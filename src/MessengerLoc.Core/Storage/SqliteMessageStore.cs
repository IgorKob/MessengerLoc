using System.Net;
using MessengerLoc.Core.Models;
using Microsoft.Data.Sqlite;

namespace MessengerLoc.Core.Storage;

/// <summary>
/// SQLite-backed implementation of <see cref="IMessageStore"/> persisting peers, conversations,
/// message history, and delivery states across client restarts.
/// </summary>
public sealed class SqliteMessageStore : IMessageStore, IAsyncDisposable, IDisposable
{
    private const string MessageColumns =
        "MessageId, ConversationId, ConversationKind, SenderId, SenderName, IsOutgoing, Text, TimestampUtcMs, DeliveryState, EditVersion, EditedAtUtcMs, IsDeleted, DeletedAtUtcMs";

    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private SqliteConnection? _connection;
    private bool _initialized;
    private bool _disposed;

    public SqliteMessageStore(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("Database path cannot be empty.", nameof(databasePath));
        }

        _databasePath = databasePath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    public static SqliteMessageStore ForProfileSlot(string slot, string? baseDirectory = null)
    {
        var dir = baseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MessengerLoc");
        var dbPath = Path.Combine(dir, $"history_{slot}.db");
        return new SqliteMessageStore(dbPath);
    }

    public async Task SaveMessageAsync(ChatMessage message, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var tsMs = message.TimestampUtc.ToUnixTimeMilliseconds();

            await using (var convCmd = conn.CreateCommand())
            {
                convCmd.Transaction = tx;
                convCmd.CommandText = """
                    INSERT INTO Conversations (ConversationId, Kind, Title, UpdatedAtUtcMs)
                    VALUES ($cid, $kind, NULL, $ts)
                    ON CONFLICT(ConversationId) DO UPDATE SET
                        UpdatedAtUtcMs = CASE
                            WHEN excluded.UpdatedAtUtcMs > Conversations.UpdatedAtUtcMs THEN excluded.UpdatedAtUtcMs
                            ELSE Conversations.UpdatedAtUtcMs
                        END;
                    """;
                convCmd.Parameters.AddWithValue("$cid", message.ConversationId.ToString("D"));
                convCmd.Parameters.AddWithValue("$kind", (int)message.ConversationKind);
                convCmd.Parameters.AddWithValue("$ts", tsMs);
                await convCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var msgCmd = conn.CreateCommand())
            {
                msgCmd.Transaction = tx;
                msgCmd.CommandText = """
                    INSERT INTO Messages (
                        MessageId, ConversationId, ConversationKind, SenderId, SenderName,
                        IsOutgoing, Text, TimestampUtcMs, DeliveryState,
                        EditVersion, EditedAtUtcMs, IsDeleted, DeletedAtUtcMs)
                    VALUES (
                        $mid, $cid, $kind, $sid, $sname,
                        $out, $text, $ts, $state,
                        $editVer, $editedMs, $deleted, $deletedMs)
                    ON CONFLICT(MessageId) DO UPDATE SET
                        DeliveryState = CASE
                            WHEN (Messages.DeliveryState = $sending AND excluded.DeliveryState = $queued)
                              OR ((CASE WHEN Messages.DeliveryState = $queued THEN 0 ELSE Messages.DeliveryState END)
                                  < (CASE WHEN excluded.DeliveryState = $queued THEN 0 ELSE excluded.DeliveryState END)
                                  AND Messages.DeliveryState <> $failed AND excluded.DeliveryState <> $failed)
                              OR (Messages.DeliveryState IN ($sending, $queued) AND excluded.DeliveryState = $failed)
                                THEN excluded.DeliveryState
                            ELSE Messages.DeliveryState
                        END;
                    """;
                msgCmd.Parameters.AddWithValue("$mid", message.MessageId.ToString("D"));
                msgCmd.Parameters.AddWithValue("$cid", message.ConversationId.ToString("D"));
                msgCmd.Parameters.AddWithValue("$kind", (int)message.ConversationKind);
                msgCmd.Parameters.AddWithValue("$sid", message.SenderId.ToString("D"));
                msgCmd.Parameters.AddWithValue("$sname", (object?)message.SenderName ?? DBNull.Value);
                msgCmd.Parameters.AddWithValue("$out", message.IsOutgoing ? 1 : 0);
                msgCmd.Parameters.AddWithValue("$text", message.Text);
                msgCmd.Parameters.AddWithValue("$ts", tsMs);
                msgCmd.Parameters.AddWithValue("$state", (int)message.DeliveryState);
                msgCmd.Parameters.AddWithValue("$editVer", message.EditVersion);
                msgCmd.Parameters.AddWithValue("$editedMs", message.EditedAtUtc.HasValue ? message.EditedAtUtc.Value.ToUnixTimeMilliseconds() : DBNull.Value);
                msgCmd.Parameters.AddWithValue("$deleted", message.IsDeleted ? 1 : 0);
                msgCmd.Parameters.AddWithValue("$deletedMs", message.DeletedAtUtc.HasValue ? message.DeletedAtUtc.Value.ToUnixTimeMilliseconds() : DBNull.Value);
                msgCmd.Parameters.AddWithValue("$sending", (int)MessageDeliveryState.Sending);
                msgCmd.Parameters.AddWithValue("$queued", (int)MessageDeliveryState.Queued);
                msgCmd.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
                await msgCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateDeliveryStateAsync(
        Guid messageId,
        MessageDeliveryState newState,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE Messages
                SET DeliveryState = $newState
                WHERE MessageId = $mid
                  AND (
                    (DeliveryState = $sending AND $newState = $queued)
                    OR (
                        (CASE WHEN DeliveryState = $queued THEN 0 ELSE DeliveryState END)
                        < (CASE WHEN $newState = $queued THEN 0 ELSE $newState END)
                        AND DeliveryState <> $failed AND $newState <> $failed
                    )
                    OR (DeliveryState IN ($sending, $queued) AND $newState = $failed)
                  );
                """;
            cmd.Parameters.AddWithValue("$mid", messageId.ToString("D"));
            cmd.Parameters.AddWithValue("$newState", (int)newState);
            cmd.Parameters.AddWithValue("$sending", (int)MessageDeliveryState.Sending);
            cmd.Parameters.AddWithValue("$queued", (int)MessageDeliveryState.Queued);
            cmd.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ChatMessage?> GetMessageAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT {MessageColumns} FROM Messages WHERE MessageId = $mid LIMIT 1;";
            cmd.Parameters.AddWithValue("$mid", messageId.ToString("D"));

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? ReadMessage(reader)
                : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> EditMessageAsync(
        Guid messageId,
        string newText,
        long editVersion,
        DateTimeOffset editedAtUtc,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE Messages
                SET Text = $text,
                    EditVersion = $ver,
                    EditedAtUtcMs = $editedMs
                WHERE MessageId = $mid
                  AND IsDeleted = 0
                  AND EditVersion < $ver;
                """;
            cmd.Parameters.AddWithValue("$mid", messageId.ToString("D"));
            cmd.Parameters.AddWithValue("$text", newText);
            cmd.Parameters.AddWithValue("$ver", editVersion);
            cmd.Parameters.AddWithValue("$editedMs", editedAtUtc.ToUnixTimeMilliseconds());
            var rows = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return rows > 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> DeleteMessageAsync(
        Guid messageId,
        DateTimeOffset deletedAtUtc,
        long? deleteVersion = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE Messages
                SET Text = '',
                    IsDeleted = 1,
                    DeletedAtUtcMs = $deletedMs,
                    EditVersion = CASE
                        WHEN $targetVer IS NOT NULL AND $targetVer > EditVersion THEN $targetVer
                        ELSE EditVersion + 1
                    END
                WHERE MessageId = $mid
                  AND (IsDeleted = 0 OR ($targetVer IS NOT NULL AND $targetVer > EditVersion));
                """;
            cmd.Parameters.AddWithValue("$mid", messageId.ToString("D"));
            cmd.Parameters.AddWithValue("$deletedMs", deletedAtUtc.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$targetVer", deleteVersion.HasValue ? deleteVersion.Value : DBNull.Value);
            var rows = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return rows > 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<ChatMessage>> GetMessagesAsync(
        Guid conversationId,
        int limit = 200,
        DateTimeOffset? beforeUtc = null,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Max(1, limit);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();

            if (beforeUtc.HasValue)
            {
                cmd.CommandText = $"""
                    SELECT {MessageColumns}
                    FROM Messages
                    WHERE ConversationId = $cid AND TimestampUtcMs < $before
                    ORDER BY TimestampUtcMs DESC
                    LIMIT $limit;
                    """;
                cmd.Parameters.AddWithValue("$before", beforeUtc.Value.ToUnixTimeMilliseconds());
            }
            else
            {
                cmd.CommandText = $"""
                    SELECT {MessageColumns}
                    FROM Messages
                    WHERE ConversationId = $cid
                    ORDER BY TimestampUtcMs DESC
                    LIMIT $limit;
                    """;
            }

            cmd.Parameters.AddWithValue("$cid", conversationId.ToString("D"));
            cmd.Parameters.AddWithValue("$limit", limit);

            var result = new List<ChatMessage>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                result.Add(ReadMessage(reader));
            }

            result.Reverse();
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<IReadOnlyList<ChatMessage>> GetGroupSyncSnapshotAsync(
        Guid groupId,
        int limit = 200,
        CancellationToken cancellationToken = default) =>
        GetMessagesAsync(groupId, limit, null, cancellationToken);

    public async Task<bool> ApplyReplicatedMessageAsync(
        ChatMessage incoming,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var mid = incoming.MessageId.ToString("D");
            var tsMs = incoming.TimestampUtc.ToUnixTimeMilliseconds();

            ChatMessage? existing = null;
            await using (var findCmd = conn.CreateCommand())
            {
                findCmd.Transaction = tx;
                findCmd.CommandText = $"SELECT {MessageColumns} FROM Messages WHERE MessageId = $mid LIMIT 1;";
                findCmd.Parameters.AddWithValue("$mid", mid);
                await using var reader = await findCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    existing = ReadMessage(reader);
                }
            }

            var changed = false;
            if (existing is null)
            {
                await using (var convCmd = conn.CreateCommand())
                {
                    convCmd.Transaction = tx;
                    convCmd.CommandText = """
                        INSERT INTO Conversations (ConversationId, Kind, Title, UpdatedAtUtcMs)
                        VALUES ($cid, $kind, NULL, $ts)
                        ON CONFLICT(ConversationId) DO UPDATE SET
                            UpdatedAtUtcMs = CASE
                                WHEN excluded.UpdatedAtUtcMs > Conversations.UpdatedAtUtcMs THEN excluded.UpdatedAtUtcMs
                                ELSE Conversations.UpdatedAtUtcMs
                            END;
                        """;
                    convCmd.Parameters.AddWithValue("$cid", incoming.ConversationId.ToString("D"));
                    convCmd.Parameters.AddWithValue("$kind", (int)incoming.ConversationKind);
                    convCmd.Parameters.AddWithValue("$ts", tsMs);
                    await convCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var insCmd = conn.CreateCommand())
                {
                    insCmd.Transaction = tx;
                    insCmd.CommandText = """
                        INSERT INTO Messages (
                            MessageId, ConversationId, ConversationKind, SenderId, SenderName,
                            IsOutgoing, Text, TimestampUtcMs, DeliveryState,
                            EditVersion, EditedAtUtcMs, IsDeleted, DeletedAtUtcMs)
                        VALUES (
                            $mid, $cid, $kind, $sid, $sname,
                            $out, $text, $ts, $state,
                            $editVer, $editedMs, $deleted, $deletedMs);
                        """;
                    insCmd.Parameters.AddWithValue("$mid", mid);
                    insCmd.Parameters.AddWithValue("$cid", incoming.ConversationId.ToString("D"));
                    insCmd.Parameters.AddWithValue("$kind", (int)incoming.ConversationKind);
                    insCmd.Parameters.AddWithValue("$sid", incoming.SenderId.ToString("D"));
                    insCmd.Parameters.AddWithValue("$sname", (object?)incoming.SenderName ?? DBNull.Value);
                    insCmd.Parameters.AddWithValue("$out", incoming.IsOutgoing ? 1 : 0);
                    insCmd.Parameters.AddWithValue("$text", incoming.IsDeleted ? string.Empty : incoming.Text);
                    insCmd.Parameters.AddWithValue("$ts", tsMs);
                    insCmd.Parameters.AddWithValue("$state", (int)incoming.DeliveryState);
                    insCmd.Parameters.AddWithValue("$editVer", incoming.EditVersion);
                    insCmd.Parameters.AddWithValue("$editedMs", incoming.EditedAtUtc.HasValue ? incoming.EditedAtUtc.Value.ToUnixTimeMilliseconds() : DBNull.Value);
                    insCmd.Parameters.AddWithValue("$deleted", incoming.IsDeleted ? 1 : 0);
                    insCmd.Parameters.AddWithValue("$deletedMs", incoming.DeletedAtUtc.HasValue ? incoming.DeletedAtUtc.Value.ToUnixTimeMilliseconds() : DBNull.Value);
                    await insCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                changed = true;
            }
            else if (incoming.IsDeleted && (!existing.IsDeleted || incoming.EditVersion > existing.EditVersion))
            {
                await using var delCmd = conn.CreateCommand();
                delCmd.Transaction = tx;
                delCmd.CommandText = """
                    UPDATE Messages
                    SET Text = '',
                        IsDeleted = 1,
                        DeletedAtUtcMs = $deletedMs,
                        EditVersion = $ver
                    WHERE MessageId = $mid;
                    """;
                delCmd.Parameters.AddWithValue("$mid", mid);
                delCmd.Parameters.AddWithValue("$deletedMs", (incoming.DeletedAtUtc ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds());
                delCmd.Parameters.AddWithValue("$ver", Math.Max(existing.EditVersion, incoming.EditVersion));
                await delCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                changed = true;
            }
            else if (!existing.IsDeleted && !incoming.IsDeleted && incoming.EditVersion > existing.EditVersion)
            {
                await using var editCmd = conn.CreateCommand();
                editCmd.Transaction = tx;
                editCmd.CommandText = """
                    UPDATE Messages
                    SET Text = $text,
                        EditVersion = $ver,
                        EditedAtUtcMs = $editedMs
                    WHERE MessageId = $mid;
                    """;
                editCmd.Parameters.AddWithValue("$mid", mid);
                editCmd.Parameters.AddWithValue("$text", incoming.Text);
                editCmd.Parameters.AddWithValue("$ver", incoming.EditVersion);
                editCmd.Parameters.AddWithValue("$editedMs", (incoming.EditedAtUtc ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds());
                await editCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                changed = true;
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return changed;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<ChatMessage>> MarkConversationReadAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var cid = conversationId.ToString("D");
            var unread = new List<ChatMessage>();

            await using (var selectCmd = conn.CreateCommand())
            {
                selectCmd.Transaction = tx;
                selectCmd.CommandText = $"""
                    SELECT {MessageColumns}
                    FROM Messages
                    WHERE ConversationId = $cid AND IsOutgoing = 0 AND DeliveryState != $read
                    ORDER BY TimestampUtcMs ASC;
                    """;
                selectCmd.Parameters.AddWithValue("$cid", cid);
                selectCmd.Parameters.AddWithValue("$read", (int)MessageDeliveryState.Read);

                await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    unread.Add(ReadMessage(reader) with { DeliveryState = MessageDeliveryState.Read });
                }
            }

            if (unread.Count > 0)
            {
                await using var updateCmd = conn.CreateCommand();
                updateCmd.Transaction = tx;
                updateCmd.CommandText = """
                    UPDATE Messages
                    SET DeliveryState = $read
                    WHERE ConversationId = $cid AND IsOutgoing = 0 AND DeliveryState != $read;
                    """;
                updateCmd.Parameters.AddWithValue("$cid", cid);
                updateCmd.Parameters.AddWithValue("$read", (int)MessageDeliveryState.Read);
                await updateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return unread;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpsertKnownPeerAsync(PeerInfo peer, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Peers (PeerId, DisplayName, IpAddress, TcpPort, StatusText, ClientKind, AvatarColorHex, LastSeenUtcMs)
                VALUES ($pid, $name, $ip, $port, $statusText, $clientKind, $color, $lastSeen)
                ON CONFLICT(PeerId) DO UPDATE SET
                    DisplayName = excluded.DisplayName,
                    IpAddress = excluded.IpAddress,
                    TcpPort = excluded.TcpPort,
                    StatusText = excluded.StatusText,
                    ClientKind = CASE
                        WHEN excluded.ClientKind != 0 THEN excluded.ClientKind
                        ELSE Peers.ClientKind
                    END,
                    AvatarColorHex = excluded.AvatarColorHex,
                    LastSeenUtcMs = excluded.LastSeenUtcMs;
                """;
            cmd.Parameters.AddWithValue("$pid", peer.PeerId.ToString("D"));
            cmd.Parameters.AddWithValue("$name", peer.DisplayName);
            cmd.Parameters.AddWithValue("$ip", peer.EndPoint.Address.ToString());
            cmd.Parameters.AddWithValue("$port", peer.EndPoint.Port);
            cmd.Parameters.AddWithValue("$statusText", peer.StatusText ?? string.Empty);
            cmd.Parameters.AddWithValue("$clientKind", (int)peer.ClientKind);
            cmd.Parameters.AddWithValue("$color", peer.AvatarColorHex);
            cmd.Parameters.AddWithValue("$lastSeen", peer.LastSeenUtc.ToUnixTimeMilliseconds());
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<PeerInfo>> GetKnownPeersAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT
                    p.PeerId,
                    p.DisplayName,
                    p.IpAddress,
                    p.TcpPort,
                    p.StatusText,
                    p.ClientKind,
                    p.AvatarColorHex,
                    p.LastSeenUtcMs,
                    (SELECT m.Text FROM Messages m WHERE m.ConversationId = p.PeerId ORDER BY m.TimestampUtcMs DESC LIMIT 1) AS LastText,
                    (SELECT m.TimestampUtcMs FROM Messages m WHERE m.ConversationId = p.PeerId ORDER BY m.TimestampUtcMs DESC LIMIT 1) AS LastMsgTs,
                    (SELECT COUNT(*) FROM Messages m WHERE m.ConversationId = p.PeerId AND m.IsOutgoing = 0 AND m.DeliveryState != $read) AS UnreadCount
                FROM Peers p
                ORDER BY COALESCE(LastMsgTs, p.LastSeenUtcMs) DESC;
                """;
            cmd.Parameters.AddWithValue("$read", (int)MessageDeliveryState.Read);

            var peers = new List<PeerInfo>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var peerId = Guid.Parse(reader.GetString(0));
                var displayName = reader.GetString(1);
                var ipStr = reader.GetString(2);
                var port = reader.GetInt32(3);
                var statusText = reader.GetString(4);
                var clientKind = (ClientKind)reader.GetInt32(5);
                var avatarHex = reader.GetString(6);
                var lastSeenMs = reader.GetInt64(7);
                var lastText = reader.IsDBNull(8) ? null : reader.GetString(8);
                var lastMsgTs = reader.IsDBNull(9) ? (DateTimeOffset?)null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9));
                var unreadCount = reader.GetInt32(10);

                var ip = IPAddress.TryParse(ipStr, out var parsed) ? parsed : IPAddress.Loopback;

                peers.Add(new PeerInfo
                {
                    PeerId = peerId,
                    DisplayName = displayName,
                    EndPoint = new IPEndPoint(ip, port),
                    Status = PeerStatus.Offline,
                    StatusText = statusText,
                    ClientKind = clientKind,
                    AvatarColorHex = avatarHex,
                    LastSeenUtc = DateTimeOffset.FromUnixTimeMilliseconds(lastSeenMs),
                    LastMessagePreview = lastText,
                    LastMessageAtUtc = lastMsgTs,
                    UnreadCount = unreadCount
                });
            }

            return peers;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpsertGroupAsync(GroupConversation group, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var gid = group.GroupId.ToString("D");
            var updatedMs = (group.LastMessageAtUtc ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();

            long existingVersion = -1;
            await using (var verCmd = conn.CreateCommand())
            {
                verCmd.Transaction = tx;
                verCmd.CommandText = "SELECT Version FROM Conversations WHERE ConversationId = $gid LIMIT 1;";
                verCmd.Parameters.AddWithValue("$gid", gid);
                var scalar = await verCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (scalar is long ver)
                {
                    existingVersion = ver;
                }
            }

            var acceptMetadata = existingVersion < 0 || group.Version >= existingVersion;
            if (acceptMetadata)
            {
                await using (var convCmd = conn.CreateCommand())
                {
                    convCmd.Transaction = tx;
                    convCmd.CommandText = """
                        INSERT INTO Conversations (ConversationId, Kind, Title, UpdatedAtUtcMs, GroupKind, Version, AvatarColorHex, IsJoined)
                        VALUES ($gid, $kind, $title, $ts, $gkind, $ver, $color, $joined)
                        ON CONFLICT(ConversationId) DO UPDATE SET
                            Kind = excluded.Kind,
                            Title = excluded.Title,
                            GroupKind = excluded.GroupKind,
                            Version = excluded.Version,
                            AvatarColorHex = excluded.AvatarColorHex,
                            IsJoined = excluded.IsJoined,
                            UpdatedAtUtcMs = CASE
                                WHEN excluded.UpdatedAtUtcMs > Conversations.UpdatedAtUtcMs THEN excluded.UpdatedAtUtcMs
                                ELSE Conversations.UpdatedAtUtcMs
                            END;
                        """;
                    convCmd.Parameters.AddWithValue("$gid", gid);
                    convCmd.Parameters.AddWithValue("$kind", (int)ConversationKind.Group);
                    convCmd.Parameters.AddWithValue("$title", group.Title);
                    convCmd.Parameters.AddWithValue("$ts", updatedMs);
                    convCmd.Parameters.AddWithValue("$gkind", (int)group.Kind);
                    convCmd.Parameters.AddWithValue("$ver", group.Version);
                    convCmd.Parameters.AddWithValue("$color", group.AvatarColorHex);
                    convCmd.Parameters.AddWithValue("$joined", group.IsJoined ? 1 : 0);
                    await convCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var delMembers = conn.CreateCommand())
                {
                    delMembers.Transaction = tx;
                    delMembers.CommandText = "DELETE FROM GroupMembers WHERE GroupId = $gid;";
                    delMembers.Parameters.AddWithValue("$gid", gid);
                    await delMembers.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                foreach (var memberId in group.MemberIds.Distinct())
                {
                    await using var insMember = conn.CreateCommand();
                    insMember.Transaction = tx;
                    insMember.CommandText = """
                        INSERT INTO GroupMembers (GroupId, PeerId, DisplayName)
                        VALUES ($gid, $pid, $name);
                        """;
                    insMember.Parameters.AddWithValue("$gid", gid);
                    insMember.Parameters.AddWithValue("$pid", memberId.ToString("D"));
                    insMember.Parameters.AddWithValue(
                        "$name",
                        group.MemberNames.TryGetValue(memberId, out var mName) ? mName : string.Empty);
                    await insMember.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteGroupAsync(Guid groupId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var gid = groupId.ToString("D");

            await using (var cmd1 = conn.CreateCommand())
            {
                cmd1.Transaction = tx;
                cmd1.CommandText = "DELETE FROM GroupMembers WHERE GroupId = $gid;";
                cmd1.Parameters.AddWithValue("$gid", gid);
                await cmd1.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var cmd2 = conn.CreateCommand())
            {
                cmd2.Transaction = tx;
                cmd2.CommandText = "DELETE FROM Conversations WHERE ConversationId = $gid;";
                cmd2.Parameters.AddWithValue("$gid", gid);
                await cmd2.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var cmd3 = conn.CreateCommand())
            {
                cmd3.Transaction = tx;
                cmd3.CommandText = "DELETE FROM PendingDeliveries WHERE ConversationId = $gid;";
                cmd3.Parameters.AddWithValue("$gid", gid);
                await cmd3.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task EnqueuePendingDeliveryAsync(PendingDelivery item, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var tid = item.TargetPeerId.ToString("D");
            var mid = item.MessageId.ToString("D");

            if (item.OpKind == PendingOpKind.Edit)
            {
                await using var delEdit = conn.CreateCommand();
                delEdit.Transaction = tx;
                delEdit.CommandText = """
                    DELETE FROM PendingDeliveries
                    WHERE TargetPeerId = $tid AND MessageId = $mid AND OpKind = $editKind AND Version <= $ver;
                    """;
                delEdit.Parameters.AddWithValue("$tid", tid);
                delEdit.Parameters.AddWithValue("$mid", mid);
                delEdit.Parameters.AddWithValue("$editKind", (int)PendingOpKind.Edit);
                delEdit.Parameters.AddWithValue("$ver", item.Version);
                await delEdit.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (item.OpKind == PendingOpKind.Delete)
            {
                await using var delOld = conn.CreateCommand();
                delOld.Transaction = tx;
                delOld.CommandText = """
                    DELETE FROM PendingDeliveries
                    WHERE TargetPeerId = $tid AND MessageId = $mid AND OpKind IN ($editKind, $deleteKind);
                    """;
                delOld.Parameters.AddWithValue("$tid", tid);
                delOld.Parameters.AddWithValue("$mid", mid);
                delOld.Parameters.AddWithValue("$editKind", (int)PendingOpKind.Edit);
                delOld.Parameters.AddWithValue("$deleteKind", (int)PendingOpKind.Delete);
                await delOld.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (item.OpKind == PendingOpKind.Send)
            {
                await using var checkCmd = conn.CreateCommand();
                checkCmd.Transaction = tx;
                checkCmd.CommandText = """
                    SELECT COUNT(1) FROM PendingDeliveries
                    WHERE TargetPeerId = $tid AND MessageId = $mid AND OpKind = $sendKind;
                    """;
                checkCmd.Parameters.AddWithValue("$tid", tid);
                checkCmd.Parameters.AddWithValue("$mid", mid);
                checkCmd.Parameters.AddWithValue("$sendKind", (int)PendingOpKind.Send);
                if (Convert.ToInt64(await checkCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }
            }

            await using (var insCmd = conn.CreateCommand())
            {
                insCmd.Transaction = tx;
                insCmd.CommandText = """
                    INSERT OR REPLACE INTO PendingDeliveries (
                        OpId, TargetPeerId, ConversationId, MessageId, OpKind, PacketType, Payload, Version, CreatedAtUtcMs)
                    VALUES ($opId, $tid, $cid, $mid, $opKind, $ptype, $payload, $ver, $ts);
                    """;
                insCmd.Parameters.AddWithValue("$opId", item.OpId.ToString("D"));
                insCmd.Parameters.AddWithValue("$tid", tid);
                insCmd.Parameters.AddWithValue("$cid", item.ConversationId.ToString("D"));
                insCmd.Parameters.AddWithValue("$mid", mid);
                insCmd.Parameters.AddWithValue("$opKind", (int)item.OpKind);
                insCmd.Parameters.AddWithValue("$ptype", (int)item.PacketType);
                insCmd.Parameters.AddWithValue("$payload", item.Payload);
                insCmd.Parameters.AddWithValue("$ver", item.Version);
                insCmd.Parameters.AddWithValue("$ts", item.CreatedAtUtc.ToUnixTimeMilliseconds());
                await insCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<PendingDelivery>> GetPendingDeliveriesForPeerAsync(
        Guid targetPeerId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT OpId, TargetPeerId, ConversationId, MessageId, OpKind, PacketType, Payload, Version, CreatedAtUtcMs
                FROM PendingDeliveries
                WHERE TargetPeerId = $tid
                ORDER BY CreatedAtUtcMs ASC, OpKind ASC;
                """;
            cmd.Parameters.AddWithValue("$tid", targetPeerId.ToString("D"));

            var list = new List<PendingDelivery>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                list.Add(new PendingDelivery
                {
                    OpId = Guid.Parse(reader.GetString(0)),
                    TargetPeerId = Guid.Parse(reader.GetString(1)),
                    ConversationId = Guid.Parse(reader.GetString(2)),
                    MessageId = Guid.Parse(reader.GetString(3)),
                    OpKind = (PendingOpKind)reader.GetInt32(4),
                    PacketType = (byte)reader.GetInt32(5),
                    Payload = (byte[])reader[6],
                    Version = reader.GetInt64(7),
                    CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(8))
                });
            }

            return list;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemovePendingDeliveryByMessageAsync(
        Guid targetPeerId,
        Guid messageId,
        PendingOpKind? opKind = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            if (opKind.HasValue)
            {
                cmd.CommandText = """
                    DELETE FROM PendingDeliveries
                    WHERE TargetPeerId = $tid AND MessageId = $mid AND OpKind = $opKind;
                    """;
                cmd.Parameters.AddWithValue("$opKind", (int)opKind.Value);
            }
            else
            {
                cmd.CommandText = """
                    DELETE FROM PendingDeliveries
                    WHERE TargetPeerId = $tid AND MessageId = $mid;
                    """;
            }

            cmd.Parameters.AddWithValue("$tid", targetPeerId.ToString("D"));
            cmd.Parameters.AddWithValue("$mid", messageId.ToString("D"));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemovePendingDeliveryByOpIdAsync(Guid opId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM PendingDeliveries WHERE OpId = $opId;";
            cmd.Parameters.AddWithValue("$opId", opId.ToString("D"));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemovePendingDeliveriesForConversationAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM PendingDeliveries WHERE ConversationId = $cid;";
            cmd.Parameters.AddWithValue("$cid", conversationId.ToString("D"));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<GroupConversation>> GetGroupsAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            var groups = new List<GroupConversation>();

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT
                    c.ConversationId,
                    COALESCE(c.Title, 'Group'),
                    c.GroupKind,
                    c.Version,
                    c.AvatarColorHex,
                    c.IsJoined,
                    (SELECT m.Text FROM Messages m WHERE m.ConversationId = c.ConversationId ORDER BY m.TimestampUtcMs DESC LIMIT 1) AS LastText,
                    (SELECT m.SenderName FROM Messages m WHERE m.ConversationId = c.ConversationId ORDER BY m.TimestampUtcMs DESC LIMIT 1) AS LastSender,
                    (SELECT m.IsOutgoing FROM Messages m WHERE m.ConversationId = c.ConversationId ORDER BY m.TimestampUtcMs DESC LIMIT 1) AS LastOutgoing,
                    (SELECT m.TimestampUtcMs FROM Messages m WHERE m.ConversationId = c.ConversationId ORDER BY m.TimestampUtcMs DESC LIMIT 1) AS LastMsgTs,
                    (SELECT COUNT(*) FROM Messages m WHERE m.ConversationId = c.ConversationId AND m.IsOutgoing = 0 AND m.DeliveryState != $read) AS UnreadCount
                FROM Conversations c
                WHERE c.Kind = $groupKind AND c.IsJoined = 1
                ORDER BY COALESCE(LastMsgTs, c.UpdatedAtUtcMs) DESC;
                """;
            cmd.Parameters.AddWithValue("$groupKind", (int)ConversationKind.Group);
            cmd.Parameters.AddWithValue("$read", (int)MessageDeliveryState.Read);

            var tempRows = new List<(Guid Id, string Title, GroupKind Kind, long Version, string Color, bool Joined, string? Preview, DateTimeOffset? LastTs, int Unread)>();
            await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var id = Guid.Parse(reader.GetString(0));
                    var title = reader.GetString(1);
                    var kind = (GroupKind)reader.GetInt32(2);
                    var version = reader.GetInt64(3);
                    var color = reader.GetString(4);
                    var joined = reader.GetInt32(5) != 0;
                    var lastText = reader.IsDBNull(6) ? null : reader.GetString(6);
                    var lastSender = reader.IsDBNull(7) ? null : reader.GetString(7);
                    var lastOutgoing = !reader.IsDBNull(8) && reader.GetInt32(8) != 0;
                    var lastTs = reader.IsDBNull(9) ? (DateTimeOffset?)null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9));
                    var unread = reader.GetInt32(10);

                    var preview = lastText is null
                        ? null
                        : lastOutgoing
                            ? $"Вы: {lastText}"
                            : (!string.IsNullOrWhiteSpace(lastSender) ? $"{lastSender}: {lastText}" : lastText);

                    tempRows.Add((id, title, kind, version, color, joined, preview, lastTs, unread));
                }
            }

            foreach (var row in tempRows)
            {
                var memberIds = new List<Guid>();
                var memberNames = new Dictionary<Guid, string>();

                await using var memCmd = conn.CreateCommand();
                memCmd.CommandText = "SELECT PeerId, DisplayName FROM GroupMembers WHERE GroupId = $gid;";
                memCmd.Parameters.AddWithValue("$gid", row.Id.ToString("D"));
                await using var memReader = await memCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await memReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var pid = Guid.Parse(memReader.GetString(0));
                    var name = memReader.GetString(1);
                    memberIds.Add(pid);
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        memberNames[pid] = name;
                    }
                }

                groups.Add(new GroupConversation
                {
                    GroupId = row.Id,
                    Title = row.Title,
                    Kind = row.Kind,
                    Version = row.Version,
                    AvatarColorHex = row.Color,
                    IsJoined = row.Joined,
                    MemberIds = memberIds,
                    MemberNames = memberNames,
                    LastMessagePreview = row.Preview,
                    LastMessageAtUtc = row.LastTs,
                    UnreadCount = row.Unread
                });
            }

            return groups;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SqliteConnection> EnsureConnectionAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_connection is not null && _initialized)
        {
            return _connection;
        }

        if (_databasePath != ":memory:")
        {
            var directory = Path.GetDirectoryName(_databasePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }
        }

        var conn = new SqliteConnection(_connectionString);
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA busy_timeout = 3000;

                CREATE TABLE IF NOT EXISTS Peers (
                    PeerId TEXT PRIMARY KEY,
                    DisplayName TEXT NOT NULL,
                    IpAddress TEXT NOT NULL,
                    TcpPort INTEGER NOT NULL,
                    StatusText TEXT NOT NULL DEFAULT '',
                    ClientKind INTEGER NOT NULL DEFAULT 0,
                    AvatarColorHex TEXT NOT NULL DEFAULT '#89B4FA',
                    LastSeenUtcMs INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS Conversations (
                    ConversationId TEXT PRIMARY KEY,
                    Kind INTEGER NOT NULL DEFAULT 0,
                    Title TEXT NULL,
                    UpdatedAtUtcMs INTEGER NOT NULL,
                    GroupKind INTEGER NOT NULL DEFAULT 0,
                    Version INTEGER NOT NULL DEFAULT 1,
                    AvatarColorHex TEXT NOT NULL DEFAULT '#CBA6F7',
                    IsJoined INTEGER NOT NULL DEFAULT 1
                );

                CREATE TABLE IF NOT EXISTS GroupMembers (
                    GroupId TEXT NOT NULL,
                    PeerId TEXT NOT NULL,
                    DisplayName TEXT NOT NULL DEFAULT '',
                    PRIMARY KEY (GroupId, PeerId)
                );

                CREATE TABLE IF NOT EXISTS Messages (
                    MessageId TEXT PRIMARY KEY,
                    ConversationId TEXT NOT NULL,
                    ConversationKind INTEGER NOT NULL DEFAULT 0,
                    SenderId TEXT NOT NULL,
                    SenderName TEXT NULL,
                    IsOutgoing INTEGER NOT NULL,
                    Text TEXT NOT NULL,
                    TimestampUtcMs INTEGER NOT NULL,
                    DeliveryState INTEGER NOT NULL
                );

                CREATE INDEX IF NOT EXISTS IX_Messages_Conversation_Time
                    ON Messages (ConversationId, TimestampUtcMs);

                CREATE TABLE IF NOT EXISTS PendingDeliveries (
                    OpId TEXT PRIMARY KEY,
                    TargetPeerId TEXT NOT NULL,
                    ConversationId TEXT NOT NULL,
                    MessageId TEXT NOT NULL,
                    OpKind INTEGER NOT NULL,
                    PacketType INTEGER NOT NULL,
                    Payload BLOB NOT NULL,
                    Version INTEGER NOT NULL DEFAULT 0,
                    CreatedAtUtcMs INTEGER NOT NULL
                );

                CREATE INDEX IF NOT EXISTS IX_PendingDeliveries_Target_Time
                    ON PendingDeliveries (TargetPeerId, CreatedAtUtcMs);
                """;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await EnsureColumnAsync(conn, "Conversations", "GroupKind", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            await EnsureColumnAsync(conn, "Conversations", "Version", "INTEGER NOT NULL DEFAULT 1", ct).ConfigureAwait(false);
            await EnsureColumnAsync(conn, "Conversations", "AvatarColorHex", "TEXT NOT NULL DEFAULT '#CBA6F7'", ct).ConfigureAwait(false);
            await EnsureColumnAsync(conn, "Conversations", "IsJoined", "INTEGER NOT NULL DEFAULT 1", ct).ConfigureAwait(false);

            await EnsureColumnAsync(conn, "Messages", "EditVersion", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            await EnsureColumnAsync(conn, "Messages", "EditedAtUtcMs", "INTEGER NULL", ct).ConfigureAwait(false);
            await EnsureColumnAsync(conn, "Messages", "IsDeleted", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            await EnsureColumnAsync(conn, "Messages", "DeletedAtUtcMs", "INTEGER NULL", ct).ConfigureAwait(false);

            _connection = conn;
            _initialized = true;
            return conn;
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task EnsureColumnAsync(
        SqliteConnection conn,
        string tableName,
        string columnName,
        string columnDefinition,
        CancellationToken ct)
    {
        await using var checkCmd = conn.CreateCommand();
        checkCmd.CommandText = $"PRAGMA table_info({tableName});";
        await using var reader = await checkCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        await reader.CloseAsync().ConfigureAwait(false);
        await using var alterCmd = conn.CreateCommand();
        alterCmd.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnDefinition};";
        await alterCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static ChatMessage ReadMessage(SqliteDataReader reader) => new()
    {
        MessageId = Guid.Parse(reader.GetString(0)),
        ConversationId = Guid.Parse(reader.GetString(1)),
        ConversationKind = (ConversationKind)reader.GetInt32(2),
        SenderId = Guid.Parse(reader.GetString(3)),
        SenderName = reader.IsDBNull(4) ? null : reader.GetString(4),
        IsOutgoing = reader.GetInt32(5) != 0,
        Text = reader.GetString(6),
        TimestampUtc = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(7)),
        DeliveryState = (MessageDeliveryState)reader.GetInt32(8),
        EditVersion = reader.GetInt64(9),
        EditedAtUtc = reader.IsDBNull(10) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(10)),
        IsDeleted = reader.GetInt32(11) != 0,
        DeletedAtUtc = reader.IsDBNull(12) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(12))
    };

    private int _disposeStarted;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        var acquired = await _gate.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        if (!acquired)
        {
            return;
        }

        try
        {
            _disposed = true;
            if (_connection is not null)
            {
                await _connection.CloseAsync().ConfigureAwait(false);
                SqliteConnection.ClearPool(_connection);
                await _connection.DisposeAsync().ConfigureAwait(false);
                _connection = null;
            }
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        var acquired = _gate.Wait(TimeSpan.FromSeconds(5));
        if (!acquired)
        {
            return;
        }

        try
        {
            _disposed = true;
            if (_connection is not null)
            {
                _connection.Close();
                SqliteConnection.ClearPool(_connection);
                _connection.Dispose();
                _connection = null;
            }
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }
}
