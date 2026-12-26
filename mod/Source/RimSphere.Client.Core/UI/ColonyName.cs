using RimSphere.Client.Replica;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace RimSphere.Client.UI;

internal static class ColonyName
{
    internal static string Read(Map map) =>
        map.Parent is Settlement home ? Read(home) : DisplayText(map.Parent?.Label);

    internal static string Read(Settlement home)
    {
        if (Current.Game is { } game && !ReplicaClientManager.ShouldIsolatePureCoopReplica &&
            home.Faction != null && home.Faction == Faction.OfPlayer &&
            game.GetComponent<RimSphereGameComponent>()?.PublicColonyName is { } alias &&
            !string.IsNullOrWhiteSpace(alias))
            return DisplayText(alias);
        return OriginalName(home);
    }

    // Settlement.Name is the local game's name. Label supplies the game's
    // default for a new colony before the player has chosen one.
    private static string OriginalName(Settlement home) =>
        DisplayText(string.IsNullOrWhiteSpace(home.Name) ? home.Label : home.Name);

    private static bool Invalid(char c) => char.IsControl(c) || c is '<' or '>';

    private static string DisplayText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "殖民地";
        var text = value.Any(Invalid) ? new string(value.Where(c => !Invalid(c)).ToArray()) : value;
        return string.IsNullOrWhiteSpace(text) ? "殖民地" : text.Trim();
    }

    private static Settlement? EditableHome()
    {
        if (Current.ProgramState != ProgramState.Playing || ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            ReplicaClientManager.IsReplicaMap(Find.CurrentMap)) return null;
        // Match the one player settlement registered for this save.
        return Current.Game?.World?.worldObjects?.Settlements?.FirstOrDefault(
            s => s.Faction != null && s.Faction == Faction.OfPlayer);
    }

    internal static void OpenEditor()
    {
        if (EditableHome() is not { } home || Current.Game?.GetComponent<RimSphereGameComponent>() is not { } state)
        {
            Messages.Message("请先回到自己的殖民地，再修改联机名称。", MessageTypeDefOf.RejectInput, false);
            return;
        }
        if (!Find.WindowStack.IsOpen<Editor>()) Find.WindowStack.Add(new Editor(home, state));
    }

    private sealed class Editor : Window
    {
        private readonly Settlement _home;
        private readonly RimSphereGameComponent _state;
        private string _alias;

        public override Vector2 InitialSize => new(510f, 252f);

        internal Editor(Settlement home, RimSphereGameComponent state)
        {
            _home = home;
            _state = state;
            _alias = state.PublicColonyName ?? "";
            doCloseX = true;
            absorbInputAroundWindow = true;
            forcePause = false;
            closeOnAccept = false;
        }

        public override void DoWindowContents(Rect rect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0, 0, rect.width, 34f), "殖民地的联机名称");
            Text.Font = GameFont.Small;
            Widgets.Label(new Rect(0, 42f, rect.width, 26f), ("游戏原名  " + OriginalName(_home)).Truncate(rect.width));
            _alias = Widgets.TextField(new Rect(0, 76f, rect.width, 32f), _alias);
            Widgets.Label(new Rect(0, 116f, rect.width, 46f), "最多 32 个字，只影响联机显示。留空会跟随游戏里的名称。");
            float y = rect.yMax - 36f;
            if (Widgets.ButtonText(new Rect(0, y, 122f, 36f), "恢复原名")) _alias = "";
            if (Widgets.ButtonText(new Rect(rect.xMax - 214f, y, 102f, 36f), "取消")) Close();
            if (Widgets.ButtonText(new Rect(rect.xMax - 102f, y, 102f, 36f), "确定")) Save();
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
                Messages.Message("名称最多 32 个字，请去掉换行和尖括号。", MessageTypeDefOf.RejectInput, false);
                return;
            }
            _state.PublicColonyName = name;
            RimSphereRuntime.RegisterOrSyncLocalHomeSettlement();
            Close();
        }
    }
}
