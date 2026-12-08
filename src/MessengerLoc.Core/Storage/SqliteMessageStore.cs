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
                    INSERT INTO Messages (MessageId, ConversationId, ConversationKind, SenderId, SenderName, IsOutgoing, Text, TimestampUtcMs, DeliveryState)
                    VALUES ($mid, $cid, $kind, $sid, $sname, $out, $text, $ts, $state)
                    ON CONFLICT(MessageId) DO UPDATE SET
                        Text = excluded.Text,
                        DeliveryState = CASE
                            WHEN excluded.DeliveryState > Messages.DeliveryState OR excluded.DeliveryState = $failed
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
                    (DeliveryState < $newState AND DeliveryState <> $failed)
                    OR (DeliveryState = $sending AND $newState = $failed)
                  );
                """;
            cmd.Parameters.AddWithValue("$mid", messageId.ToString("D"));
            cmd.Parameters.AddWithValue("$newState", (int)newState);
            cmd.Parameters.AddWithValue("$sending", (int)MessageDeliveryState.Sending);
            cmd.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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
                cmd.CommandText = """
                    SELECT MessageId, ConversationId, ConversationKind, SenderId, SenderName, IsOutgoing, Text, TimestampUtcMs, DeliveryState
                    FROM Messages
                    WHERE ConversationId = $cid AND TimestampUtcMs < $before
                    ORDER BY TimestampUtcMs DESC
                    LIMIT $limit;
                    """;
                cmd.Parameters.AddWithValue("$before", beforeUtc.Value.ToUnixTimeMilliseconds());
            }
            else
            {
                cmd.CommandText = """
                    SELECT MessageId, ConversationId, ConversationKind, SenderId, SenderName, IsOutgoing, Text, TimestampUtcMs, DeliveryState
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
                selectCmd.CommandText = """
                    SELECT MessageId, ConversationId, ConversationKind, SenderId, SenderName, IsOutgoing, Text, TimestampUtcMs, DeliveryState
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

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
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
                """;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await EnsureColumnAsync(conn, "Conversations", "GroupKind", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            await EnsureColumnAsync(conn, "Conversations", "Version", "INTEGER NOT NULL DEFAULT 1", ct).ConfigureAwait(false);
            await EnsureColumnAsync(conn, "Conversations", "AvatarColorHex", "TEXT NOT NULL DEFAULT '#CBA6F7'", ct).ConfigureAwait(false);
            await EnsureColumnAsync(conn, "Conversations", "IsJoined", "INTEGER NOT NULL DEFAULT 1", ct).ConfigureAwait(false);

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
        DeliveryState = (MessageDeliveryState)reader.GetInt32(8)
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
