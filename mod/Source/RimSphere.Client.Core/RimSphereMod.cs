using HarmonyLib;
using RimSphere.Compat.Api;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client;

public sealed partial class RimSphereSettings : ModSettings
{
    public string PlayerName = string.Empty;
    public string LastServerAddress = "127.0.0.1:25670";
    public string PlayerId = string.Empty;
    public string AuthToken = string.Empty;
    public bool AutoReconnectOnLoad = true;
    public bool AllowCoopJoinDefault = false;
    public bool ShowOnlineHud = true;
    public bool OnlineHudCollapsed = false;
    public bool ShowReplicaBanner = true;
    public bool EnableViewportCache = true;
    public bool EnableMotionPreview = true;
    public bool EnableRoutePlayback = true;
    public bool ShowSelectedPaths = true;
    public bool ShowWorkProgress = true;
    public bool SearchSteamRooms = true;
    public bool ShowPlayerSelections = true;
    public bool ShareWorldPointers = true;
    public bool ShowChatPopups = true;
    public float OnlineHudPosX = -1f;
    public float OnlineHudPosY = -1f;

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref PlayerName, "playerName", string.Empty);
        Scribe_Values.Look(ref LastServerAddress, "lastServerAddress", "127.0.0.1:25670");
        Scribe_Values.Look(ref PlayerId, "playerId", string.Empty);
        Scribe_Values.Look(ref AuthToken, "authToken", string.Empty);
        ExposeAccounts();
        Scribe_Values.Look(ref AutoReconnectOnLoad, "autoReconnectOnLoad", true);
        Scribe_Values.Look(ref AllowCoopJoinDefault, "allowCoopJoinDefault", false);
        Scribe_Values.Look(ref ShowOnlineHud, "showOnlineHud", true);
        Scribe_Values.Look(ref OnlineHudCollapsed, "onlineHudCollapsed", false);
        Scribe_Values.Look(ref ShowReplicaBanner, "showReplicaBanner", true);
        Scribe_Values.Look(ref EnableViewportCache, "enableViewportCache", true);
        Scribe_Values.Look(ref EnableMotionPreview, "enableMotionPreview", true);
        Scribe_Values.Look(ref EnableRoutePlayback, "enableRoutePlayback", true);
        Scribe_Values.Look(ref ShowSelectedPaths, "showSelectedPaths", true);
        Scribe_Values.Look(ref ShowWorkProgress, "showWorkProgress", true);
        Scribe_Values.Look(ref SearchSteamRooms, "searchSteamRooms", true);
        Scribe_Values.Look(ref ShowPlayerSelections, "showPlayerSelections", true);
        Scribe_Values.Look(ref ShareWorldPointers, "shareWorldPointers", true);
        Scribe_Values.Look(ref ShowChatPopups, "showChatPopups", true);
        Scribe_Values.Look(ref OnlineHudPosX, "onlineHudPosX", -1f);
        Scribe_Values.Look(ref OnlineHudPosY, "onlineHudPosY", -1f);
    }

    public void EnsureDefaults()
    {
        if (string.IsNullOrWhiteSpace(PlayerName))
            PlayerName = Environment.UserName ?? "Colonist";
        if (string.IsNullOrWhiteSpace(LastServerAddress))
            LastServerAddress = "127.0.0.1:25670";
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
        Settings = GetSettings<RimSphereSettings>();
        Settings.EnsureDefaults();
        Compat = new CompatRegistry(
            info => Log.Message(info),
            warn => Log.Warning(warn));

        var harmony = new Harmony(HarmonyId);
        harmony.PatchAll(typeof(RimSphereMod).Assembly);
        LongEventHandler.ExecuteWhenFinished(() => Client.Compat.ExplicitTimingsForecast.Install(harmony));

        DiscoverExternalCompatModules();
        LongEventHandler.ExecuteWhenFinished(Client.Compat.ModContentIndex.Begin);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RimSphereRuntime.StopLocalDedicatedServer();
        RimSphereLog.Info("CLIENT", $"星环共境 v6.12 loaded (RimWorld {VersionControl.CurrentVersionStringWithRev}, Protocol v{RimSphere.Protocol.ProtocolConstants.ProtocolVersion})");
    }

    private static void DiscoverExternalCompatModules()
    {
        var activeIds = new HashSet<string>(
            ModsConfig.ActiveModsInLoadOrder.Select(m => m.PackageId.ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);

        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            string? asmName = asm.GetName().Name;
            if (string.IsNullOrEmpty(asmName) || asmName.StartsWith("System") || asmName.StartsWith("Microsoft") || asmName == "Assembly-CSharp")
                continue;

            Type[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch
            {
                continue;
            }

            foreach (Type t in types)
            {
                if (t.IsAbstract || t.IsInterface || !typeof(IRimSphereCompatModule).IsAssignableFrom(t))
                    continue;

                try
                {
                    if (Activator.CreateInstance(t) is IRimSphereCompatModule module)
                        Compat.TryRegisterModule(module, id => activeIds.Contains(id));
                }
                catch (Exception ex)
                {
                    Log.Warning($"[RimSphere] Failed to instantiate compat module {t.FullName}: {ex.Message}");
                }
            }
        }
    }

    public override string SettingsCategory() => "RimSphere_ModName".Translate();
    private Vector2 _settingsScroll;
    private float _settingsHeight = 550f;

    public override void DoSettingsWindowContents(Rect inRect)
    {
        var list = new Listing_Standard();
        var view = new Rect(0, 0, inRect.width - 20f, Math.Max(inRect.height, _settingsHeight));
        Widgets.BeginScrollView(inRect, ref _settingsScroll, view);
        list.Begin(view);
        Settings.PlayerName = list.TextEntryLabeled("RimSphere_PlayerName".Translate() + " ", Settings.PlayerName);
        Settings.LastServerAddress = list.TextEntryLabeled("RimSphere_ServerAddress".Translate() + " ", Settings.LastServerAddress);
        bool en = LanguageDatabase.activeLanguage?.folderName == "English";
        list.GapLine();
        list.CheckboxLabeled(en ? "Reconnect when loading a save" : "读档时自动重连上次服务器", ref Settings.AutoReconnectOnLoad);
        list.CheckboxLabeled(en ? "Open new colonies for co-op by default" : "新殖民地默认开放共管", ref Settings.AllowCoopJoinDefault);
        list.CheckboxLabeled(en ? "Search public Steam rooms when refreshing" : "刷新服务器列表时也搜索 Steam 公开房间", ref Settings.SearchSteamRooms);
        list.GapLine();
        list.CheckboxLabeled(en ? "Viewport buffering" : "视野缓存", ref Settings.EnableViewportCache);
        list.Label(en ? "Reduce distant movement updates. Disable to update the whole map." : "优先更新镜头内和周围的人物。关闭后，整张地图都会更新。");
        list.CheckboxLabeled(en ? "Fast movement updates when joining (reconnect to apply)" : "加入共管时启用人物快传（重连生效）", ref Settings.EnableMotionPreview);
        list.CheckboxLabeled(en ? "Smooth movement along paths (reconnect to apply)" : "沿路径平滑移动，偏离时自动切回坐标（重连生效）", ref Settings.EnableRoutePlayback);
        list.CheckboxLabeled(en ? "Show selected pawns’ paths" : "显示选中小人的行走路线", ref Settings.ShowSelectedPaths);
        list.CheckboxLabeled(en ? "Show work progress bars" : "显示共管地图上的工作进度条", ref Settings.ShowWorkProgress);
        list.GapLine();
        list.CheckboxLabeled(en ? "Show players and bandwidth" : "显示在线玩家和上传下载速度", ref Settings.ShowOnlineHud);
        list.CheckboxLabeled(en ? "Show the co-op banner" : "显示共管地图顶部横条", ref Settings.ShowReplicaBanner);
        list.CheckboxLabeled(en ? "Show other players’ selections" : "显示队友的选中框和名字", ref Settings.ShowPlayerSelections);
        list.CheckboxLabeled(en ? "Share world map pointers with other players" : "与同服玩家互相显示世界地图指针", ref Settings.ShareWorldPointers);
        list.CheckboxLabeled(en ? "Show chat notifications" : "收到聊天消息时弹出提示", ref Settings.ShowChatPopups);
        _settingsHeight = list.CurHeight + 8f;
        list.End();
        Widgets.EndScrollView();
    }
}
