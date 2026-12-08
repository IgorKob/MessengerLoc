using System.Globalization;
using System.Text;
using System.Threading.Channels;
using MessengerLoc.Core;
using MessengerLoc.Core.Models;
using MessengerLoc.Tui.Rendering;

namespace MessengerLoc.Tui.Ui;

public sealed class TuiApp : IAsyncDisposable
{
    private enum FocusArea
    {
        Contacts,
        Filter,
        Messages,
        Composer,
        ProfileModal,
        GroupModal,
        DeleteConfirmModal
    }

    private enum SidebarCategory
    {
        All = 0,
        Direct = 1,
        Groups = 2
    }

    private sealed record ChatListEntry(
        Guid Id,
        ConversationKind Kind,
        string Title,
        string AvatarColorHex,
        string Tag,
        RgbColor TagColor,
        string Subline,
        RgbColor SublineColor,
        int UnreadCount,
        bool IsOnline,
        bool IsTyping,
        DateTimeOffset? LastMessageAtUtc,
        PeerInfo? Peer,
        GroupConversation? Group);

    private sealed record ToastMessage(
        string Title,
        string Body,
        RgbColor Accent,
        DateTimeOffset ExpiresAtUtc,
        Guid? TargetConversationId = null,
        ConversationKind TargetKind = ConversationKind.Direct);

    private readonly record struct Rect(int X, int Y, int Width, int Height)
    {
        public bool Contains(int px, int py) =>
            px >= X && px < X + Width && py >= Y && py < Y + Height;
    }

    private sealed record HitTarget(Rect Bounds, Func<MouseAction, bool> Matches, Func<MouseAction, Task> Handler);

    private static readonly char[] SpinnerFrames = ['⠋', '⠙', '⠹', '⠸', '⠼', '⠴', '⠦', '⠧', '⠇', '⠏'];

    private readonly MessengerNode _node;
    private readonly CellBuffer _buffer = new();
    private readonly InputReader _input = new();
    private readonly List<HitTarget> _hitTargets = [];
    private readonly Channel<Action> _uiQueue = Channel.CreateUnbounded<Action>();
    private readonly CancellationTokenSource _cts = new();
    private CancellationTokenSource? _loadConversationCts;

    private Action<PeerInfo>? _peerUpdatedHandler;
    private Action<GroupConversation>? _groupUpdatedHandler;
    private Action<Guid>? _groupRemovedHandler;
    private Action? _publicRoomsChangedHandler;
    private Action<ChatMessage>? _messageReceivedHandler;
    private Action<ChatMessage>? _messageUpdatedHandler;
    private Action<Guid, MessageDeliveryState>? _messageStateChangedHandler;
    private Action<Guid, bool>? _typingChangedHandler;
    private Action<UserProfile>? _profileChangedHandler;

    private IReadOnlyList<PeerInfo> _allPeers = [];
    private IReadOnlyList<GroupConversation> _allGroups = [];
    private IReadOnlyList<GroupConversation> _publicRooms = [];
    private List<ChatListEntry> _filteredEntries = [];

    private Guid? _selectedConversationId;
    private ConversationKind _selectedKind = ConversationKind.Direct;
    private List<ChatMessage> _activeMessages = [];
    private Guid? _selectedMessageId;
    private Guid? _editingMessageId;
    private Guid? _pendingDeleteMessageId;

    private FocusArea _focus = FocusArea.Contacts;
    private FocusArea _focusBeforeModal = FocusArea.Contacts;
    private SidebarCategory _category = SidebarCategory.All;

    private string _filterText = string.Empty;
    private int _contactsScrollOffset;
    private readonly StringBuilder _composer = new();
    private int _composerCursor;
    private int _chatScrollFromBottom;

    // Typing debounce state
    private bool _sentTypingState;
    private DateTimeOffset _lastKeyTypedUtc = DateTimeOffset.MinValue;

    // Profile modal state
    private int _modalFieldIndex; // 0 = name, 1 = status, 2 = statusText
    private string _modalName = string.Empty;
    private PeerStatus _modalStatus = PeerStatus.Online;
    private string _modalStatusText = string.Empty;

    // Group modal state
    private int _groupModalSection; // 0 = title, 1 = kind, 2 = members
    private string _groupModalTitle = string.Empty;
    private GroupKind _groupModalKind = GroupKind.Private;
    private readonly HashSet<Guid> _groupModalMembers = [];
    private int _groupMemberCursor;

    private ToastMessage? _toast;
    private int _spinnerTick;
    private bool _ensureSelectedContactVisible;
    private bool _dirty = true;

    public TuiApp(MessengerNode node)
    {
        _node = node;
        SubscribeToNode();
    }

    public async Task RunAsync()
    {
        using var console = new ConsoleNative();
        RefreshAllSnapshots();

        var lastSpinUpdate = DateTimeOffset.UtcNow;

        while (!_cts.IsCancellationRequested)
        {
            while (_uiQueue.Reader.TryRead(out var action))
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    ShowToast("Ошибка UI", ex.Message, Theme.Busy);
                }

                _dirty = true;
            }

            foreach (var ev in _input.PollEvents())
            {
                switch (ev)
                {
                    case KeyInputEvent keyEv:
                        await HandleKeyAsync(keyEv.Key).ConfigureAwait(false);
                        _dirty = true;
                        break;
                    case MouseInputEvent mouseEv:
                        await HandleMouseAsync(mouseEv).ConfigureAwait(false);
                        _dirty = true;
                        break;
                    case ResizeInputEvent:
                        _dirty = true;
                        break;
                }
            }

            var now = DateTimeOffset.UtcNow;

            if (_sentTypingState && now - _lastKeyTypedUtc > TimeSpan.FromSeconds(2.5))
            {
                _sentTypingState = false;
                SendCurrentTyping(false);
            }

            if (_toast is not null && now >= _toast.ExpiresAtUtc)
            {
                _toast = null;
                _dirty = true;
            }

            if (now - lastSpinUpdate >= TimeSpan.FromMilliseconds(100))
            {
                lastSpinUpdate = now;
                if (_allPeers.Any(p => p.IsTyping) ||
                    _allGroups.Any(g => g.TypingMembers.Count > 0) ||
                    _activeMessages.Any(m => m.DeliveryState == MessageDeliveryState.Sending))
                {
                    _spinnerTick = (_spinnerTick + 1) % SpinnerFrames.Length;
                    _dirty = true;
                }
            }

            var (w, h) = GetWindowSizeSafe();
            if (w != _buffer.Width || h != _buffer.Height)
            {
                _dirty = true;
            }

            if (_dirty)
            {
                _dirty = false;
                RenderFrame(w, h);
                _buffer.Flush();
            }

            await Task.Delay(30, _cts.Token).ConfigureAwait(false);
        }
    }

    private void SubscribeToNode()
    {
        _peerUpdatedHandler = peer => _uiQueue.Writer.TryWrite(() =>
        {
            var prev = _allPeers.FirstOrDefault(p => p.PeerId == peer.PeerId);
            RefreshAllSnapshots();

            if ((prev is null || prev.Status == PeerStatus.Offline) && peer.Status != PeerStatus.Offline)
            {
                ShowToast("Пир в сети", $"{peer.DisplayName} [{peer.ClientKind}] подключился", Theme.Online, peer.PeerId, ConversationKind.Direct);
            }
        });
        _node.PeerUpdated += _peerUpdatedHandler;

        _groupUpdatedHandler = group => _uiQueue.Writer.TryWrite(() =>
        {
            var prev = _allGroups.FirstOrDefault(g => g.GroupId == group.GroupId);
            RefreshAllSnapshots();

            if (prev is null)
            {
                ShowToast("Новая группа", $"{group.Title} ({group.MemberIds.Count} уч.)", Theme.Mauve, group.GroupId, ConversationKind.Group);
            }
        });
        _node.GroupUpdated += _groupUpdatedHandler;

        _groupRemovedHandler = groupId => _uiQueue.Writer.TryWrite(() =>
        {
            if (_selectedConversationId == groupId)
            {
                _selectedConversationId = null;
                _activeMessages = [];
                _node.SetActiveConversation(null);
            }

            RefreshAllSnapshots();
        });
        _node.GroupRemoved += _groupRemovedHandler;

        _publicRoomsChangedHandler = () => _uiQueue.Writer.TryWrite(RefreshAllSnapshots);
        _node.PublicRoomsChanged += _publicRoomsChangedHandler;

        _messageReceivedHandler = msg => _uiQueue.Writer.TryWrite(() =>
        {
            RefreshAllSnapshots();

            if (_selectedConversationId == msg.ConversationId)
            {
                if (_activeMessages.All(m => m.MessageId != msg.MessageId))
                {
                    _activeMessages.Add(msg);
                }

                if (_chatScrollFromBottom > 0 && !msg.IsOutgoing)
                {
                    _chatScrollFromBottom++;
                }
                else
                {
                    _chatScrollFromBottom = 0;
                }
            }
            else if (!msg.IsOutgoing)
            {
                var sender = _allPeers.FirstOrDefault(p => p.PeerId == msg.SenderId)?.DisplayName ?? msg.SenderName ?? "Peer";
                var title = msg.ConversationKind == ConversationKind.Group
                    ? $"{_allGroups.FirstOrDefault(g => g.GroupId == msg.ConversationId)?.Title ?? "Группа"} · {sender}"
                    : $"Сообщение от {sender}";
                ShowToast(title, msg.Text, Theme.Accent, msg.ConversationId, msg.ConversationKind);
            }
        });
        _node.MessageReceived += _messageReceivedHandler;

        _messageStateChangedHandler = (msgId, state) => _uiQueue.Writer.TryWrite(() =>
        {
            var idx = _activeMessages.FindIndex(m => m.MessageId == msgId);
            if (idx >= 0)
            {
                _activeMessages[idx] = _activeMessages[idx] with { DeliveryState = state };
            }
        });
        _node.MessageStateChanged += _messageStateChangedHandler;

        _messageUpdatedHandler = msg => _uiQueue.Writer.TryWrite(() =>
        {
            RefreshAllSnapshots();
            if (_selectedConversationId == msg.ConversationId)
            {
                var idx = _activeMessages.FindIndex(m => m.MessageId == msg.MessageId);
                if (idx >= 0)
                {
                    _activeMessages[idx] = msg;
                }
            }

            if (_editingMessageId == msg.MessageId && msg.IsDeleted)
            {
                _editingMessageId = null;
                _composer.Clear();
                _composerCursor = 0;
            }
        });
        _node.MessageUpdated += _messageUpdatedHandler;

        _typingChangedHandler = (_, _) => _uiQueue.Writer.TryWrite(RefreshAllSnapshots);
        _node.TypingChanged += _typingChangedHandler;

        _profileChangedHandler = _ => _uiQueue.Writer.TryWrite(() => _dirty = true);
        _node.ProfileChanged += _profileChangedHandler;
    }

    private void RefreshAllSnapshots()
    {
        _allPeers = _node.GetPeers();
        _allGroups = _node.GetGroups();
        _publicRooms = _node.GetAvailablePublicRooms();
        ApplyFilter();
    }

    private void ShowToast(
        string title,
        string body,
        RgbColor accent,
        Guid? targetConversationId = null,
        ConversationKind targetKind = ConversationKind.Direct)
    {
        _toast = new ToastMessage(title, body, accent, DateTimeOffset.UtcNow.AddSeconds(4), targetConversationId, targetKind);
    }

    private async Task HandleMouseAsync(MouseInputEvent mouse)
    {
        for (var i = _hitTargets.Count - 1; i >= 0; i--)
        {
            var target = _hitTargets[i];
            if (target.Bounds.Contains(mouse.X, mouse.Y) && target.Matches(mouse.Action))
            {
                await target.Handler(mouse.Action).ConfigureAwait(false);
                return;
            }
        }
    }

    private void RegisterClick(int x, int y, int width, int height, Func<Task> onLeftClick)
    {
        _hitTargets.Add(new HitTarget(
            new Rect(x, y, width, height),
            action => action == MouseAction.LeftClick,
            _ => onLeftClick()));
    }

    private void RegisterMouse(int x, int y, int width, int height, Func<MouseAction, Task> handler)
    {
        _hitTargets.Add(new HitTarget(
            new Rect(x, y, width, height),
            _ => true,
            handler));
    }

    private void RegisterScroll(int x, int y, int width, int height, Func<MouseAction, Task> handler)
    {
        _hitTargets.Add(new HitTarget(
            new Rect(x, y, width, height),
            action => action is MouseAction.WheelUp or MouseAction.WheelDown,
            handler));
    }

    private static (int Width, int Height) GetWindowSizeSafe()
    {
        try
        {
            return (Math.Max(40, Console.WindowWidth), Math.Max(16, Console.WindowHeight));
        }
        catch
        {
            return (120, 35);
        }
    }

    private void ApplyFilter()
    {
        var query = _filterText.Trim();
        var entries = new List<ChatListEntry>();

        if (_category is SidebarCategory.All or SidebarCategory.Groups)
        {
            foreach (var group in _allGroups)
            {
                if (!string.IsNullOrEmpty(query) &&
                    !group.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var isTyping = group.TypingMembers.Count > 0;
                string subline;
                RgbColor subColor;
                if (isTyping)
                {
                    subline = $"{SpinnerFrames[_spinnerTick]} {string.Join(", ", group.TypingMembers)}...";
                    subColor = Theme.Accent;
                }
                else if (!string.IsNullOrWhiteSpace(group.LastMessagePreview))
                {
                    subline = group.LastMessagePreview.Replace('\n', ' ');
                    subColor = Theme.TextSecondary;
                }
                else
                {
                    subline = $"{group.MemberIds.Count} уч.";
                    subColor = Theme.TextMuted;
                }

                entries.Add(new ChatListEntry(
                    group.GroupId,
                    ConversationKind.Group,
                    group.Title,
                    group.AvatarColorHex,
                    group.Kind == GroupKind.PublicRoom ? "[LAN]" : "[GRP]",
                    group.Kind == GroupKind.PublicRoom ? Theme.Teal : Theme.Mauve,
                    subline,
                    subColor,
                    group.UnreadCount,
                    IsOnline: true,
                    IsTyping: isTyping,
                    group.LastMessageAtUtc,
                    Peer: null,
                    Group: group));
            }
        }

        if (_category is SidebarCategory.All or SidebarCategory.Direct)
        {
            foreach (var peer in _allPeers)
            {
                if (!string.IsNullOrEmpty(query) &&
                    !peer.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                    !peer.EndPoint.ToString().Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var (_, _, statusLabel) = GetStatusStyle(peer.Status);
                string subline;
                RgbColor subColor;
                if (peer.IsTyping)
                {
                    subline = $"{SpinnerFrames[_spinnerTick]} печатает...";
                    subColor = Theme.Accent;
                }
                else if (!string.IsNullOrWhiteSpace(peer.LastMessagePreview))
                {
                    subline = peer.LastMessagePreview.Replace('\n', ' ');
                    subColor = Theme.TextSecondary;
                }
                else if (!string.IsNullOrWhiteSpace(peer.StatusText))
                {
                    subline = peer.StatusText;
                    subColor = Theme.TextMuted;
                }
                else
                {
                    subline = statusLabel;
                    subColor = Theme.TextMuted;
                }

                entries.Add(new ChatListEntry(
                    peer.PeerId,
                    ConversationKind.Direct,
                    peer.DisplayName,
                    peer.AvatarColorHex,
                    peer.ClientKind == ClientKind.Unknown ? string.Empty : $"[{peer.ClientKind}]",
                    peer.ClientKind == ClientKind.Gui ? Theme.Mauve : Theme.Teal,
                    subline,
                    subColor,
                    peer.UnreadCount,
                    IsOnline: peer.Status != PeerStatus.Offline,
                    IsTyping: peer.IsTyping,
                    peer.LastMessageAtUtc,
                    Peer: peer,
                    Group: null));
            }
        }

        _filteredEntries = entries
            .OrderBy(e => e.IsOnline ? 0 : 1)
            .ThenByDescending(e => e.LastMessageAtUtc ?? DateTimeOffset.MinValue)
            .ThenBy(e => e.Kind == ConversationKind.Group ? 0 : 1)
            .ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void RunBackground(Func<Task> work, string? errorTitle = null)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrWhiteSpace(errorTitle))
                {
                    _uiQueue.Writer.TryWrite(() => ShowToast(errorTitle, ex.Message, Theme.Busy));
                }
            }
        });
    }

    private Task SelectConversationAsync(Guid conversationId, ConversationKind kind, bool focusComposer)
    {
        _selectedConversationId = conversationId;
        _selectedKind = kind;
        _chatScrollFromBottom = 0;
        _selectedMessageId = null;
        _pendingDeleteMessageId = null;
        if (_editingMessageId.HasValue)
        {
            _editingMessageId = null;
            _composer.Clear();
            _composerCursor = 0;
        }
        _activeMessages = [];
        _node.SetActiveConversation(conversationId);

        if (focusComposer)
        {
            _focus = FocusArea.Composer;
        }

        _loadConversationCts?.Cancel();
        _loadConversationCts?.Dispose();
        _loadConversationCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var ct = _loadConversationCts.Token;

        RunBackground(async () =>
        {
            var history = await _node.GetConversationMessagesAsync(conversationId, cancellationToken: ct)
                .ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            _uiQueue.Writer.TryWrite(() =>
            {
                if (!ct.IsCancellationRequested && _selectedConversationId == conversationId)
                {
                    var merged = history.ToList();
                    var existingIds = merged.Select(m => m.MessageId).ToHashSet();
                    foreach (var inFlight in _activeMessages)
                    {
                        if (inFlight.ConversationId == conversationId && existingIds.Add(inFlight.MessageId))
                        {
                            merged.Add(inFlight);
                        }
                    }

                    _activeMessages = merged;
                    _chatScrollFromBottom = 0;
                }
            });

            await _node.MarkConversationReadAsync(conversationId, ct).ConfigureAwait(false);
            _uiQueue.Writer.TryWrite(RefreshAllSnapshots);
        });

        return Task.CompletedTask;
    }

    private async Task HandleKeyAsync(ConsoleKeyInfo key)
    {
        if ((key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.Q) || key.Key == ConsoleKey.F10)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            return;
        }

        if (_focus == FocusArea.ProfileModal)
        {
            await HandleModalKeyAsync(key).ConfigureAwait(false);
            return;
        }

        if (_focus == FocusArea.GroupModal)
        {
            await HandleGroupModalKeyAsync(key).ConfigureAwait(false);
            return;
        }

        if (_focus == FocusArea.DeleteConfirmModal)
        {
            HandleDeleteModalKey(key);
            return;
        }

        if (key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key == ConsoleKey.E)
        {
            StartEditingSelectedOrLast();
            return;
        }

        if (key.Key == ConsoleKey.F2)
        {
            OpenProfileModal();
            return;
        }

        if (key.Key == ConsoleKey.F3)
        {
            OpenGroupModal();
            return;
        }

        if (key.Key == ConsoleKey.Tab)
        {
            if (_selectedConversationId.HasValue)
            {
                _focus = _focus == FocusArea.Composer ? FocusArea.Contacts : FocusArea.Composer;
            }
            else
            {
                _focus = FocusArea.Contacts;
            }

            return;
        }

        if (key.Key == ConsoleKey.PageUp)
        {
            _chatScrollFromBottom += 5;
            return;
        }

        if (key.Key == ConsoleKey.PageDown)
        {
            _chatScrollFromBottom = Math.Max(0, _chatScrollFromBottom - 5);
            return;
        }

        if (key.Modifiers.HasFlag(ConsoleModifiers.Alt) && key.Key == ConsoleKey.UpArrow)
        {
            _chatScrollFromBottom++;
            return;
        }

        if (key.Modifiers.HasFlag(ConsoleModifiers.Alt) && key.Key == ConsoleKey.DownArrow)
        {
            _chatScrollFromBottom = Math.Max(0, _chatScrollFromBottom - 1);
            return;
        }

        switch (_focus)
        {
            case FocusArea.Contacts:
                await HandleContactsKeyAsync(key).ConfigureAwait(false);
                break;
            case FocusArea.Filter:
                HandleFilterKey(key);
                break;
            case FocusArea.Messages:
                HandleMessagesKey(key);
                break;
            case FocusArea.Composer:
                await HandleComposerKeyAsync(key).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleContactsKeyAsync(ConsoleKeyInfo key)
    {
        if (key.KeyChar == '/')
        {
            _focus = FocusArea.Filter;
            return;
        }

        if (key.Key == ConsoleKey.Escape && _filterText.Length > 0)
        {
            _filterText = string.Empty;
            ApplyFilter();
            return;
        }

        if (_filteredEntries.Count == 0)
        {
            return;
        }

        var currentIdx = _selectedConversationId.HasValue
            ? _filteredEntries.FindIndex(e => e.Id == _selectedConversationId.Value)
            : -1;

        if (key.Key == ConsoleKey.DownArrow)
        {
            var nextIdx = currentIdx < 0 ? 0 : Math.Min(_filteredEntries.Count - 1, currentIdx + 1);
            var target = _filteredEntries[nextIdx];
            _ensureSelectedContactVisible = true;
            await SelectConversationAsync(target.Id, target.Kind, focusComposer: false).ConfigureAwait(false);
        }
        else if (key.Key == ConsoleKey.UpArrow)
        {
            var prevIdx = currentIdx <= 0 ? 0 : currentIdx - 1;
            var target = _filteredEntries[prevIdx];
            _ensureSelectedContactVisible = true;
            await SelectConversationAsync(target.Id, target.Kind, focusComposer: false).ConfigureAwait(false);
        }
        else if (key.Key == ConsoleKey.Enter)
        {
            var target = currentIdx >= 0 ? _filteredEntries[currentIdx] : _filteredEntries[0];
            await SelectConversationAsync(target.Id, target.Kind, focusComposer: true).ConfigureAwait(false);
        }
    }

    private void HandleFilterKey(ConsoleKeyInfo key)
    {
        if (key.Key == ConsoleKey.Escape)
        {
            _filterText = string.Empty;
            ApplyFilter();
            _focus = FocusArea.Contacts;
            return;
        }

        if (key.Key == ConsoleKey.Enter)
        {
            _focus = FocusArea.Contacts;
            return;
        }

        if (key.Key == ConsoleKey.Backspace && _filterText.Length > 0)
        {
            _filterText = _filterText[..^1];
            ApplyFilter();
            return;
        }

        if (!char.IsControl(key.KeyChar))
        {
            _filterText += key.KeyChar;
            ApplyFilter();
        }
    }

    private async Task HandleComposerKeyAsync(ConsoleKeyInfo key)
    {
        if (key.Key == ConsoleKey.Escape)
        {
            if (_editingMessageId.HasValue)
            {
                _editingMessageId = null;
                _composer.Clear();
                _composerCursor = 0;
                return;
            }

            _focus = FocusArea.Contacts;
            return;
        }

        if (key.Key == ConsoleKey.UpArrow && _composer.Length == 0 && _activeMessages.Count > 0 && !_editingMessageId.HasValue)
        {
            _selectedMessageId = _activeMessages[^1].MessageId;
            _focus = FocusArea.Messages;
            return;
        }

        if (key.Key == ConsoleKey.Enter && !_selectedConversationId.HasValue)
        {
            return;
        }

        if (key.Key == ConsoleKey.Enter && key.Modifiers.HasFlag(ConsoleModifiers.Shift))
        {
            _composer.Insert(_composerCursor, '\n');
            _composerCursor++;
            return;
        }

        if (key.Key == ConsoleKey.Enter)
        {
            await SendCurrentComposerAsync().ConfigureAwait(false);
            return;
        }

        switch (key.Key)
        {
            case ConsoleKey.LeftArrow:
                _composerCursor = Math.Max(0, _composerCursor - 1);
                return;
            case ConsoleKey.RightArrow:
                _composerCursor = Math.Min(_composer.Length, _composerCursor + 1);
                return;
            case ConsoleKey.Home:
                _composerCursor = 0;
                return;
            case ConsoleKey.End:
                _composerCursor = _composer.Length;
                return;
            case ConsoleKey.Backspace:
                if (_composerCursor > 0)
                {
                    _composer.Remove(_composerCursor - 1, 1);
                    _composerCursor--;
                    NotifyTyping();
                }

                return;
            case ConsoleKey.Delete:
                if (_composerCursor < _composer.Length)
                {
                    _composer.Remove(_composerCursor, 1);
                    NotifyTyping();
                }

                return;
        }

        if (!char.IsControl(key.KeyChar))
        {
            _composer.Insert(_composerCursor, key.KeyChar);
            _composerCursor++;
            NotifyTyping();
        }
    }

    private Task SendCurrentComposerAsync()
    {
        var text = _composer.ToString().Trim();
        if (text.Length == 0 || !_selectedConversationId.HasValue)
        {
            return Task.CompletedTask;
        }

        if (_editingMessageId is { } editingId)
        {
            _editingMessageId = null;
            _selectedMessageId = editingId;
            _composer.Clear();
            _composerCursor = 0;

            RunBackground(
                () => _node.EditMessageAsync(editingId, text, _cts.Token),
                "Ошибка редактирования");
            return Task.CompletedTask;
        }

        var targetId = _selectedConversationId.Value;
        var kind = _selectedKind;

        _composer.Clear();
        _composerCursor = 0;
        _chatScrollFromBottom = 0;

        if (_sentTypingState)
        {
            _sentTypingState = false;
            SendCurrentTyping(false);
        }

        RunBackground(
            () => kind == ConversationKind.Group
                ? _node.SendGroupMessageAsync(targetId, text, _cts.Token)
                : _node.SendMessageAsync(targetId, text, _cts.Token),
            "Ошибка отправки");

        return Task.CompletedTask;
    }

    private void StartEditingMessage(ChatMessage msg)
    {
        if (!msg.IsOutgoing || msg.IsDeleted)
        {
            return;
        }

        _editingMessageId = msg.MessageId;
        _selectedMessageId = msg.MessageId;
        _composer.Clear();
        _composer.Append(msg.Text);
        _composerCursor = _composer.Length;
        _focus = FocusArea.Composer;
    }

    private void StartEditingSelectedOrLast()
    {
        var selected = _selectedMessageId.HasValue
            ? _activeMessages.FirstOrDefault(m => m.MessageId == _selectedMessageId.Value)
            : null;
        if (selected is not null && selected.IsOutgoing && !selected.IsDeleted)
        {
            StartEditingMessage(selected);
            return;
        }

        var lastMine = _activeMessages.LastOrDefault(m => m.IsOutgoing && !m.IsDeleted);
        if (lastMine is not null)
        {
            StartEditingMessage(lastMine);
        }
    }

    private void OpenDeleteConfirmModal(ChatMessage msg)
    {
        if (!msg.IsOutgoing || msg.IsDeleted)
        {
            return;
        }

        _pendingDeleteMessageId = msg.MessageId;
        _focusBeforeModal = FocusArea.Messages;
        _focus = FocusArea.DeleteConfirmModal;
    }

    private void HandleMessagesKey(ConsoleKeyInfo key)
    {
        if (key.Key == ConsoleKey.Escape)
        {
            _selectedMessageId = null;
            _focus = FocusArea.Composer;
            return;
        }

        if (_activeMessages.Count == 0)
        {
            _focus = FocusArea.Composer;
            return;
        }

        var idx = _selectedMessageId.HasValue
            ? _activeMessages.FindIndex(m => m.MessageId == _selectedMessageId.Value)
            : _activeMessages.Count - 1;
        if (idx < 0) idx = _activeMessages.Count - 1;

        if (key.Key == ConsoleKey.UpArrow)
        {
            idx = Math.Max(0, idx - 1);
            _selectedMessageId = _activeMessages[idx].MessageId;
            return;
        }

        if (key.Key == ConsoleKey.DownArrow)
        {
            if (idx >= _activeMessages.Count - 1)
            {
                _selectedMessageId = null;
                _focus = FocusArea.Composer;
                return;
            }

            _selectedMessageId = _activeMessages[idx + 1].MessageId;
            return;
        }

        var current = _activeMessages[idx];
        if (key.Key is ConsoleKey.E or ConsoleKey.F4 or ConsoleKey.Enter)
        {
            if (current.IsOutgoing && !current.IsDeleted)
            {
                StartEditingMessage(current);
            }
            else
            {
                ShowToast("Недоступно", "Можно редактировать только свои сообщения", Theme.Away);
            }

            return;
        }

        if (key.Key is ConsoleKey.Delete or ConsoleKey.Backspace or ConsoleKey.D)
        {
            if (current.IsOutgoing && !current.IsDeleted)
            {
                OpenDeleteConfirmModal(current);
            }
            else
            {
                ShowToast("Недоступно", "Можно удалять только свои сообщения", Theme.Away);
            }
        }
    }

    private void HandleDeleteModalKey(ConsoleKeyInfo key)
    {
        if (key.Key == ConsoleKey.Escape)
        {
            _pendingDeleteMessageId = null;
            _focus = _focusBeforeModal;
            return;
        }

        if (key.Key == ConsoleKey.Enter)
        {
            ConfirmDeleteMessage();
        }
    }

    private void ConfirmDeleteMessage()
    {
        var id = _pendingDeleteMessageId;
        _pendingDeleteMessageId = null;
        _focus = FocusArea.Messages;
        if (id.HasValue)
        {
            RunBackground(() => _node.DeleteMessageAsync(id.Value, _cts.Token), "Ошибка удаления");
        }
    }

    private void NotifyTyping()
    {
        if (!_selectedConversationId.HasValue)
        {
            return;
        }

        _lastKeyTypedUtc = DateTimeOffset.UtcNow;
        if (!_sentTypingState)
        {
            _sentTypingState = true;
            SendCurrentTyping(true);
        }
    }

    private void SendCurrentTyping(bool isTyping)
    {
        if (!_selectedConversationId.HasValue)
        {
            return;
        }

        var targetId = _selectedConversationId.Value;
        var kind = _selectedKind;
        RunBackground(() => kind == ConversationKind.Group
            ? _node.SendGroupTypingAsync(targetId, isTyping, _cts.Token)
            : _node.SendTypingAsync(targetId, isTyping, _cts.Token));
    }

    private void OpenProfileModal()
    {
        _focusBeforeModal = _focus is FocusArea.ProfileModal or FocusArea.GroupModal ? FocusArea.Contacts : _focus;
        _focus = FocusArea.ProfileModal;
        _modalFieldIndex = 0;
        _modalName = _node.Profile.DisplayName;
        _modalStatus = _node.Profile.Status == PeerStatus.Offline ? PeerStatus.Online : _node.Profile.Status;
        _modalStatusText = _node.Profile.StatusText;
    }

    private void OpenGroupModal()
    {
        _focusBeforeModal = _focus is FocusArea.ProfileModal or FocusArea.GroupModal ? FocusArea.Contacts : _focus;
        _focus = FocusArea.GroupModal;
        _groupModalSection = 0;
        _groupModalTitle = string.Empty;
        _groupModalKind = GroupKind.Private;
        _groupModalMembers.Clear();
        _groupMemberCursor = 0;
    }

    private async Task HandleModalKeyAsync(ConsoleKeyInfo key)
    {
        if (key.Key == ConsoleKey.Escape)
        {
            _focus = _focusBeforeModal;
            return;
        }

        if (key.Key is ConsoleKey.Tab or ConsoleKey.DownArrow)
        {
            _modalFieldIndex = (_modalFieldIndex + 1) % 3;
            return;
        }

        if (key.Key == ConsoleKey.UpArrow)
        {
            _modalFieldIndex = (_modalFieldIndex + 2) % 3;
            return;
        }

        if (key.Key == ConsoleKey.Enter)
        {
            SaveProfileFromModal();
            return;
        }

        if (_modalFieldIndex == 1)
        {
            PeerStatus[] statuses = [PeerStatus.Online, PeerStatus.Away, PeerStatus.Busy];
            var idx = Array.IndexOf(statuses, _modalStatus);
            if (idx < 0) idx = 0;
            if (key.Key is ConsoleKey.RightArrow or ConsoleKey.Spacebar)
            {
                _modalStatus = statuses[(idx + 1) % statuses.Length];
            }
            else if (key.Key == ConsoleKey.LeftArrow)
            {
                _modalStatus = statuses[(idx + statuses.Length - 1) % statuses.Length];
            }

            return;
        }

        ref var target = ref _modalFieldIndex == 0 ? ref _modalName : ref _modalStatusText;
        if (key.Key == ConsoleKey.Backspace && target.Length > 0)
        {
            target = target[..^1];
        }
        else if (!char.IsControl(key.KeyChar) && target.Length < 40)
        {
            target += key.KeyChar;
        }
    }

    private async Task HandleGroupModalKeyAsync(ConsoleKeyInfo key)
    {
        if (key.Key == ConsoleKey.Escape)
        {
            _focus = _focusBeforeModal;
            return;
        }

        if (key.Key == ConsoleKey.Tab)
        {
            _groupModalSection = (_groupModalSection + 1) % 3;
            return;
        }

        if (key.Key == ConsoleKey.Enter)
        {
            await CreateGroupFromModalAsync().ConfigureAwait(false);
            return;
        }

        switch (_groupModalSection)
        {
            case 0:
                if (key.Key == ConsoleKey.Backspace && _groupModalTitle.Length > 0)
                {
                    _groupModalTitle = _groupModalTitle[..^1];
                }
                else if (key.Key == ConsoleKey.DownArrow)
                {
                    _groupModalSection = 1;
                }
                else if (!char.IsControl(key.KeyChar) && _groupModalTitle.Length < 36)
                {
                    _groupModalTitle += key.KeyChar;
                }

                break;

            case 1:
                if (key.Key is ConsoleKey.LeftArrow or ConsoleKey.RightArrow or ConsoleKey.Spacebar)
                {
                    _groupModalKind = _groupModalKind == GroupKind.Private
                        ? GroupKind.PublicRoom
                        : GroupKind.Private;
                }
                else if (key.Key == ConsoleKey.DownArrow)
                {
                    _groupModalSection = 2;
                }
                else if (key.Key == ConsoleKey.UpArrow)
                {
                    _groupModalSection = 0;
                }

                break;

            case 2:
                if (_allPeers.Count == 0) return;
                if (key.Key == ConsoleKey.DownArrow)
                {
                    _groupMemberCursor = Math.Min(_allPeers.Count - 1, _groupMemberCursor + 1);
                }
                else if (key.Key == ConsoleKey.UpArrow)
                {
                    if (_groupMemberCursor == 0)
                    {
                        _groupModalSection = 1;
                    }
                    else
                    {
                        _groupMemberCursor--;
                    }
                }
                else if (key.Key == ConsoleKey.Spacebar)
                {
                    var pid = _allPeers[_groupMemberCursor].PeerId;
                    if (!_groupModalMembers.Remove(pid))
                    {
                        _groupModalMembers.Add(pid);
                    }
                }

                break;
        }
    }

    private void SaveProfileFromModal()
    {
        var name = _modalName;
        var status = _modalStatus;
        var statusText = _modalStatusText;
        _focus = _focusBeforeModal;
        ShowToast("Профиль обновлён", $"{name} · {status}", Theme.Online);

        RunBackground(() => _node.UpdateProfileAsync(name, status, statusText, _cts.Token), "Ошибка профиля");
    }

    private Task CreateGroupFromModalAsync()
    {
        var title = string.IsNullOrWhiteSpace(_groupModalTitle)
            ? (_groupModalKind == GroupKind.PublicRoom ? "#general" : "Новая группа")
            : _groupModalTitle.Trim();
        var kind = _groupModalKind;
        var members = _groupModalMembers.ToArray();

        _focus = FocusArea.Composer;

        RunBackground(async () =>
        {
            var created = await _node.CreateGroupAsync(title, kind, members, _cts.Token).ConfigureAwait(false);
            _uiQueue.Writer.TryWrite(() =>
                _ = SelectConversationAsync(created.GroupId, ConversationKind.Group, focusComposer: true));
        }, "Ошибка создания группы");

        return Task.CompletedTask;
    }

    private void JoinPublicRoomFromModal(Guid roomId)
    {
        _focus = FocusArea.Composer;
        RunBackground(async () =>
        {
            var joined = await _node.JoinPublicRoomAsync(roomId, _cts.Token).ConfigureAwait(false);
            if (joined is not null)
            {
                _uiQueue.Writer.TryWrite(() =>
                    _ = SelectConversationAsync(joined.GroupId, ConversationKind.Group, focusComposer: true));
            }
        }, "Ошибка входа в комнату");
    }

    private void RenderFrame(int width, int height)
    {
        _hitTargets.Clear();
        _buffer.EnsureSize(width, height);
        _buffer.Clear(Theme.TextPrimary, Theme.BgBase);

        RenderHeader(width);

        var bodyTop = 3;
        var bodyHeight = Math.Max(6, height - 4);
        var minChatWidth = Math.Min(20, Math.Max(14, width / 2));
        var maxSidebarWidth = Math.Max(18, width - minChatWidth);
        var sidebarWidth = Math.Clamp((int)(width * 0.30), Math.Min(24, maxSidebarWidth), Math.Min(42, maxSidebarWidth));
        var chatWidth = Math.Max(1, width - sidebarWidth);

        RenderSidebar(0, bodyTop, sidebarWidth, bodyHeight);
        RenderChatPane(sidebarWidth, bodyTop, chatWidth, bodyHeight);
        RenderFooter(width, height - 1);

        if (_toast is not null)
        {
            RenderToast(width, _toast);
        }

        if (_focus == FocusArea.ProfileModal)
        {
            RenderProfileModal(width, height);
        }
        else if (_focus == FocusArea.GroupModal)
        {
            RenderGroupModal(width, height);
        }
        else if (_focus == FocusArea.DeleteConfirmModal)
        {
            RenderDeleteConfirmModal(width, height);
        }
    }

    private void RenderHeader(int width)
    {
        DrawingPrimitives.FillRect(_buffer, 0, 0, width, 3, Theme.BgHeader);

        for (var x = 0; x < width; x++)
        {
            _buffer.SetCell(x, 2, '─', Theme.BorderIdle, Theme.BgHeader);
        }

        DrawingPrimitives.DrawText(_buffer, 2, 1, "◈", Theme.Accent, Theme.BgHeader, 1, CellStyle.Bold);
        DrawingPrimitives.DrawText(_buffer, 4, 1, "MessengerLoc", Theme.TextPrimary, Theme.BgHeader, 16, CellStyle.Bold);
        DrawingPrimitives.DrawBadge(_buffer, 17, 1, "LAN P2P", Theme.Mauve, Theme.BgSurface);

        var profile = _node.Profile;
        var (statusIcon, statusColor, statusName) = GetStatusStyle(profile.Status);
        var onlineCount = _allPeers.Count(p => p.Status != PeerStatus.Offline);
        var rightInfo = $"{statusIcon} {profile.DisplayName} ({statusName})  ·  {_node.LocalAddress}:{_node.ListeningPort}  ·  Online: {onlineCount}";

        var startX = Math.Max(28, width - rightInfo.Length - 2);
        var profileLabel = $"{profile.DisplayName} ({statusName})";
        DrawingPrimitives.DrawText(_buffer, startX, 1, statusIcon.ToString(), statusColor, Theme.BgHeader, 1, CellStyle.Bold);
        DrawingPrimitives.DrawText(_buffer, startX + 2, 1, profileLabel, Theme.TextPrimary, Theme.BgHeader, width - startX - 4, CellStyle.Bold);

        RegisterClick(startX, 0, Math.Min(width - startX, profileLabel.Length + 3), 3, () =>
        {
            OpenProfileModal();
            return Task.CompletedTask;
        });

        var suffixOffset = startX + 2 + profileLabel.Length;
        if (suffixOffset + 4 < width)
        {
            var netPart = $"  ·  {_node.LocalAddress}:{_node.ListeningPort}  ·  Online: {onlineCount}";
            DrawingPrimitives.DrawText(_buffer, suffixOffset, 1, netPart, Theme.TextMuted, Theme.BgHeader, width - suffixOffset - 1);
        }
    }

    private void RenderSidebar(int x, int y, int width, int height)
    {
        var focused = _focus is FocusArea.Contacts or FocusArea.Filter;
        var border = focused ? Theme.BorderFocus : Theme.BorderIdle;

        DrawingPrimitives.DrawRoundedBox(_buffer, x, y, width, height, border, Theme.BgPanel, "Chats", focused ? Theme.Accent : Theme.TextSecondary);

        // "+ Group" button in top-right of sidebar border
        var roomHint = _publicRooms.Count > 0 ? $" +Группа ({_publicRooms.Count}) " : " +Группа ";
        var addBtnX = Math.Max(x + 9, x + width - roomHint.Length - 2);
        var addBtnBg = _publicRooms.Count > 0 ? Theme.Away : Theme.BgSurface;
        var addBtnFg = _publicRooms.Count > 0 ? Theme.TextDark : Theme.Accent;
        DrawingPrimitives.DrawText(_buffer, addBtnX, y, roomHint, addBtnFg, addBtnBg, roomHint.Length, CellStyle.Bold);
        RegisterClick(addBtnX, y, roomHint.Length, 1, () =>
        {
            OpenGroupModal();
            return Task.CompletedTask;
        });

        var innerW = Math.Max(4, width - 2);
        var filterBorder = _focus == FocusArea.Filter ? Theme.BorderFocus : Theme.BorderIdle;
        DrawingPrimitives.DrawRoundedBox(_buffer, x + 1, y + 1, innerW, 3, filterBorder, Theme.BgBase);
        RegisterClick(x + 1, y + 1, innerW, 3, () =>
        {
            _focus = FocusArea.Filter;
            return Task.CompletedTask;
        });

        var filterPlaceholder = _filterText.Length == 0 && _focus != FocusArea.Filter;
        var filterDisplay = filterPlaceholder ? "/ Поиск чатов..." : $"/ {_filterText}";
        if (_focus == FocusArea.Filter)
        {
            filterDisplay += "▌";
        }

        DrawingPrimitives.DrawText(
            _buffer,
            x + 2,
            y + 2,
            filterDisplay,
            filterPlaceholder ? Theme.TextDim : Theme.TextPrimary,
            Theme.BgBase,
            innerW - 2);

        // Category pills row
        var catY = y + 4;
        var cx = x + 2;
        cx += DrawCategoryPill(cx, catY, x + width - 1, "Все", SidebarCategory.All);
        cx += DrawCategoryPill(cx, catY, x + width - 1, "Личные", SidebarCategory.Direct);
        DrawCategoryPill(cx, catY, x + width - 1, "Группы", SidebarCategory.Groups);

        var listTop = y + 5;
        var listBottom = y + height - 1;
        var availableRows = listBottom - listTop;
        const int cardHeight = 3;
        var maxCards = Math.Max(1, availableRows / cardHeight);

        RegisterScroll(x, listTop, width, Math.Max(1, availableRows), action =>
        {
            var maxScroll = Math.Max(0, _filteredEntries.Count - maxCards);
            if (action == MouseAction.WheelUp)
            {
                _contactsScrollOffset = Math.Max(0, _contactsScrollOffset - 1);
            }
            else if (action == MouseAction.WheelDown)
            {
                _contactsScrollOffset = Math.Min(maxScroll, _contactsScrollOffset + 1);
            }

            return Task.CompletedTask;
        });

        if (_filteredEntries.Count == 0)
        {
            var msg = _allPeers.Count == 0 && _allGroups.Count == 0 ? "Поиск пиров в LAN..." : "Нет чатов";
            DrawingPrimitives.DrawText(_buffer, x + 3, listTop + 1, msg, Theme.TextMuted, Theme.BgPanel, innerW - 4, CellStyle.Italic);
            return;
        }

        var maxScrollOffset = Math.Max(0, _filteredEntries.Count - maxCards);
        _contactsScrollOffset = Math.Clamp(_contactsScrollOffset, 0, maxScrollOffset);
        var selectedIdx = _selectedConversationId.HasValue
            ? _filteredEntries.FindIndex(e => e.Id == _selectedConversationId.Value)
            : -1;
        if (_ensureSelectedContactVisible && selectedIdx >= 0)
        {
            if (selectedIdx < _contactsScrollOffset)
            {
                _contactsScrollOffset = selectedIdx;
            }
            else if (selectedIdx >= _contactsScrollOffset + maxCards)
            {
                _contactsScrollOffset = selectedIdx - maxCards + 1;
            }
        }
        _ensureSelectedContactVisible = false;

        var scrollOffset = _contactsScrollOffset;

        for (var i = 0; i < maxCards && i + scrollOffset < _filteredEntries.Count; i++)
        {
            var entry = _filteredEntries[i + scrollOffset];
            var cardY = listTop + (i * cardHeight);
            var isSelected = entry.Id == _selectedConversationId;
            var cardBg = isSelected ? Theme.BgSelected : Theme.BgPanel;

            DrawingPrimitives.FillRect(_buffer, x + 1, cardY, innerW, 2, cardBg);

            var capturedId = entry.Id;
            var capturedKind = entry.Kind;
            RegisterClick(x + 1, cardY, innerW, 2, () => SelectConversationAsync(capturedId, capturedKind, focusComposer: true));

            if (isSelected)
            {
                _buffer.SetCell(x + 1, cardY, '┃', Theme.Accent, cardBg, CellStyle.Bold);
                _buffer.SetCell(x + 1, cardY + 1, '┃', Theme.Accent, cardBg, CellStyle.Bold);
            }

            var avatarBg = RgbColor.FromHex(entry.AvatarColorHex, Theme.Accent);
            var initials = entry.Kind == ConversationKind.Group
                ? $"#{GetFirstGrapheme(entry.Title)}"
                : UserProfile.GetInitials(entry.Title);
            DrawingPrimitives.DrawBadge(_buffer, x + 2, cardY, initials, Theme.TextDark, avatarBg);

            var unreadText = entry.UnreadCount > 0 ? $" {entry.UnreadCount} " : string.Empty;
            var rightReserve = unreadText.Length + entry.Tag.Length + 2;
            var nameMaxW = Math.Max(4, innerW - 7 - rightReserve);

            DrawingPrimitives.DrawText(_buffer, x + 7, cardY, entry.Title, Theme.TextPrimary, cardBg, nameMaxW, CellStyle.Bold);

            if (entry.Tag.Length > 0)
            {
                var tagX = x + innerW - unreadText.Length - entry.Tag.Length - (unreadText.Length > 0 ? 1 : 0);
                DrawingPrimitives.DrawText(_buffer, tagX, cardY, entry.Tag, entry.TagColor, cardBg, entry.Tag.Length);
            }

            if (entry.UnreadCount > 0)
            {
                var badgeX = x + innerW - unreadText.Length;
                DrawingPrimitives.DrawText(_buffer, badgeX, cardY, unreadText, Theme.TextDark, Theme.Accent, unreadText.Length, CellStyle.Bold);
            }

            if (entry.Kind == ConversationKind.Group)
            {
                var icon = entry.Group?.Kind == GroupKind.PublicRoom ? '#' : '◈';
                DrawingPrimitives.DrawText(_buffer, x + 7, cardY + 1, icon.ToString(), entry.TagColor, cardBg, 1, CellStyle.Bold);
            }
            else if (entry.Peer is not null)
            {
                var (dot, dotColor, _) = GetStatusStyle(entry.Peer.Status);
                DrawingPrimitives.DrawText(_buffer, x + 7, cardY + 1, dot.ToString(), dotColor, cardBg, 1, CellStyle.Bold);
            }

            DrawingPrimitives.DrawText(_buffer, x + 9, cardY + 1, entry.Subline, entry.SublineColor, cardBg, innerW - 9);

            if (cardY + 2 < listBottom)
            {
                for (var dx = 2; dx < innerW; dx++)
                {
                    _buffer.SetCell(x + dx, cardY + 2, '·', Theme.TextDim, Theme.BgPanel);
                }
            }
        }
    }

    private int DrawCategoryPill(int x, int y, int maxX, string label, SidebarCategory cat)
    {
        var text = $" {label} ";
        if (x + text.Length >= maxX) return 0;

        var active = _category == cat;
        DrawingPrimitives.DrawText(
            _buffer,
            x,
            y,
            text,
            active ? Theme.TextDark : Theme.TextMuted,
            active ? Theme.Accent : Theme.BgBase,
            text.Length,
            active ? CellStyle.Bold : CellStyle.None);

        RegisterClick(x, y, text.Length, 1, () =>
        {
            _category = cat;
            _contactsScrollOffset = 0;
            ApplyFilter();
            return Task.CompletedTask;
        });

        return text.Length + 1;
    }

    private void RenderChatPane(int x, int y, int width, int height)
    {
        if (!_selectedConversationId.HasValue)
        {
            RenderWelcomeDashboard(x, y, width, height);
            return;
        }

        var peer = _selectedKind == ConversationKind.Direct ? _allPeers.FirstOrDefault(p => p.PeerId == _selectedConversationId.Value) : null;
        var group = _selectedKind == ConversationKind.Group ? _allGroups.FirstOrDefault(g => g.GroupId == _selectedConversationId.Value) : null;

        if (peer is null && group is null)
        {
            RenderWelcomeDashboard(x, y, width, height);
            return;
        }

        // Chat header (3 rows)
        DrawingPrimitives.DrawRoundedBox(_buffer, x, y, width, 3, Theme.BorderIdle, Theme.BgPanel);
        if (group is not null)
        {
            var avatarBg = RgbColor.FromHex(group.AvatarColorHex, Theme.Mauve);
            DrawingPrimitives.DrawBadge(_buffer, x + 2, y + 1, $"#{GetFirstGrapheme(group.Title)}", Theme.TextDark, avatarBg);
            const string leaveLabel = " Выйти ";
            var leaveX = Math.Max(x + 8, x + width - leaveLabel.Length - 2);
            var titleMaxW = Math.Max(1, leaveX - (x + 7) - 1);
            var shownTitleLen = Math.Min(Math.Min(24, group.Title.Length), titleMaxW);
            DrawingPrimitives.DrawText(_buffer, x + 7, y + 1, group.Title, Theme.TextPrimary, Theme.BgPanel, titleMaxW, CellStyle.Bold);

            var memberNames = group.MemberIds
                .Select(id => group.MemberNames.TryGetValue(id, out var n) ? n : "?")
                .Take(4);
            var membersText = $" ({group.MemberIds.Count} уч.: {string.Join(", ", memberNames)})";
            var nameEnd = x + 7 + shownTitleLen;
            var membersAvail = leaveX - nameEnd - 1;
            if (membersAvail > 4)
            {
                DrawingPrimitives.DrawText(_buffer, nameEnd, y + 1, membersText, Theme.TextMuted, Theme.BgPanel, membersAvail);
            }

            DrawingPrimitives.DrawText(_buffer, leaveX, y + 1, leaveLabel, Theme.Busy, Theme.BgSurface, leaveLabel.Length, CellStyle.Bold);
            var gid = group.GroupId;
            RegisterClick(leaveX, y + 1, leaveLabel.Length, 1, () =>
            {
                RunBackground(() => _node.LeaveGroupAsync(gid, _cts.Token), "Ошибка выхода");
                return Task.CompletedTask;
            });
        }
        else if (peer is not null)
        {
            var (dot, dotColor, statusText) = GetStatusStyle(peer.Status);
            var avatarBg = RgbColor.FromHex(peer.AvatarColorHex, Theme.Accent);
            DrawingPrimitives.DrawBadge(_buffer, x + 2, y + 1, UserProfile.GetInitials(peer.DisplayName), Theme.TextDark, avatarBg);

            var endpointInfo = $"{peer.EndPoint}";
            var showEndpoint = width >= 36 + endpointInfo.Length;
            var rightBoundary = showEndpoint ? x + width - endpointInfo.Length - 3 : x + width - 2;
            var nameMaxW = Math.Max(4, Math.Min(24, rightBoundary - (x + 7)));
            DrawingPrimitives.DrawText(_buffer, x + 7, y + 1, peer.DisplayName, Theme.TextPrimary, Theme.BgPanel, nameMaxW, CellStyle.Bold);

            var statusSegment = $" {dot} {(string.IsNullOrWhiteSpace(peer.StatusText) ? statusText : $"{statusText} · {peer.StatusText}")}";
            var nameEnd = x + 7 + Math.Min(nameMaxW, peer.DisplayName.Length);
            var statusAvail = rightBoundary - nameEnd;
            if (statusAvail > 3)
            {
                DrawingPrimitives.DrawText(_buffer, nameEnd, y + 1, statusSegment, dotColor, Theme.BgPanel, statusAvail);
            }

            if (showEndpoint)
            {
                DrawingPrimitives.DrawText(_buffer, x + width - endpointInfo.Length - 2, y + 1, endpointInfo, Theme.TextMuted, Theme.BgPanel, endpointInfo.Length);
            }
        }

        // Composer area
        const int composerHeight = 4;
        var composerY = y + height - composerHeight;
        var typingY = composerY - 1;
        var msgAreaTop = y + 3;
        var msgAreaHeight = Math.Max(3, typingY - msgAreaTop);

        RenderMessagesViewport(x, msgAreaTop, width, msgAreaHeight, peer?.DisplayName ?? group?.Title ?? "Chat");

        // Typing strip / selected message quick actions
        DrawingPrimitives.FillRect(_buffer, x, typingY, width, 1, Theme.BgBase);
        var selectedMsg = _selectedMessageId.HasValue
            ? _activeMessages.FirstOrDefault(m => m.MessageId == _selectedMessageId.Value)
            : null;
        if (selectedMsg is not null && selectedMsg.IsOutgoing && !selectedMsg.IsDeleted && !_editingMessageId.HasValue)
        {
            const string hintText = "Выбрано ваше сообщение:";
            DrawingPrimitives.DrawText(_buffer, x + 2, typingY, hintText, Theme.TextMuted, Theme.BgBase, Math.Min(hintText.Length, Math.Max(0, width - 28)));
            const string editBtn = " [E] Редактировать ";
            const string delBtn = " [Del] Удалить ";
            var ex = Math.Min(x + 2 + hintText.Length + 1, x + width - editBtn.Length - delBtn.Length - 3);
            if (ex > x + 2)
            {
                DrawingPrimitives.DrawText(_buffer, ex, typingY, editBtn, Theme.TextDark, Theme.Accent, editBtn.Length, CellStyle.Bold);
                RegisterClick(ex, typingY, editBtn.Length, 1, () =>
                {
                    StartEditingMessage(selectedMsg);
                    return Task.CompletedTask;
                });

                var dx = ex + editBtn.Length + 1;
                DrawingPrimitives.DrawText(_buffer, dx, typingY, delBtn, Theme.TextDark, Theme.Busy, delBtn.Length, CellStyle.Bold);
                RegisterClick(dx, typingY, delBtn.Length, 1, () =>
                {
                    OpenDeleteConfirmModal(selectedMsg);
                    return Task.CompletedTask;
                });
            }
        }
        else if (group is not null && group.TypingMembers.Count > 0)
        {
            var who = string.Join(", ", group.TypingMembers);
            var suffix = group.TypingMembers.Count == 1 ? "печатает..." : "печатают...";
            DrawingPrimitives.DrawText(_buffer, x + 2, typingY, $"{SpinnerFrames[_spinnerTick]} {who} {suffix}", Theme.Accent, Theme.BgBase, width - 4, CellStyle.Italic);
        }
        else if (peer is not null && peer.IsTyping)
        {
            DrawingPrimitives.DrawText(_buffer, x + 2, typingY, $"{SpinnerFrames[_spinnerTick]} {peer.DisplayName} печатает...", Theme.Accent, Theme.BgBase, width - 4, CellStyle.Italic);
        }

        // Composer box
        var isEditing = _editingMessageId.HasValue;
        var composerFocused = _focus == FocusArea.Composer;
        var composerBorder = isEditing ? Theme.Away : (composerFocused ? Theme.BorderFocus : Theme.BorderIdle);
        var composerTitle = isEditing
            ? "Редактирование (Enter — сохранить, Esc — отмена)"
            : (composerFocused ? "Message (Enter — отправить, Ctrl+E / ↑ — сообщения)" : "Message [Click or Tab to focus]");
        DrawingPrimitives.DrawRoundedBox(
            _buffer,
            x,
            composerY,
            width,
            composerHeight,
            composerBorder,
            Theme.BgPanel,
            composerTitle,
            isEditing ? Theme.Away : (composerFocused ? Theme.Accent : Theme.TextMuted));

        RegisterClick(x, composerY, width, composerHeight, () =>
        {
            _focus = FocusArea.Composer;
            return Task.CompletedTask;
        });

        var sendBtnLabel = isEditing ? "Save ▸" : "Send ▸";
        var sendBtnW = sendBtnLabel.Length + 2;
        var sendBtnX = x + width - sendBtnW - 2;
        var hasDraft = _composer.Length > 0;
        var innerW = Math.Max(4, width - 6 - sendBtnW);
        var rawText = _composer.ToString().Replace('\n', ' ');
        if (rawText.Length == 0 && !composerFocused)
        {
            DrawingPrimitives.DrawText(_buffer, x + 2, composerY + 1, "Кликните сюда или нажмите Tab, чтобы написать...", Theme.TextDim, Theme.BgPanel, innerW, CellStyle.Italic);
        }
        else
        {
            var visibleStart = Math.Max(0, _composerCursor - innerW + 2);
            var slice = visibleStart < rawText.Length ? rawText[visibleStart..] : string.Empty;
            DrawingPrimitives.DrawText(_buffer, x + 2, composerY + 1, slice, Theme.TextPrimary, Theme.BgPanel, innerW);

            if (composerFocused)
            {
                var cursorX = x + 2 + Math.Clamp(_composerCursor - visibleStart, 0, innerW - 1);
                var under = _composerCursor < rawText.Length ? rawText[_composerCursor] : ' ';
                _buffer.SetCell(cursorX, composerY + 1, under, Theme.TextDark, Theme.Accent, CellStyle.Bold);
            }
        }

        if (sendBtnX > x + 6)
        {
            var btnBg = hasDraft ? Theme.Accent : Theme.BgSurface;
            var btnFg = hasDraft ? Theme.TextDark : Theme.TextMuted;
            DrawingPrimitives.DrawBadge(_buffer, sendBtnX, composerY + 1, sendBtnLabel, btnFg, btnBg);
            RegisterClick(sendBtnX, composerY + 1, sendBtnW, 1, async () =>
            {
                _focus = FocusArea.Composer;
                await SendCurrentComposerAsync().ConfigureAwait(false);
            });
        }
    }

    private void RenderMessagesViewport(int x, int y, int width, int height, string title)
    {
        DrawingPrimitives.DrawRoundedBox(_buffer, x, y, width, height, Theme.BorderIdle, Theme.BgBase);
        RegisterMouse(x, y, width, height, action =>
        {
            switch (action)
            {
                case MouseAction.WheelUp:
                    _chatScrollFromBottom += 3;
                    break;
                case MouseAction.WheelDown:
                    _chatScrollFromBottom = Math.Max(0, _chatScrollFromBottom - 3);
                    break;
                case MouseAction.LeftClick:
                    if (_focus == FocusArea.Filter)
                    {
                        _focus = FocusArea.Contacts;
                    }

                    break;
            }

            return Task.CompletedTask;
        });

        if (_activeMessages.Count == 0)
        {
            var empty = $"Начните общение в «{title}»";
            var cx = x + Math.Max(2, (width - empty.Length) / 2);
            var cy = y + (height / 2);
            DrawingPrimitives.DrawText(_buffer, cx, cy, empty, Theme.TextMuted, Theme.BgBase, width - 4, CellStyle.Italic);
            return;
        }

        var contentW = Math.Max(14, width - 4);
        var maxBubbleW = Math.Clamp((int)(contentW * 0.72), 16, 68);

        var renderedLines = new List<Action<int>>();
        DateOnly? lastDate = null;

        foreach (var msg in _activeMessages)
        {
            var localTime = msg.TimestampUtc.ToLocalTime();
            var dateOnly = DateOnly.FromDateTime(localTime.DateTime);
            if (lastDate != dateOnly)
            {
                lastDate = dateOnly;
                var label = dateOnly == DateOnly.FromDateTime(DateTime.Now)
                    ? " Сегодня "
                    : $" {dateOnly:dd.MM.yyyy} ";
                renderedLines.Add(rowY =>
                {
                    var line = new string('─', Math.Max(4, (contentW - label.Length) / 2));
                    var full = $"{line}{label}{line}";
                    var start = x + 2 + Math.Max(0, (contentW - full.Length) / 2);
                    DrawingPrimitives.DrawText(_buffer, start, rowY, full, Theme.TextDim, Theme.BgBase, contentW);
                });
            }

            var isSelectedMsg = _selectedMessageId == msg.MessageId;
            var displayText = msg.IsDeleted ? "⊘ Сообщение удалено" : msg.Text;
            var textWrapW = Math.Max(8, maxBubbleW - 4);
            var wrapped = DrawingPrimitives.WrapText(displayText, textWrapW);
            var longestLine = wrapped.Max(l => l.Length);

            var showSenderHeader = msg.ConversationKind == ConversationKind.Group && !msg.IsOutgoing;
            var senderLabel = showSenderHeader ? (msg.SenderName ?? "Peer") : string.Empty;
            if (showSenderHeader)
            {
                longestLine = Math.Max(longestLine, senderLabel.Length);
            }

            var timeStr = localTime.ToString("HH:mm");
            var editedPrefix = (!msg.IsDeleted && msg.EditVersion > 0) ? "изм. " : string.Empty;
            var (receiptStr, receiptColor) = msg.IsDeleted ? (string.Empty, Theme.TextMuted) : GetDeliveryGlyph(msg);
            var metaStr = msg.IsOutgoing && receiptStr.Length > 0
                ? $"{editedPrefix}{timeStr} {receiptStr}"
                : $"{editedPrefix}{timeStr}";

            var bubbleInnerW = Math.Max(longestLine, metaStr.Length) + 2;
            var bubbleW = Math.Min(maxBubbleW, bubbleInnerW + 2);
            var bubbleX = msg.IsOutgoing ? x + width - 2 - bubbleW : x + 2;

            var fill = msg.IsDeleted
                ? Theme.BgBase
                : (msg.IsOutgoing ? Theme.BgOutgoingBubble : Theme.BgIncomingBubble);
            var border = isSelectedMsg
                ? Theme.Accent
                : (msg.IsDeleted ? Theme.TextDim : (msg.IsOutgoing ? Theme.BorderOutgoing : Theme.BorderIncoming));
            var textFg = msg.IsDeleted ? Theme.TextMuted : Theme.TextPrimary;
            var textStyle = msg.IsDeleted ? CellStyle.Italic : CellStyle.None;
            var capturedMsgId = msg.MessageId;

            void RegisterBubbleClick(int rowY)
            {
                RegisterClick(bubbleX, rowY, bubbleW, 1, () =>
                {
                    _selectedMessageId = capturedMsgId;
                    _focus = FocusArea.Messages;
                    return Task.CompletedTask;
                });
            }

            renderedLines.Add(rowY =>
            {
                _buffer.SetCell(bubbleX, rowY, '╭', border, Theme.BgBase);
                for (var i = 1; i < bubbleW - 1; i++) _buffer.SetCell(bubbleX + i, rowY, '─', border, Theme.BgBase);
                _buffer.SetCell(bubbleX + bubbleW - 1, rowY, '╮', border, Theme.BgBase);
                RegisterBubbleClick(rowY);
            });

            if (showSenderHeader)
            {
                var senderColor = RgbColor.FromHex(UserProfile.PickAvatarColor(msg.SenderId), Theme.Accent);
                renderedLines.Add(rowY =>
                {
                    _buffer.SetCell(bubbleX, rowY, '│', border, fill);
                    DrawingPrimitives.FillRect(_buffer, bubbleX + 1, rowY, bubbleW - 2, 1, fill);
                    DrawingPrimitives.DrawText(_buffer, bubbleX + 2, rowY, senderLabel, senderColor, fill, bubbleW - 4, CellStyle.Bold);
                    _buffer.SetCell(bubbleX + bubbleW - 1, rowY, '│', border, fill);
                    RegisterBubbleClick(rowY);
                });
            }

            foreach (var line in wrapped)
            {
                var captured = line;
                renderedLines.Add(rowY =>
                {
                    _buffer.SetCell(bubbleX, rowY, '│', border, fill);
                    DrawingPrimitives.FillRect(_buffer, bubbleX + 1, rowY, bubbleW - 2, 1, fill);
                    DrawingPrimitives.DrawText(_buffer, bubbleX + 2, rowY, captured, textFg, fill, bubbleW - 4, textStyle);
                    _buffer.SetCell(bubbleX + bubbleW - 1, rowY, '│', border, fill);
                    RegisterBubbleClick(rowY);
                });
            }

            renderedLines.Add(rowY =>
            {
                _buffer.SetCell(bubbleX, rowY, '╰', border, Theme.BgBase);
                for (var i = 1; i < bubbleW - 1; i++) _buffer.SetCell(bubbleX + i, rowY, '─', border, Theme.BgBase);
                _buffer.SetCell(bubbleX + bubbleW - 1, rowY, '╯', border, Theme.BgBase);

                var metaX = bubbleX + bubbleW - metaStr.Length - 2;
                var timeBlock = $"{editedPrefix}{timeStr}";
                DrawingPrimitives.DrawText(_buffer, metaX, rowY, timeBlock, Theme.TextMuted, Theme.BgBase, timeBlock.Length);
                if (msg.IsOutgoing && receiptStr.Length > 0)
                {
                    DrawingPrimitives.DrawText(_buffer, metaX + timeBlock.Length + 1, rowY, receiptStr, receiptColor, Theme.BgBase, receiptStr.Length, CellStyle.Bold);
                }

                RegisterBubbleClick(rowY);
            });
        }

        var visibleRows = Math.Max(1, height - 2);
        var maxScroll = Math.Max(0, renderedLines.Count - visibleRows);
        _chatScrollFromBottom = Math.Clamp(_chatScrollFromBottom, 0, maxScroll);

        var endIndex = renderedLines.Count - _chatScrollFromBottom;
        var startIndex = Math.Max(0, endIndex - visibleRows);
        var topOffset = renderedLines.Count < visibleRows ? visibleRows - renderedLines.Count : 0;

        for (var i = startIndex; i < endIndex; i++)
        {
            var rowY = y + 1 + topOffset + (i - startIndex);
            renderedLines[i](rowY);
        }

        if (maxScroll > 0 && visibleRows >= 3)
        {
            var thumbPos = (int)((1.0 - (double)_chatScrollFromBottom / maxScroll) * (visibleRows - 1));
            for (var sy = 0; sy < visibleRows; sy++)
            {
                var ch = sy == thumbPos ? '┃' : '│';
                var col = sy == thumbPos ? Theme.Accent : Theme.TextDim;
                _buffer.SetCell(x + width - 1, y + 1 + sy, ch, col, Theme.BgBase);
            }
        }
    }

    private void RenderWelcomeDashboard(int x, int y, int width, int height)
    {
        DrawingPrimitives.DrawRoundedBox(_buffer, x, y, width, height, Theme.BorderIdle, Theme.BgBase, "Welcome", Theme.Accent);

        string[] logo =
        [
            "  ◈  M E S S E N G E R   L O C  ",
            "   Peer-to-Peer LAN Messenger   "
        ];

        var centerY = y + Math.Max(2, (height - 11) / 2);
        for (var i = 0; i < logo.Length; i++)
        {
            var lx = x + Math.Max(2, (width - logo[i].Length) / 2);
            DrawingPrimitives.DrawText(_buffer, lx, centerY + i, logo[i], i == 0 ? Theme.Accent : Theme.Mauve, Theme.BgBase, width - 4, CellStyle.Bold);
        }

        var online = _allPeers.Count(p => p.Status != PeerStatus.Offline);
        string[] tips =
        [
            $"Узел: {_node.LocalAddress}:{_node.ListeningPort}  ·  Онлайн: {online}  ·  Групп: {_allGroups.Count}  ·  LAN-комнат: {_publicRooms.Count}",
            "",
            "  [Мышь]    Клик по чатам, кнопкам, скролл колесом",
            "  [↑ / ↓]   Выбрать чат слева (в пустом поле ввода — выбор сообщения)",
            "  [Ctrl+E]  Редактировать своё сообщение (в списке: E / Del)",
            "  [Enter]   Открыть чат и начать писать",
            "  [  F2 ]   Профиль и статус",
            "  [  F3 ]   Создать группу / войти в LAN-комнату",
            "  [Ctrl+Q]  Выход из мессенджера"
        ];

        for (var i = 0; i < tips.Length; i++)
        {
            var ty = centerY + 3 + i;
            if (ty >= y + height - 1) break;
            var tx = x + Math.Max(3, (width - 56) / 2);
            DrawingPrimitives.DrawText(_buffer, tx, ty, tips[i], i == 0 ? Theme.Teal : Theme.TextSecondary, Theme.BgBase, width - 6);
        }
    }

    private void RenderFooter(int width, int y)
    {
        DrawingPrimitives.FillRect(_buffer, 0, y, width, 1, Theme.BgHeader);
        var fx = 1;

        fx += DrawFooterAction(fx, y, width, "Tab Фокус", () =>
        {
            if (_selectedConversationId.HasValue)
            {
                _focus = _focus == FocusArea.Composer ? FocusArea.Contacts : FocusArea.Composer;
            }
            else
            {
                _focus = FocusArea.Contacts;
            }

            return Task.CompletedTask;
        });

        fx += DrawFooterAction(fx, y, width, "/ Поиск", () =>
        {
            _focus = FocusArea.Filter;
            return Task.CompletedTask;
        });

        fx += DrawFooterAction(fx, y, width, "F2 Профиль", () =>
        {
            OpenProfileModal();
            return Task.CompletedTask;
        });

        fx += DrawFooterAction(fx, y, width, "F3 +Группа", () =>
        {
            OpenGroupModal();
            return Task.CompletedTask;
        });

        fx += DrawFooterAction(fx, y, width, "Ctrl+Q Выход", async () =>
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        });
    }

    private int DrawFooterAction(int x, int y, int screenWidth, string label, Func<Task> onClick)
    {
        var text = $" {label} ";
        if (x + text.Length >= screenWidth)
        {
            return 0;
        }

        DrawingPrimitives.DrawText(_buffer, x, y, text, Theme.TextSecondary, Theme.BgSurface, text.Length);
        RegisterClick(x, y, text.Length, 1, onClick);
        return text.Length + 1;
    }

    private void RenderToast(int screenWidth, ToastMessage toast)
    {
        var toastW = Math.Min(42, Math.Max(24, screenWidth - 4));
        var toastX = screenWidth - toastW - 1;
        const int toastY = 3;
        DrawingPrimitives.DrawRoundedBox(_buffer, toastX, toastY, toastW, 4, toast.Accent, Theme.BgToast, toast.Title, toast.Accent);
        DrawingPrimitives.DrawText(_buffer, toastX + 2, toastY + 2, toast.Body.Replace('\n', ' '), Theme.TextPrimary, Theme.BgToast, toastW - 4);

        var targetId = toast.TargetConversationId;
        var targetKind = toast.TargetKind;
        RegisterClick(toastX, toastY, toastW, 4, async () =>
        {
            _toast = null;
            if (targetId.HasValue)
            {
                await SelectConversationAsync(targetId.Value, targetKind, focusComposer: true).ConfigureAwait(false);
            }
        });
    }

    private void RenderProfileModal(int screenWidth, int screenHeight)
    {
        DrawingPrimitives.DimRect(_buffer, 0, 0, screenWidth, screenHeight);

        RegisterClick(0, 0, screenWidth, screenHeight, () =>
        {
            _focus = _focusBeforeModal;
            return Task.CompletedTask;
        });

        var modalW = Math.Min(54, Math.Max(34, screenWidth - 6));
        const int modalH = 14;
        var mx = (screenWidth - modalW) / 2;
        var my = (screenHeight - modalH) / 2;

        DrawingPrimitives.DrawRoundedBox(_buffer, mx, my, modalW, modalH, Theme.Accent, Theme.BgPanel, "Профиль и статус (F2)", Theme.Accent);
        RegisterClick(mx, my, modalW, modalH, () => Task.CompletedTask);

        RenderModalField(mx + 2, my + 2, modalW - 4, "Имя (Display Name):", _modalName, _modalFieldIndex == 0);
        RegisterClick(mx + 2, my + 2, modalW - 4, 2, () =>
        {
            _modalFieldIndex = 0;
            return Task.CompletedTask;
        });

        var statusFocused = _modalFieldIndex == 1;
        DrawingPrimitives.DrawText(_buffer, mx + 2, my + 5, "Статус (клик или ← / →):", statusFocused ? Theme.Accent : Theme.TextSecondary, Theme.BgPanel, modalW - 4, CellStyle.Bold);
        var sx = mx + 2;
        foreach (var st in new[] { PeerStatus.Online, PeerStatus.Away, PeerStatus.Busy })
        {
            var (icon, col, label) = GetStatusStyle(st);
            var selected = st == _modalStatus;
            var bg = selected ? Theme.BgSelected : Theme.BgBase;
            var chip = $" {icon} {label} ";
            DrawingPrimitives.DrawText(_buffer, sx, my + 6, chip, selected ? col : Theme.TextMuted, bg, chip.Length, selected ? CellStyle.Bold : CellStyle.None);
            var capturedStatus = st;
            RegisterClick(sx, my + 6, chip.Length, 1, () =>
            {
                _modalFieldIndex = 1;
                _modalStatus = capturedStatus;
                return Task.CompletedTask;
            });
            sx += chip.Length + 1;
        }

        RenderModalField(mx + 2, my + 8, modalW - 4, "Статус-текст:", _modalStatusText, _modalFieldIndex == 2);
        RegisterClick(mx + 2, my + 8, modalW - 4, 2, () =>
        {
            _modalFieldIndex = 2;
            return Task.CompletedTask;
        });

        const string saveLabel = " Сохранить ";
        const string cancelLabel = " Отмена ";
        var cancelX = mx + modalW - cancelLabel.Length - 2;
        var saveX = cancelX - saveLabel.Length - 2;

        DrawingPrimitives.DrawText(_buffer, saveX, my + 11, saveLabel, Theme.TextDark, Theme.Online, saveLabel.Length, CellStyle.Bold);
        RegisterClick(saveX, my + 11, saveLabel.Length, 1, () =>
        {
            SaveProfileFromModal();
            return Task.CompletedTask;
        });

        DrawingPrimitives.DrawText(_buffer, cancelX, my + 11, cancelLabel, Theme.TextPrimary, Theme.BgSurface, cancelLabel.Length);
        RegisterClick(cancelX, my + 11, cancelLabel.Length, 1, () =>
        {
            _focus = _focusBeforeModal;
            return Task.CompletedTask;
        });
    }

    private void RenderGroupModal(int screenWidth, int screenHeight)
    {
        DrawingPrimitives.DimRect(_buffer, 0, 0, screenWidth, screenHeight);
        RegisterClick(0, 0, screenWidth, screenHeight, () =>
        {
            _focus = _focusBeforeModal;
            return Task.CompletedTask;
        });

        var modalW = Math.Clamp(screenWidth - 4, Math.Min(34, screenWidth), 64);
        var roomsShown = _publicRooms.Count > 0 ? Math.Min(3, _publicRooms.Count) : 0;
        var roomsRows = roomsShown > 0 ? roomsShown + 2 : 0;
        var memberRows = Math.Clamp(_allPeers.Count, 1, 6);
        var desiredH = 13 + roomsRows + memberRows;
        var modalH = Math.Min(screenHeight - 2, desiredH);
        var mx = Math.Max(0, (screenWidth - modalW) / 2);
        var my = Math.Max(0, (screenHeight - modalH) / 2);

        DrawingPrimitives.DrawRoundedBox(_buffer, mx, my, modalW, modalH, Theme.Mauve, Theme.BgPanel, "Группы и LAN-комнаты (F3)", Theme.Mauve);
        RegisterClick(mx, my, modalW, modalH, () => Task.CompletedTask);

        var btnY = my + modalH - 2;
        var maxContentY = btnY - 1;
        var row = my + 2;

        // Reserve space for: title(3) + kind(3) + membersHeader(1) + at least 1 member row = 8 rows
        var maxRoomsFits = Math.Max(0, (maxContentY - row + 1) - 8);
        if (roomsShown > 0 && maxRoomsFits >= 3)
        {
            var roomsCap = Math.Min(roomsShown, maxRoomsFits - 2);
            DrawingPrimitives.DrawText(_buffer, mx + 2, row, "Открытые LAN-комнаты в сети (клик для входа):", Theme.Teal, Theme.BgPanel, modalW - 4, CellStyle.Bold);
            row++;
            foreach (var room in _publicRooms.Take(roomsCap))
            {
                const string joinBtn = " Войти ";
                var roomInfo = $"# {room.Title} ({room.MemberIds.Count} уч.)";
                DrawingPrimitives.FillRect(_buffer, mx + 2, row, modalW - 4, 1, Theme.BgBase);
                DrawingPrimitives.DrawText(_buffer, mx + 3, row, roomInfo, Theme.TextPrimary, Theme.BgBase, modalW - joinBtn.Length - 7);
                var jx = mx + modalW - joinBtn.Length - 3;
                DrawingPrimitives.DrawText(_buffer, jx, row, joinBtn, Theme.TextDark, Theme.Teal, joinBtn.Length, CellStyle.Bold);
                var capturedRoomId = room.GroupId;
                RegisterClick(mx + 2, row, modalW - 4, 1, () =>
                {
                    JoinPublicRoomFromModal(capturedRoomId);
                    return Task.CompletedTask;
                });
                row++;
            }

            row++;
        }

        // Create group section
        if (row + 1 <= maxContentY)
        {
            RenderModalField(mx + 2, row, modalW - 4, "Название новой группы:", _groupModalTitle, _groupModalSection == 0);
            RegisterClick(mx + 2, row, modalW - 4, 2, () =>
            {
                _groupModalSection = 0;
                return Task.CompletedTask;
            });
            row += 3;
        }

        // Kind selector
        if (row + 1 <= maxContentY)
        {
            DrawingPrimitives.DrawText(_buffer, mx + 2, row, "Тип чата:", _groupModalSection == 1 ? Theme.Accent : Theme.TextSecondary, Theme.BgPanel, modalW - 4, CellStyle.Bold);
            row++;
            var privText = _groupModalKind == GroupKind.Private ? " ● Приватная группа " : " ○ Приватная группа ";
            var pubText = _groupModalKind == GroupKind.PublicRoom ? " ● Публичная LAN-комната " : " ○ Публичная LAN-комната ";

            DrawingPrimitives.DrawText(_buffer, mx + 2, row, privText, _groupModalKind == GroupKind.Private ? Theme.Mauve : Theme.TextMuted, _groupModalKind == GroupKind.Private ? Theme.BgSelected : Theme.BgBase, Math.Min(privText.Length, modalW - 4));
            RegisterClick(mx + 2, row, Math.Min(privText.Length, modalW - 4), 1, () =>
            {
                _groupModalSection = 1;
                _groupModalKind = GroupKind.Private;
                return Task.CompletedTask;
            });

            var pubX = mx + 3 + privText.Length;
            if (pubX + pubText.Length <= mx + modalW - 2)
            {
                DrawingPrimitives.DrawText(_buffer, pubX, row, pubText, _groupModalKind == GroupKind.PublicRoom ? Theme.Teal : Theme.TextMuted, _groupModalKind == GroupKind.PublicRoom ? Theme.BgSelected : Theme.BgBase, pubText.Length);
                RegisterClick(pubX, row, pubText.Length, 1, () =>
                {
                    _groupModalSection = 1;
                    _groupModalKind = GroupKind.PublicRoom;
                    return Task.CompletedTask;
                });
            }
            else if (row + 1 <= maxContentY)
            {
                row++;
                DrawingPrimitives.DrawText(_buffer, mx + 2, row, pubText, _groupModalKind == GroupKind.PublicRoom ? Theme.Teal : Theme.TextMuted, _groupModalKind == GroupKind.PublicRoom ? Theme.BgSelected : Theme.BgBase, Math.Min(pubText.Length, modalW - 4));
                RegisterClick(mx + 2, row, Math.Min(pubText.Length, modalW - 4), 1, () =>
                {
                    _groupModalSection = 1;
                    _groupModalKind = GroupKind.PublicRoom;
                    return Task.CompletedTask;
                });
            }

            row += 2;
        }

        // Members checklist
        if (row <= maxContentY)
        {
            DrawingPrimitives.DrawText(_buffer, mx + 2, row, "Участники (Space / клик):", _groupModalSection == 2 ? Theme.Accent : Theme.TextSecondary, Theme.BgPanel, modalW - 4, CellStyle.Bold);
            row++;

            var availRows = Math.Max(0, maxContentY - row + 1);
            if (_allPeers.Count == 0 && availRows > 0)
            {
                DrawingPrimitives.DrawText(_buffer, mx + 3, row, "Пока нет контактов (можно создать пустую LAN-комнату)", Theme.TextDim, Theme.BgPanel, modalW - 5, CellStyle.Italic);
            }
            else if (availRows > 0)
            {
                var visibleCount = Math.Min(availRows, _allPeers.Count);
                var memStart = Math.Clamp(_groupMemberCursor - visibleCount + 1, 0, Math.Max(0, _allPeers.Count - visibleCount));
                for (var idx = 0; idx < visibleCount && memStart + idx < _allPeers.Count; idx++)
                {
                    var peerIdx = memStart + idx;
                    var peer = _allPeers[peerIdx];
                    var checkedBox = _groupModalMembers.Contains(peer.PeerId) ? "[x]" : "[ ]";
                    var isCursor = _groupModalSection == 2 && _groupMemberCursor == peerIdx;
                    var rowBg = isCursor ? Theme.BgSelected : Theme.BgBase;
                    DrawingPrimitives.FillRect(_buffer, mx + 2, row, modalW - 4, 1, rowBg);
                    DrawingPrimitives.DrawText(_buffer, mx + 3, row, $"{checkedBox} {peer.DisplayName}", _groupModalMembers.Contains(peer.PeerId) ? Theme.Online : Theme.TextPrimary, rowBg, modalW - 6);

                    var capturedPeerId = peer.PeerId;
                    var capturedIndex = peerIdx;
                    RegisterClick(mx + 2, row, modalW - 4, 1, () =>
                    {
                        _groupModalSection = 2;
                        _groupMemberCursor = capturedIndex;
                        if (!_groupModalMembers.Remove(capturedPeerId))
                        {
                            _groupModalMembers.Add(capturedPeerId);
                        }

                        return Task.CompletedTask;
                    });
                    row++;
                }
            }
        }

        // Action buttons
        const string createLabel = " Создать ";
        const string cancelLabel = " Отмена ";
        var cancelX = mx + modalW - cancelLabel.Length - 2;
        var createX = cancelX - createLabel.Length - 2;

        DrawingPrimitives.DrawText(_buffer, createX, btnY, createLabel, Theme.TextDark, Theme.Mauve, createLabel.Length, CellStyle.Bold);
        RegisterClick(createX, btnY, createLabel.Length, 1, CreateGroupFromModalAsync);

        DrawingPrimitives.DrawText(_buffer, cancelX, btnY, cancelLabel, Theme.TextPrimary, Theme.BgSurface, cancelLabel.Length);
        RegisterClick(cancelX, btnY, cancelLabel.Length, 1, () =>
        {
            _focus = _focusBeforeModal;
            return Task.CompletedTask;
        });
    }

    private void RenderDeleteConfirmModal(int screenWidth, int screenHeight)
    {
        DrawingPrimitives.DimRect(_buffer, 0, 0, screenWidth, screenHeight);
        RegisterClick(0, 0, screenWidth, screenHeight, () =>
        {
            _pendingDeleteMessageId = null;
            _focus = _focusBeforeModal;
            return Task.CompletedTask;
        });

        var modalW = Math.Clamp(screenWidth - 6, Math.Min(36, screenWidth), 54);
        const int modalH = 9;
        var mx = Math.Max(0, (screenWidth - modalW) / 2);
        var my = Math.Max(0, (screenHeight - modalH) / 2);

        DrawingPrimitives.DrawRoundedBox(_buffer, mx, my, modalW, modalH, Theme.Busy, Theme.BgPanel, "Удалить сообщение?", Theme.Busy);
        RegisterClick(mx, my, modalW, modalH, () => Task.CompletedTask);

        var targetMsg = _pendingDeleteMessageId.HasValue
            ? _activeMessages.FirstOrDefault(m => m.MessageId == _pendingDeleteMessageId.Value)
            : null;
        var preview = targetMsg is null ? "Сообщение будет удалено у всех участников." : $"«{targetMsg.Text.Replace('\n', ' ')}»";
        DrawingPrimitives.DrawText(_buffer, mx + 2, my + 2, preview, Theme.TextSecondary, Theme.BgPanel, modalW - 4);
        DrawingPrimitives.DrawText(_buffer, mx + 2, my + 4, "У всех участников оно сменится на «Сообщение удалено».", Theme.TextMuted, Theme.BgPanel, modalW - 4, CellStyle.Italic);

        const string delLabel = " Удалить (Enter) ";
        const string cancelLabel = " Отмена (Esc) ";
        var btnY = my + modalH - 2;
        var cancelX = mx + modalW - cancelLabel.Length - 2;
        var delX = Math.Max(mx + 2, cancelX - delLabel.Length - 2);

        DrawingPrimitives.DrawText(_buffer, delX, btnY, delLabel, Theme.TextDark, Theme.Busy, delLabel.Length, CellStyle.Bold);
        RegisterClick(delX, btnY, delLabel.Length, 1, () =>
        {
            ConfirmDeleteMessage();
            return Task.CompletedTask;
        });

        DrawingPrimitives.DrawText(_buffer, cancelX, btnY, cancelLabel, Theme.TextPrimary, Theme.BgSurface, cancelLabel.Length);
        RegisterClick(cancelX, btnY, cancelLabel.Length, 1, () =>
        {
            _pendingDeleteMessageId = null;
            _focus = _focusBeforeModal;
            return Task.CompletedTask;
        });
    }

    private void RenderModalField(int x, int y, int width, string label, string value, bool focused)
    {
        DrawingPrimitives.DrawText(_buffer, x, y, label, focused ? Theme.Accent : Theme.TextSecondary, Theme.BgPanel, width, CellStyle.Bold);
        var bg = Theme.BgBase;
        DrawingPrimitives.FillRect(_buffer, x, y + 1, width, 1, bg);
        var innerW = Math.Max(1, width - 2);
        var raw = focused ? value + "▌" : value;
        var display = raw.Length > innerW ? raw[^(innerW)..] : raw;
        DrawingPrimitives.DrawText(_buffer, x + 1, y + 1, display, Theme.TextPrimary, bg, innerW);
    }

    private static string GetFirstGrapheme(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return "?";
        }

        return StringInfo.GetNextTextElement(trimmed, 0);
    }

    private static (char Icon, RgbColor Color, string Label) GetStatusStyle(PeerStatus status) => status switch
    {
        PeerStatus.Online => ('●', Theme.Online, "Online"),
        PeerStatus.Away => ('◐', Theme.Away, "Away"),
        PeerStatus.Busy => ('⊘', Theme.Busy, "Busy"),
        _ => ('○', Theme.Offline, "Offline")
    };

    private (string Glyph, RgbColor Color) GetDeliveryGlyph(ChatMessage msg) => msg.DeliveryState switch
    {
        MessageDeliveryState.Sending => (SpinnerFrames[_spinnerTick].ToString(), Theme.Away),
        MessageDeliveryState.Queued => ("◷", Theme.Away),
        MessageDeliveryState.Sent => ("✓", Theme.TextSecondary),
        MessageDeliveryState.Delivered => ("✓✓", Theme.TextSecondary),
        MessageDeliveryState.Read => ("✓✓", Theme.Teal),
        MessageDeliveryState.Failed => ("!", Theme.Busy),
        _ => ("", Theme.TextMuted)
    };

    public async ValueTask DisposeAsync()
    {
        if (_peerUpdatedHandler is not null) _node.PeerUpdated -= _peerUpdatedHandler;
        if (_groupUpdatedHandler is not null) _node.GroupUpdated -= _groupUpdatedHandler;
        if (_groupRemovedHandler is not null) _node.GroupRemoved -= _groupRemovedHandler;
        if (_publicRoomsChangedHandler is not null) _node.PublicRoomsChanged -= _publicRoomsChangedHandler;
        if (_messageReceivedHandler is not null) _node.MessageReceived -= _messageReceivedHandler;
        if (_messageUpdatedHandler is not null) _node.MessageUpdated -= _messageUpdatedHandler;
        if (_messageStateChangedHandler is not null) _node.MessageStateChanged -= _messageStateChangedHandler;
        if (_typingChangedHandler is not null) _node.TypingChanged -= _typingChangedHandler;
        if (_profileChangedHandler is not null) _node.ProfileChanged -= _profileChangedHandler;

        await _cts.CancelAsync().ConfigureAwait(false);
        _loadConversationCts?.Cancel();
        _loadConversationCts?.Dispose();
        _cts.Dispose();
    }
}
