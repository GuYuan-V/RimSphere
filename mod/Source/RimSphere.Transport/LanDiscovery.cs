using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace RimSphere.Transport;

public sealed class LanServerBeacon
{
    public string ServerName { get; set; } = string.Empty;
    public string ServerDescription { get; set; } = string.Empty;
    public int TcpPort { get; set; }
    public int OnlinePlayers { get; set; }
    public int MaxPlayers { get; set; }
    public string GameVersion { get; set; } = "1.7";
    public int RequiredCoreMods { get; set; }
    public bool PasswordProtected { get; set; }
    public string HostAddress { get; set; } = string.Empty;
}

/// <summary>
/// Zero-config LAN / Radmin VPN / ZeroTier UDP server discovery responder (server-side).
/// Listens for tiny "RIMSPHERE_DISCOVER" probes and replies with JSON server summary.
/// </summary>
public sealed class LanDiscoveryResponder : IAsyncDisposable
{
    public const int DefaultDiscoveryPort = 25671;
    public const string ProbeMagic = "RIMSPHERE_DISCOVER_V1";

    private readonly UdpClient _udp;
    private readonly Func<LanServerBeacon> _beaconProvider;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loopTask;

    public int BoundPort { get; }

    public LanDiscoveryResponder(int discoveryPort, Func<LanServerBeacon> beaconProvider)
    {
        _beaconProvider = beaconProvider;
        _udp = new UdpClient(new IPEndPoint(IPAddress.Any, discoveryPort));
        BoundPort = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        _loopTask = Task.Run(() => LoopAsync(_cts.Token));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult res = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
                string msg = Encoding.UTF8.GetString(res.Buffer);
                if (!string.Equals(msg, ProbeMagic, StringComparison.Ordinal))
                    continue;

                byte[] reply = JsonSerializer.SerializeToUtf8Bytes(_beaconProvider());
                await _udp.SendAsync(reply, res.RemoteEndPoint, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _udp.Close(); } catch { }
        try { await _loopTask.ConfigureAwait(false); } catch { }
        _udp.Dispose();
        _cts.Dispose();
    }
}

public static class LanDiscoveryClient
{
    // Discover rooms on the selected LAN interface.
    public static async Task<List<LanServerBeacon>> ProbeAsync(
        int discoveryPort = LanDiscoveryResponder.DefaultDiscoveryPort,
        int timeoutMs = 900,
        IPAddress? targetAddress = null)
    {
        var results = new Dictionary<string, LanServerBeacon>(StringComparer.OrdinalIgnoreCase);
        using var udp = new UdpClient(0);
        udp.EnableBroadcast = true;

        byte[] probe = Encoding.UTF8.GetBytes(LanDiscoveryResponder.ProbeMagic);
        var targets = new List<IPAddress>();
        if (targetAddress != null)
        {
            targets.Add(targetAddress);
        }
        else
        {
            targets.Add(IPAddress.Broadcast);
            targets.Add(IPAddress.Loopback);
            AddDirectedSubnetBroadcasts(targets);
        }

        foreach (IPAddress dest in targets.Distinct())
        {
            try
            {
                await udp.SendAsync(probe, new IPEndPoint(dest, discoveryPort)).ConfigureAwait(false);
            }
            catch
            {
                // Skip blocked or virtual interfaces so discovery continues on reachable NICs.
            }
        }

        using var cts = new CancellationTokenSource(timeoutMs);
        while (!cts.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult res = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                var beacon = JsonSerializer.Deserialize<LanServerBeacon>(res.Buffer);
                if (beacon is { TcpPort: > 0 and <= 65535 })
                {
                    beacon.ServerName = PublicRoomListing.Text(beacon.ServerName, PublicRoomListing.NameLimit);
                    beacon.ServerDescription = PublicRoomListing.Text(beacon.ServerDescription, PublicRoomListing.DescriptionLimit);
                    if (beacon.ServerName.Length == 0) continue;
                    beacon.HostAddress = res.RemoteEndPoint.Address.ToString();
                    results[$"{beacon.HostAddress}:{beacon.TcpPort}"] = beacon;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }
        }

        return results.Values.ToList();
    }

    private static void AddDirectedSubnetBroadcasts(List<IPAddress> targets)
    {
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                IPInterfaceProperties props;
                try { props = ni.GetIPProperties(); }
                catch { continue; }

                foreach (UnicastIPAddressInformation uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork || uni.IPv4Mask == null)
                        continue;

                    string ipStr = uni.Address.ToString();
                    if (IPAddress.IsLoopback(uni.Address) ||
                        ipStr.StartsWith("169.254.", StringComparison.Ordinal) ||
                        ipStr.StartsWith("198.18.", StringComparison.Ordinal) ||
                        ipStr.StartsWith("198.19.", StringComparison.Ordinal))
                        continue;

                    byte[] ipBytes = uni.Address.GetAddressBytes();
                    byte[] maskBytes = uni.IPv4Mask.GetAddressBytes();
                    if (ipBytes.Length != 4 || maskBytes.Length != 4)
                        continue;

                    byte[] bcast = new byte[4];
                    for (int i = 0; i < 4; i++)
                        bcast[i] = (byte)(ipBytes[i] | ~maskBytes[i]);

                    targets.Add(new IPAddress(bcast));
                }
            }
        }
        catch
        {
        }
    }
}
