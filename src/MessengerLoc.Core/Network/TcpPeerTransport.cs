using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MessengerLoc.Core.Models;
using MessengerLoc.Core.Protocol;

namespace MessengerLoc.Core.Network;

/// <summary>
/// Manages incoming and outgoing persistent TCP connections to peers using length-prefixed framing.
/// </summary>
public sealed class TcpPeerTransport : IAsyncDisposable
{
    private readonly int _requestedPort;
    private readonly Func<HandshakePayload> _handshakeFactory;
    private readonly Action<HandshakePayload, IPAddress> _onHandshake;
    private readonly Func<Guid, WireFrame, Task> _onFrameReceived;
    private readonly Action<string>? _onLog;

    private readonly ConcurrentDictionary<Guid, PeerConnection> _connections = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _connectLocks = new();
    private readonly ConcurrentDictionary<PeerConnection, byte> _retiredConnections = new();
    private readonly CancellationTokenSource _cts = new();
    private int _disposed;

    private TcpListener? _listener;
    private Task? _acceptTask;

    public int ListeningPort { get; private set; }

    public TcpPeerTransport(
        int requestedPort,
        Func<HandshakePayload> handshakeFactory,
        Action<HandshakePayload, IPAddress> onHandshake,
        Func<Guid, WireFrame, Task> onFrameReceived,
        Action<string>? onLog = null)
    {
        _requestedPort = requestedPort;
        _handshakeFactory = handshakeFactory;
        _onHandshake = onHandshake;
        _onFrameReceived = onFrameReceived;
        _onLog = onLog;
    }

    public void Start()
    {
        if (_listener is not null)
        {
            return;
        }

        _listener = new TcpListener(IPAddress.Any, _requestedPort);
        _listener.Start();
        ListeningPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));

        _onLog?.Invoke($"TCP Transport listening on 0.0.0.0:{ListeningPort}");
    }

    public async Task<bool> SendAsync(
        PeerInfo peer,
        PacketType packetType,
        byte[] payload,
        CancellationToken cancellationToken = default)
    {
        var hadCached = _connections.TryGetValue(peer.PeerId, out var cached) && cached.IsConnected;
        var conn = hadCached ? cached! : await GetOrConnectAsync(peer, cancellationToken).ConfigureAwait(false);
        if (conn is null)
        {
            return false;
        }

        try
        {
            await conn.SendAsync(packetType, payload, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (!conn.IsRetiring)
            {
                RemoveConnection(peer.PeerId, conn);
                await conn.DisposeAsync().ConfigureAwait(false);
            }

            _onLog?.Invoke($"TCP send failed to {peer.DisplayName}: {ex.Message}. Retrying once...");
            var retryConn = await GetOrConnectAsync(peer, cancellationToken).ConfigureAwait(false);
            if (retryConn is null)
            {
                return false;
            }

            try
            {
                await retryConn.SendAsync(packetType, payload, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                if (!retryConn.IsRetiring)
                {
                    RemoveConnection(peer.PeerId, retryConn);
                    await retryConn.DisposeAsync().ConfigureAwait(false);
                }

                return false;
            }
        }
    }

    public async Task BroadcastToConnectedAsync(
        PacketType packetType,
        byte[] payload,
        CancellationToken cancellationToken = default)
    {
        var tasks = _connections.Select(async kvp =>
        {
            var (peerId, conn) = kvp;
            try
            {
                await conn.SendAsync(packetType, payload, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Best-effort broadcast timed out for caller token; keep healthy connection alive.
            }
            catch
            {
                if (!conn.IsRetiring)
                {
                    RemoveConnection(peerId, conn);
                    await conn.DisposeAsync().ConfigureAwait(false);
                }
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task<PeerConnection?> GetOrConnectAsync(PeerInfo peer, CancellationToken ct)
    {
        if (_connections.TryGetValue(peer.PeerId, out var existing) && existing.IsConnected)
        {
            return existing;
        }

        if (peer.EndPoint.Port <= 0)
        {
            return null;
        }

        var gate = _connectLocks.GetOrAdd(peer.PeerId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        TcpClient? client = null;
        try
        {
            if (_connections.TryGetValue(peer.PeerId, out existing) && existing.IsConnected)
            {
                return existing;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return null;
            }

            client = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(1500));

            await client.ConnectAsync(peer.EndPoint.Address, peer.EndPoint.Port, timeoutCts.Token)
                .ConfigureAwait(false);

            var stream = client.GetStream();
            var localHandshake = _handshakeFactory();
            await FrameCodec.WriteFrameAsync(
                stream,
                PacketType.Handshake,
                WireJson.Serialize(localHandshake),
                timeoutCts.Token).ConfigureAwait(false);

            var replyFrame = await FrameCodec.ReadFrameAsync(stream, timeoutCts.Token).ConfigureAwait(false);
            if (replyFrame is null || replyFrame.Value.Type != PacketType.Handshake)
            {
                return null;
            }

            var remoteHandshake = WireJson.Deserialize<HandshakePayload>(replyFrame.Value.Payload);
            if (remoteHandshake is null ||
                remoteHandshake.PeerId == Guid.Empty ||
                remoteHandshake.PeerId != peer.PeerId ||
                remoteHandshake.PeerId == localHandshake.PeerId)
            {
                return null;
            }

            _onHandshake(remoteHandshake, peer.EndPoint.Address);

            var ownedClient = client;
            client = null;
            var conn = new PeerConnection(
                remoteHandshake.PeerId,
                ownedClient,
                stream,
                isInitiator: true,
                _onFrameReceived,
                OnConnectionClosed);

            var active = RegisterConnection(remoteHandshake.PeerId, conn);
            if (!ReferenceEquals(active, conn))
            {
                await conn.DisposeAsync().ConfigureAwait(false);
            }

            return Volatile.Read(ref _disposed) != 0 ? null : active;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _onLog?.Invoke($"TCP connect failed to {peer.DisplayName} ({peer.EndPoint}): {ex.Message}");
            return null;
        }
        finally
        {
            client?.Dispose();
            gate.Release();
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        if (_listener is null)
        {
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    client.Dispose();
                    break;
                }

                try
                {
                    _ = Task.Run(() => HandleIncomingClientAsync(client, ct), ct);
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"TCP accept error: {ex.Message}");
            }
        }
    }

    private async Task HandleIncomingClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshakeCts.CancelAfter(TimeSpan.FromSeconds(5));

            var stream = client.GetStream();
            var frame = await FrameCodec.ReadFrameAsync(stream, handshakeCts.Token).ConfigureAwait(false);
            if (frame is null || frame.Value.Type != PacketType.Handshake)
            {
                client.Dispose();
                return;
            }

            var remoteHandshake = WireJson.Deserialize<HandshakePayload>(frame.Value.Payload);
            if (remoteHandshake is null || remoteHandshake.PeerId == Guid.Empty)
            {
                client.Dispose();
                return;
            }

            var localHandshake = _handshakeFactory();
            if (remoteHandshake.PeerId == localHandshake.PeerId)
            {
                client.Dispose();
                return;
            }

            await FrameCodec.WriteFrameAsync(
                stream,
                PacketType.Handshake,
                WireJson.Serialize(localHandshake),
                handshakeCts.Token).ConfigureAwait(false);

            var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.Loopback;
            if (remoteIp.IsIPv4MappedToIPv6)
            {
                remoteIp = remoteIp.MapToIPv4();
            }

            _onHandshake(remoteHandshake, remoteIp);

            var conn = new PeerConnection(
                remoteHandshake.PeerId,
                client,
                stream,
                isInitiator: false,
                _onFrameReceived,
                OnConnectionClosed);

            var active = RegisterConnection(remoteHandshake.PeerId, conn);
            if (!ReferenceEquals(active, conn))
            {
                await conn.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            client.Dispose();
        }
    }

    private PeerConnection RegisterConnection(Guid remotePeerId, PeerConnection candidate)
    {
        var selfId = _handshakeFactory().PeerId;

        while (true)
        {
            if (Volatile.Read(ref _disposed) != 0 || _cts.IsCancellationRequested)
            {
                return candidate;
            }

            if (!_connections.TryGetValue(remotePeerId, out var existing) || !existing.IsConnected)
            {
                if (_connections.TryAdd(remotePeerId, candidate) ||
                    (existing is not null && _connections.TryUpdate(remotePeerId, candidate, existing)))
                {
                    if (existing is not null && !ReferenceEquals(existing, candidate))
                    {
                        _ = existing.DisposeAsync();
                    }

                    StartReadLoopIfActive(candidate);
                    return candidate;
                }

                continue;
            }

            // Simultaneous open tie-breaker: peer with smaller Guid keeps its outbound connection.
            if (existing.IsInitiator != candidate.IsInitiator)
            {
                var keepCandidate = candidate.IsInitiator
                    ? selfId.CompareTo(remotePeerId) < 0
                    : remotePeerId.CompareTo(selfId) < 0;

                if (!keepCandidate)
                {
                    return existing;
                }
            }

            // Replace older/losing connection; let any in-flight inbound frames drain before disposing.
            if (_connections.TryUpdate(remotePeerId, candidate, existing))
            {
                RetireConnection(existing);
                StartReadLoopIfActive(candidate);
                return candidate;
            }
        }
    }

    private void StartReadLoopIfActive(PeerConnection conn)
    {
        if (Volatile.Read(ref _disposed) != 0 || _cts.IsCancellationRequested)
        {
            RemoveConnection(conn.RemotePeerId, conn);
            _ = conn.DisposeAsync();
            return;
        }

        try
        {
            conn.StartReadLoop(_cts.Token);
        }
        catch (ObjectDisposedException)
        {
            RemoveConnection(conn.RemotePeerId, conn);
            _ = conn.DisposeAsync();
        }
    }

    private void RetireConnection(PeerConnection existing)
    {
        _retiredConnections.TryAdd(existing, 0);
        _ = Task.Run(async () =>
        {
            try
            {
                await existing.RetireAndDrainAsync().ConfigureAwait(false);
            }
            finally
            {
                _retiredConnections.TryRemove(existing, out _);
            }
        });
    }

    private void RemoveConnection(Guid peerId, PeerConnection conn)
    {
        if (_connections.TryGetValue(peerId, out var current) && ReferenceEquals(current, conn))
        {
            _connections.TryRemove(new KeyValuePair<Guid, PeerConnection>(peerId, conn));
        }
    }

    private void OnConnectionClosed(Guid peerId, PeerConnection conn)
    {
        RemoveConnection(peerId, conn);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            _listener?.Stop();
        }
        catch
        {
            // Ignore shutdown errors.
        }

        foreach (var (_, conn) in _connections)
        {
            await conn.DisposeAsync().ConfigureAwait(false);
        }

        _connections.Clear();

        foreach (var (retired, _) in _retiredConnections)
        {
            await retired.DisposeAsync().ConfigureAwait(false);
        }

        _retiredConnections.Clear();

        if (_acceptTask is not null)
        {
            await Task.WhenAny(_acceptTask, Task.Delay(400)).ConfigureAwait(false);
        }

        _cts.Dispose();
    }

    private sealed class PeerConnection : IAsyncDisposable
    {
        private readonly Guid _remotePeerId;
        private readonly TcpClient _client;
        private readonly NetworkStream _stream;
        private readonly Func<Guid, WireFrame, Task> _onFrameReceived;
        private readonly Action<Guid, PeerConnection> _onClosed;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly CancellationTokenSource _localCts = new();

        private Task? _readTask;
        private int _disposed;
        private int _retiring;

        public Guid RemotePeerId => _remotePeerId;
        public bool IsInitiator { get; }
        public bool IsRetiring => Volatile.Read(ref _retiring) != 0;
        public bool IsConnected => Volatile.Read(ref _disposed) == 0 && !IsRetiring && _client.Connected;

        public PeerConnection(
            Guid remotePeerId,
            TcpClient client,
            NetworkStream stream,
            bool isInitiator,
            Func<Guid, WireFrame, Task> onFrameReceived,
            Action<Guid, PeerConnection> onClosed)
        {
            _remotePeerId = remotePeerId;
            _client = client;
            _stream = stream;
            IsInitiator = isInitiator;
            _onFrameReceived = onFrameReceived;
            _onClosed = onClosed;
        }

        public void StartReadLoop(CancellationToken parentCt)
        {
            var linked = CancellationTokenSource.CreateLinkedTokenSource(parentCt, _localCts.Token);
            _readTask = Task.Run(() => ReadLoopAsync(linked));
        }

        public async Task SendAsync(PacketType type, byte[] payload, CancellationToken ct)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(PeerConnection));
            }

            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    throw new ObjectDisposedException(nameof(PeerConnection));
                }

                await FrameCodec.WriteFrameAsync(_stream, type, payload, ct).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    _writeLock.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Disposed concurrently.
                }
            }
        }

        private async Task ReadLoopAsync(CancellationTokenSource linkedCts)
        {
            using (linkedCts)
            {
                var ct = linkedCts.Token;
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        var frame = await FrameCodec.ReadFrameAsync(_stream, ct).ConfigureAwait(false);
                        if (frame is null)
                        {
                            break;
                        }

                        if (frame.Value.Type == PacketType.Ping)
                        {
                            await SendAsync(PacketType.Pong, [], ct).ConfigureAwait(false);
                            continue;
                        }

                        if (frame.Value.Type == PacketType.Pong)
                        {
                            continue;
                        }

                        try
                        {
                            await _onFrameReceived(_remotePeerId, frame.Value).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            break;
                        }
                        catch
                        {
                            // Ignore malformed payload or handler errors without dropping a healthy connection.
                        }
                    }
                }
                catch
                {
                    // Connection dropped or cancelled.
                }
                finally
                {
                    _onClosed(_remotePeerId, this);
                }
            }
        }

        public async Task RetireAndDrainAsync()
        {
            if (Interlocked.Exchange(ref _retiring, 1) != 0 || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                await _writeLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_client.Connected)
                    {
                        _client.Client.Shutdown(SocketShutdown.Send);
                    }
                }
                finally
                {
                    try
                    {
                        _writeLock.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Disposed concurrently.
                    }
                }
            }
            catch
            {
                // Ignore half-close errors.
            }

            if (_readTask is not null)
            {
                await Task.WhenAny(_readTask, Task.Delay(1500)).ConfigureAwait(false);
            }

            await DisposeAsync().ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await _localCts.CancelAsync().ConfigureAwait(false);
            try
            {
                _client.Dispose();
            }
            catch
            {
                // Ignore dispose errors.
            }

            if (_readTask is not null)
            {
                await Task.WhenAny(_readTask, Task.Delay(250)).ConfigureAwait(false);
            }

            _localCts.Dispose();
        }
    }
}
