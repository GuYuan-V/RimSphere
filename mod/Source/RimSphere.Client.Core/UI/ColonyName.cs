using RimSphere.Client.Replica;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimSphere.Client.UI;

internal static class ColonyName
{
    internal static Map? FindLocalHomeMap()
    {
        if (Current.ProgramState != ProgramState.Playing || ReplicaClientManager.ShouldIsolatePureCoopReplica)
            return null;
        if (Find.CurrentMap is { Disposed: false } curHome &&
            !ReplicaClientManager.IsReplicaMap(curHome) && curHome.IsPlayerHome)
            return curHome;
        if (Find.Maps?.FirstOrDefault(m => m is { Disposed: false } && !ReplicaClientManager.IsReplicaMap(m) && m.IsPlayerHome) is { } homeMap)
            return homeMap;
        if (Find.CurrentMap is { Disposed: false } cur &&
            !ReplicaClientManager.IsReplicaMap(cur) &&
            (cur.Parent?.Faction == Faction.OfPlayer || cur.mapPawns?.FreeColonistsSpawnedCount > 0))
            return cur;
        return Find.Maps?.FirstOrDefault(m => m is { Disposed: false } && !ReplicaClientManager.IsReplicaMap(m) &&
            (m.Parent?.Faction == Faction.OfPlayer || m.mapPawns?.FreeColonistsSpawnedCount > 0));
    }

    internal static Map? FindActiveStreamMap()
    {
        if (Current.ProgramState != ProgramState.Playing || ReplicaClientManager.ShouldIsolatePureCoopReplica)
            return null;
        if (Find.CurrentMap is { Disposed: false } cur &&
            !ReplicaClientManager.IsReplicaMap(cur) &&
            (cur.IsPlayerHome || cur.Parent?.Faction == Faction.OfPlayer || cur.mapPawns?.FreeColonistsSpawnedCount > 0))
            return cur;
        return FindLocalHomeMap();
    }

    internal static Settlement? FindLocalHomeSettlement()
    {
        if (FindLocalHomeMap()?.Parent is Settlement active && active.Faction == Faction.OfPlayer)
            return active;
        if (Find.Maps?.FirstOrDefault(m => m is { Disposed: false } && !ReplicaClientManager.IsReplicaMap(m) &&
                m.IsPlayerHome && m.Parent is Settlement s && s.Faction == Faction.OfPlayer)?.Parent is Settlement homeMapSettlement)
            return homeMapSettlement;
        return Current.Game?.World?.worldObjects?.Settlements?.FirstOrDefault(
            s => s.Faction != null && s.Faction == Faction.OfPlayer);
    }

    internal static MapParent? FindLocalHomeParent() =>
        FindLocalHomeMap()?.Parent ?? FindLocalHomeSettlement();

    internal static string Read(Map map) => Read(map.Parent, map);

    internal static string Read(Settlement home) => Read(home, home.Map);

    internal static string Read(MapParent? parent, Map? map = null)
    {
        if (Current.Game is { } game && !ReplicaClientManager.ShouldIsolatePureCoopReplica &&
            (parent?.Faction == Faction.OfPlayer || map?.IsPlayerHome == true) &&
            game.GetComponent<RimSphereGameComponent>()?.PublicColonyName is { } alias &&
            !string.IsNullOrWhiteSpace(alias))
            return DisplayText(alias);
        return OriginalName(map, parent);
    }

    // Settlement.Name is the local game's name. Label/Faction.Name supply the
    // default for a new colony before the player has chosen one.
    private static string OriginalName(Settlement home)
    {
        if (!string.IsNullOrWhiteSpace(home.Name)) return DisplayText(home.Name);
        if (!string.IsNullOrWhiteSpace(home.Faction?.Name)) return DisplayText(home.Faction.Name);
        return DisplayText(home.Label);
    }

    private static string OriginalName(Map? map, MapParent? parent)
    {
        if (parent is Settlement s) return OriginalName(s);
        if (ModsConfig.OdysseyActive && map != null &&
            GravshipUtility.TryGetNameOfGravshipOnMap(map, out string shipName) &&
            !string.IsNullOrWhiteSpace(shipName))
            return DisplayText(shipName);
        if (!string.IsNullOrWhiteSpace(Faction.OfPlayer?.Name))
            return DisplayText(Faction.OfPlayer.Name);
        return DisplayText(parent?.Label);
    }

    private static bool Invalid(char c) => char.IsControl(c) || c is '<' or '>';

    private static string DisplayText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return RimText.Get("殖民地");
        var text = value.Any(Invalid) ? new string(value.Where(c => !Invalid(c)).ToArray()) : value;
        return string.IsNullOrWhiteSpace(text) ? RimText.Get("殖民地") : text.Trim();
    }

    private static MapParent? EditableHome()
    {
        if (Current.ProgramState != ProgramState.Playing || ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            ReplicaClientManager.IsReplicaMap(Find.CurrentMap)) return null;
        return FindLocalHomeParent();
    }

    internal static void OpenEditor()
    {
        if (EditableHome() is not { } home || Current.Game?.GetComponent<RimSphereGameComponent>() is not { } state)
        {
            Messages.Message(RimText.Get("请先回到自己的殖民地，再修改联机名称。"), MessageTypeDefOf.RejectInput, false);
            return;
        }
        if (!Find.WindowStack.IsOpen<Editor>()) Find.WindowStack.Add(new Editor(home, FindLocalHomeMap(), state));
    }

    private sealed class Editor : Window
    {
        private readonly MapParent _home;
        private readonly Map? _map;
        private readonly RimSphereGameComponent _state;
        private readonly string _original;
        private string _alias;

        public override Vector2 InitialSize => new(510f, 252f);

        internal Editor(MapParent home, Map? map, RimSphereGameComponent state)
        {
            _home = home;
            _map = map;
            _state = state;
            _original = OriginalName(map, home);
            _alias = string.IsNullOrWhiteSpace(state.PublicColonyName) ? _original : state.PublicColonyName;
            doCloseX = true;
            absorbInputAroundWindow = true;
            forcePause = false;
            closeOnAccept = false;
        }

        public override void DoWindowContents(Rect rect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0, 0, rect.width, 34f), RimText.Get("殖民地的联机名称"));
            Text.Font = GameFont.Small;
            Widgets.Label(new Rect(0, 42f, rect.width, 26f), (RimText.Get("游戏原名  ") + _original).Truncate(rect.width));
            _alias = Widgets.TextField(new Rect(0, 76f, rect.width, 32f), _alias);
            Widgets.Label(new Rect(0, 116f, rect.width, 46f), RimText.Get("最多 32 个字，只影响联机显示。留空或与原名相同会跟随游戏里的名称。"));
            float y = rect.yMax - 36f;
            if (Widgets.ButtonText(new Rect(0, y, 122f, 36f), RimText.Get("恢复原名"))) _alias = _original;
            if (Widgets.ButtonText(new Rect(rect.xMax - 214f, y, 102f, 36f), RimText.Get("取消"))) Close();
            if (Widgets.ButtonText(new Rect(rect.xMax - 102f, y, 102f, 36f), RimText.Get("确定"))) Save();
        }

        public override void OnAcceptKeyPressed() => Save();

        private void Save()
        {
            if (EditableHome() != _home || Current.Game?.GetComponent<RimSphereGameComponent>() != _state)
            {
                Close();
                return;
            }
            string name = _alias.Trim();
            if (name.Length > 32 || name.Any(Invalid))
            {
                Messages.Message(RimText.Get("名称最多 32 个字，请去掉换行和尖括号。"), MessageTypeDefOf.RejectInput, false);
                return;
            }
            _state.PublicColonyName = string.Equals(name, _original, StringComparison.Ordinal) ? "" : name;
            RimSphereRuntime.RegisterOrSyncLocalHomeSettlement();
            Close();
        }
    }
}
