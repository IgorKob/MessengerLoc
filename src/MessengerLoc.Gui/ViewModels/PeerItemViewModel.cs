using CommunityToolkit.Mvvm.ComponentModel;
using MessengerLoc.Core.Models;

namespace MessengerLoc.Gui.ViewModels;

public sealed partial class PeerItemViewModel : ObservableObject
{
    public Guid PeerId { get; }

    [ObservableProperty] private string _displayName = string.Empty;
    [ObservableProperty] private PeerStatus _status = PeerStatus.Offline;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private ClientKind _clientKind = ClientKind.Unknown;
    [ObservableProperty] private string _avatarColorHex = "#60A5FA";
    [ObservableProperty] private string _endPointText = string.Empty;
    [ObservableProperty] private bool _isTyping;
    [ObservableProperty] private int _unreadCount;
    [ObservableProperty] private string? _lastMessagePreview;
    [ObservableProperty] private DateTimeOffset? _lastMessageAtUtc;

    public PeerItemViewModel(PeerInfo peer)
    {
        PeerId = peer.PeerId;
        Apply(peer);
    }

    public string SublineText
    {
        get
        {
            if (IsTyping) return "печатает...";
            if (!string.IsNullOrWhiteSpace(LastMessagePreview)) return LastMessagePreview.Replace('\n', ' ');
            if (!string.IsNullOrWhiteSpace(StatusText)) return StatusText;
            return Status switch
            {
                PeerStatus.Online => "В сети",
                PeerStatus.Away => "Отошёл",
                PeerStatus.Busy => "Не беспокоить",
                _ => "Не в сети"
            };
        }
    }

    public string LastTimeText =>
        LastMessageAtUtc.HasValue ? LastMessageAtUtc.Value.ToLocalTime().ToString("HH:mm") : string.Empty;

    public bool HasUnread => UnreadCount > 0;
    public bool IsOnline => Status != PeerStatus.Offline;

    public void Apply(PeerInfo peer)
    {
        DisplayName = peer.DisplayName;
        Status = peer.Status;
        StatusText = peer.StatusText;
        ClientKind = peer.ClientKind;
        AvatarColorHex = peer.AvatarColorHex;
        EndPointText = peer.EndPoint.ToString();
        IsTyping = peer.IsTyping;
        UnreadCount = peer.UnreadCount;
        LastMessagePreview = peer.LastMessagePreview;
        LastMessageAtUtc = peer.LastMessageAtUtc;

        OnPropertyChanged(nameof(SublineText));
        OnPropertyChanged(nameof(LastTimeText));
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(IsOnline));
    }
}
