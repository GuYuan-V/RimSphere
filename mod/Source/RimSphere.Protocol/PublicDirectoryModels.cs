namespace RimSphere.Protocol;

// Fields visible to anyone browsing rooms.
public sealed class PublicDirectoryEntry
{
    public string ServerId { get; set; } = string.Empty;
    public string PublicHost { get; set; } = string.Empty;
    public int GamePort { get; set; } = ProtocolConstants.DefaultPort;
    public string ServerName { get; set; } = string.Empty;
    public string ServerDescription { get; set; } = string.Empty;
    public string GameVersionPrefix { get; set; } = "1.7";
    public ushort ProtocolVersion { get; set; } = ProtocolConstants.ProtocolVersion;
    public int OnlinePlayers { get; set; }
    public int MaxPlayers { get; set; } = 32;
    public bool PasswordProtected { get; set; }
    public int RequiredModsCount { get; set; }
    public long LastHeartbeatUnix { get; set; }
}

// Registration data travels only between the server and the directory.
public sealed class PublicDirectoryHeartbeatRequest
{
    public string ServerToken { get; set; } = string.Empty;
    public string PublicHost { get; set; } = string.Empty;
    public int GamePort { get; set; } = ProtocolConstants.DefaultPort;
    public string ServerName { get; set; } = string.Empty;
    public string ServerDescription { get; set; } = string.Empty;
    public string GameVersionPrefix { get; set; } = "1.7";
    public ushort ProtocolVersion { get; set; } = ProtocolConstants.ProtocolVersion;
    public int OnlinePlayers { get; set; }
    public int MaxPlayers { get; set; } = 32;
    public bool PasswordProtected { get; set; }
    public int RequiredModsCount { get; set; }
    public bool Unlist { get; set; }
}

public sealed class PublicDirectoryListResponse
{
    public ushort ProtocolVersion { get; set; } = ProtocolConstants.ProtocolVersion;
    public long ServerUnixTime { get; set; }
    public List<PublicDirectoryEntry> Servers { get; set; } = new();
}
