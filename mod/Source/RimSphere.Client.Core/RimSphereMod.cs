using HarmonyLib;
using RimSphere.Compat.Api;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client;

public sealed partial class RimSphereSettings : ModSettings
{
    public string PlayerName = string.Empty;
    public bool CustomPlayerName = false;
    public string LastServerAddress = "127.0.0.1:25670";
    public string PlayerId = string.Empty;
    public string AuthToken = string.Empty;
    public bool AutoReconnectOnLoad = true;
    public bool AllowCoopJoinDefault = false;
    public bool ShowOnlineHud = true;
    public bool OnlineHudCollapsed = false;
    public bool ShowReplicaBanner = true;
    public bool PinReplicaBanner = false;
    public bool EnableViewportCache = true;
    public bool EnableMotionPreview = true;
    public bool EnableRoutePlayback = true;
    public bool ShowSelectedPaths = true;
    public bool ShowWorkProgress = true;
    public bool ShowReplicaDamageNumbers = true;
    public bool SyncDecorativeWildPlants = false;
    public bool SearchSteamRooms = true;
    public bool SearchPublicDirectory = true;
    public string PublicDirectoryUrl = RimSphere.Protocol.ProtocolConstants.DefaultPublicDirectoryUrl;
    public bool ShowPlayerSelections = true;
    public bool ShareWorldPointers = true;
    public bool ShowChatPopups = true;
    public bool VerboseDiagnosticLogs = false;
    public float OnlineHudPosX = -1f;
    public float OnlineHudPosY = -1f;
    public List<string> BlockedCoopPlayers = new();
    public List<string> PermissionPresets = new();

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref PlayerName, "playerName", string.Empty);
        Scribe_Values.Look(ref CustomPlayerName, "customPlayerName", false);
        Scribe_Values.Look(ref LastServerAddress, "lastServerAddress", "127.0.0.1:25670");
        Scribe_Values.Look(ref PlayerId, "playerId", string.Empty);
        Scribe_Values.Look(ref AuthToken, "authToken", string.Empty);
        ExposeAccounts();
        Scribe_Values.Look(ref AutoReconnectOnLoad, "autoReconnectOnLoad", true);
        Scribe_Values.Look(ref AllowCoopJoinDefault, "allowCoopJoinDefault", false);
        Scribe_Values.Look(ref ShowOnlineHud, "showOnlineHud", true);
        Scribe_Values.Look(ref OnlineHudCollapsed, "onlineHudCollapsed", false);
        Scribe_Values.Look(ref ShowReplicaBanner, "showReplicaBanner", true);
        Scribe_Values.Look(ref PinReplicaBanner, "pinReplicaBanner", false);
        Scribe_Values.Look(ref EnableViewportCache, "enableViewportCache", true);
        Scribe_Values.Look(ref EnableMotionPreview, "enableMotionPreview", true);
        Scribe_Values.Look(ref EnableRoutePlayback, "enableRoutePlayback", true);
        Scribe_Values.Look(ref ShowSelectedPaths, "showSelectedPaths", true);
        Scribe_Values.Look(ref ShowWorkProgress, "showWorkProgress", true);
        Scribe_Values.Look(ref ShowReplicaDamageNumbers, "showReplicaDamageNumbers", true);
        Scribe_Values.Look(ref SyncDecorativeWildPlants, "syncDecorativeWildPlants", false);
        Scribe_Values.Look(ref SearchSteamRooms, "searchSteamRooms", true);
        Scribe_Values.Look(ref SearchPublicDirectory, "searchPublicDirectory", true);
        Scribe_Values.Look(ref PublicDirectoryUrl, "publicDirectoryUrl", RimSphere.Protocol.ProtocolConstants.DefaultPublicDirectoryUrl);
        PublicDirectoryUrl ??= string.Empty;
        Scribe_Values.Look(ref ShowPlayerSelections, "showPlayerSelections", true);
        Scribe_Values.Look(ref ShareWorldPointers, "shareWorldPointers", true);
        Scribe_Values.Look(ref ShowChatPopups, "showChatPopups", true);
        Scribe_Values.Look(ref VerboseDiagnosticLogs, "verboseDiagnosticLogs", false);
        Scribe_Values.Look(ref OnlineHudPosX, "onlineHudPosX", -1f);
        Scribe_Values.Look(ref OnlineHudPosY, "onlineHudPosY", -1f);
        Scribe_Collections.Look(ref BlockedCoopPlayers, "blockedCoopPlayers", LookMode.Value);
        BlockedCoopPlayers ??= new List<string>();
        Scribe_Collections.Look(ref PermissionPresets, "permissionPresets", LookMode.Value);
        PermissionPresets ??= new List<string>();
    }

    public void EnsureDefaults()
    {
        SyncSteamDefaults(writeIfChanged: false);
        if (string.IsNullOrWhiteSpace(LastServerAddress))
            LastServerAddress = "127.0.0.1:25670";
    }

    public bool SyncSteamDefaults(bool writeIfChanged = false)
    {
        bool allowSteam = !SteamIdentity.IsCoopLabProfile();
        string steamName = allowSteam ? SteamIdentity.SteamPersonaName : string.Empty;
        string resolved = RimSphere.Transport.PlayerIdentityRules.ResolveDefaultPlayerName(
            PlayerName, CustomPlayerName, steamName, Environment.UserName, allowSteam);
        if (string.Equals(PlayerName, resolved, StringComparison.Ordinal))
            return false;
        PlayerName = resolved;
        if (writeIfChanged) Write();
        return true;
    }

    public void ApplyUserEditedName(string? rawInput)
    {
        string cleaned = RimSphere.Transport.PlayerIdentityRules.SanitizeDisplayName(rawInput);
        bool allowSteam = !SteamIdentity.IsCoopLabProfile();
        string steamName = allowSteam ? SteamIdentity.SteamPersonaName : string.Empty;
        if (cleaned.Length == 0)
        {
            CustomPlayerName = false;
            PlayerName = steamName.Length > 0 ? steamName : RimSphere.Transport.PlayerIdentityRules.OfflineFallbackName;
        }
        else if (steamName.Length > 0 && string.Equals(cleaned, steamName, StringComparison.Ordinal))
        {
            CustomPlayerName = false;
            PlayerName = cleaned;
        }
        else
        {
            CustomPlayerName = true;
            PlayerName = cleaned;
        }
    }

    public bool ResetToSteamName()
    {
        if (!SteamIdentity.TryRead(out _, out string steamName) || steamName.Length == 0)
            return false;
        PlayerName = steamName;
        CustomPlayerName = false;
        Write();
        return true;
    }
}

[DefOf]
public static class RimSphereDefOf
{
    public static WorldObjectDef RimSphere_RemoteSettlement = null!;
    public static WorldObjectDef RimSphere_LiveReplicaParent = null!;
    public static WorldObjectDef RimSphere_TravelMarker = null!;
    public static MapGeneratorDef RimSphere_LiveReplicaMap = null!;
    public static MapGeneratorDef RimSphere_LiveReplicaSpaceMap = null!;
    public static MainButtonDef RimSphere_MainButton = null!;

    static RimSphereDefOf()
    {
        DefOfHelper.EnsureInitializedInCtor(typeof(RimSphereDefOf));
    }
}

public sealed class RimSphereMod : Mod
{
    public const string HarmonyId = "rimsphere.multiplayer";

    public static RimSphereMod Instance { get; private set; } = null!;
    public static RimSphereSettings Settings { get; private set; } = null!;
    public static CompatRegistry Compat { get; private set; } = null!;

    public RimSphereMod(ModContentPack content) : base(content)
    {
        Instance = this;
        Client.Compat.DynamicPortraitCompat.Install();
        Settings = GetSettings<RimSphereSettings>();
        Settings.EnsureDefaults();
        Compat = new CompatRegistry(
            info => Log.Message(info),
            warn => Log.Warning(warn))
        {
            BuildingTransport = new Client.Compat.BuildingSettingsBridge(),
            SyncTransport = new Client.Compat.ModSyncBridge()
        };

        var harmony = new Harmony(HarmonyId);
        PatchAssemblySafely(harmony, typeof(RimSphereMod).Assembly);
        Client.Compat.DiscoveriesCompat.Install(harmony);
        LongEventHandler.ExecuteWhenFinished(Client.Compat.DeityConceptCompat.Install);
        LongEventHandler.ExecuteWhenFinished(() => Client.Compat.ExplicitTimingsForecast.Install(harmony));

        DiscoverExternalCompatModules();
        LongEventHandler.ExecuteWhenFinished(Client.Compat.ModContentIndex.Begin);
        LongEventHandler.ExecuteWhenFinished(() => Settings.SyncSteamDefaults(writeIfChanged: true));
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RimSphereRuntime.DisposeServerAtExit();
        RimSphereLog.Info("CLIENT", $"星环共境 v0.1.9 loaded (RimWorld {VersionControl.CurrentVersionStringWithRev}, Protocol v{RimSphere.Protocol.ProtocolConstants.ProtocolVersion})");
    }

    private static void PatchAssemblySafely(Harmony harmony, System.Reflection.Assembly assembly)
    {
        foreach (Type type in AccessTools.GetTypesFromAssembly(assembly))
        {
            if (type.GetCustomAttributes(typeof(HarmonyPatch), inherit: true).Length == 0)
                continue;
            try
            {
                harmony.CreateClassProcessor(type).Patch();
            }
            catch (Exception ex)
            {
                Log.Warning($"[RimSphere] 补丁类 {type.FullName} 遇到第三方异常已降级逐项修补：{ex.GetBaseException().Message}");
                FallbackPatchMethods(harmony, type);
            }
        }
    }

    private static void FallbackPatchMethods(Harmony harmony, Type type)
    {
        const System.Reflection.BindingFlags bf = System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var targetMethods = type.GetMethod("TargetMethods", bf, null, Type.EmptyTypes, null);
        if (targetMethods == null) return;
        IEnumerable<System.Reflection.MethodBase>? methods;
        try { methods = targetMethods.Invoke(null, null) as IEnumerable<System.Reflection.MethodBase>; }
        catch { return; }
        if (methods == null) return;

        var pre = type.GetMethod("Prefix", bf);
        var post = type.GetMethod("Postfix", bf);
        var trans = type.GetMethod("Transpiler", bf);
        var fin = type.GetMethod("Finalizer", bf);
        foreach (var m in methods)
        {
            if (m == null) continue;
            try
            {
                harmony.Patch(
                    m,
                    prefix: pre != null ? new HarmonyMethod(pre) : null,
                    postfix: post != null ? new HarmonyMethod(post) : null,
                    transpiler: trans != null ? new HarmonyMethod(trans) : null,
                    finalizer: fin != null ? new HarmonyMethod(fin) : null);
            }
            catch (Exception ex)
            {
                Log.Warning($"[RimSphere] 跳过不可修补的第三方方法 {m.DeclaringType?.FullName}.{m.Name}：{ex.GetBaseException().Message}");
            }
        }
    }

    private static void DiscoverExternalCompatModules()
    {
        var activeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in ModsConfig.ActiveModsInLoadOrder)
        {
            if (!string.IsNullOrWhiteSpace(mod.PackageId)) activeIds.Add(mod.PackageId);
            // Workshop and local copies can have a source suffix on the active ID.
            if (!string.IsNullOrWhiteSpace(mod.PackageIdNonUnique)) activeIds.Add(mod.PackageIdNonUnique);
        }

        foreach (Type t in ModuleDiscovery.Find(AppDomain.CurrentDomain.GetAssemblies()))
        {
            try
            {
                if (Activator.CreateInstance(t) is IRimSphereCompatModule module)
                    Compat.TryRegisterModule(module, activeIds.Contains);
            }
            catch (Exception ex)
            {
                Log.Warning($"[RimSphere] Failed to instantiate compat module {t.FullName}: {ex.Message}");
            }
        }
    }

    public override string SettingsCategory() => "RimSphere_ModName".Translate();
    private Vector2 _settingsScroll;
    private float _settingsHeight = 550f;

    // Keep account controls separate from preferences shared across colonies.
    public override void DoSettingsWindowContents(Rect inRect)
    {
        var list = new Listing_Standard();
        var view = new Rect(0, 0, inRect.width - 20f, Math.Max(inRect.height, _settingsHeight));
        Widgets.BeginScrollView(inRect, ref _settingsScroll, view);
        list.Begin(view);
        string prevName = Settings.PlayerName;
        string editedName = list.TextEntryLabeled("RimSphere_PlayerName".Translate() + " ", Settings.PlayerName);
        bool en = !RimText.Chinese;
        if (!string.Equals(editedName, prevName, StringComparison.Ordinal))
        {
            Settings.PlayerName = editedName;
            string currentSteam = SteamIdentity.SteamPersonaName;
            Settings.CustomPlayerName = !string.IsNullOrWhiteSpace(editedName) &&
                !string.Equals(editedName.Trim(), currentSteam, StringComparison.Ordinal);
        }
        if (SteamIdentity.TryRead(out ulong steamId, out string steamName))
        {
            string formattedId = RimSphere.Transport.PlayerIdentityRules.FormatSteamPlayerId(steamId);
            Rect steamRow = list.GetRect(24f);
            bool showReset = steamName.Length > 0 && !string.Equals(Settings.PlayerName, steamName, StringComparison.Ordinal);
            Rect textRect = showReset ? new Rect(steamRow.x, steamRow.y, steamRow.width - 130f, steamRow.height) : steamRow;
            GUI.color = new Color(0.72f, 0.88f, 1f);
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(textRect, (en ? $"Steam detected: {steamName} ({formattedId})" : $"Steam 已识别：{steamName}（{formattedId}）").Truncate(textRect.width));
            Text.Anchor = TextAnchor.UpperLeft;
            GUI.color = Color.white;
            if (showReset && Widgets.ButtonText(new Rect(steamRow.xMax - 124f, steamRow.y, 124f, 22f), en ? "Use Steam name" : "使用 Steam 名称"))
                Settings.ResetToSteamName();
        }
        else if (!SteamIdentity.IsCoopLabProfile())
        {
            GUI.color = new Color(0.75f, 0.78f, 0.82f);
            list.Label(en ? "Steam offline." : "Steam 未登录（离线模式）");
            GUI.color = Color.white;
        }
        Settings.LastServerAddress = list.TextEntryLabeled("RimSphere_ServerAddress".Translate() + " ", Settings.LastServerAddress);
        list.GapLine();
        list.CheckboxLabeled(en ? "Reconnect on load or network interruption" : "读档或网络中断时自动重连（共管保留画面 30 秒）", ref Settings.AutoReconnectOnLoad);
        list.CheckboxLabeled(en ? "Open new colonies for co-op by default" : "新殖民地默认开放共管", ref Settings.AllowCoopJoinDefault);
        list.CheckboxLabeled(en ? "Search public Steam rooms when refreshing" : "刷新服务器列表时也搜索 Steam 公开房间", ref Settings.SearchSteamRooms);
        list.CheckboxLabeled(en ? "Fetch public directory server list when refreshing" : "刷新列表时拉取公网目录服务器", ref Settings.SearchPublicDirectory);
        Settings.PublicDirectoryUrl = list.TextEntryLabeled(en ? "Public directory URL (optional) " : "公网目录地址（可留空） ", Settings.PublicDirectoryUrl ?? string.Empty);
        list.GapLine();
        list.CheckboxLabeled(en ? "Viewport buffering" : "视野缓存", ref Settings.EnableViewportCache);
        list.Label(en ? "Reduce distant movement updates. Disable to update the whole map." : "优先更新镜头内和周围的人物。关闭后，整张地图都会更新。");
        list.CheckboxLabeled(en ? "Fast movement updates" : "人物快速移动同步", ref Settings.EnableMotionPreview);
        list.CheckboxLabeled(en ? "Smooth path movement" : "沿路径平滑移动", ref Settings.EnableRoutePlayback);
        list.CheckboxLabeled(en ? "Show selected pawns’ paths" : "显示选中小人的行走路线", ref Settings.ShowSelectedPaths);
        list.CheckboxLabeled(en ? "Show work progress bars" : "显示工作进度条", ref Settings.ShowWorkProgress);
        list.CheckboxLabeled(en ? "Show damage numbers" : "显示伤害数字", ref Settings.ShowReplicaDamageNumbers);
        list.CheckboxLabeled(en ? "Sync decorative wild plants" : "同步野生装饰草木", ref Settings.SyncDecorativeWildPlants);
        list.GapLine();
        list.CheckboxLabeled(en ? "Show players and bandwidth" : "显示在线玩家和上传下载速度", ref Settings.ShowOnlineHud);
        list.CheckboxLabeled(en ? "Pin the top co-op banner (off = auto-hide to top edge)" : "顶部镜像横条固定显示（关闭则自动向上收起，悬停顶部中间展开）", ref Settings.PinReplicaBanner);
        list.CheckboxLabeled(en ? "Show other players’ selections" : "显示队友的选中框和名字", ref Settings.ShowPlayerSelections);
        list.CheckboxLabeled(en ? "Share world map pointers with other players" : "与同服玩家互相显示世界地图指针", ref Settings.ShareWorldPointers);
        list.CheckboxLabeled(en ? "Show chat notifications" : "收到聊天消息时弹出提示", ref Settings.ShowChatPopups);
        list.CheckboxLabeled(en ? "Verbose network diagnostic logs" : "输出详细联机诊断日志", ref Settings.VerboseDiagnosticLogs);
        _settingsHeight = list.CurHeight + 8f;
        list.End();
        Widgets.EndScrollView();
    }
}
