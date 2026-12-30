using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

// These are portrait sources only. They are deliberately absent from MapPawns,
// WorldPawns, the selection/command ID maps, and the map movement simulation.
internal static class TravelPortraits
{
    private sealed class Passenger(TravelGroupDto group, CompactPawnLook look)
    {
        internal TravelGroupDto Group = group;
        internal CompactPawnLook Look = look;
        internal Pawn? Pawn;
    }

    private static readonly Dictionary<int, Passenger> Passengers = new();
    private static readonly Dictionary<Pawn, Passenger> Visible = new(ReferenceEqualityComparer.Instance);
    private static MapSnapshotData? _snapshot;
    private static bool _pending;

    internal static bool HasPassengers => Visible.Count > 0;

    // Share exactly the same appearance table and encoding as the map snapshot.
    internal static CompactPawnLook Capture(Pawn pawn, MapSnapshotData snap, Dictionary<string, ushort> defs)
    {
        var look = new CompactPawnLook
        {
            ThingId = pawn.thingIDNumber,
            KindDefIdx = snap.InternDef(pawn.kindDef?.defName, defs),
            RaceDefIdx = snap.InternDef(pawn.def.defName, defs),
            DisplayName = pawn.LabelShortCap ?? pawn.LabelCap ?? "Pawn",
            Gender = (byte)pawn.gender,
            FactionTag = ReplicaHostSampler.ComputeFactionTag(pawn.Faction),
            LockedToHost = Control.RemoteControlHost.IsPawnLockedToHost(pawn.thingIDNumber),
            WeaponDefIdx = snap.InternDef(pawn.equipment?.Primary?.def.defName, defs),
            DisplayOrder = pawn.playerSettings?.displayOrder ?? 0,
            HairDefIdx = snap.InternDef(pawn.story?.hairDef?.defName, defs),
            HeadTypeDefIdx = snap.InternDef(pawn.story?.headType?.defName, defs),
            BodyTypeDefIdx = snap.InternDef(pawn.story?.bodyType?.defName, defs),
            HairColorRgba = pawn.story != null ? ReplicaHostSampler.ColorToRgba(pawn.story.HairColor) : 0,
            SkinColorRgba = pawn.story != null ? ReplicaHostSampler.ColorToRgba(pawn.story.SkinColor) : 0,
            XenotypeDefIdx = snap.InternDef(pawn.genes?.Xenotype?.defName, defs),
            MoodPercent = pawn.needs?.mood is { } mood
                ? (byte)Math.Clamp((int)(mood.CurLevelPercentage * 100f), 0, 100) : (byte)100
        };
        if (pawn.apparel != null)
            foreach (var app in pawn.apparel.WornApparel)
                look.ApparelDefIdxs.Add(snap.InternDef(app.def.defName, defs));
        return look;
    }

    private static bool Active => _snapshot != null && ReplicaClientManager.ShouldIsolatePureCoopReplica &&
        ReplicaClientManager.CurrentReplica(ReplicaClientManager.ActiveMap) &&
        _snapshot.SettlementKey == ReplicaClientManager.ActiveSettlementKey;

    internal static void Clear()
    {
        bool dirty = Visible.Count > 0;
        Passengers.Clear();
        Visible.Clear();
        _snapshot = null;
        _pending = false;
        if (dirty) MarkDirty();
    }

    private static void MarkDirty()
    {
        if (Find.UIRoot is UIRoot_Play play) play.mapUI?.colonistBar?.MarkColonistsDirty();
    }

    internal static void Apply(TravelStatePacket packet)
    {
        if (string.IsNullOrEmpty(packet.SettlementKey) || packet.SettlementKey != ReplicaClientManager.ActiveSettlementKey)
            return;
        if (_snapshot != null && _snapshot.SettlementKey != packet.SettlementKey) Clear();
        var snap = new MapSnapshotData { SettlementKey = packet.SettlementKey, DefTable = packet.DefTable };
        var seen = new HashSet<int>();
        bool dirty = false;
        foreach (var group in packet.Groups)
        foreach (var look in group.Pawns)
        {
            if (look.ThingId <= 0 || look.FactionTag != 1 || !seen.Add(look.ThingId)) continue;
            if (!Passengers.TryGetValue(look.ThingId, out var entry))
                Passengers.Add(look.ThingId, new Passenger(group, look));
            else
            {
                if (entry.Pawn is { } pawn && pawn.def.defName != snap.ResolveDef(look.RaceDefIdx))
                {
                    dirty |= Visible.Remove(pawn);
                    entry.Pawn = null;
                }
                dirty |= entry.Group.Id != group.Id || entry.Group.Kind != group.Kind ||
                         entry.Look.DisplayOrder != look.DisplayOrder || entry.Look.DisplayName != look.DisplayName;
                entry.Group = group;
                entry.Look = look;
            }
        }
        foreach (var id in Passengers.Keys.Where(id => !seen.Contains(id)).ToArray())
        {
            var pawn = Passengers[id].Pawn;
            Passengers.Remove(id);
            if (pawn == null) continue;
            dirty |= Visible.Remove(pawn);
            // The landing event can be queued behind this packet. Keep the
            // detached instance briefly, without leaving a stale bar entry.
            if (Active && Detached(pawn)) ReplicaFallenColonists.KeepDetached(id, pawn);
        }
        _snapshot = snap;
        _pending = Passengers.Count != 0;
        if (dirty) MarkDirty();
    }

    private static bool Detached(Pawn pawn) =>
        !pawn.Spawned && !pawn.Destroyed && !pawn.Dead && pawn.ParentHolder == null;

    internal static void LeftMap(int id)
    {
        if (Passengers.ContainsKey(id)) _pending = true;
    }

    // Wait for the initial map build. Never generate pawns inside OnGUI, and
    // budget at most one fresh character per frame for a mid-flight join.
    internal static void Tick()
    {
        if (!_pending || !Active) return;
        _pending = false;
        bool generated = false;
        foreach (var (id, entry) in Passengers)
        {
            if (ReplicaClientManager.TryResolveRemoteThing(id, out _) || ReplicaFallenColonists.ContainsPawn(id))
            {
                if (entry.Pawn != null && Visible.Remove(entry.Pawn)) MarkDirty();
                entry.Pawn = null;
                continue;
            }
            try
            {
                if (entry.Pawn == null)
                {
                    var race = _snapshot!.ResolveDef(entry.Look.RaceDefIdx);
                    var pawn = ReplicaFallenColonists.TakePassenger(id, race);
                    if (pawn == null)
                    {
                        if (generated) { _pending = true; continue; }
                        generated = true;
                        pawn = MakePortrait(_snapshot, entry.Look);
                    }
                    if (pawn == null || !Detached(pawn)) continue;
                    entry.Pawn = pawn;
                    Visible[pawn] = entry;
                    MarkDirty();
                }
                if (entry.Pawn.playerSettings != null)
                    entry.Pawn.playerSettings.displayOrder = entry.Look.DisplayOrder;
                if (entry.Pawn.needs?.mood is { } mood)
                    mood.CurLevel = Math.Clamp(entry.Look.MoodPercent / 100f, 0f, 1f);
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 未能恢复在途殖民者头像：{ex.Message}", unchecked(547144 + id));
            }
        }
    }

    private static Pawn? MakePortrait(MapSnapshotData snap, CompactPawnLook look)
    {
        var kind = DefDatabase<PawnKindDef>.GetNamedSilentFail(snap.ResolveDef(look.KindDefIdx));
        if (kind?.race?.race?.Humanlike != true || kind.race.defName != snap.ResolveDef(look.RaceDefIdx)) return null;
        var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(kind, Faction.OfPlayer,
            PawnGenerationContext.NonPlayer, forceGenerateNewPawn: true, canGeneratePawnRelations: false,
            forceNoGear: true, allowAddictions: false, allowFood: false,
            fixedGender: look.Gender is 1 or 2 ? (Gender)look.Gender : null));
        if (pawn == null || !Detached(pawn) || pawn.def != kind.race) return null;
        if (look.DisplayName.Length > 0) pawn.Name = new NameSingle(look.DisplayName);
        pawn.playerSettings ??= new Pawn_PlayerSettings(pawn);
        pawn.playerSettings.displayOrder = look.DisplayOrder;
        ReplicaClientManager.ApplyFallbackPawnAppearance(pawn, snap, look);
        ReplicaClientManager.RestoreReplicaGear(pawn, snap, look, generated: true);
        pawn.Drawer?.renderer?.SetAllGraphicsDirty();
        PortraitsCache.SetDirty(pawn);
        return pawn;
    }

    // A map spawn is the only event allowed to reattach a passenger. Never
    // infer a landing position from a travel packet or a world-map tile.
    internal static Pawn? TakeLanding(MapDeltaEvent ev, out bool locked)
    {
        locked = false;
        if (!ReplicaClientManager.ShouldIsolatePureCoopReplica || ReplicaHostilityFlags.FactionTag(ev.Flags) != 1)
            return null;
        var race = ev.StuffDefName;
        var pawn = ReplicaFallenColonists.TakePassenger(ev.ThingId, race);
        if (Active && Passengers.Remove(ev.ThingId, out var entry))
        {
            if (entry.Pawn != null && Visible.Remove(entry.Pawn)) MarkDirty();
            if (race == _snapshot!.ResolveDef(entry.Look.RaceDefIdx))
            {
                locked = entry.Look.LockedToHost;
                pawn ??= entry.Pawn;
                if (pawn == null)
                {
                    try { pawn = MakePortrait(_snapshot, entry.Look); }
                    catch (Exception ex)
                    {
                        Log.WarningOnce($"[RimSphere] 未能恢复乘客外观：{ex.Message}", 547143);
                    }
                }
            }
        }
        return pawn != null && Detached(pawn) && pawn.def.defName == race && pawn.Faction == Faction.OfPlayer
            ? pawn : null;
    }

    internal static int AppendGroups(List<ColonistBar.Entry> entries, int nextGroup)
    {
        if (Visible.Count == 0 || !Active) return nextGroup;
        // Group indices must be contiguous, even when the entire colony left.
        foreach (var group in Visible.Values.GroupBy(e => (e.Group.Kind, e.Group.Id))
                     .OrderBy(g => g.Key.Kind).ThenBy(g => g.Key.Id))
        {
            int before = entries.Count;
            foreach (var entry in group.OrderBy(e => e.Look.DisplayOrder).ThenBy(e => e.Look.ThingId))
            {
                if (entry.Pawn is not { } pawn || !Detached(pawn) || ReplicaFallenColonists.ContainsPawn(entry.Look.ThingId) ||
                    ReplicaClientManager.TryResolveRemoteThing(entry.Look.ThingId, out _) ||
                    entries.Any(item => ReferenceEquals(item.pawn, pawn))) continue;
                entries.Add(new ColonistBar.Entry(pawn, null, nextGroup));
            }
            if (entries.Count != before) nextGroup++;
        }
        return nextGroup;
    }

    internal static bool DrawStatus(Rect rect, Pawn pawn)
    {
        if (!Visible.TryGetValue(pawn, out var passenger) || !Active) return false;
        if (passenger.Group.Kind == TravelKind.Boarded && passenger.Group.ShuttleDef.Length == 0)
        {
            TooltipHandler.TipRegion(rect, string.Format(RimText.Get("位于「{0}」· 房主切图后自动跟随"), passenger.Group.Label));
            return true;
        }
        string state = passenger.Group.Kind switch
        {
            TravelKind.Boarded => RimText.Get("已登机"),
            TravelKind.Flight => RimText.Get("飞行中"),
            _ => RimText.Get("远行队")
        };
        TooltipHandler.TipRegion(rect, state + RimText.Get(" · 点击定位"));
        return true;
    }

    [HarmonyPatch(typeof(ColonistBarColonistDrawer), nameof(ColonistBarColonistDrawer.HandleClicks))]
    private static class SelectPassenger
    {
        private static bool Prefix(Rect __0, Pawn __1, ref bool __3)
        {
            if (!Visible.TryGetValue(__1, out var passenger) || !Active) return true;
            __3 = false;
            if (!Mouse.IsOver(__0) || Event.current.type is not (EventType.MouseDown or EventType.MouseUp)) return false;
            bool focus = Event.current.button == 0 && Event.current.type == EventType.MouseDown;
            Event.current.Use();
            if (focus) World.TravelSync.Focus(passenger.Group);
            return false;
        }
    }
}
