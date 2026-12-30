using RimSphere.Transport;
using Steamworks;
using Verse;
using Verse.Steam;

namespace RimSphere.Client;

/// <summary>
/// Auto-detects the local SteamID64 and Steam persona name. Steamworks types live inside
/// a nested class so non-Steam environments do not fail type loading.
/// </summary>
internal static class SteamIdentity
{
    private static bool _loggedIdentity;

    internal static bool IsCoopLabProfile()
    {
        try
        {
            string lab = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RimSphere", "CoopLab") + Path.DirectorySeparatorChar;
            return Path.GetFullPath(GenFilePaths.SaveDataFolderPath)
                .StartsWith(lab, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryRead(out ulong steamId64, out string steamName)
    {
        steamId64 = 0;
        steamName = string.Empty;
        if (IsCoopLabProfile()) return false;
        try
        {
            if (!SteamManager.Initialized) return false;
            if (!Api.TryReadRaw(out ulong rawId, out string rawName)) return false;
            steamId64 = rawId;
            steamName = PlayerIdentityRules.SanitizeDisplayName(rawName);
            if (!_loggedIdentity)
            {
                _loggedIdentity = true;
                RimSphereLog.Info("CLIENT",
                    string.Format(RimText.Get("已自动识别 Steam 账号：{0}（{1}）"), (steamName.Length > 0 ? steamName : RimText.Get("(无昵称)")), PlayerIdentityRules.FormatSteamPlayerId(steamId64)));
            }
            return true;
        }
        catch
        {
            steamId64 = 0;
            steamName = string.Empty;
            return false;
        }
    }

    internal static ulong SteamId64 => TryRead(out ulong id, out _) ? id : 0;
    internal static string SteamPlayerId => TryRead(out ulong id, out _) ? PlayerIdentityRules.FormatSteamPlayerId(id) : string.Empty;
    internal static string SteamPersonaName => TryRead(out _, out string name) ? name : string.Empty;

    private static class Api
    {
        internal static bool TryReadRaw(out ulong steamId64, out string personaName)
        {
            steamId64 = 0;
            personaName = string.Empty;
            if (!SteamUser.BLoggedOn()) return false;
            CSteamID id = SteamUser.GetSteamID();
            if (!id.IsValid() || id.m_SteamID == 0) return false;
            steamId64 = id.m_SteamID;
            personaName = SteamFriends.GetPersonaName() ?? string.Empty;
            return true;
        }
    }
}
