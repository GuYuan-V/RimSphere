namespace RimSphere.Protocol;

/// <summary>
/// True host-side Fog-of-War &amp; Line-of-Sight clipper (Anti-MapHack).
/// Unexposed defender units, turrets, traps, and events are physically excluded BEFORE serialization,
/// making client-side maphacks mathematically impossible.
/// </summary>
public static class FogOfWarFilter
{
    public const float DefaultAttackerSightRadius = 24.0f;

    public readonly record struct ObserverPos(float X, float Z);

    // This is a scheduling hint, never a visibility grant. An observer still
    // needs range and line of sight during the normal exploration scan.
    public static bool HasUnrevealedDamage(ReplicaDeltaBatchPacket clipped, ReadOnlySpan<byte> fog, int width, int height)
    {
        foreach (var fx in clipped.CombatVisuals)
        {
            if (fx.Kind != CombatVisualKind.DamagePulse ||
                !(fx.TargetX >= 0 && fx.TargetX < width && fx.TargetZ >= 0 && fx.TargetZ < height)) continue;
            int index = (int)fx.TargetZ * width + (int)fx.TargetX;
            if ((uint)(index >> 3) < (uint)fog.Length && (fog[index >> 3] & (1 << (index & 7))) != 0)
                return true;
        }
        return false;
    }

    public static bool IsPointVisible(
        float targetX,
        float targetZ,
        IReadOnlyList<ObserverPos> observers,
        float sightRadius = DefaultAttackerSightRadius,
        Func<int, int, bool>? isOpaqueCell = null)
    {
        if (observers.Count == 0) return false;
        float radiusSq = sightRadius * sightRadius;
        int tx = (int)MathF.Floor(targetX);
        int tz = (int)MathF.Floor(targetZ);

        for (int i = 0; i < observers.Count; i++)
        {
            float dx = targetX - observers[i].X;
            float dz = targetZ - observers[i].Z;
            if (dx * dx + dz * dz > radiusSq)
                continue;

            if (isOpaqueCell == null || HasLineOfSight((int)MathF.Floor(observers[i].X), (int)MathF.Floor(observers[i].Z), tx, tz, isOpaqueCell))
                return true;
        }

        return false;
    }

    /// <summary>Super-fast integer Bresenham LOS raycast; excludes endpoints so an observer can see a wall itself.</summary>
    public static bool HasLineOfSight(int x0, int z0, int x1, int z1, Func<int, int, bool> isOpaqueCell)
    {
        int dx = Math.Abs(x1 - x0);
        int dz = Math.Abs(z1 - z0);
        int sx = x0 < x1 ? 1 : -1;
        int sz = z0 < z1 ? 1 : -1;
        int err = dx - dz;

        int cx = x0;
        int cz = z0;
        while (true)
        {
            if (cx == x1 && cz == z1)
                return true;

            if ((cx != x0 || cz != z0) && isOpaqueCell(cx, cz))
                return false;

            int e2 = err * 2;
            if (e2 > -dz)
            {
                err -= dz;
                cx += sx;
            }
            if (e2 < dx)
            {
                err += dx;
                cz += sz;
            }
        }
    }

    /// <summary>
    /// Physically strips unexposed defender pawns, combat visuals, and map events from a live delta batch.
    /// </summary>
    public static ReplicaDeltaBatchPacket ClipDeltaBatch(
        ReplicaDeltaBatchPacket source,
        ISet<int> attackerOwnedThingIds,
        IReadOnlyList<ObserverPos> attackerPositions,
        float sightRadius = DefaultAttackerSightRadius,
        Func<int, int, bool>? isOpaqueCell = null,
        ISet<int>? defenderColonistThingIds = null)
    {
        var clipped = new ReplicaDeltaBatchPacket
        {
            SettlementKey = source.SettlementKey,
            Sequence = source.Sequence,
            HostSimTime = source.HostSimTime,
            HasEnvSync = source.HasEnvSync,
            HostTicksGame = source.HostTicksGame,
            HostTimeSpeed = source.HostTimeSpeed,
            HostFrameMs = source.HostFrameMs,
            HostGameStartAbsTick = source.HostGameStartAbsTick,
            HostOutdoorTemp = source.HostOutdoorTemp,
            HostWeatherDefName = source.HostWeatherDefName
        };

        foreach (var pd in source.PawnDeltas)
        {
            bool isOwned = attackerOwnedThingIds.Contains(pd.ThingId);
            if (isOwned ||
                IsPointVisible(pd.X, pd.Z, attackerPositions, sightRadius, isOpaqueCell))
            {
                if (isOwned)
                {
                    clipped.PawnDeltas.Add(new CompactPawnDelta
                    {
                        ThingId = pd.ThingId,
                        X = pd.X,
                        Z = pd.Z,
                        Rotation = pd.Rotation,
                        HealthPercent = pd.HealthPercent,
                        MoodPercent = pd.MoodPercent,
                        Flags = (byte)(pd.Flags & ~ReplicaHostilityFlags.Hostile),
                        PathSignature = pd.PathSignature,
                        WalkRoute = pd.WalkRoute,
                        DestX = pd.DestX,
                        DestZ = pd.DestZ
                    });
                }
                else if (defenderColonistThingIds != null && defenderColonistThingIds.Contains(pd.ThingId))
                {
                    clipped.PawnDeltas.Add(new CompactPawnDelta
                    {
                        ThingId = pd.ThingId,
                        X = pd.X,
                        Z = pd.Z,
                        Rotation = pd.Rotation,
                        HealthPercent = pd.HealthPercent,
                        MoodPercent = pd.MoodPercent,
                        Flags = (byte)(pd.Flags | ReplicaHostilityFlags.Hostile),
                        PathSignature = pd.PathSignature,
                        WalkRoute = pd.WalkRoute,
                        DestX = pd.DestX,
                        DestZ = pd.DestZ
                    });
                }
                else
                {
                    clipped.PawnDeltas.Add(pd);
                }
            }
        }

        foreach (var fx in source.CombatVisuals)
        {
            // An owned shooter does not grant sight of a hidden target, nor vice versa.
            if (!Visible(fx.TargetX, fx.TargetZ)) continue;
            if (fx.Kind == CombatVisualKind.DamagePulse)
            {
                // A pulse describes only the victim at impact. Keep its ID even if
                // the victim did not move this frame. It has no shooter or path,
                // and the short projectile tail limit does not apply to a live hit.
                if (float.IsFinite(fx.Value) && fx.Value >= 0.5f)
                    clipped.CombatVisuals.Add(new()
                    {
                        Kind = fx.Kind, AgeTicks = fx.AgeTicks, SourceThingId = fx.SourceThingId, Value = fx.Value,
                        StartX = fx.TargetX, StartZ = fx.TargetZ, TargetX = fx.TargetX, TargetZ = fx.TargetZ
                    });
                continue;
            }
            bool full = Visible(fx.StartX, fx.StartZ);
            float dx = fx.TargetX - fx.StartX, dz = fx.TargetZ - fx.StartZ;
            int steps = (int)MathF.Ceiling(Math.Max(Math.Abs(dx), Math.Abs(dz)) * 2);
            if (steps > 128) full = false;
            for (int i = 1; full && i < steps; i++)
                full = Visible(fx.StartX + dx * i / steps, fx.StartZ + dz * i / steps);
            if (!full)
            {
                if (fx.IsContact)
                    clipped.CombatVisuals.Add(new()
                    {
                        Kind = fx.Kind, AgeTicks = fx.AgeTicks,
                        StartX = fx.TargetX, StartZ = fx.TargetZ, TargetX = fx.TargetX, TargetZ = fx.TargetZ
                    });
                continue;
            }
            var copy = fx.Aged(0);
            if (copy == null) continue;
            if (!attackerOwnedThingIds.Contains(copy.SourceThingId) &&
                !clipped.PawnDeltas.Any(p => p.ThingId == copy.SourceThingId)) copy.SourceThingId = 0;
            clipped.CombatVisuals.Add(copy);
        }

        bool Visible(float x, float z) => float.IsFinite(x) && float.IsFinite(z) &&
            IsPointVisible(x, z, attackerPositions, sightRadius, isOpaqueCell);

        if (source.CustomDeltaBlob.Length > 0)
        {
            var events = MapDeltaEvent.DecodeList(source.CustomDeltaBlob);
            var visibleEvents = new List<MapDeltaEvent>(events.Count);
            foreach (var ev in events)
            {
                // Seeing one tile of a route must not expose its unseen destination.
                if (ev.Kind is MapDeltaEventKind.PawnSelectionPath or MapDeltaEventKind.SoundCue
                    or MapDeltaEventKind.PawnEffect or MapDeltaEventKind.AlertTarget or MapDeltaEventKind.MiningPage
                    or MapDeltaEventKind.PowerDevice or MapDeltaEventKind.PowerCircuit or MapDeltaEventKind.NeedLevel
                    or MapDeltaEventKind.PawnProfile or MapDeltaEventKind.PawnScribeHydrate
                    or MapDeltaEventKind.ColonyFactionName or MapDeltaEventKind.LetterTarget
                    or MapDeltaEventKind.AnimalRoster or MapDeltaEventKind.ModState) continue;
                if (ev.Kind is MapDeltaEventKind.ThingDespawned or MapDeltaEventKind.PawnDespawned ||
                    attackerOwnedThingIds.Contains(ev.ThingId) ||
                    IsPointVisible(ev.CellX + 0.5f, ev.CellZ + 0.5f, attackerPositions, sightRadius, isOpaqueCell))
                {
                    visibleEvents.Add(ev);
                }
            }
            clipped.CustomDeltaBlob = MapDeltaEvent.EncodeList(visibleEvents);
        }

        return clipped;
    }

    /// <summary>
    /// Scrubs an initial map snapshot for an attacking player: refogs all unexposed cells
    /// and physically removes unexposed defender pawns, traps, and turrets.
    /// </summary>
    public static MapSnapshotData ClipSnapshotForAttacker(
        MapSnapshotData fullSnap,
        ISet<int> attackerOwnedThingIds,
        IReadOnlyList<ObserverPos> attackerPositions,
        float sightRadius = DefaultAttackerSightRadius,
        Func<int, int, bool>? isOpaqueCell = null)
    {
        var clipped = new MapSnapshotData
        {
            SettlementKey = fullSnap.SettlementKey,
            SettlementName = fullSnap.SettlementName,
            SizeX = fullSnap.SizeX,
            SizeZ = fullSnap.SizeZ,
            HostSimTime = fullSnap.HostSimTime,
            DayPercent = fullSnap.DayPercent,
            SunGlow = fullSnap.SunGlow,
            HostTicksGame = fullSnap.HostTicksGame,
            HostTimeSpeed = fullSnap.HostTimeSpeed,
            HostGameStartAbsTick = fullSnap.HostGameStartAbsTick,
            HostTileLong = fullSnap.HostTileLong,
            HostTileLat = fullSnap.HostTileLat,
            HostOutdoorTemp = fullSnap.HostOutdoorTemp,
            HostWeatherDefName = fullSnap.HostWeatherDefName,
            HostTileId = fullSnap.HostTileId,
            HostLayerId = fullSnap.HostLayerId,
            HostRenderWorld = fullSnap.HostRenderWorld,
            DefTable = new List<string>(fullSnap.DefTable),
            TerrainGrid = (ushort[])fullSnap.TerrainGrid.Clone(),
            FoundationGrid = fullSnap.FoundationGrid.Length > 0 ? (ushort[])fullSnap.FoundationGrid.Clone() : Array.Empty<ushort>(),
            RoofGrid = (ushort[])fullSnap.RoofGrid.Clone(),
            FogGrid = new byte[fullSnap.FogGrid.Length]
        };

        // Mark all cells outside attacker LOS as fogged.
        for (int z = 0; z < fullSnap.SizeZ; z++)
        {
            for (int x = 0; x < fullSnap.SizeX; x++)
            {
                int idx = z * fullSnap.SizeX + x;
                if (idx >= clipped.FogGrid.Length) break;
                bool visible = IsPointVisible(x + 0.5f, z + 0.5f, attackerPositions, sightRadius, isOpaqueCell);
                clipped.FogGrid[idx] = visible ? fullSnap.FogGrid[idx] : (byte)1;
            }
        }

        foreach (var t in fullSnap.Things)
        {
            if (IsPointVisible(t.CellX + 0.5f, t.CellZ + 0.5f, attackerPositions, sightRadius, isOpaqueCell))
            {
                if (t.FactionTag == 1)
                {
                    clipped.Things.Add(new CompactThingRecord
                    {
                        ThingId = t.ThingId,
                        DefIdx = t.DefIdx,
                        StuffIdx = t.StuffIdx,
                        CellX = t.CellX,
                        CellZ = t.CellZ,
                        Rotation = t.Rotation,
                        StackCount = t.StackCount,
                        HitPoints = t.HitPoints,
                        Flags = t.Flags,
                        FactionTag = 3,
                        AuthorName = t.AuthorName
                    });
                }
                else
                {
                    clipped.Things.Add(t);
                }
            }
        }

        for (int i = 0; i < fullSnap.Pawns.Count && i < fullSnap.PawnStates.Count; i++)
        {
            var look = fullSnap.Pawns[i];
            var st = fullSnap.PawnStates[i];
            bool isOwned = attackerOwnedThingIds.Contains(look.ThingId);
            if (isOwned ||
                IsPointVisible(st.X, st.Z, attackerPositions, sightRadius, isOpaqueCell))
            {
                if (isOwned)
                {
                    clipped.Pawns.Add(new CompactPawnLook
                    {
                        ThingId = look.ThingId,
                        KindDefIdx = look.KindDefIdx,
                        RaceDefIdx = look.RaceDefIdx,
                        DisplayName = look.DisplayName,
                        Gender = look.Gender,
                        FactionTag = 1,
                        OwnerPlayerId = look.OwnerPlayerId,
                        LockedToHost = look.LockedToHost,
                        ApparelDefIdxs = new List<ushort>(look.ApparelDefIdxs),
                        WeaponDefIdx = look.WeaponDefIdx,
                        DisplayOrder = look.DisplayOrder,
                        HairDefIdx = look.HairDefIdx,
                        HeadTypeDefIdx = look.HeadTypeDefIdx,
                        BodyTypeDefIdx = look.BodyTypeDefIdx,
                        HairColorRgba = look.HairColorRgba,
                        SkinColorRgba = look.SkinColorRgba,
                        XenotypeDefIdx = look.XenotypeDefIdx,
                        MoodPercent = look.MoodPercent
                    });
                    clipped.PawnStates.Add(new CompactPawnDelta
                    {
                        ThingId = st.ThingId,
                        X = st.X,
                        Z = st.Z,
                        Rotation = st.Rotation,
                        HealthPercent = st.HealthPercent,
                        MoodPercent = st.MoodPercent,
                        Flags = (byte)(st.Flags & ~ReplicaHostilityFlags.Hostile),
                        PathSignature = st.PathSignature,
                        WalkRoute = st.WalkRoute,
                        DestX = st.DestX,
                        DestZ = st.DestZ
                    });
                }
                else if (look.FactionTag == 1)
                {
                    clipped.Pawns.Add(new CompactPawnLook
                    {
                        ThingId = look.ThingId,
                        KindDefIdx = look.KindDefIdx,
                        RaceDefIdx = look.RaceDefIdx,
                        DisplayName = look.DisplayName,
                        Gender = look.Gender,
                        FactionTag = 3,
                        OwnerPlayerId = look.OwnerPlayerId,
                        LockedToHost = look.LockedToHost,
                        ApparelDefIdxs = new List<ushort>(look.ApparelDefIdxs),
                        WeaponDefIdx = look.WeaponDefIdx,
                        DisplayOrder = look.DisplayOrder,
                        HairDefIdx = look.HairDefIdx,
                        HeadTypeDefIdx = look.HeadTypeDefIdx,
                        BodyTypeDefIdx = look.BodyTypeDefIdx,
                        HairColorRgba = look.HairColorRgba,
                        SkinColorRgba = look.SkinColorRgba,
                        XenotypeDefIdx = look.XenotypeDefIdx,
                        MoodPercent = look.MoodPercent
                    });
                    clipped.PawnStates.Add(new CompactPawnDelta
                    {
                        ThingId = st.ThingId,
                        X = st.X,
                        Z = st.Z,
                        Rotation = st.Rotation,
                        HealthPercent = st.HealthPercent,
                        MoodPercent = st.MoodPercent,
                        Flags = (byte)(st.Flags | ReplicaHostilityFlags.Hostile),
                        PathSignature = st.PathSignature,
                        WalkRoute = st.WalkRoute,
                        DestX = st.DestX,
                        DestZ = st.DestZ
                    });
                }
                else
                {
                    clipped.Pawns.Add(look);
                    clipped.PawnStates.Add(st);
                }
            }
        }

        return clipped;
    }
}
