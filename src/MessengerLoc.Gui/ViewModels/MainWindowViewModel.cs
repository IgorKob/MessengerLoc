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
    private CancellationTokenSource? _loadConversationCts;
    private Guid? _loadedConversationPeerId;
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
        var nextId = value?.PeerId;
        if (nextId == _loadedConversationPeerId && nextId.HasValue)
        {
            return;
        }

        _ = LoadConversationAsync(nextId);
    }

    partial void OnDraftTextChanged(string value)
    {
        if (SelectedPeer is null)
        {
            return;
        }

        var targetPeerId = SelectedPeer.PeerId;

        if (string.IsNullOrEmpty(value))
        {
            _typingResetCts?.Cancel();
            if (_sentTyping)
            {
                _sentTyping = false;
                RunBackground(() => _node.SendTypingAsync(targetPeerId, false));
            }

            return;
        }

        if (!_sentTyping)
        {
            _sentTyping = true;
            RunBackground(() => _node.SendTypingAsync(targetPeerId, true));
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
                await _node.SendTypingAsync(targetPeerId, false, ct).ConfigureAwait(false);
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
    private void SendMessage()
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
        ScrollToBottomRequested?.Invoke();

        RunBackground(async () =>
        {
            await _node.SendMessageAsync(peerId, text).ConfigureAwait(false);
        });
    }

    private async Task LoadConversationAsync(Guid? peerId)
    {
        _loadConversationCts?.Cancel();
        _loadConversationCts?.Dispose();
        _loadConversationCts = new CancellationTokenSource();
        var ct = _loadConversationCts.Token;

        _loadedConversationPeerId = peerId;
        _node.SetActiveConversation(peerId);
        Messages.Clear();

        if (!peerId.HasValue)
        {
            return;
        }

        try
        {
            var history = await Task.Run(
                () => _node.GetConversationMessagesAsync(peerId.Value, cancellationToken: ct),
                ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested)
            {
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || _loadedConversationPeerId != peerId)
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

            RunBackground(() => _node.MarkConversationReadAsync(peerId.Value, ct));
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

        _node.NetworkLog += AppendLog;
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

        // Sync FilteredPeers in-place so SelectedPeer and ListBox containers are never wiped unnecessarily.
        var targetSet = ordered.ToHashSet();
        for (var i = FilteredPeers.Count - 1; i >= 0; i--)
        {
            if (!targetSet.Contains(FilteredPeers[i]))
            {
                FilteredPeers.RemoveAt(i);
            }
        }

        for (var targetIdx = 0; targetIdx < ordered.Count; targetIdx++)
        {
            var desired = ordered[targetIdx];
            if (targetIdx < FilteredPeers.Count && ReferenceEquals(FilteredPeers[targetIdx], desired))
            {
                continue;
            }

            var existingIdx = FilteredPeers.IndexOf(desired);
            if (existingIdx >= 0)
            {
                FilteredPeers.Move(existingIdx, targetIdx);
            }
            else
            {
                FilteredPeers.Insert(targetIdx, desired);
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
