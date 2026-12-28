using RimSphere.Transport;
using System.Xml;

namespace RimSphere.Client.UI;

// Read only the mod's metadata, on a worker thread. No Verse calls or Scribe globals here.
internal sealed record LocalColonySave(string Name, string Colony, DateTime Updated, long Length)
{
    internal static LocalColonySave[] FindMatches(string folder, string endpoint, string player, CancellationToken token)
    {
        if (!Directory.Exists(folder) || !GameAddress.TryParse(endpoint, out var address)) return [];
        var matches = new List<LocalColonySave>();
        foreach (FileInfo file in new DirectoryInfo(folder).EnumerateFiles("*.rws"))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // Generated recovery copies must not outrank a player's own manual saves.
                if (file.Name.StartsWith("RimSphere-Online-", StringComparison.OrdinalIgnoreCase) ||
                    file.Name.StartsWith("RimSphere-Offline-", StringComparison.OrdinalIgnoreCase) ||
                    (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                using var input = file.OpenRead();
                using var xml = XmlReader.Create(input, new XmlReaderSettings {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 256L << 20
                });
                while (xml.Read())
                {
                    if (xml.Depth == 2 && xml.NodeType == XmlNodeType.EndElement && xml.Name == "components") break;
                    if (xml.Depth != 3 || xml.NodeType != XmlNodeType.Element || xml.Name != "li" ||
                        xml.GetAttribute("Class") != "RimSphere.Client.RimSphereGameComponent") continue;
                    string server = "", owner = "", name = "";
                    using var part = xml.ReadSubtree();
                    while (part.Read())
                    {
                        if (part.NodeType != XmlNodeType.Element || part.Depth != 1) continue;
                        switch (part.Name)
                        {
                            case "rimsphere_serverAddress": server = part.ReadString(); break;
                            case "rimsphere_owner": owner = part.ReadString(); break;
                            case "rimsphere_colonyName": name = part.ReadString(); break;
                        }
                    }
                    if (GameAddress.TryParse(server, out var bound) && bound == address &&
                        (owner.Length == 0 || string.Equals(owner, player, StringComparison.Ordinal)))
                        matches.Add(new(Path.GetFileNameWithoutExtension(file.Name), name, file.LastWriteTimeUtc, file.Length));
                    break;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException) { }
        }
        return matches.OrderByDescending(c => c.Updated).ThenBy(c => c.Name, StringComparer.Ordinal).ToArray();
    }
}
