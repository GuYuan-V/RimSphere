using System.Net;
using System.Net.NetworkInformation;

namespace RimSphere.Client.UI;

// Only the launcher's isolated profiles get a local room. Its server never
// advertises a loopback address on the LAN or to another machine.
internal sealed record LocalTestRoom(bool Guest)
{
    public string Address => Guest ? "127.0.0.1:35771" : "127.0.0.1:35770";
    public string Label => Guest ? RimText.Get("队友 · 模拟网络") : RimText.Get("房主 · 直连");

    internal static LocalTestRoom? ForProfile(string folder, string root)
    {
        var role = new DirectoryInfo(folder);
        if (role.Parent is not { Parent: { } parent } run ||
            !run.Name.StartsWith("Play-", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(parent.FullName, Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase))
            return null;
        return role.Name switch
        {
            "Owner" => new(false),
            "Friend" => new(true),
            _ => null
        };
    }

    internal static LocalTestRoom? Find(string folder)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RimSphere", "CoopLab");
            var room = ForProfile(folder, root);
            if (room == null || !Mutex.TryOpenExisting(@"Local\RimSphere.CoopDesk", out var desk)) return null;
            using (desk)
            {
                var ports = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
                return ports.Contains(new IPEndPoint(IPAddress.Loopback, 35770)) &&
                       ports.Contains(new IPEndPoint(IPAddress.Loopback, 35771)) ? room : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NetworkInformationException or ArgumentException)
        {
            return null;
        }
    }
}
