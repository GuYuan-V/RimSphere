using System.Runtime.CompilerServices;
using System.Text;
using RimSphere.Client.Control;
using RimSphere.Client.Replica;
using RimSphere.Compat.Api;
using RimSphere.Protocol;
using RimSphere.Transport;
using RimWorld;
using Verse;

namespace RimSphere.Client.Compat;

internal sealed class ModSyncBridge : ISyncTransport
{
    private static readonly ConditionalWeakTable<Map, Session> Sessions = new();
    private static CompatRegistry Registry => RimSphereMod.Compat;

    public bool Supports(Type t) => !t.ContainsGenericParameters && (typeof(Thing).IsAssignableFrom(t) ||
        t == typeof(Map) || (!t.IsAbstract && (t.IsSubclassOf(typeof(MapComponent)) || t.IsSubclassOf(typeof(ThingComp)))));

    public bool CanRequest => UnityData.IsInMainThread && !ReplicaFieldSync.Restoring;

    // Resolve in both directions with the same category rules. Never allow
    // foreign pawns, carried items, fogged cells or inactive replica maps.
    private static ModTarget Kind(Map map, Thing t)
    {
        if (!t.Spawned || t.Destroyed || t.Map != map || t.thingIDNumber <= 0 || t.def == null ||
            t.Position.Fogged(map)) return 0;
        return t switch
        {
            Pawn p when p.Faction == Faction.OfPlayer || p.IsPrisonerOfColony || p.IsSlaveOfColony => ModTarget.Pawn,
            Building b when b.Faction == Faction.OfPlayer => ModTarget.Building,
            Plant p when p.Faction == null || p.Faction == Faction.OfPlayer => ModTarget.Plant,
            _ when (t.Faction == null || t.Faction == Faction.OfPlayer) && ReplicaItemSync.Eligible(t) => ModTarget.Item,
            _ => 0
        };
    }

    private static (Map? Map, Thing? Thing) Root(object target) => target switch
    {
        Map m => (m, null),
        MapComponent c => (c.map, null),
        Thing t => (t.Map, t),
        ThingComp c when c.parent != null => (c.parent.Map, c.parent),
        _ => default
    };

    // Count only matching components. A client-only MapComponent added by a
    // UI mod must not shift the numbering of unrelated gameplay components.
    private static int Slot<T>(IReadOnlyList<T> list, object target, SyncChannel channel) where T : class
    {
        int slot = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (!channel.TargetType.IsInstanceOfType(list[i])) continue;
            slot++;
            if (ReferenceEquals(list[i], target)) return slot;
        }
        return -1;
    }

    private static int Slot(Map map, Thing? thing, object target, SyncChannel channel)
    {
        if (ReferenceEquals(target, thing) || ReferenceEquals(target, map)) return 0;
        if (thing == null) return Slot(map.components, target, channel);
        return thing is ThingWithComps owner ? Slot(owner.AllComps, target, channel) : -1;
    }

    private static object? At<T>(IReadOnlyList<T> list, int slot, SyncChannel channel) where T : class
    {
        for (int i = 0; i < list.Count; i++)
            if (channel.TargetType.IsInstanceOfType(list[i]) && --slot == 0) return list[i];
        return null;
    }

    private static object? Resolve(Map map, Thing? thing, ModTarget kind, string def, int slot, SyncChannel channel)
    {
        if (kind == ModTarget.Map)
        {
            if (thing != null || def != "Map") return null;
            return slot == 0 ? map : At(map.components, slot, channel) is MapComponent c && c.map == map ? c : null;
        }
        if (thing == null || Kind(map, thing) != kind || thing.def.defName != def) return null;
        if (slot == 0) return thing;
        return thing is ThingWithComps owner && At(owner.AllComps, slot, channel) is ThingComp comp &&
            comp.parent == owner ? comp : null;
    }

    public bool Request(SyncChannel channel, object target, string value)
    {
        var (map, thing) = Root(target);
        if (!CanRequest || map is not { Disposed: false } || map != Find.CurrentMap ||
            !ReferenceEquals(Registry.Channel(channel.Schema), channel)) return false;
        var kind = thing == null ? ModTarget.Map : Kind(map, thing);
        int slot = Slot(map, thing, target, channel);
        if (kind == 0 || (uint)slot > ushort.MaxValue) return false;
        if (ReplicaClientManager.IsReplicaMap(map))
        {
            int id = 0;
            if (!RimSphereRuntime.IsConnected || !ReplicaClientManager.CurrentReplica(map) ||
                !ModSync.Allowed(ReplicaClientManager.CurrentPermissions, kind) ||
                (thing != null && !ReplicaClientManager.TryGetRemoteId(thing, out id))) return false;
            var cmd = ModSync.Command(ReplicaClientManager.ActiveSettlementKey, kind, id, thing?.def.defName ?? "Map",
                slot, channel.Schema, value);
            return ModSync.Valid(cmd) && RimSphereRuntime.Transport.Send(cmd);
        }
        if (!channel.TryExecute(target, value)) return false;
        if (RimSphereRuntime.IsConnected)
        {
            Sessions.GetOrCreateValue(map).Prioritize(channel, target);
            ReplicaHostSampler.RequestPanelRefresh(map);
        }
        return true;
    }

    private static readonly Dictionary<string, ulong> GlobalHashes = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, ulong> PendingGlobalHashes = new(StringComparer.Ordinal);
    private static float _nextGlobalCheckAt;

    internal static void ForceRefreshGlobals()
    {
        GlobalHashes.Clear();
        PendingGlobalHashes.Clear();
        _nextGlobalCheckAt = 0f;
    }

    internal static void ConfirmGlobalsWritten(List<string>? writtenSchemas)
    {
        if (PendingGlobalHashes.Count == 0) return;
        if (writtenSchemas != null)
        {
            for (int i = 0; i < writtenSchemas.Count; i++)
            {
                string key = writtenSchemas[i];
                if (PendingGlobalHashes.Remove(key, out ulong hash))
                    GlobalHashes[key] = hash;
            }
        }
        // Any remaining schema in PendingGlobalHashes was dropped by the frame budget; retry on next capture.
        if (PendingGlobalHashes.Count > 0)
            _nextGlobalCheckAt = 0f;
        PendingGlobalHashes.Clear();
    }

    public bool RequestGlobal(SyncChannel channel, string value)
    {
        if (!CanRequest || !channel.IsGlobal || !ReferenceEquals(Registry.Channel(channel.Schema), channel))
            return false;
        var map = Find.CurrentMap;
        if (map != null && ReplicaClientManager.IsReplicaMap(map))
        {
            if (!RimSphereRuntime.IsConnected || !ReplicaClientManager.CurrentReplica(map) ||
                !ModSync.Allowed(ReplicaClientManager.CurrentPermissions, ModTarget.Global))
                return false;
            var cmd = ModSync.Command(ReplicaClientManager.ActiveSettlementKey, ModTarget.Global, 0, "Global", 0,
                channel.Schema, value);
            return ModSync.Valid(cmd) && RimSphereRuntime.Transport.Send(cmd);
        }
        if (!channel.TryExecuteGlobal(value)) return false;
        if (RimSphereRuntime.IsConnected && map != null)
        {
            GlobalHashes.Remove(channel.Schema);
            ReplicaHostSampler.RequestPanelRefresh(map);
        }
        return true;
    }

    internal static List<ReplicaGlobalModEntry>? CaptureGlobals(bool initial)
    {
        if (ReplicaClientManager.ShouldIsolatePureCoopReplica) return null;
        float now = UnityEngine.Time.realtimeSinceStartup;
        if (!initial && now < _nextGlobalCheckAt) return null;
        _nextGlobalCheckAt = now + 2.0f;

        List<ReplicaGlobalModEntry>? list = null;
        foreach (var ch in Registry.Channels)
        {
            if (!ch.IsGlobal || !ch.CanRead) continue;
            if (!ch.TryReadGlobal(out string json) || string.IsNullOrEmpty(json)) continue;
            ulong hash = Fnv1a(json);
            if (!initial && GlobalHashes.TryGetValue(ch.Schema, out ulong prev) && prev == hash) continue;
            PendingGlobalHashes[ch.Schema] = hash;
            if (initial) GlobalHashes[ch.Schema] = hash;
            list ??= [];
            list.Add(new ReplicaGlobalModEntry(ch.Schema, json));
            if (list.Count >= ReplicaColonyExtras.MaxGlobalModEntries) break;
        }
        return list;
    }

    internal static void RestoreGlobals(List<ReplicaGlobalModEntry>? entries)
    {
        if (entries == null || entries.Count == 0 || !ReplicaClientManager.ShouldIsolatePureCoopReplica) return;
        foreach (var e in entries)
        {
            if (Registry.Channel(e.Schema) is { IsGlobal: true, CanRead: true } ch)
                ch.TryApplyGlobal(e.JsonPayload);
        }
    }

    internal static void ClearGlobals()
    {
        GlobalHashes.Clear();
        PendingGlobalHashes.Clear();
        _nextGlobalCheckAt = 0f;
    }

    private static ulong Fnv1a(string text)
    {
        ulong h = 14695981039346656037UL;
        for (int i = 0; i < text.Length; i++)
        {
            h ^= text[i];
            h *= 1099511628211UL;
        }
        return h;
    }

    internal static string? Execute(Map map, RemoteCommandPacket cmd)
    {
        var kind = (ModTarget)cmd.Rotation;
        if (!UnityData.IsInMainThread || !ModSync.Valid(cmd) || map.Disposed || ReplicaClientManager.IsReplicaMap(map) ||
            !UI.CoopAccess.TryGetMemberPermissions(cmd.SenderPlayerId, cmd.SettlementKey, out var rights) ||
            !ModSync.Allowed(rights, kind)) return RimText.Get("共管权限已变更或模组指令无效。");
        var session = Sessions.GetOrCreateValue(map);
        if (!session.Limit.TryConsume()) return RimText.Get("模组操作过于频繁，请稍后重试。");
        if (Registry.Channel(cmd.StuffDefName) is not { CanWrite: true } channel)
            return RimText.Get("找不到可写入的同步通道，请核对双方的模组版本。");
        if (kind == ModTarget.Global)
        {
            if (!channel.IsGlobal || !channel.TryExecuteGlobal(cmd.Label))
                return RimText.Get("房主拒绝了全局模组操作。");
            GlobalHashes.Remove(channel.Schema);
            ReplicaHostSampler.RequestPanelRefresh(map);
            return null;
        }
        int id = cmd.ClickedThingIds[0];
        if (kind == ModTarget.Pawn && RemoteControlHost.IsPawnLockedToHost(id)) return RimText.Get("目标已被房主锁定。");
        Thing? thing = kind switch
        {
            ModTarget.Pawn => map.mapPawns.AllPawnsSpawned.FirstOrDefault(t => t.thingIDNumber == id),
            ModTarget.Building => map.listerBuildings.allBuildingsColonist.FirstOrDefault(t => t.thingIDNumber == id),
            ModTarget.Plant => map.listerThings.ThingsInGroup(ThingRequestGroup.Plant).FirstOrDefault(t => t.thingIDNumber == id),
            ModTarget.Item => map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver).FirstOrDefault(t => t.thingIDNumber == id),
            _ => null
        };
        var target = Resolve(map, thing, kind, cmd.DefName, cmd.IntValue, channel);
        if (target == null || !channel.TryExecute(target, cmd.Label)) return RimText.Get("模组目标已变更或房主拒绝了操作。");
        session.Prioritize(channel, target);
        return null;
    }

    internal static void Restore(Map map, MapDeltaEvent ev)
    {
        if (!UnityData.IsInMainThread || !ModSync.Valid(ev) || !ReplicaClientManager.CurrentReplica(map) ||
            Registry.Channel(ev.StuffDefName) is not { CanRead: true } channel) return;
        Thing? thing = null;
        if (ev.ThingId != 0 && !ReplicaClientManager.TryResolveRemoteThing(ev.ThingId, out thing)) return;
        var target = Resolve(map, thing, (ModTarget)ev.Rotation, ev.DefName, ev.IntValue, channel);
        if (target != null) channel.TryApply(target, ev.Label);
    }

    // A sparse setting on a single plant in a forest should not wait for an
    // entire polling cycle when a viewer opens that plant's UI. The packet
    // only supplies lookup hints. Resolve against the real cell and host ID.
    internal static void OnSelection(Map map, CoopSelectionPacket packet)
    {
        if (!Registry.HasMirrors || packet.Targets.Count == 0 || ReplicaClientManager.IsReplicaMap(map)) return;
        var session = Sessions.GetOrCreateValue(map);
        foreach (var selection in packet.Targets)
        {
            if (selection.Kind != SelectionKind.Thing || selection.ThingId <= 0) continue;
            var cell = new IntVec3(selection.X, 0, selection.Z);
            if (!cell.InBounds(map)) continue;
            var thing = cell.GetThingList(map).FirstOrDefault(t => t.thingIDNumber == selection.ThingId);
            if (thing == null || Kind(map, thing) == 0) continue;
            session.Inspect(thing);
            if (thing is ThingWithComps owner)
                foreach (var comp in owner.AllComps)
                    if (comp?.parent == thing) session.Inspect(comp);
        }
    }

    internal static void Capture(Map map, List<MapDeltaEvent> events)
    {
        if (!Registry.HasMirrors || map.Disposed || ReplicaClientManager.IsReplicaMap(map)) return;
        Sessions.GetOrCreateValue(map).Capture(map, events);
    }

    private sealed class Session
    {
        internal readonly TokenBucketRateLimiter Limit = new(24, 48);
        private readonly SyncHistory _history = new();
        private readonly SyncPage _map = new(), _pawns = new(), _buildings = new(), _items = new(), _plants = new();
        private readonly Queue<(SyncChannel Channel, System.WeakReference<object> Target)> _priority = [];
        private Map[]? _single;

        internal void Inspect(object target)
        {
            // Reserve at least half of the queue for explicit writes.
            foreach (var channel in Registry.ReadersFor(target.GetType()))
            {
                if (_priority.Count >= 12) break;
                Prioritize(channel, target);
            }
        }

        internal void Prioritize(SyncChannel channel, object target)
        {
            if (channel.CanRead && _priority.Count < 24) _priority.Enqueue((channel, new(target)));
        }

        // Collect changed values from registered mod channels.
        internal void Capture(Map map, List<MapDeltaEvent> events)
        {
            long now = Environment.TickCount64;
            int Emit(Thing? thing, object target, SyncChannel channel, string value)
            {
                var kind = thing == null ? ModTarget.Map : Kind(map, thing);
                if (kind == 0) return 0;
                int slot = Slot(map, thing, target, channel);
                if ((uint)slot > ushort.MaxValue) return 0;
                var ev = ModSync.State(kind, thing?.thingIDNumber ?? 0, thing?.def.defName ?? "Map", slot, channel.Schema, value);
                if (!ModSync.Valid(ev) || !_history.ShouldSend(target, channel, value, now)) return 0;
                events.Add(ev);
                return 96 + Encoding.UTF8.GetByteCount(ev.DefName) + Encoding.UTF8.GetByteCount(value);
            }

            int urgent = 3072;
            while (urgent > 0 && _priority.TryDequeue(out var entry))
            {
                if (!entry.Target.TryGetTarget(out var target)) continue;
                var (owner, root) = Root(target);
                if (owner == map && entry.Channel.TryRead(target, out var value))
                    urgent -= Emit(root, target, entry.Channel, value);
            }

            bool mapComponents = false, comps = false, pawns = false, buildings = false, items = false, plants = false;
            foreach (var channel in Registry.Channels)
            {
                if (!channel.CanRead) continue;
                var type = channel.TargetType;
                if (typeof(MapComponent).IsAssignableFrom(type)) mapComponents = true;
                else if (typeof(ThingComp).IsAssignableFrom(type)) comps = true;
                else if (typeof(Pawn).IsAssignableFrom(type)) pawns = true;
                else if (typeof(Building).IsAssignableFrom(type)) buildings = true;
                else if (typeof(Plant).IsAssignableFrom(type)) plants = true;
                else if (typeof(Thing).IsAssignableFrom(type))
                {
                    items = true;
                    pawns |= type.IsAssignableFrom(typeof(Pawn));
                    buildings |= type.IsAssignableFrom(typeof(Building));
                    plants |= type.IsAssignableFrom(typeof(Plant));
                }
            }

            // Independent budgets keep huge stacks of items and plants from
            // delaying pets and buildings. Each category resumes mid-object.
            int Slots(Thing t) => Kind(map, t) == 0 ? 0 : comps && t is ThingWithComps owner ? 1 + owner.AllComps.Count : 1;
            static object? Target(Thing t, int i) => i == 0 ? t :
                ((ThingWithComps)t).AllComps[i - 1] is { } c && c.parent == t ? c : null;
            if (mapComponents || Registry.ReadersFor(typeof(Map)).Length != 0)
                _map.Visit(Registry, _single ??= [map], 1, 32, 12, 3072,
                    m => mapComponents ? m.components.Count + 1 : 1,
                    static (m, i) => i == 0 ? m : m.components[i - 1] is { } c && c.map == m ? c : null,
                    (_, obj, ch, val) => Emit(null, obj, ch, val));
            if (comps || pawns)
                _pawns.Visit(Registry, map.mapPawns.AllPawnsSpawned, 192, 64, 24, 5120, Slots, Target, Emit);
            if (comps || buildings)
                _buildings.Visit(Registry, map.listerBuildings.allBuildingsColonist, 384, 64, 20, 4096, Slots, Target, Emit);
            if (comps || items)
                _items.Visit(Registry, map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver),
                    384, 128, 16, 2048, Slots, Target, Emit);
            if (comps || plants)
                _plants.Visit(Registry, map.listerThings.ThingsInGroup(ThingRequestGroup.Plant),
                    512, 256, 16, 2048, Slots, Target, Emit);
        }
    }
}
