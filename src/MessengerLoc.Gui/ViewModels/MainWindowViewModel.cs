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
    private readonly Dictionary<Guid, PeerItemViewModel> _peerIndex = new();
    private CancellationTokenSource? _typingResetCts;
    private bool _sentTyping;

    [ObservableProperty] private string _localDisplayName = string.Empty;
    [ObservableProperty] private PeerStatus _localStatus = PeerStatus.Online;
    [ObservableProperty] private string _localStatusText = string.Empty;
    [ObservableProperty] private string _localAvatarColorHex = "#60A5FA";
    [ObservableProperty] private string _localEndpointText = string.Empty;
    [ObservableProperty] private int _onlinePeersCount;
    [ObservableProperty] private int _totalUnreadCount;

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private PeerItemViewModel? _selectedPeer;
    [ObservableProperty] private string _draftText = string.Empty;

    [ObservableProperty] private int _activeTabIndex; // 0 = Chats, 1 = Network Inspector
    [ObservableProperty] private bool _isProfileModalOpen;
    [ObservableProperty] private string _editDisplayName = string.Empty;
    [ObservableProperty] private PeerStatus _editStatus = PeerStatus.Online;
    [ObservableProperty] private string _editStatusText = string.Empty;

    public ObservableCollection<PeerItemViewModel> FilteredPeers { get; } = [];
    public ObservableCollection<MessageItemViewModel> Messages { get; } = [];
    public ObservableCollection<string> NetworkLogs { get; } = [];

    public IReadOnlyList<PeerStatus> AvailableStatuses { get; } =
        [PeerStatus.Online, PeerStatus.Away, PeerStatus.Busy];

    public bool HasSelectedPeer => SelectedPeer is not null;
    public bool IsChatsTab => ActiveTabIndex == 0;
    public bool IsNetworkTab => ActiveTabIndex == 1;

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
        RebuildPeers(_node.GetPeers());
    }

    partial void OnSearchQueryChanged(string value) => ApplyFilter();

    partial void OnActiveTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsChatsTab));
        OnPropertyChanged(nameof(IsNetworkTab));
    }

    partial void OnSelectedPeerChanged(PeerItemViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelectedPeer));
        _ = LoadConversationAsync(value?.PeerId);
    }

    partial void OnDraftTextChanged(string value)
    {
        if (SelectedPeer is null)
        {
            return;
        }

        if (string.IsNullOrEmpty(value))
        {
            _typingResetCts?.Cancel();
            if (_sentTyping)
            {
                _sentTyping = false;
                _ = _node.SendTypingAsync(SelectedPeer.PeerId, false);
            }

            return;
        }

        if (!_sentTyping)
        {
            _sentTyping = true;
            _ = _node.SendTypingAsync(SelectedPeer.PeerId, true);
        }

        _typingResetCts?.Cancel();
        _typingResetCts?.Dispose();
        _typingResetCts = new CancellationTokenSource();
        var ct = _typingResetCts.Token;
        var targetPeerId = SelectedPeer.PeerId;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2.5), ct).ConfigureAwait(false);
                _sentTyping = false;
                await _node.SendTypingAsync(targetPeerId, false, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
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
    private async Task SaveProfileAsync()
    {
        await _node.UpdateProfileAsync(EditDisplayName, EditStatus, EditStatusText);
        IsProfileModalOpen = false;
    }

    [RelayCommand]
    private void SelectStatusOption(PeerStatus status)
    {
        EditStatus = status;
    }

    [RelayCommand]
    private async Task SendMessageAsync()
    {
        if (SelectedPeer is null)
        {
            return;
        }

        var text = DraftText.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var peerId = SelectedPeer.PeerId;
        DraftText = string.Empty;

        await _node.SendMessageAsync(peerId, text);
        ScrollToBottomRequested?.Invoke();
    }

    private async Task LoadConversationAsync(Guid? peerId)
    {
        _node.SetActiveConversation(peerId);
        Messages.Clear();

        if (!peerId.HasValue)
        {
            return;
        }

        var history = await _node.GetConversationMessagesAsync(peerId.Value);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            DateOnly? prevDate = null;
            foreach (var msg in history)
            {
                var vm = new MessageItemViewModel(msg, prevDate);
                prevDate = DateOnly.FromDateTime(msg.TimestampUtc.ToLocalTime().DateTime);
                Messages.Add(vm);
            }

            ScrollToBottomRequested?.Invoke();
        });

        await _node.MarkConversationReadAsync(peerId.Value);
    }

    private void SubscribeToNode()
    {
        _node.PeerUpdated += peer => Dispatcher.UIThread.Post(() =>
        {
            if (_peerIndex.TryGetValue(peer.PeerId, out var existing))
            {
                existing.Apply(peer);
            }
            else
            {
                var created = new PeerItemViewModel(peer);
                _peerIndex[peer.PeerId] = created;
            }

            RefreshCountersAndFilter();
        });

        _node.MessageReceived += msg => Dispatcher.UIThread.Post(() =>
        {
            if (SelectedPeer?.PeerId == msg.ConversationId &&
                Messages.All(m => m.MessageId != msg.MessageId))
            {
                DateOnly? prevDate = Messages.Count > 0
                    ? DateOnly.FromDateTime(Messages[^1].TimestampUtc.ToLocalTime().DateTime)
                    : null;
                Messages.Add(new MessageItemViewModel(msg, prevDate));
                ScrollToBottomRequested?.Invoke();
            }

            RebuildPeers(_node.GetPeers());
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
            if (_peerIndex.TryGetValue(peerId, out var vm))
            {
                vm.IsTyping = isTyping;
                vm.Apply(_node.GetPeer(peerId) ?? new PeerInfo
                {
                    PeerId = peerId,
                    DisplayName = vm.DisplayName,
                    EndPoint = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0),
                    IsTyping = isTyping
                });
            }
        });

        _node.ProfileChanged += profile => Dispatcher.UIThread.Post(() => ApplyLocalProfile(profile));

        _node.NetworkLog += line => Dispatcher.UIThread.Post(() =>
        {
            NetworkLogs.Insert(0, line);
            while (NetworkLogs.Count > 200)
            {
                NetworkLogs.RemoveAt(NetworkLogs.Count - 1);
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

    private void RebuildPeers(IReadOnlyList<PeerInfo> snapshot)
    {
        foreach (var peer in snapshot)
        {
            if (_peerIndex.TryGetValue(peer.PeerId, out var vm))
            {
                vm.Apply(peer);
            }
            else
            {
                _peerIndex[peer.PeerId] = new PeerItemViewModel(peer);
            }
        }

        RefreshCountersAndFilter();
    }

    private void RefreshCountersAndFilter()
    {
        OnlinePeersCount = _peerIndex.Values.Count(p => p.Status != PeerStatus.Offline);
        TotalUnreadCount = _peerIndex.Values.Sum(p => p.UnreadCount);
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var query = SearchQuery.Trim();
        var ordered = _peerIndex.Values
            .Where(p => string.IsNullOrEmpty(query) ||
                        p.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        p.EndPointText.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Status == PeerStatus.Offline ? 1 : 0)
            .ThenByDescending(p => p.LastMessageAtUtc ?? DateTimeOffset.MinValue)
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var selectedId = SelectedPeer?.PeerId;

        FilteredPeers.Clear();
        foreach (var item in ordered)
        {
            FilteredPeers.Add(item);
        }

        if (selectedId.HasValue && _peerIndex.TryGetValue(selectedId.Value, out var keep) && FilteredPeers.Contains(keep))
        {
            if (!ReferenceEquals(SelectedPeer, keep))
            {
                SelectedPeer = keep;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _typingResetCts?.Cancel();
        _typingResetCts?.Dispose();
        await _node.DisposeAsync().ConfigureAwait(false);
    }
}
