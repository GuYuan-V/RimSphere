using System.Text;

namespace RimSphere.Transport;

/// <summary>
/// Shared, side-effect-free player identity rules (SteamID64 formatting, display name fallback,
/// and legacy OS-username migration) used by both client and dedicated server.
/// </summary>
public static class PlayerIdentityRules
{
    public const string OfflineFallbackName = "Colonist";
    public const int MaxDisplayNameLength = 32;
    public const int MaxPlayerIdLength = 64;

    public static string SanitizeDisplayName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var sb = new StringBuilder(Math.Min(raw.Length, MaxDisplayNameLength));
        foreach (char c in raw.Trim())
        {
            if (char.IsControl(c) || c == '<' || c == '>') continue;
            sb.Append(c);
            if (sb.Length >= MaxDisplayNameLength) break;
        }
        return sb.ToString().Trim();
    }

    public static string FormatSteamPlayerId(ulong steamId64) =>
        steamId64 == 0 ? string.Empty : FormattableString.Invariant($"steam_{steamId64}");

    public static bool IsValidRequestedPlayerId(string? playerId)
    {
        if (string.IsNullOrWhiteSpace(playerId)) return false;
        string trimmed = playerId.Trim();
        if (trimmed.Length is < 1 or > MaxPlayerIdLength) return false;
        foreach (char c in trimmed)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c == '<' || c == '>')
                return false;
        }
        return true;
    }

    public static bool MatchesAdminEntry(ISet<string> configuredAdmins, string playerId)
    {
        if (configuredAdmins == null || configuredAdmins.Count == 0 || string.IsNullOrWhiteSpace(playerId))
            return false;
        if (configuredAdmins.Contains(playerId))
            return true;
        const string prefix = "steam_";
        if (playerId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && playerId.Length > prefix.Length)
        {
            string digits = playerId[prefix.Length..];
            if (digits.All(char.IsAsciiDigit) && configuredAdmins.Contains(digits))
                return true;
        }
        return false;
    }

    public static string ResolveDefaultPlayerName(
        string? currentSavedName,
        bool customNameLocked,
        string? steamPersonaName,
        string? systemUserName,
        bool allowSteam = true)
    {
        string steamName = allowSteam ? SanitizeDisplayName(steamPersonaName) : string.Empty;
        string saved = SanitizeDisplayName(currentSavedName);
        string osName = SanitizeDisplayName(systemUserName);

        bool replaceable =
            saved.Length == 0 ||
            string.Equals(saved, OfflineFallbackName, StringComparison.OrdinalIgnoreCase) ||
            (!customNameLocked && osName.Length > 0 && string.Equals(saved, osName, StringComparison.OrdinalIgnoreCase));

        if (replaceable)
            return steamName.Length > 0 ? steamName : OfflineFallbackName;
        return saved;
    }

    public static string ResolveEffectivePlayerId(
        string? savedServerPlayerId,
        ulong steamId64,
        bool allowSteam = true)
    {
        if (!string.IsNullOrWhiteSpace(savedServerPlayerId))
            return savedServerPlayerId.Trim();
        if (allowSteam && steamId64 != 0)
            return FormatSteamPlayerId(steamId64);
        return string.Empty;
    }
}
