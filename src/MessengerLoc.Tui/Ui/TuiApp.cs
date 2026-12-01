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
        Composer,
        ProfileModal
    }

    private sealed record ToastMessage(string Title, string Body, RgbColor Accent, DateTimeOffset ExpiresAtUtc, Guid? TargetPeerId = null);

    private readonly record struct Rect(int X, int Y, int Width, int Height)
    {
        public bool Contains(int px, int py) =>
            px >= X && px < X + Width && py >= Y && py < Y + Height;
    }

    private sealed record HitTarget(Rect Bounds, Func<MouseAction, Task> Handler);

    private static readonly char[] SpinnerFrames = ['⠋', '⠙', '⠹', '⠸', '⠼', '⠴', '⠦', '⠧', '⠇', '⠏'];

    private readonly MessengerNode _node;
    private readonly CellBuffer _buffer = new();
    private readonly InputReader _input = new();
    private readonly List<HitTarget> _hitTargets = [];
    private readonly Channel<Action> _uiQueue = Channel.CreateUnbounded<Action>();
    private readonly CancellationTokenSource _cts = new();

    private IReadOnlyList<PeerInfo> _allPeers = [];
    private List<PeerInfo> _filteredPeers = [];
    private Guid? _selectedPeerId;
    private List<ChatMessage> _activeMessages = [];

    private FocusArea _focus = FocusArea.Contacts;
    private FocusArea _focusBeforeModal = FocusArea.Contacts;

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

    private ToastMessage? _toast;
    private int _spinnerTick;
    private bool _dirty = true;

    public TuiApp(MessengerNode node)
    {
        _node = node;
        SubscribeToNode();
    }

    public async Task RunAsync()
    {
        using var console = new ConsoleNative();
        _allPeers = _node.GetPeers();
        ApplyFilter();

        var lastSpinUpdate = DateTimeOffset.UtcNow;

        while (!_cts.IsCancellationRequested)
        {
            // Drain all pending node events on UI thread.
            while (_uiQueue.Reader.TryRead(out var action))
            {
                action();
                _dirty = true;
            }

            // Read all buffered keyboard and mouse events.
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

            // Typing timeout check (stop typing indicator after 2.5s of idle).
            if (_sentTypingState && now - _lastKeyTypedUtc > TimeSpan.FromSeconds(2.5))
            {
                _sentTypingState = false;
                if (_selectedPeerId.HasValue)
                {
                    _ = _node.SendTypingAsync(_selectedPeerId.Value, false);
                }
            }

            // Expire toast if needed.
            if (_toast is not null && now >= _toast.ExpiresAtUtc)
            {
                _toast = null;
                _dirty = true;
            }

            // Advance typing spinner at ~10 Hz when any peer is typing.
            if (now - lastSpinUpdate >= TimeSpan.FromMilliseconds(100))
            {
                lastSpinUpdate = now;
                if (_allPeers.Any(p => p.IsTyping))
                {
                    _spinnerTick = (_spinnerTick + 1) % SpinnerFrames.Length;
                    _dirty = true;
                }
            }

            // Detect terminal resize safely.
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
        _node.PeerUpdated += peer => _uiQueue.Writer.TryWrite(() =>
        {
            var prev = _allPeers.FirstOrDefault(p => p.PeerId == peer.PeerId);
            _allPeers = _node.GetPeers();
            ApplyFilter();

            if ((prev is null || prev.Status == PeerStatus.Offline) && peer.Status != PeerStatus.Offline)
            {
                ShowToast("Пир в сети", $"{peer.DisplayName} [{peer.ClientKind}] подключился", Theme.Online, peer.PeerId);
            }
        });

        _node.MessageReceived += msg => _uiQueue.Writer.TryWrite(() =>
        {
            _allPeers = _node.GetPeers();
            ApplyFilter();

            if (_selectedPeerId == msg.ConversationId)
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
                ShowToast($"Сообщение от {sender}", msg.Text, Theme.Accent, msg.SenderId);
            }
        });

        _node.MessageStateChanged += (msgId, state) => _uiQueue.Writer.TryWrite(() =>
        {
            var idx = _activeMessages.FindIndex(m => m.MessageId == msgId);
            if (idx >= 0)
            {
                _activeMessages[idx] = _activeMessages[idx] with { DeliveryState = state };
            }
        });

        _node.TypingChanged += (_, _) => _uiQueue.Writer.TryWrite(() =>
        {
            _allPeers = _node.GetPeers();
            ApplyFilter();
        });

        _node.ProfileChanged += _ => _uiQueue.Writer.TryWrite(() => _dirty = true);
    }

    private void ShowToast(string title, string body, RgbColor accent, Guid? targetPeerId = null)
    {
        _toast = new ToastMessage(title, body, accent, DateTimeOffset.UtcNow.AddSeconds(4), targetPeerId);
    }

    private async Task HandleMouseAsync(MouseInputEvent mouse)
    {
        for (var i = _hitTargets.Count - 1; i >= 0; i--)
        {
            var target = _hitTargets[i];
            if (target.Bounds.Contains(mouse.X, mouse.Y))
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
            action => action == MouseAction.LeftClick ? onLeftClick() : Task.CompletedTask));
    }

    private void RegisterMouse(int x, int y, int width, int height, Func<MouseAction, Task> handler)
    {
        _hitTargets.Add(new HitTarget(new Rect(x, y, width, height), handler));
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
        if (string.IsNullOrWhiteSpace(_filterText))
        {
            _filteredPeers = [.. _allPeers];
            return;
        }

        var query = _filterText.Trim();
        _filteredPeers = _allPeers
            .Where(p => p.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        p.EndPoint.ToString().Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private async Task SelectPeerAsync(Guid peerId, bool focusComposer)
    {
        _selectedPeerId = peerId;
        _chatScrollFromBottom = 0;
        _node.SetActiveConversation(peerId);

        var history = await _node.GetConversationMessagesAsync(peerId).ConfigureAwait(false);
        _activeMessages = [.. history];

        await _node.MarkConversationReadAsync(peerId).ConfigureAwait(false);
        _allPeers = _node.GetPeers();
        ApplyFilter();

        if (focusComposer)
        {
            _focus = FocusArea.Composer;
        }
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

        if (key.Key == ConsoleKey.F2)
        {
            OpenProfileModal();
            return;
        }

        if (key.Key == ConsoleKey.Tab)
        {
            if (_selectedPeerId.HasValue)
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

        if (_filteredPeers.Count == 0)
        {
            return;
        }

        var currentIdx = _selectedPeerId.HasValue
            ? _filteredPeers.FindIndex(p => p.PeerId == _selectedPeerId.Value)
            : -1;

        if (key.Key == ConsoleKey.DownArrow)
        {
            var nextIdx = currentIdx < 0 ? 0 : Math.Min(_filteredPeers.Count - 1, currentIdx + 1);
            await SelectPeerAsync(_filteredPeers[nextIdx].PeerId, focusComposer: false).ConfigureAwait(false);
        }
        else if (key.Key == ConsoleKey.UpArrow)
        {
            var prevIdx = currentIdx <= 0 ? 0 : currentIdx - 1;
            await SelectPeerAsync(_filteredPeers[prevIdx].PeerId, focusComposer: false).ConfigureAwait(false);
        }
        else if (key.Key == ConsoleKey.Enter)
        {
            var target = currentIdx >= 0 ? _filteredPeers[currentIdx] : _filteredPeers[0];
            await SelectPeerAsync(target.PeerId, focusComposer: true).ConfigureAwait(false);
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
            _focus = FocusArea.Contacts;
            return;
        }

        if (key.Key == ConsoleKey.Enter && !_selectedPeerId.HasValue)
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

    private async Task SendCurrentComposerAsync()
    {
        var text = _composer.ToString().Trim();
        if (text.Length == 0 || !_selectedPeerId.HasValue)
        {
            return;
        }

        _composer.Clear();
        _composerCursor = 0;
        if (_sentTypingState)
        {
            _sentTypingState = false;
            await _node.SendTypingAsync(_selectedPeerId.Value, false).ConfigureAwait(false);
        }

        await _node.SendMessageAsync(_selectedPeerId.Value, text).ConfigureAwait(false);
        _chatScrollFromBottom = 0;
    }

    private void NotifyTyping()
    {
        if (!_selectedPeerId.HasValue)
        {
            return;
        }

        _lastKeyTypedUtc = DateTimeOffset.UtcNow;
        if (!_sentTypingState)
        {
            _sentTypingState = true;
            _ = _node.SendTypingAsync(_selectedPeerId.Value, true);
        }
    }

    private void OpenProfileModal()
    {
        _focusBeforeModal = _focus;
        _focus = FocusArea.ProfileModal;
        _modalFieldIndex = 0;
        _modalName = _node.Profile.DisplayName;
        _modalStatus = _node.Profile.Status == PeerStatus.Offline ? PeerStatus.Online : _node.Profile.Status;
        _modalStatusText = _node.Profile.StatusText;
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
            await _node.UpdateProfileAsync(_modalName, _modalStatus, _modalStatusText).ConfigureAwait(false);
            _focus = _focusBeforeModal;
            ShowToast("Профиль обновлён", $"{_modalName} · {_modalStatus}", Theme.Online);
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

    private void RenderFrame(int width, int height)
    {
        _hitTargets.Clear();
        _buffer.EnsureSize(width, height);
        _buffer.Clear(Theme.TextPrimary, Theme.BgBase);

        RenderHeader(width);

        var bodyTop = 3;
        var bodyHeight = Math.Max(6, height - 4);
        var sidebarWidth = Math.Clamp((int)(width * 0.30), 26, 40);
        var chatWidth = Math.Max(20, width - sidebarWidth);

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
    }

    private void RenderHeader(int width)
    {
        DrawingPrimitives.FillRect(_buffer, 0, 0, width, 3, Theme.BgHeader);

        // Bottom accent separator
        for (var x = 0; x < width; x++)
        {
            _buffer.SetCell(x, 2, '─', Theme.BorderIdle, Theme.BgHeader);
        }

        // Brand left
        DrawingPrimitives.DrawText(_buffer, 2, 1, "◈", Theme.Accent, Theme.BgHeader, 1, CellStyle.Bold);
        DrawingPrimitives.DrawText(_buffer, 4, 1, "MessengerLoc", Theme.TextPrimary, Theme.BgHeader, 16, CellStyle.Bold);
        DrawingPrimitives.DrawBadge(_buffer, 17, 1, "LAN P2P", Theme.Mauve, Theme.BgSurface);

        // Self profile + network stats right
        var profile = _node.Profile;
        var (statusIcon, statusColor, statusName) = GetStatusStyle(profile.Status);
        var onlineCount = _allPeers.Count(p => p.Status != PeerStatus.Offline);
        var rightInfo = $"{statusIcon} {profile.DisplayName} ({statusName})  ·  {_node.LocalAddress}:{_node.ListeningPort}  ·  Online: {onlineCount}";

        var startX = Math.Max(28, width - rightInfo.Length - 2);
        var profileLabel = $"{profile.DisplayName} ({statusName})";
        DrawingPrimitives.DrawText(_buffer, startX, 1, statusIcon.ToString(), statusColor, Theme.BgHeader, 1, CellStyle.Bold);
        DrawingPrimitives.DrawText(_buffer, startX + 2, 1, profileLabel, Theme.TextPrimary, Theme.BgHeader, width - startX - 4, CellStyle.Bold);

        // Make self profile clickable to open the F2 status/profile modal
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

        DrawingPrimitives.DrawRoundedBox(_buffer, x, y, width, height, border, Theme.BgPanel, "Contacts", focused ? Theme.Accent : Theme.TextSecondary);

        var innerW = Math.Max(4, width - 2);
        var filterBorder = _focus == FocusArea.Filter ? Theme.BorderFocus : Theme.BorderIdle;
        DrawingPrimitives.DrawRoundedBox(_buffer, x + 1, y + 1, innerW, 3, filterBorder, Theme.BgBase);
        RegisterClick(x + 1, y + 1, innerW, 3, () =>
        {
            _focus = FocusArea.Filter;
            return Task.CompletedTask;
        });

        var filterPlaceholder = _filterText.Length == 0 && _focus != FocusArea.Filter;
        var filterDisplay = filterPlaceholder ? "/ Поиск контактов..." : $"/ {_filterText}";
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

        var listTop = y + 4;
        var listBottom = y + height - 1;
        var availableRows = listBottom - listTop;
        const int cardHeight = 3;
        var maxCards = Math.Max(1, availableRows / cardHeight);

        RegisterMouse(x, listTop, width, Math.Max(1, availableRows), action =>
        {
            var maxScroll = Math.Max(0, _filteredPeers.Count - maxCards);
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

        if (_filteredPeers.Count == 0)
        {
            var msg = _allPeers.Count == 0 ? "Поиск пиров в LAN..." : "Никого не найдено";
            DrawingPrimitives.DrawText(_buffer, x + 3, listTop + 1, msg, Theme.TextMuted, Theme.BgPanel, innerW - 4, CellStyle.Italic);
            return;
        }

        var maxScrollOffset = Math.Max(0, _filteredPeers.Count - maxCards);
        _contactsScrollOffset = Math.Clamp(_contactsScrollOffset, 0, maxScrollOffset);
        var selectedIdx = _selectedPeerId.HasValue
            ? _filteredPeers.FindIndex(p => p.PeerId == _selectedPeerId.Value)
            : -1;
        if (selectedIdx >= 0 && _focus == FocusArea.Contacts)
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

        var scrollOffset = _contactsScrollOffset;

        for (var i = 0; i < maxCards && i + scrollOffset < _filteredPeers.Count; i++)
        {
            var peer = _filteredPeers[i + scrollOffset];
            var cardY = listTop + (i * cardHeight);
            var isSelected = peer.PeerId == _selectedPeerId;
            var cardBg = isSelected ? Theme.BgSelected : Theme.BgPanel;

            DrawingPrimitives.FillRect(_buffer, x + 1, cardY, innerW, 2, cardBg);

            var capturedPeerId = peer.PeerId;
            RegisterClick(x + 1, cardY, innerW, 2, () => SelectPeerAsync(capturedPeerId, focusComposer: true));

            if (isSelected)
            {
                _buffer.SetCell(x + 1, cardY, '┃', Theme.Accent, cardBg, CellStyle.Bold);
                _buffer.SetCell(x + 1, cardY + 1, '┃', Theme.Accent, cardBg, CellStyle.Bold);
            }

            // Line 1: Avatar + Name + Client badge + Unread badge
            var avatarBg = RgbColor.FromHex(peer.AvatarColorHex, Theme.Accent);
            var initials = UserProfile.GetInitials(peer.DisplayName);
            DrawingPrimitives.DrawBadge(_buffer, x + 2, cardY, initials, Theme.TextDark, avatarBg);

            var unreadText = peer.UnreadCount > 0 ? $" {peer.UnreadCount} " : string.Empty;
            var clientTag = peer.ClientKind == ClientKind.Unknown ? string.Empty : $"[{peer.ClientKind}]";
            var rightReserve = unreadText.Length + clientTag.Length + 2;
            var nameMaxW = Math.Max(4, innerW - 7 - rightReserve);

            DrawingPrimitives.DrawText(_buffer, x + 7, cardY, peer.DisplayName, Theme.TextPrimary, cardBg, nameMaxW, CellStyle.Bold);

            if (clientTag.Length > 0)
            {
                var tagX = x + innerW - unreadText.Length - clientTag.Length - (unreadText.Length > 0 ? 1 : 0);
                var tagColor = peer.ClientKind == ClientKind.Gui ? Theme.Mauve : Theme.Teal;
                DrawingPrimitives.DrawText(_buffer, tagX, cardY, clientTag, tagColor, cardBg, clientTag.Length);
            }

            if (peer.UnreadCount > 0)
            {
                var badgeX = x + innerW - unreadText.Length;
                DrawingPrimitives.DrawText(_buffer, badgeX, cardY, unreadText, Theme.TextDark, Theme.Accent, unreadText.Length, CellStyle.Bold);
            }

            // Line 2: Status dot + typing or preview
            var (dot, dotColor, statusLabel) = GetStatusStyle(peer.Status);
            DrawingPrimitives.DrawText(_buffer, x + 7, cardY + 1, dot.ToString(), dotColor, cardBg, 1, CellStyle.Bold);

            string subLine;
            RgbColor subColor;
            if (peer.IsTyping)
            {
                subLine = $"{SpinnerFrames[_spinnerTick]} печатает...";
                subColor = Theme.Accent;
            }
            else if (!string.IsNullOrWhiteSpace(peer.LastMessagePreview))
            {
                subLine = peer.LastMessagePreview.Replace('\n', ' ');
                subColor = Theme.TextSecondary;
            }
            else if (!string.IsNullOrWhiteSpace(peer.StatusText))
            {
                subLine = peer.StatusText;
                subColor = Theme.TextMuted;
            }
            else
            {
                subLine = statusLabel;
                subColor = Theme.TextMuted;
            }

            DrawingPrimitives.DrawText(_buffer, x + 9, cardY + 1, subLine, subColor, cardBg, innerW - 9);

            // Subtle divider line between cards
            if (cardY + 2 < listBottom)
            {
                for (var dx = 2; dx < innerW; dx++)
                {
                    _buffer.SetCell(x + dx, cardY + 2, '·', Theme.TextDim, Theme.BgPanel);
                }
            }
        }
    }

    private void RenderChatPane(int x, int y, int width, int height)
    {
        var peer = _selectedPeerId.HasValue ? _allPeers.FirstOrDefault(p => p.PeerId == _selectedPeerId.Value) : null;
        if (peer is null)
        {
            RenderWelcomeDashboard(x, y, width, height);
            return;
        }

        // Chat header (3 rows)
        DrawingPrimitives.DrawRoundedBox(_buffer, x, y, width, 3, Theme.BorderIdle, Theme.BgPanel);
        var (dot, dotColor, statusText) = GetStatusStyle(peer.Status);
        var avatarBg = RgbColor.FromHex(peer.AvatarColorHex, Theme.Accent);
        DrawingPrimitives.DrawBadge(_buffer, x + 2, y + 1, UserProfile.GetInitials(peer.DisplayName), Theme.TextDark, avatarBg);
        DrawingPrimitives.DrawText(_buffer, x + 7, y + 1, peer.DisplayName, Theme.TextPrimary, Theme.BgPanel, 24, CellStyle.Bold);

        var statusSegment = $" {dot} {(string.IsNullOrWhiteSpace(peer.StatusText) ? statusText : $"{statusText} · {peer.StatusText}")}";
        var nameEnd = x + 7 + Math.Min(24, peer.DisplayName.Length);
        DrawingPrimitives.DrawText(_buffer, nameEnd, y + 1, statusSegment, dotColor, Theme.BgPanel, Math.Max(0, width - (nameEnd - x) - 24));

        var endpointInfo = $"{peer.EndPoint}";
        DrawingPrimitives.DrawText(_buffer, Math.Max(x + 2, x + width - endpointInfo.Length - 2), y + 1, endpointInfo, Theme.TextMuted, Theme.BgPanel, endpointInfo.Length);

        // Composer area (4 rows at bottom)
        const int composerHeight = 4;
        var composerY = y + height - composerHeight;
        var typingY = composerY - 1;
        var msgAreaTop = y + 3;
        var msgAreaHeight = Math.Max(3, typingY - msgAreaTop);

        RenderMessagesViewport(x, msgAreaTop, width, msgAreaHeight, peer);

        // Typing indicator strip
        DrawingPrimitives.FillRect(_buffer, x, typingY, width, 1, Theme.BgBase);
        if (peer.IsTyping)
        {
            var typingLabel = $"{SpinnerFrames[_spinnerTick]} {peer.DisplayName} печатает...";
            DrawingPrimitives.DrawText(_buffer, x + 2, typingY, typingLabel, Theme.Accent, Theme.BgBase, width - 4, CellStyle.Italic);
        }

        // Composer box
        var composerFocused = _focus == FocusArea.Composer;
        var composerBorder = composerFocused ? Theme.BorderFocus : Theme.BorderIdle;
        DrawingPrimitives.DrawRoundedBox(
            _buffer,
            x,
            composerY,
            width,
            composerHeight,
            composerBorder,
            Theme.BgPanel,
            composerFocused ? "Message (Enter to send)" : "Message [Click or Tab to focus]",
            composerFocused ? Theme.Accent : Theme.TextMuted);

        RegisterClick(x, composerY, width, composerHeight, () =>
        {
            _focus = FocusArea.Composer;
            return Task.CompletedTask;
        });

        const string sendBtnLabel = "Send ▸";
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

        // Clickable Send button inside composer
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

    private void RenderMessagesViewport(int x, int y, int width, int height, PeerInfo peer)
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
            var empty = $"Начните личный чат с {peer.DisplayName}";
            var cx = x + Math.Max(2, (width - empty.Length) / 2);
            var cy = y + (height / 2);
            DrawingPrimitives.DrawText(_buffer, cx, cy, empty, Theme.TextMuted, Theme.BgBase, width - 4, CellStyle.Italic);
            return;
        }

        var contentW = Math.Max(14, width - 4);
        var maxBubbleW = Math.Clamp((int)(contentW * 0.72), 16, 68);

        // Build virtual rendered lines from bottom to top using bubble blocks.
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

            var textWrapW = Math.Max(8, maxBubbleW - 4);
            var wrapped = DrawingPrimitives.WrapText(msg.Text, textWrapW);
            var longestLine = wrapped.Max(l => l.Length);

            var timeStr = localTime.ToString("HH:mm");
            var (receiptStr, receiptColor) = GetDeliveryGlyph(msg);
            var metaStr = msg.IsOutgoing ? $"{timeStr} {receiptStr}" : timeStr;

            var bubbleInnerW = Math.Max(longestLine, metaStr.Length) + 2;
            var bubbleW = Math.Min(maxBubbleW, bubbleInnerW + 2);
            var bubbleX = msg.IsOutgoing ? x + width - 2 - bubbleW : x + 2;

            var fill = msg.IsOutgoing ? Theme.BgOutgoingBubble : Theme.BgIncomingBubble;
            var border = msg.IsOutgoing ? Theme.BorderOutgoing : Theme.BorderIncoming;

            // Top border
            renderedLines.Add(rowY =>
            {
                _buffer.SetCell(bubbleX, rowY, '╭', border, Theme.BgBase);
                for (var i = 1; i < bubbleW - 1; i++) _buffer.SetCell(bubbleX + i, rowY, '─', border, Theme.BgBase);
                _buffer.SetCell(bubbleX + bubbleW - 1, rowY, '╮', border, Theme.BgBase);
            });

            // Text lines
            foreach (var line in wrapped)
            {
                var captured = line;
                renderedLines.Add(rowY =>
                {
                    _buffer.SetCell(bubbleX, rowY, '│', border, fill);
                    DrawingPrimitives.FillRect(_buffer, bubbleX + 1, rowY, bubbleW - 2, 1, fill);
                    DrawingPrimitives.DrawText(_buffer, bubbleX + 2, rowY, captured, Theme.TextPrimary, fill, bubbleW - 4);
                    _buffer.SetCell(bubbleX + bubbleW - 1, rowY, '│', border, fill);
                });
            }

            // Bottom meta + border line
            renderedLines.Add(rowY =>
            {
                _buffer.SetCell(bubbleX, rowY, '╰', border, Theme.BgBase);
                for (var i = 1; i < bubbleW - 1; i++) _buffer.SetCell(bubbleX + i, rowY, '─', border, Theme.BgBase);
                _buffer.SetCell(bubbleX + bubbleW - 1, rowY, '╯', border, Theme.BgBase);

                var metaX = bubbleX + bubbleW - metaStr.Length - 2;
                DrawingPrimitives.DrawText(_buffer, metaX, rowY, timeStr, Theme.TextMuted, Theme.BgBase, timeStr.Length);
                if (msg.IsOutgoing)
                {
                    DrawingPrimitives.DrawText(_buffer, metaX + timeStr.Length + 1, rowY, receiptStr, receiptColor, Theme.BgBase, receiptStr.Length, CellStyle.Bold);
                }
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

        // Scrollbar indicator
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

        var centerY = y + Math.Max(2, (height - 10) / 2);
        for (var i = 0; i < logo.Length; i++)
        {
            var lx = x + Math.Max(2, (width - logo[i].Length) / 2);
            DrawingPrimitives.DrawText(_buffer, lx, centerY + i, logo[i], i == 0 ? Theme.Accent : Theme.Mauve, Theme.BgBase, width - 4, CellStyle.Bold);
        }

        var online = _allPeers.Count(p => p.Status != PeerStatus.Offline);
        string[] tips =
        [
            $"Узел активен: {_node.LocalAddress}:{_node.ListeningPort}  ·  Пиров в сети: {online}",
            "",
            "  [Мышь]    Клик по контактам, полям, кнопкам и скролл",
            "  [↑ / ↓]   Выбрать собеседника слева",
            "  [Enter]   Открыть личный чат и начать писать",
            "  [  /  ]   Быстрый поиск контактов",
            "  [  F2 ]   Сменить имя, статус и статус-сообщение",
            "  [Ctrl+Q]  Выход из мессенджера"
        ];

        for (var i = 0; i < tips.Length; i++)
        {
            var ty = centerY + 3 + i;
            if (ty >= y + height - 1) break;
            var tx = x + Math.Max(3, (width - 52) / 2);
            DrawingPrimitives.DrawText(_buffer, tx, ty, tips[i], i == 0 ? Theme.Teal : Theme.TextSecondary, Theme.BgBase, width - 6);
        }
    }

    private void RenderFooter(int width, int y)
    {
        DrawingPrimitives.FillRect(_buffer, 0, y, width, 1, Theme.BgHeader);
        var fx = 1;

        fx += DrawFooterAction(fx, y, width, "Tab Фокус", () =>
        {
            if (_selectedPeerId.HasValue)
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

        fx += DrawFooterAction(fx, y, width, "Ctrl+Q Выход", async () =>
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        });

        const string mouseHint = "  ·  Мышь: клик и колесо";
        if (fx + mouseHint.Length < width)
        {
            DrawingPrimitives.DrawText(_buffer, fx, y, mouseHint, Theme.TextDim, Theme.BgHeader, width - fx);
        }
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

        var targetPeerId = toast.TargetPeerId;
        RegisterClick(toastX, toastY, toastW, 4, async () =>
        {
            _toast = null;
            if (targetPeerId.HasValue)
            {
                await SelectPeerAsync(targetPeerId.Value, focusComposer: true).ConfigureAwait(false);
            }
        });
    }

    private void RenderProfileModal(int screenWidth, int screenHeight)
    {
        DrawingPrimitives.DimRect(_buffer, 0, 0, screenWidth, screenHeight);

        // Backdrop click closes modal.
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
        // Absorb clicks inside modal box so they don't hit the backdrop.
        RegisterClick(mx, my, modalW, modalH, () => Task.CompletedTask);

        RenderModalField(mx + 2, my + 2, modalW - 4, "Имя (Display Name):", _modalName, _modalFieldIndex == 0);
        RegisterClick(mx + 2, my + 2, modalW - 4, 2, () =>
        {
            _modalFieldIndex = 0;
            return Task.CompletedTask;
        });

        // Status selector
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

        // Clickable Save / Cancel buttons
        const string saveLabel = " Сохранить ";
        const string cancelLabel = " Отмена ";
        var cancelX = mx + modalW - cancelLabel.Length - 2;
        var saveX = cancelX - saveLabel.Length - 2;

        DrawingPrimitives.DrawText(_buffer, saveX, my + 11, saveLabel, Theme.TextDark, Theme.Online, saveLabel.Length, CellStyle.Bold);
        RegisterClick(saveX, my + 11, saveLabel.Length, 1, async () =>
        {
            await _node.UpdateProfileAsync(_modalName, _modalStatus, _modalStatusText).ConfigureAwait(false);
            _focus = _focusBeforeModal;
            ShowToast("Профиль обновлён", $"{_modalName} · {_modalStatus}", Theme.Online);
        });

        DrawingPrimitives.DrawText(_buffer, cancelX, my + 11, cancelLabel, Theme.TextPrimary, Theme.BgSurface, cancelLabel.Length);
        RegisterClick(cancelX, my + 11, cancelLabel.Length, 1, () =>
        {
            _focus = _focusBeforeModal;
            return Task.CompletedTask;
        });
    }

    private void RenderModalField(int x, int y, int width, string label, string value, bool focused)
    {
        DrawingPrimitives.DrawText(_buffer, x, y, label, focused ? Theme.Accent : Theme.TextSecondary, Theme.BgPanel, width, CellStyle.Bold);
        var bg = Theme.BgBase;
        DrawingPrimitives.FillRect(_buffer, x, y + 1, width, 1, bg);
        var text = focused ? value + "▌" : value;
        DrawingPrimitives.DrawText(_buffer, x + 1, y + 1, text, Theme.TextPrimary, bg, width - 2);
    }

    private static (char Icon, RgbColor Color, string Label) GetStatusStyle(PeerStatus status) => status switch
    {
        PeerStatus.Online => ('●', Theme.Online, "Online"),
        PeerStatus.Away => ('◐', Theme.Away, "Away"),
        PeerStatus.Busy => ('⊘', Theme.Busy, "Busy"),
        _ => ('○', Theme.Offline, "Offline")
    };

    private static (string Glyph, RgbColor Color) GetDeliveryGlyph(ChatMessage msg) => msg.DeliveryState switch
    {
        MessageDeliveryState.Sending => ("○", Theme.TextMuted),
        MessageDeliveryState.Sent => ("✓", Theme.TextSecondary),
        MessageDeliveryState.Delivered => ("✓✓", Theme.TextSecondary),
        MessageDeliveryState.Read => ("✓✓", Theme.Teal),
        MessageDeliveryState.Failed => ("!", Theme.Busy),
        _ => ("", Theme.TextMuted)
    };

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
