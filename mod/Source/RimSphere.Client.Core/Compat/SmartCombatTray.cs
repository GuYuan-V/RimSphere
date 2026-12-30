using System.Reflection;
using RimSphere.Protocol;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Compat;

// The native trays read Find.Selector and write to CombatMap directly. Reuse
// their art only. The host reconstructs and checks its own tray on every click.
internal sealed class SmartCombatTray : Gizmo
{
    private const string Stances = "sc:stance:", Arms = "sc:arms:";
    private static readonly string[] Modes = ["Hold", "Charge", "Skirmish", "Hunt"];
    private static readonly Assembly? Mod = AppDomain.CurrentDomain.GetAssemblies()
        .FirstOrDefault(a => a.GetName().Name == "SmartCombat" && a.GetType("SmartCombat.CombatTray") != null);
    private static Type TypeOf(string name) => Mod!.GetType("SmartCombat." + name, true)!;
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static MethodInfo Method(string type, string name, params Type[] parameters) =>
        TypeOf(type).GetMethod(name, Flags, null, parameters, null) ?? throw new MissingMethodException(name);
    private static object? Loadout(string name, Pawn pawn, ThingWithComps? weapon = null) => weapon == null
        ? Method("WeaponLoadouts", name, typeof(Pawn)).Invoke(null, [pawn])
        : Method("WeaponLoadouts", name, typeof(Pawn), typeof(ThingWithComps)).Invoke(null, [pawn, weapon]);

    internal static bool Matches(string key) => key.StartsWith(Stances, StringComparison.Ordinal) ||
        key.StartsWith(Arms, StringComparison.Ordinal);

    private static string Stance(Pawn p)
    {
        var component = p.Map.GetComponent(TypeOf("CombatMap"));
        var state = Method("CombatMap", "Get", typeof(Pawn), typeof(bool)).Invoke(component, [p, false]);
        return state == null ? "Hold" : TypeOf("CombatState").GetField("stance", Flags)!.GetValue(state)!.ToString()!;
    }

    private static string StanceBlocker(Pawn p)
    {
        if (Method("IsekaiDungeonCompat", "AutopilotOwns", typeof(Pawn)).Invoke(null, [p]) is true)
            return "SC_DungeonAutopilotOwns".Translate().ToString();
        if (Method("Integration", "Busy", typeof(Pawn)).Invoke(null, [p]) is true)
            return "SC_ForcedWorkActive".Translate().ToString();
        return string.Empty;
    }

    internal static RemoteGizmoDescriptor? Describe(Pawn p, Gizmo g)
    {
        if (Mod == null || g.GetType().Assembly != Mod ||
            g.GetType().FullName is not ("SmartCombat.CombatTray" or "SmartCombat.WeaponsGizmo")) return null;
        try
        {
            if (!g.Visible || g.Disabled || (RimSphereMod.Compat?.GizmoRules.TryGetValue(g.GetType().Name, out var ok) == true && !ok))
                return null;
            var d = new RemoteGizmoDescriptor { Order = g.Order, Groupable = true };
            if (g.GetType() == TypeOf("CombatTray"))
            {
                if (Method("CombatMap", "Commandable", typeof(Pawn)).Invoke(null, [p]) is not true) return null;
                d.TopRightLabel = Stance(p);
                d.GizmoKey = Stances + d.TopRightLabel;
                d.DisabledReason = StanceBlocker(p);
                foreach (string mode in Modes)
                    d.Choices.Add(new() { Label = mode, TargetId = (int)Enum.Parse(TypeOf("CombatStance"), mode),
                        Disabled = d.DisabledReason.Length != 0 });
            }
            else
            {
                if (Loadout("Eligible", p) is not true || Loadout("Weapons", p) is not List<ThingWithComps> weapons)
                    return null;
                int main = p.equipment.Primary?.thingIDNumber ?? (Loadout("IsUnarmed", p) is true ? 0 : -1);
                d.TopRightLabel = main.ToString();
                d.Choices.Add(new() { Label = "Unarmed", Disabled = Loadout("UnarmedBlocker", p) != null });
                foreach (var item in weapons.Take(RemoteGizmoDescriptor.MaxChoices - 1))
                    if (item.thingIDNumber > 0 && item.def.IsWeapon && !item.Destroyed)
                        d.Choices.Add(new() { Label = item.def.defName, TargetId = item.thingIDNumber,
                            Disabled = Loadout("EquipBlocker", p, item) != null });
                d.GizmoKey = Arms + main + ":" + string.Join(",", d.Choices.Select(x => x.TargetId));
            }
            return d;
        }
        catch (Exception ex)
        {
            Log.WarningOnce($"[RimSphere] SmartCombat 按钮读取失败：{ex.GetBaseException().Message}", 515801);
            return null;
        }
    }

    internal static string? Execute(Pawn pawn, RemoteGizmoDescriptor d, RemoteCommandPacket cmd)
    {
        string error = RimText.Get("战斗状态或可用武器已变化，请重新选择。");
        if (cmd.Kind != RemoteCommandKind.TriggerGizmo || cmd.Label != d.GizmoKey || cmd.PawnIds.Count != 1 ||
            cmd.PawnIds[0] != pawn.thingIDNumber || cmd.ClickedThingIds.Count != 0 || cmd.IntValue <= 0 ||
            cmd.IntValue > d.Choices.Count || d.Disabled || pawn.Dead || pawn.Downed || !pawn.Spawned) return error;
        var choice = d.Choices[cmd.IntValue - 1];
        if (cmd.DefName != choice.Label) return error;
        if (choice.Disabled) return d.DisabledReason.Length > 0 ? d.DisabledReason : error;
        if (d.GizmoKey.StartsWith(Stances, StringComparison.Ordinal))
        {
            string blocker = StanceBlocker(pawn);
            if (blocker.Length > 0) return blocker;
            string mode = Modes[cmd.IntValue - 1];
            Type type = TypeOf("CombatStance");
            Method("CombatMap", "Set", typeof(Pawn), type, typeof(Pawn))
                .Invoke(pawn.Map.GetComponent(TypeOf("CombatMap")), [pawn, Enum.Parse(type, mode), null]);
            return Stance(pawn) == mode ? null : error;
        }
        if (cmd.IntValue == 1) return Loadout("MakeUnarmed", pawn) is true ? null : error;
        var weapon = (Loadout("Weapons", pawn) as List<ThingWithComps>)?.FirstOrDefault(x =>
            x.thingIDNumber == choice.TargetId && x.def.defName == choice.Label && !x.Destroyed);
        if (weapon == null || Loadout("EquipBlocker", pawn, weapon) != null) return error;
        Loadout("Equip", pawn, weapon);
        return pawn.equipment.Primary == weapon ? null : error;
    }

    private readonly RemoteGizmoDescriptor _desc;
    private readonly List<SmartCombatTray> _group = [];
    private readonly Action<int> _send;
    private readonly Pawn _pawn;
    private static int _page, _selectionHash;

    internal SmartCombatTray(Pawn pawn, RemoteGizmoDescriptor desc, Action<int> send)
    {
        _pawn = pawn;
        _desc = desc;
        _send = send;
        _group.Add(this);
        Order = desc.Order;
        alsoClickIfOtherInGroupClicked = false;
    }
    private bool IsStance => _desc.GizmoKey.StartsWith(Stances, StringComparison.Ordinal);
    public override float GetWidth(float maxWidth) => Mathf.Min(75f, maxWidth);
    public override bool GroupsWith(Gizmo other) => other is SmartCombatTray t && IsStance == t.IsStance;
    public override void MergeWith(Gizmo other)
    {
        if (other is SmartCombatTray t && IsStance == t.IsStance && !_group.Any(x => x._pawn == t._pawn)) _group.Add(t);
    }
    public override void ProcessInput(Event ev) { }

    // A visual tile can represent different inventory slots, even for a single pawn.
    // Keep the original host index with its own descriptor through sorting and paging.
    private readonly record struct Owner(SmartCombatTray Tray, int Index)
    {
        internal RemoteMenuOptionDto Choice => Tray._desc.Choices[Index];
        internal bool Active => Tray._desc.TopRightLabel == Choice.TargetId.ToString();
        internal bool CanSwitch => !Active && !Choice.Disabled;
        internal void Switch() => Tray._send(Index);
    }

    private void PickWeapon(List<Owner> owners, ThingDef? def, bool right)
    {
        bool hand = owners[0].Index == 0;
        string label = def?.label ?? owners[0].Choice.Label;
        bool shared = _group.Count > 1 && owners.Count == _group.Count &&
            owners.Select(o => o.Tray).Distinct().Count() == _group.Count;
        bool canAll = shared && owners.All(o => o.Active || o.CanSwitch) && owners.Any(o => o.CanSwitch);
        void SwitchAll()
        {
            if (owners.Any(o => !Find.Selector.IsSelected(o.Tray._pawn))) return;
            foreach (var owner in owners)
                if (owner.CanSwitch) owner.Switch();
        }
        if (!right && canAll) { SwitchAll(); return; }
        if (!right && owners.Count == 1 && owners[0].CanSwitch) { owners[0].Switch(); return; }

        var options = new List<FloatMenuOption>();
        void AddOption(string text, Action? action)
        {
            options.Add(hand ? new FloatMenuOption(text, action, Art.Hand, Color.white)
                : def != null ? new FloatMenuOption(text, action, def) : new FloatMenuOption(text, action));
        }
        if (shared)
        {
            string text = hand ? "SC_WeaponUnarmedAll".Translate().ToString() :
                "SC_WeaponEquipAll".Translate(label).ToString();
            AddOption(text, canAll ? SwitchAll : null);
        }
        foreach (var owner in owners)
        {
            var name = owner.Tray._pawn.LabelShortCap;
            string text = hand ? "SC_WeaponUnarmedPawn".Translate(name).ToString() :
                (owner.Active ? "SC_WeaponEquipped" : "SC_WeaponSwitch").Translate(name, label).ToString();
            if (owners.Count(o => o.Tray == owner.Tray) > 1)
                text += $" ({owners.Count(o => o.Tray == owner.Tray && o.Index <= owner.Index)})";
            AddOption(text, owner.CanSwitch ? owner.Switch : null);
        }
        Find.WindowStack.Add(new FloatMenu(options));
    }

    private void DrawWeapons(Rect rect, float s)
    {
        int hash = 17;
        var slots = new List<Owner>();
        foreach (var tray in _group)
        {
            hash = unchecked(hash * 31 + tray._pawn.thingIDNumber);
            for (int i = 0; i < tray._desc.Choices.Count; i++) slots.Add(new Owner(tray, i));
        }
        if (_selectionHash != hash) { _selectionHash = hash; _page = 0; }
        var tiles = slots.GroupBy(o => (Hand: o.Index == 0, o.Choice.Label))
            .Select(g => (g.Key.Hand, Def: g.Key.Hand ? null : DefDatabase<ThingDef>.GetNamedSilentFail(g.Key.Label),
                Owners: g.ToList()))
            .OrderByDescending(t => t.Hand).ThenByDescending(t => t.Owners.Any(o => o.Active))
            .ThenBy(t => t.Def?.label).ToList();
        int pages = Math.Max(1, (tiles.Count + 3) / 4);
        _page = Mathf.Clamp(_page, 0, pages - 1);
        if (pages > 1 && Mouse.IsOver(rect) && Event.current.type == EventType.ScrollWheel)
        {
            _page = (_page + pages + (Event.current.delta.y > 0 ? 1 : -1)) % pages;
            Event.current.Use();
        }
        for (int i = _page * 4; i < Math.Min(_page * 4 + 4, tiles.Count); i++)
        {
            var (hand, def, owners) = tiles[i];
            var cell = tiles.Count == 1 ? rect.ContractedBy(4) : Cell(rect, s, i);
            int active = owners.Count(o => o.Active);
            Art.Cell(cell, active == _group.Count, active != 0);
            if (hand) GUI.DrawTexture(cell.ContractedBy(2), Art.Hand, ScaleMode.ScaleToFit);
            else if (def != null) Widgets.ThingIcon(cell.ContractedBy(2), def);
            if (Mouse.IsOver(cell))
            {
                string names = string.Join(", ", owners.Select(o => o.Tray._pawn.LabelShort).Distinct());
                string tip = hand ? "SC_WeaponUnarmed".Translate().ToString() + "\n" + "SC_WeaponUnarmedTip".Translate(_page + 1, pages).ToString()
                    : "SC_WeaponTileTip".Translate(def?.label ?? owners[0].Choice.Label, names, _page + 1, pages).ToString();
                TooltipHandler.TipRegion(cell, tip);
                if (Event.current.type == EventType.MouseDown && Event.current.button == 1)
                {
                    Event.current.Use();
                    PickWeapon(owners, def, true);
                    continue;
                }
            }
            if (Widgets.ButtonInvisible(cell)) PickWeapon(owners, def, false);
        }
    }

    private static Rect Cell(Rect rect, float s, int i) =>
        new(rect.x + (4 + i % 2 * 35) * s, rect.y + (4 + i % 4 / 2 * 35) * s, 32 * s, 32 * s);

    public override GizmoResult GizmoOnGUI(Vector2 topLeft, float maxWidth, GizmoRenderParms parms)
    {
        if (Mod == null || _desc.Choices.Count == 0) return default;
        try
        {
            float w = GetWidth(maxWidth), s = w / 75f;
            var rect = new Rect(topLeft.x, topLeft.y, w, w);
            Widgets.DrawBoxSolid(rect, new Color(.055f, .07f, .092f, .98f));
            Art.Load();
            if (!IsStance) { DrawWeapons(rect, s); return default; }
            for (int i = 0; i < Modes.Length; i++)
            {
                string label = Modes[i];
                var cell = Cell(rect, s, i);
                int active = _group.Count(t => t._desc.TopRightLabel == label);
                bool all = active == _group.Count, mixed = active != 0 && !all;
                int mode = (int)Enum.Parse(TypeOf("CombatStance"), label);
                bool clicked = Art.Button(cell, mode, all, mixed);
                string tip = ("SC_" + label).Translate() + "\n" + ("SC_" + label + "Tip").Translate();
                foreach (var t in _group)
                    if (t._desc.DisabledReason.Length > 0) tip += $"\n{t._pawn.LabelShortCap}  {t._desc.DisabledReason}";
                TooltipHandler.TipRegion(cell, tip);
                if (clicked)
                    foreach (var tray in _group)
                        if (i < tray._desc.Choices.Count && !tray._desc.Choices[i].Disabled) tray._send(i);
            }
        }
        catch (Exception e) { Log.WarningOnce($"[RimSphere] SmartCombat 按钮绘制失败：{e.GetBaseException().Message}", 515802); }
        return default;
    }

    private static class Art
    {
        internal static readonly Action Load = Method("CombatTrayArt", "EnsureLoaded").CreateDelegate<Action>();
        internal static readonly Func<Rect, int, bool, bool, bool> Button =
            Method("CombatTrayArt", "Button", typeof(Rect), typeof(int), typeof(bool), typeof(bool))
                .CreateDelegate<Func<Rect, int, bool, bool, bool>>();
        internal static readonly Action<Rect, bool, bool> Cell =
            Method("WeaponsGizmo", "DrawCell", typeof(Rect), typeof(bool), typeof(bool)).CreateDelegate<Action<Rect, bool, bool>>();
        internal static readonly Texture2D Hand = ContentFinder<Texture2D>.Get("UI/SmartCombat/Actions/Unarmed", false) ?? BaseContent.BadTex;
    }
}
