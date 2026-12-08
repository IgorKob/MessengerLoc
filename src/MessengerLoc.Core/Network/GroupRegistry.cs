using System.Collections.Concurrent;
using MessengerLoc.Core.Models;
using MessengerLoc.Core.Protocol;

namespace MessengerLoc.Core.Network;

/// <summary>
/// Thread-safe registry for joined P2P groups, discovered public LAN rooms, and group typing indicators.
/// </summary>
public sealed class GroupRegistry
{
    private sealed record DiscoveredRoomEntry(GroupConversation Room, DateTimeOffset LastSeenUtc);
    private sealed record TypingEntry(string DisplayName, DateTimeOffset ExpiresAtUtc);

    private readonly ConcurrentDictionary<Guid, GroupConversation> _groups = new();
    private readonly ConcurrentDictionary<Guid, DiscoveredRoomEntry> _discoveredRooms = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, TypingEntry>> _typing = new();

    public void SeedGroups(IEnumerable<GroupConversation> groups)
    {
        foreach (var group in groups)
        {
            _groups[group.GroupId] = group with { TypingMembers = [] };
        }
    }

    public GroupConversation UpsertGroup(GroupConversation incoming)
    {
        return _groups.AddOrUpdate(
            incoming.GroupId,
            _ => incoming,
            (_, existing) =>
            {
                if (incoming.Version < existing.Version)
                {
                    return existing;
                }

                var mergedNames = new Dictionary<Guid, string>(existing.MemberNames);
                foreach (var (id, name) in incoming.MemberNames)
                {
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        mergedNames[id] = name;
                    }
                }

                IReadOnlyList<Guid> mergedMembers;
                if (incoming.Version == existing.Version && incoming.MemberIds.Count > 0 && existing.MemberIds.Count > 0)
                {
                    mergedMembers = [.. existing.MemberIds.Union(incoming.MemberIds)];
                }
                else
                {
                    mergedMembers = incoming.MemberIds.Count > 0 ? incoming.MemberIds : existing.MemberIds;
                }

                return existing with
                {
                    Title = string.IsNullOrWhiteSpace(incoming.Title) ? existing.Title : incoming.Title,
                    Kind = incoming.Kind,
                    Version = incoming.Version,
                    AvatarColorHex = string.IsNullOrWhiteSpace(incoming.AvatarColorHex)
                        ? existing.AvatarColorHex
                        : incoming.AvatarColorHex,
                    MemberIds = mergedMembers,
                    MemberNames = mergedNames,
                    IsJoined = incoming.IsJoined
                };
            });
    }

    public bool RemoveGroup(Guid groupId)
    {
        _typing.TryRemove(groupId, out _);
        return _groups.TryRemove(groupId, out _);
    }

    public bool TryGet(Guid groupId, out GroupConversation? group) =>
        _groups.TryGetValue(groupId, out group);

    public GroupConversation? RecordMessagePreview(
        Guid groupId,
        string preview,
        DateTimeOffset timestampUtc,
        bool incrementUnread)
    {
        while (_groups.TryGetValue(groupId, out var existing))
        {
            var updated = existing with
            {
                LastMessagePreview = preview,
                LastMessageAtUtc = timestampUtc,
                UnreadCount = incrementUnread ? existing.UnreadCount + 1 : existing.UnreadCount
            };
            if (_groups.TryUpdate(groupId, updated, existing))
            {
                return updated;
            }
        }

        return null;
    }

    public GroupConversation? ClearUnread(Guid groupId)
    {
        while (_groups.TryGetValue(groupId, out var existing))
        {
            if (existing.UnreadCount == 0)
            {
                return existing;
            }

            var updated = existing with { UnreadCount = 0 };
            if (_groups.TryUpdate(groupId, updated, existing))
            {
                return updated;
            }
        }

        return null;
    }

    public GroupConversation? SetTyping(
        Guid groupId,
        Guid senderId,
        string senderName,
        bool isTyping,
        DateTimeOffset nowUtc)
    {
        var map = _typing.GetOrAdd(groupId, _ => new ConcurrentDictionary<Guid, TypingEntry>());
        if (isTyping)
        {
            map[senderId] = new TypingEntry(senderName, nowUtc.AddSeconds(3.5));
        }
        else
        {
            map.TryRemove(senderId, out _);
        }

        return SyncTypingNames(groupId, nowUtc);
    }

    public IReadOnlyList<GroupConversation> ExpireTyping(DateTimeOffset nowUtc)
    {
        var changed = new List<GroupConversation>();
        foreach (var (groupId, map) in _typing)
        {
            var removedAny = false;
            foreach (var (senderId, entry) in map)
            {
                if (nowUtc >= entry.ExpiresAtUtc && map.TryRemove(senderId, out _))
                {
                    removedAny = true;
                }
            }

            if (removedAny)
            {
                var updated = SyncTypingNames(groupId, nowUtc);
                if (updated is not null)
                {
                    changed.Add(updated);
                }
            }
        }

        return changed;
    }

    private GroupConversation? SyncTypingNames(Guid groupId, DateTimeOffset nowUtc)
    {
        if (!_typing.TryGetValue(groupId, out var map))
        {
            return null;
        }

        var activeNames = map.Values
            .Where(e => e.ExpiresAtUtc > nowUtc)
            .Select(e => e.DisplayName)
            .Distinct()
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        while (_groups.TryGetValue(groupId, out var existing))
        {
            if (existing.TypingMembers.SequenceEqual(activeNames))
            {
                return null;
            }

            var updated = existing with { TypingMembers = activeNames };
            if (_groups.TryUpdate(groupId, updated, existing))
            {
                return updated;
            }
        }

        return null;
    }

    public bool RecordDiscoveredPublicRooms(IEnumerable<PublicRoomBeacon> rooms, DateTimeOffset nowUtc)
    {
        var changed = false;
        foreach (var roomBeacon in rooms)
        {
            if (roomBeacon.GroupId == Guid.Empty || string.IsNullOrWhiteSpace(roomBeacon.Title))
            {
                continue;
            }

            var room = new GroupConversation
            {
                GroupId = roomBeacon.GroupId,
                Title = roomBeacon.Title.Trim(),
                Kind = GroupKind.PublicRoom,
                Version = roomBeacon.Version,
                AvatarColorHex = string.IsNullOrWhiteSpace(roomBeacon.AvatarColorHex)
                    ? UserProfile.PickAvatarColor(roomBeacon.GroupId)
                    : roomBeacon.AvatarColorHex,
                MemberIds = roomBeacon.MemberIds.Count > 0 ? roomBeacon.MemberIds : [],
                MemberNames = roomBeacon.MemberNames ?? new Dictionary<Guid, string>(),
                IsJoined = false
            };

            if (_discoveredRooms.TryGetValue(room.GroupId, out var existing))
            {
                if (room.Version < existing.Room.Version)
                {
                    continue;
                }

                if (existing.Room.Version < room.Version ||
                    existing.Room.MemberIds.Count != room.MemberIds.Count ||
                    existing.Room.Title != room.Title)
                {
                    changed = true;
                }
            }
            else
            {
                changed = true;
            }

            _discoveredRooms[room.GroupId] = new DiscoveredRoomEntry(room, nowUtc);
        }

        return changed;
    }

    public IReadOnlyList<GroupConversation> GetDiscoveredPublicRooms() =>
        _discoveredRooms.Values
            .Select(e => e.Room)
            .Where(r => !_groups.ContainsKey(r.GroupId))
            .OrderBy(r => r.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public bool ExpireDiscoveredRooms(DateTimeOffset nowUtc, TimeSpan ttl)
    {
        var removed = false;
        foreach (var (id, entry) in _discoveredRooms)
        {
            if (nowUtc - entry.LastSeenUtc > ttl && _discoveredRooms.TryRemove(id, out _))
            {
                removed = true;
            }
        }

        return removed;
    }

    public IReadOnlyList<GroupConversation> GetSnapshot() =>
        _groups.Values
            .OrderByDescending(g => g.LastMessageAtUtc ?? DateTimeOffset.MinValue)
            .ThenBy(g => g.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
