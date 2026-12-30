using RimSphere.Protocol;

namespace RimSphere.Server;

public sealed class ServerChatRecord
{
    public long Seq { get; set; }
    public long UnixTime { get; set; }
    public string Channel { get; set; } = string.Empty;
    public string SenderId { get; set; } = string.Empty;
    public string SenderName { get; set; } = string.Empty;
    public string TargetName { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
}

// Connection statistics for a single player.
public sealed class ServerPlayerTelemetryDto
{
    public string PlayerId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string Mode { get; set; } = string.Empty;
    public int PingMs { get; set; }
    public string ActiveColonyKey { get; set; } = string.Empty;
    public double SentBytesPerSec { get; set; }
    public double RecvBytesPerSec { get; set; }
    public long TotalWireSent { get; set; }
    public long TotalWireReceived { get; set; }
    public int ModCount { get; set; }
    public string RemoteEndpoint { get; set; } = string.Empty;
}

// The dashboard reads the whole sample as one unit.
public sealed class ServerMetricsSnapshot
{
    public string ServerName { get; set; } = string.Empty;
    public string ServerDescription { get; set; } = string.Empty;
    public int GamePort { get; set; }
    public int DirectoryPort { get; set; }
    public int WebPanelPort { get; set; }
    public bool AdvertisingPublic { get; set; }
    public string PublicAddress { get; set; } = string.Empty;
    public long UptimeSeconds { get; set; }
    public double MemoryMb { get; set; }
    public int ThreadCount { get; set; }
    public int OnlinePlayers { get; set; }
    public int MaxPlayers { get; set; }
    public int SettlementCount { get; set; }
    public int ActiveReplicaViewers { get; set; }
    public double TotalSentBytesPerSec { get; set; }
    public double TotalRecvBytesPerSec { get; set; }
    public long TotalWireSent { get; set; }
    public long TotalWireReceived { get; set; }
    public bool WorldInitialized { get; set; }
    public string WorldSummary { get; set; } = string.Empty;
    public int RequiredModsCount { get; set; }
    public int BlockedModsCount { get; set; }
    public List<ServerPlayerTelemetryDto> Players { get; set; } = new();
    public List<SettlementInfoDto> Settlements { get; set; } = new();
}
