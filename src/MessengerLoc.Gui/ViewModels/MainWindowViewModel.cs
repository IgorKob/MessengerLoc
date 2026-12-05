using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MessengerLoc.Core;
using MessengerLoc.Core.Models;

namespace MessengerLoc.Gui.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IAsyncDisposable
{
    private readonly MessengerNode _node;
    private readonly Dictionary<Guid, ConversationItemViewModel> _conversationIndex = new();
    private CancellationTokenSource? _typingResetCts;
    private CancellationTokenSource? _loadConversationCts;
    private Guid? _loadedConversationId;
    private bool _sentTyping;

    [ObservableProperty] private string _localDisplayName = string.Empty;
    [ObservableProperty] private PeerStatus _localStatus = PeerStatus.Online;
    [ObservableProperty] private string _localStatusText = string.Empty;
    [ObservableProperty] private string _localAvatarColorHex = "#60A5FA";
    [ObservableProperty] private string _localEndpointText = string.Empty;
    [ObservableProperty] private int _onlinePeersCount;
    [ObservableProperty] private int _totalUnreadCount;
    [ObservableProperty] private int _availableRoomsCount;

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private int _categoryFilterIndex; // 0 = All, 1 = Direct, 2 = Groups
    [ObservableProperty] private ConversationItemViewModel? _selectedConversation;
    [ObservableProperty] private string _draftText = string.Empty;

    [ObservableProperty] private int _activeTabIndex; // 0 = Chats, 1 = Network Inspector

    // Profile modal
    [ObservableProperty] private bool _isProfileModalOpen;
    [ObservableProperty] private string _editDisplayName = string.Empty;
    [ObservableProperty] private PeerStatus _editStatus = PeerStatus.Online;
    [ObservableProperty] private string _editStatusText = string.Empty;

    // Group modal
    [ObservableProperty] private bool _isGroupModalOpen;
    [ObservableProperty] private string _newGroupTitle = string.Empty;
    [ObservableProperty] private bool _isPublicRoomSelected;

    public ObservableCollection<ConversationItemViewModel> FilteredConversations { get; } = [];
    public ObservableCollection<MessageItemViewModel> Messages { get; } = [];
    public ObservableCollection<string> NetworkLogs { get; } = [];
    public ObservableCollection<SelectablePeerViewModel> SelectablePeers { get; } = [];
    public ObservableCollection<PublicRoomViewModel> AvailablePublicRooms { get; } = [];

    public IReadOnlyList<PeerStatus> AvailableStatuses { get; } =
        [PeerStatus.Online, PeerStatus.Away, PeerStatus.Busy];

    public bool HasSelectedConversation => SelectedConversation is not null;
    public bool IsSelectedGroup => SelectedConversation?.IsGroup == true;
    public bool HasAvailablePublicRooms => AvailablePublicRooms.Count > 0;
    public bool IsChatsTab => ActiveTabIndex == 0;
    public bool IsNetworkTab => ActiveTabIndex == 1;
    public bool IsAllCategory => CategoryFilterIndex == 0;
    public bool IsDirectCategory => CategoryFilterIndex == 1;
    public bool IsGroupsCategory => CategoryFilterIndex == 2;
    public bool IsPrivateGroupSelected => !IsPublicRoomSelected;

    public event Action? ScrollToBottomRequested;

    public MainWindowViewModel(MessengerNode node)
    {
        _node = node;
        SubscribeToNode();
    }

    public void InitializeFromNode()
    {
        ApplyLocalProfile(_node.Profile);
        LocalEndpointText = $"{_node.LocalAddress}:{_node.ListeningPort}";
        RebuildAllConversations();
        RefreshPublicRooms();
    }

    partial void OnSearchQueryChanged(string value) => ApplyFilter();

    partial void OnCategoryFilterIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsAllCategory));
        OnPropertyChanged(nameof(IsDirectCategory));
        OnPropertyChanged(nameof(IsGroupsCategory));
        ApplyFilter();
    }

    partial void OnIsPublicRoomSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsPrivateGroupSelected));
    }

    partial void OnActiveTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsChatsTab));
        OnPropertyChanged(nameof(IsNetworkTab));
    }

    partial void OnSelectedConversationChanged(ConversationItemViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelectedConversation));
        OnPropertyChanged(nameof(IsSelectedGroup));

        var nextId = value?.Id;
        if (nextId == _loadedConversationId && nextId.HasValue)
        {
            return;
        }

        _ = LoadConversationAsync(nextId);
    }

    partial void OnDraftTextChanged(string value)
    {
        if (SelectedConversation is null)
        {
            return;
        }

        var targetId = SelectedConversation.Id;
        var isGroup = SelectedConversation.IsGroup;

        if (string.IsNullOrEmpty(value))
        {
            _typingResetCts?.Cancel();
            if (_sentTyping)
            {
                _sentTyping = false;
                RunBackground(() => isGroup
                    ? _node.SendGroupTypingAsync(targetId, false)
                    : _node.SendTypingAsync(targetId, false));
            }

            return;
        }

        if (!_sentTyping)
        {
            _sentTyping = true;
            RunBackground(() => isGroup
                ? _node.SendGroupTypingAsync(targetId, true)
                : _node.SendTypingAsync(targetId, true));
        }

        _typingResetCts?.Cancel();
        _typingResetCts?.Dispose();
        _typingResetCts = new CancellationTokenSource();
        var ct = _typingResetCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2.5), ct).ConfigureAwait(false);
                _sentTyping = false;
                if (isGroup)
                {
                    await _node.SendGroupTypingAsync(targetId, false, ct).ConfigureAwait(false);
                }
                else
                {
                    await _node.SendTypingAsync(targetId, false, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AppendLog($"[Typing Error] {ex.Message}");
            }
        }, ct);
    }

    [RelayCommand]
    private void SwitchTab(string indexText)
    {
        if (int.TryParse(indexText, out var idx))
        {
            ActiveTabIndex = idx;
        }
    }

    [RelayCommand]
    private void SetCategory(string indexText)
    {
        if (int.TryParse(indexText, out var idx))
        {
            CategoryFilterIndex = idx;
        }
    }

    [RelayCommand]
    private void OpenProfileModal()
    {
        EditDisplayName = LocalDisplayName;
        EditStatus = LocalStatus == PeerStatus.Offline ? PeerStatus.Online : LocalStatus;
        EditStatusText = LocalStatusText;
        IsProfileModalOpen = true;
    }

    [RelayCommand]
    private void CloseProfileModal()
    {
        IsProfileModalOpen = false;
    }

    [RelayCommand]
    private void SaveProfile()
    {
        var name = string.IsNullOrWhiteSpace(EditDisplayName) ? LocalDisplayName : EditDisplayName.Trim();
        var status = EditStatus == PeerStatus.Offline ? PeerStatus.Online : EditStatus;
        var statusText = EditStatusText?.Trim() ?? string.Empty;

        LocalDisplayName = name;
        LocalStatus = status;
        LocalStatusText = statusText;
        IsProfileModalOpen = false;

        RunBackground(() => _node.UpdateProfileAsync(name, status, statusText));
    }

    [RelayCommand]
    private void SelectStatusOption(PeerStatus status)
    {
        EditStatus = status;
    }

    [RelayCommand]
    private void OpenGroupModal()
    {
        NewGroupTitle = string.Empty;
        IsPublicRoomSelected = false;
        SelectablePeers.Clear();
        foreach (var peer in _node.GetPeers())
        {
            SelectablePeers.Add(new SelectablePeerViewModel(peer));
        }

        RefreshPublicRooms();
        IsGroupModalOpen = true;
    }

    [RelayCommand]
    private void CloseGroupModal()
    {
        IsGroupModalOpen = false;
    }

    [RelayCommand]
    private void SetNewGroupKind(string isPublicText)
    {
        IsPublicRoomSelected = bool.TryParse(isPublicText, out var pub) && pub;
    }

    [RelayCommand]
    private void CreateGroup()
    {
        var kind = IsPublicRoomSelected ? GroupKind.PublicRoom : GroupKind.Private;
        var title = string.IsNullOrWhiteSpace(NewGroupTitle)
            ? (kind == GroupKind.PublicRoom ? "#general" : "Новая группа")
            : NewGroupTitle.Trim();
        var members = SelectablePeers.Where(p => p.IsSelected).Select(p => p.PeerId).ToArray();

        IsGroupModalOpen = false;
        RunBackground(async () =>
        {
            var created = await _node.CreateGroupAsync(title, kind, members).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (_conversationIndex.TryGetValue(created.GroupId, out var vm))
                {
                    SelectedConversation = vm;
                }
            });
        });
    }

    [RelayCommand]
    private void JoinPublicRoom(Guid groupId)
    {
        IsGroupModalOpen = false;
        RunBackground(async () =>
        {
            var joined = await _node.JoinPublicRoomAsync(groupId).ConfigureAwait(false);
            if (joined is not null)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_conversationIndex.TryGetValue(joined.GroupId, out var vm))
                    {
                        SelectedConversation = vm;
                    }
                });
            }
        });
    }

    [RelayCommand]
    private void LeaveSelectedGroup()
    {
        if (SelectedConversation is not { IsGroup: true } groupVm)
        {
            return;
        }

        var groupId = groupVm.Id;
        SelectedConversation = null;
        RunBackground(() => _node.LeaveGroupAsync(groupId));
    }

    [RelayCommand]
    private void SendMessage()
    {
        if (SelectedConversation is null)
        {
            return;
        }

        var text = DraftText.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var targetId = SelectedConversation.Id;
        var isGroup = SelectedConversation.IsGroup;
        DraftText = string.Empty;
        ScrollToBottomRequested?.Invoke();

        RunBackground(async () =>
        {
            if (isGroup)
            {
                await _node.SendGroupMessageAsync(targetId, text).ConfigureAwait(false);
            }
            else
            {
                await _node.SendMessageAsync(targetId, text).ConfigureAwait(false);
            }
        });
    }

    private async Task LoadConversationAsync(Guid? conversationId)
    {
        _loadConversationCts?.Cancel();
        _loadConversationCts?.Dispose();
        _loadConversationCts = new CancellationTokenSource();
        var ct = _loadConversationCts.Token;

        _loadedConversationId = conversationId;
        _node.SetActiveConversation(conversationId);
        Messages.Clear();

        if (!conversationId.HasValue)
        {
            return;
        }

        try
        {
            var history = await Task.Run(
                () => _node.GetConversationMessagesAsync(conversationId.Value, cancellationToken: ct),
                ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested)
            {
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || _loadedConversationId != conversationId)
                {
                    return;
                }

                Messages.Clear();
                DateOnly? prevDate = null;
                foreach (var msg in history)
                {
                    var vm = new MessageItemViewModel(msg, prevDate);
                    prevDate = DateOnly.FromDateTime(msg.TimestampUtc.ToLocalTime().DateTime);
                    Messages.Add(vm);
                }

                ScrollToBottomRequested?.Invoke();
            });

            RunBackground(() => _node.MarkConversationReadAsync(conversationId.Value, ct));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppendLog($"[LoadConversation Error] {ex.Message}");
        }
    }

    private void SubscribeToNode()
    {
        _node.PeerUpdated += peer => Dispatcher.UIThread.Post(() =>
        {
            if (_conversationIndex.TryGetValue(peer.PeerId, out var existing))
            {
                existing.ApplyPeer(peer);
            }
            else
            {
                _conversationIndex[peer.PeerId] = new ConversationItemViewModel(peer);
            }

            RefreshCountersAndFilter();
        });

        _node.GroupUpdated += group => Dispatcher.UIThread.Post(() =>
        {
            if (_conversationIndex.TryGetValue(group.GroupId, out var existing))
            {
                existing.ApplyGroup(group);
            }
            else
            {
                _conversationIndex[group.GroupId] = new ConversationItemViewModel(group);
            }

            RefreshCountersAndFilter();
        });

        _node.GroupRemoved += groupId => Dispatcher.UIThread.Post(() =>
        {
            if (SelectedConversation?.Id == groupId)
            {
                SelectedConversation = null;
            }

            _conversationIndex.Remove(groupId);
            RefreshCountersAndFilter();
        });

        _node.PublicRoomsChanged += () => Dispatcher.UIThread.Post(RefreshPublicRooms);

        _node.MessageReceived += msg => Dispatcher.UIThread.Post(() =>
        {
            if (SelectedConversation?.Id == msg.ConversationId &&
                Messages.All(m => m.MessageId != msg.MessageId))
            {
                DateOnly? prevDate = Messages.Count > 0
                    ? DateOnly.FromDateTime(Messages[^1].TimestampUtc.ToLocalTime().DateTime)
                    : null;
                Messages.Add(new MessageItemViewModel(msg, prevDate));
                ScrollToBottomRequested?.Invoke();
            }

            RebuildAllConversations();
        });

        _node.MessageStateChanged += (msgId, state) => Dispatcher.UIThread.Post(() =>
        {
            var item = Messages.FirstOrDefault(m => m.MessageId == msgId);
            if (item is not null)
            {
                item.DeliveryState = state;
            }
        });

        _node.TypingChanged += (peerId, isTyping) => Dispatcher.UIThread.Post(() =>
        {
            if (_conversationIndex.TryGetValue(peerId, out var vm))
            {
                var peer = _node.GetPeer(peerId);
                if (peer is not null)
                {
                    vm.ApplyPeer(peer);
                }
                else
                {
                    vm.IsTyping = isTyping;
                }
            }
        });

        _node.ProfileChanged += profile => Dispatcher.UIThread.Post(() => ApplyLocalProfile(profile));
        _node.NetworkLog += AppendLog;
    }

    private void RefreshPublicRooms()
    {
        AvailablePublicRooms.Clear();
        foreach (var room in _node.GetAvailablePublicRooms())
        {
            AvailablePublicRooms.Add(new PublicRoomViewModel(room.GroupId, room.Title, room.MemberIds.Count, room.AvatarColorHex));
        }

        AvailableRoomsCount = AvailablePublicRooms.Count;
        OnPropertyChanged(nameof(HasAvailablePublicRooms));
    }

    private void AppendLog(string line)
    {
        Dispatcher.UIThread.Post(() =>
        {
            NetworkLogs.Insert(0, line);
            while (NetworkLogs.Count > 200)
            {
                NetworkLogs.RemoveAt(NetworkLogs.Count - 1);
            }
        });
    }

    private void RunBackground(Func<Task> work)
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
                AppendLog($"[Async Error] {ex.Message}");
            }
        });
    }

    private void ApplyLocalProfile(UserProfile profile)
    {
        LocalDisplayName = profile.DisplayName;
        LocalStatus = profile.Status;
        LocalStatusText = profile.StatusText;
        LocalAvatarColorHex = profile.AvatarColorHex;
    }

    private void RebuildAllConversations()
    {
        foreach (var peer in _node.GetPeers())
        {
            if (_conversationIndex.TryGetValue(peer.PeerId, out var vm))
            {
                vm.ApplyPeer(peer);
            }
            else
            {
                _conversationIndex[peer.PeerId] = new ConversationItemViewModel(peer);
            }
        }

        foreach (var group in _node.GetGroups())
        {
            if (_conversationIndex.TryGetValue(group.GroupId, out var vm))
            {
                vm.ApplyGroup(group);
            }
            else
            {
                _conversationIndex[group.GroupId] = new ConversationItemViewModel(group);
            }
        }

        RefreshCountersAndFilter();
    }

    private void RefreshCountersAndFilter()
    {
        OnlinePeersCount = _conversationIndex.Values.Count(p => !p.IsGroup && p.Status != PeerStatus.Offline);
        TotalUnreadCount = _conversationIndex.Values.Sum(p => p.UnreadCount);
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var query = SearchQuery.Trim();
        var ordered = _conversationIndex.Values
            .Where(c => CategoryFilterIndex switch
            {
                1 => !c.IsGroup,
                2 => c.IsGroup,
                _ => true
            })
            .Where(c => string.IsNullOrEmpty(query) ||
                        c.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        c.EndPointText.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(c => c.IsOnline ? 0 : 1)
            .ThenByDescending(c => c.LastMessageAtUtc ?? DateTimeOffset.MinValue)
            .ThenBy(c => c.IsGroup ? 0 : 1)
            .ThenBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var targetSet = ordered.ToHashSet();
        for (var i = FilteredConversations.Count - 1; i >= 0; i--)
        {
            if (!targetSet.Contains(FilteredConversations[i]))
            {
                FilteredConversations.RemoveAt(i);
            }
        }

        for (var targetIdx = 0; targetIdx < ordered.Count; targetIdx++)
        {
            var desired = ordered[targetIdx];
            if (targetIdx < FilteredConversations.Count && ReferenceEquals(FilteredConversations[targetIdx], desired))
            {
                continue;
            }

            var existingIdx = FilteredConversations.IndexOf(desired);
            if (existingIdx >= 0)
            {
                FilteredConversations.Move(existingIdx, targetIdx);
            }
            else
            {
                FilteredConversations.Insert(targetIdx, desired);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _typingResetCts?.Cancel();
        _typingResetCts?.Dispose();
        _loadConversationCts?.Cancel();
        _loadConversationCts?.Dispose();
        await _node.DisposeAsync().ConfigureAwait(false);
    }
}
