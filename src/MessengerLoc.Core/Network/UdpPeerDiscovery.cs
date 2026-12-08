using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using MessengerLoc.Core.Protocol;

namespace MessengerLoc.Core.Network;

/// <summary>
/// Serverless LAN peer discovery using UDP Multicast (with loopback enabled for multi-instance testing)
/// combined with subnet-directed UDP Broadcast fallback.
/// </summary>
public sealed class UdpPeerDiscovery : IAsyncDisposable
{
    public static readonly IPAddress MulticastGroup = IPAddress.Parse("239.255.42.99");

    private readonly int _discoveryPort;
    private readonly Func<BeaconKind, PeerBeacon> _beaconFactory;
    private readonly Action<PeerBeacon, IPAddress> _onBeaconReceived;
    private readonly Action<string>? _onLog;

    private readonly SemaphoreSlim _announceSignal = new(0, int.MaxValue);
    private readonly CancellationTokenSource _cts = new();

    private Socket? _socket;
    private Task? _receiveTask;
    private Task? _announceTask;
    private IPEndPoint[] _targets = [];

    public UdpPeerDiscovery(
        int discoveryPort,
        Func<BeaconKind, PeerBeacon> beaconFactory,
        Action<PeerBeacon, IPAddress> onBeaconReceived,
        Action<string>? onLog = null)
    {
        _discoveryPort = discoveryPort;
        _beaconFactory = beaconFactory;
        _onBeaconReceived = onBeaconReceived;
        _onLog = onLog;
    }

    public void Start()
    {
        if (_socket is not null)
        {
            return;
        }

        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        if (OperatingSystem.IsWindows())
        {
            _socket.ExclusiveAddressUse = false;
        }

        _socket.EnableBroadcast = true;
        _socket.MulticastLoopback = true;
        _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 4);
        _socket.Bind(new IPEndPoint(IPAddress.Any, _discoveryPort));

        JoinMulticastGroups(_socket);
        _targets = BuildTargets();

        _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        _announceTask = Task.Run(() => AnnounceLoopAsync(_cts.Token));

        _onLog?.Invoke($"UDP Discovery listening on port {_discoveryPort} (Multicast {MulticastGroup} + Broadcast)");
    }

    public void TriggerAnnounce()
    {
        if (_cts.IsCancellationRequested)
        {
            return;
        }

        try
        {
            _announceSignal.Release();
        }
        catch (ObjectDisposedException)
        {
            // Discovery is shutting down concurrently.
        }
    }

    private void JoinMulticastGroups(Socket socket)
    {
        var joinedAny = false;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                var props = nic.GetIPProperties();
                foreach (var unicast in props.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    try
                    {
                        socket.SetSocketOption(
                            SocketOptionLevel.IP,
                            SocketOptionName.AddMembership,
                            new MulticastOption(MulticastGroup, unicast.Address));
                        joinedAny = true;
                    }
                    catch
                    {
                        // Ignore interface-specific join failures (e.g. virtual adapters).
                    }
                }
            }
        }
        catch
        {
            // Fallback below.
        }

        if (!joinedAny)
        {
            try
            {
                socket.SetSocketOption(
                    SocketOptionLevel.IP,
                    SocketOptionName.AddMembership,
                    new MulticastOption(MulticastGroup, IPAddress.Any));
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"Multicast join warning: {ex.Message}");
            }
        }
    }

    private IPEndPoint[] BuildTargets()
    {
        var endpoints = new HashSet<IPEndPoint>
        {
            new(MulticastGroup, _discoveryPort),
            new(IPAddress.Broadcast, _discoveryPort)
        };

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork ||
                        unicast.IPv4Mask is null)
                    {
                        continue;
                    }

                    var ipBytes = unicast.Address.GetAddressBytes();
                    var maskBytes = unicast.IPv4Mask.GetAddressBytes();
                    var broadcastBytes = new byte[4];
                    for (var i = 0; i < 4; i++)
                    {
                        broadcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
                    }

                    endpoints.Add(new IPEndPoint(new IPAddress(broadcastBytes), _discoveryPort));
                }
            }
        }
        catch
        {
            // Default multicast + 255.255.255.255 remain available.
        }

        return endpoints.ToArray();
    }

    private async Task AnnounceLoopAsync(CancellationToken ct)
    {
        // Send immediate announcement on startup.
        try
        {
            await SendBeaconAsync(BeaconKind.Announce, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _onLog?.Invoke($"UDP Announce error: {ex.Message}");
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _announceSignal.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                // Drain extra queued signals so rapid profile edits coalesce cleanly.
                while (_announceSignal.CurrentCount > 0)
                {
                    _announceSignal.Wait(0);
                }

                await SendBeaconAsync(BeaconKind.Announce, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"UDP Announce error: {ex.Message}");
            }
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        if (_socket is null)
        {
            return;
        }

        var buffer = new byte[65535];
        EndPoint remoteEndPoint = new IPEndPoint(IPAddress.Any, 0);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, remoteEndPoint, ct)
                    .ConfigureAwait(false);

                if (result.ReceivedBytes <= 0 || result.RemoteEndPoint is not IPEndPoint senderEp)
                {
                    continue;
                }

                var beacon = WireJson.Deserialize<PeerBeacon>(buffer.AsSpan(0, result.ReceivedBytes));
                if (beacon is null || beacon.PeerId == Guid.Empty || beacon.TcpPort is <= 0 or > 65535)
                {
                    continue;
                }

                var senderIp = senderEp.Address.IsIPv4MappedToIPv6
                    ? senderEp.Address.MapToIPv4()
                    : senderEp.Address;

                _onBeaconReceived(beacon, senderIp);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _onLog?.Invoke($"UDP Receive error: {ex.Message}");
            }
        }
    }

    private async Task SendBeaconAsync(BeaconKind kind, CancellationToken ct)
    {
        if (_socket is null)
        {
            return;
        }

        var beacon = _beaconFactory(kind);
        var bytes = WireJson.Serialize(beacon);

        foreach (var target in _targets)
        {
            try
            {
                await _socket.SendToAsync(bytes, SocketFlags.None, target, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Non-routable virtual adapter broadcast can fail safely; other targets succeed.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts.IsCancellationRequested)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);

        if (_announceTask is not null)
        {
            await Task.WhenAny(_announceTask, Task.Delay(300)).ConfigureAwait(false);
        }

        // Best-effort Goodbye packet after announce loop stops so Announce never follows Goodbye.
        if (_socket is not null)
        {
            try
            {
                using var goodbyeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                await SendBeaconAsync(BeaconKind.Goodbye, goodbyeCts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Ignore shutdown send errors.
            }
        }

        try
        {
            _socket?.Dispose();
        }
        catch
        {
            // Ignore dispose errors.
        }

        if (_receiveTask is not null)
        {
            await Task.WhenAny(_receiveTask, Task.Delay(300)).ConfigureAwait(false);
        }

        _announceSignal.Dispose();
        _cts.Dispose();
    }
}
