using CommunityToolkit.Mvvm.ComponentModel;
using MessengerLoc.Core.Models;

namespace MessengerLoc.Gui.ViewModels;

public sealed partial class ConversationItemViewModel : ObservableObject
{
    public Guid Id { get; }
    public ConversationKind Kind { get; }
    public bool IsGroup => Kind == ConversationKind.Group;
    public bool ShowStatusDot => !IsGroup;

    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private GroupKind _groupKind = GroupKind.Private;
    [ObservableProperty] private PeerStatus _status = PeerStatus.Offline;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private ClientKind _clientKind = ClientKind.Unknown;
    [ObservableProperty] private string _avatarColorHex = "#60A5FA";
    [ObservableProperty] private string _endPointText = string.Empty;
    [ObservableProperty] private bool _isTyping;
    [ObservableProperty] private string _typingLabel = string.Empty;
    [ObservableProperty] private int _unreadCount;
    [ObservableProperty] private string? _lastMessagePreview;
    [ObservableProperty] private DateTimeOffset? _lastMessageAtUtc;
    [ObservableProperty] private int _memberCount;
    [ObservableProperty] private string _membersSummary = string.Empty;

    public ConversationItemViewModel(PeerInfo peer)
    {
        Id = peer.PeerId;
        Kind = ConversationKind.Direct;
        ApplyPeer(peer);
    }

    public ConversationItemViewModel(GroupConversation group)
    {
        Id = group.GroupId;
        Kind = ConversationKind.Group;
        ApplyGroup(group);
    }

    public string AvatarText => IsGroup
        ? $"#{UserProfile.GetInitials(Title)[..1]}"
        : UserProfile.GetInitials(Title);

    public string TagText => IsGroup
        ? (GroupKind == GroupKind.PublicRoom ? "LAN" : "GROUP")
        : ClientKind switch
        {
            ClientKind.Tui => "TUI",
            ClientKind.Gui => "GUI",
            _ => "LAN"
        };

    public string SublineText
    {
        get
        {
            if (IsTyping && !string.IsNullOrWhiteSpace(TypingLabel)) return TypingLabel;
            if (!string.IsNullOrWhiteSpace(LastMessagePreview)) return LastMessagePreview.Replace('\n', ' ');
            if (IsGroup) return $"{MemberCount} уч.";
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

    public string HeaderSubtitle => IsGroup
        ? $"{(GroupKind == GroupKind.PublicRoom ? "LAN-комната" : "Группа")} · {MemberCount} уч. ({MembersSummary})"
        : Status switch
        {
            PeerStatus.Online => string.IsNullOrWhiteSpace(StatusText) ? "В сети" : $"В сети · {StatusText}",
            PeerStatus.Away => string.IsNullOrWhiteSpace(StatusText) ? "Отошёл" : $"Отошёл · {StatusText}",
            PeerStatus.Busy => string.IsNullOrWhiteSpace(StatusText) ? "Не беспокоить" : $"Не беспокоить · {StatusText}",
            _ => "Не в сети"
        };

    public string LastTimeText =>
        LastMessageAtUtc.HasValue ? LastMessageAtUtc.Value.ToLocalTime().ToString("HH:mm") : string.Empty;

    public bool HasUnread => UnreadCount > 0;
    public bool IsOnline => IsGroup || Status != PeerStatus.Offline;

    public void ApplyPeer(PeerInfo peer)
    {
        Title = peer.DisplayName;
        Status = peer.Status;
        StatusText = peer.StatusText;
        ClientKind = peer.ClientKind;
        AvatarColorHex = peer.AvatarColorHex;
        EndPointText = peer.EndPoint.ToString();
        IsTyping = peer.IsTyping;
        TypingLabel = peer.IsTyping ? $"{peer.DisplayName} печатает..." : string.Empty;
        UnreadCount = peer.UnreadCount;
        LastMessagePreview = peer.LastMessagePreview;
        LastMessageAtUtc = peer.LastMessageAtUtc;

        NotifyComputed();
    }

    public void ApplyGroup(GroupConversation group)
    {
        Title = group.Title;
        GroupKind = group.Kind;
        Status = PeerStatus.Online;
        AvatarColorHex = group.AvatarColorHex;
        MemberCount = group.MemberIds.Count;
        MembersSummary = string.Join(", ", group.MemberIds
            .Select(id => group.MemberNames.TryGetValue(id, out var n) ? n : "Peer")
            .Take(5));
        EndPointText = group.Kind == GroupKind.PublicRoom ? "Открытая LAN-комната" : "Приватная группа";
        IsTyping = group.TypingMembers.Count > 0;
        TypingLabel = group.TypingMembers.Count switch
        {
            0 => string.Empty,
            1 => $"{group.TypingMembers[0]} печатает...",
            _ => $"{string.Join(", ", group.TypingMembers)} печатают..."
        };
        UnreadCount = group.UnreadCount;
        LastMessagePreview = group.LastMessagePreview;
        LastMessageAtUtc = group.LastMessageAtUtc;

        NotifyComputed();
    }

    private void NotifyComputed()
    {
        OnPropertyChanged(nameof(AvatarText));
        OnPropertyChanged(nameof(TagText));
        OnPropertyChanged(nameof(SublineText));
        OnPropertyChanged(nameof(HeaderSubtitle));
        OnPropertyChanged(nameof(LastTimeText));
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(IsOnline));
    }
}

public sealed partial class SelectablePeerViewModel : ObservableObject
{
    public Guid PeerId { get; }
    public string DisplayName { get; }
    public string AvatarColorHex { get; }
    public PeerStatus Status { get; }

    [ObservableProperty] private bool _isSelected;

    public SelectablePeerViewModel(PeerInfo peer)
    {
        PeerId = peer.PeerId;
        DisplayName = peer.DisplayName;
        AvatarColorHex = peer.AvatarColorHex;
        Status = peer.Status;
    }
}

public sealed record PublicRoomViewModel(Guid GroupId, string Title, int MemberCount, string AvatarColorHex)
{
    public string Subtitle => $"{MemberCount} уч. · LAN-комната";
}
