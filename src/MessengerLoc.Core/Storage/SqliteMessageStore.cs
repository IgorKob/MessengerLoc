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
                  AND (DeliveryState < $newState OR $newState = $failed);
                """;
            cmd.Parameters.AddWithValue("$mid", messageId.ToString("D"));
            cmd.Parameters.AddWithValue("$newState", (int)newState);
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

        _connection = new SqliteConnection(_connectionString);
        await _connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = _connection.CreateCommand();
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
                UpdatedAtUtcMs INTEGER NOT NULL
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

        _initialized = true;
        return _connection;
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

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        var acquired = await _gate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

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
            if (acquired)
            {
                _gate.Release();
            }

            _gate.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        var acquired = _gate.Wait(TimeSpan.FromSeconds(2));
        try
        {
            if (_disposed)
            {
                return;
            }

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
            if (acquired)
            {
                _gate.Release();
            }

            _gate.Dispose();
        }
    }
}
