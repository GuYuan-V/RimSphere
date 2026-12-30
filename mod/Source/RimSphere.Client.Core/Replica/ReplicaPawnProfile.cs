using HarmonyLib;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

internal static partial class ReplicaPawnSync
{
    // Defs and primitive fields only. Neither the viewer nor a relay deserializes
    // an arbitrary pawn graph for each visitor, wound or equipment change.
    private static void CaptureProfile(Pawn p, ReplicaPawnDetails row, bool visitor)
    {
        try
        {
            bool identity = visitor && p.RaceProps.Humanlike;
            var coded = Held(p).Where(i => CompBiocodable.IsBiocoded(i.Thing)).Take(64).ToList();
            bool hasMeta = p.Faction != null || p.RaceProps.Humanlike || p.IsPrisonerOfColony || p.Name != null || p.RaceProps.Animal;
            if (!identity && !hasMeta && coded.Count == 0 && row.Conditions.Count == 0 && !Held(p).Any(i => i.Thing.TryGetComp<CompBiocodable>() != null)) return;
            using var w = new BinaryPackWriter();
            w.WriteByte(1);
            w.WriteBool(identity);
            if (identity)
            {
                w.WriteString(p.Name?.ToStringFull ?? "");
                w.WriteByte((byte)p.gender);
                w.WriteString(p.genes?.Xenotype?.defName ?? "");
                w.WriteVarInt64(p.ageTracker.AgeBiologicalTicks / 60000);
                w.WriteVarInt64(p.ageTracker.BirthAbsTicks);
                w.WriteByte(Percent(p.needs?.food));
                w.WriteByte(Percent(p.needs?.rest));
                w.WriteList(p.skills?.skills.Take(64).ToList() ?? [], static (b, skill) =>
                {
                    b.WriteString(skill.def.defName);
                    b.WriteVarInt32(skill.levelInt);
                    b.WriteByte((byte)skill.passion);
                    b.WriteSingle(skill.xpSinceLastLevel);
                });
            }
            w.WriteList(coded, (b, pair) =>
            {
                var c = pair.Thing.TryGetComp<CompBiocodable>();
                b.WriteVarInt32(pair.Thing.thingIDNumber);
                b.WriteBool(c.CodedPawn == p);
                b.WriteString(c.CodedPawnLabel ?? "");
            });
            w.WriteSingle(p.health.hediffSet.PainTotal);
            w.WriteSingle(p.health.hediffSet.BleedRateTotal);
            var caps = p.RaceProps.Humanlike
                ? DefDatabase<PawnCapacityDef>.AllDefsListForReading.Take(48).ToList() : [];
            w.WriteList(caps, (b, cap) =>
            {
                b.WriteString(cap.defName);
                try { b.WriteSingle(p.health.capacities.GetLevel(cap)); }
                catch (Exception ex)
                {
                    Log.WarningOnce($"[RimSphere] 跳过无法读取的能力 {cap.defName}：{ex.Message}", 518280 + cap.index);
                    b.WriteSingle(-1);
                }
            });
            var extras = p.health.hediffSet.hediffs.Where(h => h is Hediff_MissingPart or Hediff_ChemicalDependency ||
                h.sourceDef != null || h.sourceHediffDef != null || h.TryGetComp<HediffComp_GetsPermanent>()?.IsPermanent == true)
                .Take(128).ToList();
            w.WriteList(extras, static (b, h) =>
            {
                b.WriteVarInt32(h.loadID);
                var missing = h as Hediff_MissingPart;
                b.WriteBool(missing?.IsFresh == true);
                b.WriteString(missing?.lastInjury?.defName ?? "");
                b.WriteByte((byte)(h.TryGetComp<HediffComp_GetsPermanent>()?.PainCategory ?? 0));
                b.WriteString(h.sourceLabel ?? "");
                b.WriteString(h.sourceToolLabel ?? "");
                b.WriteString(h.sourceBodyPartGroup?.defName ?? "");
                b.WriteString(h.sourceHediffDef?.defName ?? "");
                var dependency = h as Hediff_ChemicalDependency;
                b.WriteString(dependency?.chemical?.defName ?? "");
                b.WriteVarInt32(dependency?.LinkedGene?.lastIngestedTick ?? -1);
            });
            if (hasMeta)
            {
                w.WriteByte(0xF2);
                w.WriteByte(2);
                byte factionMode = p.Faction == null ? (byte)0 : p.Faction == Faction.OfPlayer ? (byte)1 : (byte)2;
                w.WriteByte(factionMode);
                if (factionMode == 2)
                {
                    w.WriteString(p.Faction!.def?.defName ?? "");
                    w.WriteString(p.Faction!.HasName ? p.Faction.Name : "");
                    var rel = p.Faction.PlayerRelationKind;
                    if (!p.IsPrisonerOfColony && p.HostileTo(Faction.OfPlayer)) rel = FactionRelationKind.Hostile;
                    w.WriteByte((byte)rel);
                }
                byte guestFlags = (byte)((p.IsPrisonerOfColony ? 1 : 0) | (p.IsSlaveOfColony ? 2 : 0));
                w.WriteByte(guestFlags);
                w.WriteString(p.kindDef?.defName ?? "");
                byte nameKind = p.Name is NameTriple ? (byte)2 : p.Name is NameSingle ? (byte)1 : (byte)0;
                w.WriteByte(nameKind);
                if (nameKind == 1)
                {
                    var ns = (NameSingle)p.Name!;
                    w.WriteString(ns.Name ?? "");
                    w.WriteBool(ns.Numerical);
                }
                else if (nameKind == 2)
                {
                    var nt = (NameTriple)p.Name!;
                    w.WriteString(nt.First ?? "");
                    w.WriteString(nt.Nick ?? "");
                    w.WriteString(nt.Last ?? "");
                }
                w.WriteString(p.story?.title ?? "");
                w.WriteByte((byte)p.gender);
                w.WriteVarInt64(p.ageTracker != null ? p.ageTracker.AgeBiologicalTicks : -1);
                w.WriteVarInt64(p.ageTracker != null ? p.ageTracker.BirthAbsTicks : 0);
                w.WriteString(p.genes?.Xenotype?.defName ?? "");
                w.WriteString(p.story?.Childhood?.defName ?? "");
                w.WriteString(p.story?.Adulthood?.defName ?? "");
                var traits = p.RaceProps.Humanlike && p.story?.traits?.allTraits != null
                    ? p.story.traits.allTraits.Where(t => t?.def != null).Take(16).ToList()
                    : [];
                w.WriteList(traits, static (b, tr) =>
                {
                    b.WriteString(tr.def.defName);
                    b.WriteByte((byte)Math.Clamp(tr.Degree + 128, 0, 255));
                });
                var skills = p.RaceProps.Humanlike && !identity && p.skills?.skills != null
                    ? p.skills.skills.Where(s => s?.def != null).Take(32).ToList()
                    : [];
                w.WriteList(skills, static (b, sk) =>
                {
                    b.WriteString(sk.def.defName);
                    b.WriteVarInt32(sk.levelInt);
                    b.WriteByte((byte)sk.passion);
                    b.WriteSingle(sk.xpSinceLastLevel);
                });
                var trainings = new List<(string Def, byte Steps, byte Flags)>();
                if (p.RaceProps.Animal && p.Faction == Faction.OfPlayer && p.training != null)
                {
                    var stepsMap = ProfileFields.TrainSteps(p.training);
                    var learnedMap = ProfileFields.TrainLearned(p.training);
                    var wantedMap = ProfileFields.TrainWanted(p.training);
                    foreach (var td in DefDatabase<TrainableDef>.AllDefsListForReading)
                    {
                        int st = stepsMap != null ? stepsMap[td] : 0;
                        bool lr = learnedMap != null && learnedMap[td];
                        bool wt = wantedMap != null && wantedMap[td];
                        if (st <= 0 && !lr && !wt) continue;
                        trainings.Add((td.defName, (byte)Math.Clamp(st, 0, 255), (byte)((lr ? 1 : 0) | (wt ? 2 : 0))));
                        if (trainings.Count == 16) break;
                    }
                }
                w.WriteList(trainings, static (b, t) =>
                {
                    b.WriteString(t.Def);
                    b.WriteByte(t.Steps);
                    b.WriteByte(t.Flags);
                });
                if (guestFlags != 0) WriteCaptivity(w, p);
                if (p.RaceProps.Humanlike && (factionMode == 1 || p.IsPrisonerOfColony)) WriteAssignments(w, p);
                if (p.RaceProps.Animal && factionMode == 1) WriteAnimalState(w, p);
            }
            if (w.Length <= ReplicaPawns.MaxProfileBytes) row.Profile = w.ToArray();
        }
        catch (Exception e)
        {
            Log.WarningOnce($"[RimSphere] 角色附加状态不可用，仍同步基础装备和伤情：{e}", 509884);
        }

        static byte Percent(Need? need) => need == null ? byte.MaxValue :
            (byte)Math.Clamp((int)MathF.Round(need.CurLevelPercentage * 100), 0, 100);
    }

    private static class ProfileFields
    {
        internal static readonly AccessTools.FieldRef<CompBiocodable, bool> Coded =
            AccessTools.FieldRefAccess<CompBiocodable, bool>("biocoded");
        internal static readonly AccessTools.FieldRef<CompBiocodable, Pawn> Owner =
            AccessTools.FieldRefAccess<CompBiocodable, Pawn>("codedPawn");
        internal static readonly AccessTools.FieldRef<CompBiocodable, string> Label =
            AccessTools.FieldRefAccess<CompBiocodable, string>("codedPawnLabel");
        internal static readonly AccessTools.FieldRef<HediffComp_GetsPermanent, PainCategory> Pain =
            AccessTools.FieldRefAccess<HediffComp_GetsPermanent, PainCategory>("painCategory");
        internal static readonly AccessTools.FieldRef<Pawn_TrainingTracker, DefMap<TrainableDef, int>> TrainSteps =
            AccessTools.FieldRefAccess<Pawn_TrainingTracker, DefMap<TrainableDef, int>>("steps");
        internal static readonly AccessTools.FieldRef<Pawn_TrainingTracker, DefMap<TrainableDef, bool>> TrainLearned =
            AccessTools.FieldRefAccess<Pawn_TrainingTracker, DefMap<TrainableDef, bool>>("learned");
        internal static readonly AccessTools.FieldRef<Pawn_TrainingTracker, DefMap<TrainableDef, bool>> TrainWanted =
            AccessTools.FieldRefAccess<Pawn_TrainingTracker, DefMap<TrainableDef, bool>>("wantedTrainables");
    }

    private static int Count(ref BinaryPackReader reader, int max) =>
        reader.ReadListCount() is int n && n >= 0 && n <= max ? n : throw new InvalidDataException("Oversized pawn profile list.");
    private static class DefLookupCache<T> where T : Def
    {
        private static readonly Dictionary<string, T?> Map = new(StringComparer.Ordinal);
        internal static T? Get(string name)
        {
            if (name.Length == 0) return null;
            if (!Map.TryGetValue(name, out var def))
                Map[name] = def = DefDatabase<T>.GetNamedSilentFail(name);
            return def;
        }
    }

    private static T? Lookup<T>(string name) where T : Def => DefLookupCache<T>.Get(name);

    // Changing xenotype may add or remove conditions. Do that before restoring
    // the authoritative hediff set, even for a new mid-session arrival.
    private static bool ApplyIdentity(Pawn p, ref BinaryPackReader r)
    {
        if (r.ReadByte() != 1) return false;
        if (r.ReadBool())
        {
            string name = r.ReadString();
            byte gender = r.ReadByte();
            var xeno = Lookup<XenotypeDef>(r.ReadString());
            long days = r.ReadVarInt64(), birth = r.ReadVarInt64();
            if (p.Faction != Faction.OfPlayer && p.RaceProps.Humanlike)
            {
                if (name.Length is > 0 and <= 256 && name != p.Name?.ToStringFull) p.Name = new NameSingle(name);
                if (gender <= 2) p.gender = (Gender)gender;
                if (days is >= 0 and <= 60000000 && p.ageTracker.AgeBiologicalTicks / 60000 != days)
                    p.ageTracker.AgeBiologicalTicks = days * 60000;
                p.ageTracker.BirthAbsTicks = birth;
                if (xeno != null && p.genes != null && p.genes.Xenotype != xeno) p.genes.SetXenotype(xeno);
            }
            SetNeed(p.needs?.food, r.ReadByte());
            SetNeed(p.needs?.rest, r.ReadByte());
            int skills = Count(ref r, 64);
            for (int i = 0; i < skills; i++)
            {
                var def = Lookup<SkillDef>(r.ReadString());
                int level = r.ReadVarInt32();
                byte passion = r.ReadByte();
                float xp = r.ReadSingle();
                if (def == null || p.skills?.GetSkill(def) is not { } skill) continue;
                skill.levelInt = Math.Clamp(level, 0, 100);
                if (passion <= 2) skill.passion = (Passion)passion;
                if (float.IsFinite(xp)) skill.xpSinceLastLevel = xp;
            }
        }
        return true;

        static void SetNeed(Need? need, byte value)
        {
            if (value <= 100 && need != null) need.CurLevelPercentage = value / 100f;
        }
    }

    // Apply identity and appearance before refreshing portraits.
    private static void ApplyProfile(Binding binding, ref BinaryPackReader r)
    {
        var p = binding.Pawn;
        int codes = Count(ref r, 64);
        var coded = new HashSet<int>();
        for (int i = 0; i < codes; i++)
        {
            int id = r.ReadVarInt32();
            bool self = r.ReadBool();
            string label = r.ReadString();
            if (!binding.Items.TryGetValue(id, out var item) || item.TryGetComp<CompBiocodable>() is not { } c) continue;
            coded.Add(id);
            ProfileFields.Coded(c) = true;
            ProfileFields.Owner(c) = self ? p : null!;
            ProfileFields.Label(c) = label;
        }
        foreach (var (id, item) in binding.Items)
        {
            if (coded.Contains(id) || item.TryGetComp<CompBiocodable>() is not { Biocoded: true } c) continue;
            ProfileFields.Coded(c) = false;
            ProfileFields.Owner(c) = null!;
            ProfileFields.Label(c) = null!;
        }

        binding.Pain = Value(r.ReadSingle());
        binding.Bleed = Value(r.ReadSingle());
        int capacities = Count(ref r, 48);
        (binding.Capacities ??= new()).Clear();
        for (int i = 0; i < capacities; i++)
        {
            var def = Lookup<PawnCapacityDef>(r.ReadString());
            float level = Value(r.ReadSingle());
            if (def != null && level >= 0) binding.Capacities[def] = level;
        }
        int wounds = Count(ref r, 128);
        for (int i = 0; i < wounds; i++)
        {
            int id = r.ReadVarInt32();
            bool fresh = r.ReadBool();
            var injury = Lookup<HediffDef>(r.ReadString());
            var pain = (PainCategory)r.ReadByte();
            string source = r.ReadString(), tool = r.ReadString();
            var group = Lookup<BodyPartGroupDef>(r.ReadString());
            var sourceCondition = Lookup<HediffDef>(r.ReadString());
            var chemical = Lookup<ChemicalDef>(r.ReadString());
            int ingested = r.ReadVarInt32();
            if (!binding.Health.TryGetValue(id, out var h)) continue;
            h.sourceLabel = source;
            h.sourceToolLabel = tool;
            h.sourceBodyPartGroup = group;
            h.sourceHediffDef = sourceCondition;
            if (h is Hediff_MissingPart missing)
            {
                missing.lastInjury = injury?.injuryProps == null ? null : injury;
                missing.IsFresh = fresh;
            }
            if (h.TryGetComp<HediffComp_GetsPermanent>() is { } scar && Enum.IsDefined(pain))
                ProfileFields.Pain(scar) = pain;
            if (chemical != null && h is Hediff_ChemicalDependency dependency)
            {
                dependency.chemical = chemical;
                if (dependency.LinkedGene is { } gene && ingested >= 0) gene.lastIngestedTick = ingested;
            }
        }
        if (wounds > 0) p.health.hediffSet.DirtyCache();

        if (r.Remaining > 0 && r.ReadByte() == 0xF2)
        {
            byte extVer = r.ReadByte();
            if (extVer is 1 or 2)
            {
                byte factionMode = r.ReadByte();
                string fDef = "", fName = "";
                byte relByte = (byte)FactionRelationKind.Neutral;
                if (factionMode == 2)
                {
                    fDef = r.ReadString();
                    fName = r.ReadString();
                    relByte = r.ReadByte();
                }
                byte guestFlags = r.ReadByte();
                string kindDef = r.ReadString();

                Name? targetName = null;
                bool clearNonHumanName = false;
                string customTitle = "";
                byte gender;
                long ageTicks = -1, birthTicks = 0;
                bool hasExactAge = false;
                string xenoName = "", childhood = "", adulthood = "";
                List<(TraitDef Def, int Degree)>? traits = null;
                List<(SkillDef Def, int Level, byte Passion, float Xp)>? skills = null;

                if (extVer == 1)
                {
                    string displayName = r.ReadString();
                    if (displayName.Length is > 0 and <= 256) targetName = new NameSingle(displayName);
                    else if (displayName.Length == 0 && !p.RaceProps.Humanlike) clearNonHumanName = true;
                    gender = r.ReadByte();
                    long ageDays = r.ReadVarInt64();
                    if (ageDays is >= 0 and <= 60000000) ageTicks = ageDays * 60000;
                    childhood = r.ReadString();
                    adulthood = r.ReadString();
                }
                else
                {
                    byte nameKind = r.ReadByte();
                    if (nameKind == 1)
                    {
                        string s = r.ReadString();
                        bool numerical = r.ReadBool();
                        if (s.Length is > 0 and <= 256) targetName = new NameSingle(s, numerical);
                    }
                    else if (nameKind == 2)
                    {
                        string first = r.ReadString();
                        string nick = r.ReadString();
                        string last = r.ReadString();
                        if (first.Length > 0 || nick.Length > 0 || last.Length > 0)
                            targetName = new NameTriple(first, nick, last);
                    }
                    else if (!p.RaceProps.Humanlike)
                    {
                        clearNonHumanName = true;
                    }
                    customTitle = r.ReadString();
                    gender = r.ReadByte();
                    ageTicks = r.ReadVarInt64();
                    birthTicks = r.ReadVarInt64();
                    hasExactAge = true;
                    xenoName = r.ReadString();
                    childhood = r.ReadString();
                    adulthood = r.ReadString();
                    int traitCount = Count(ref r, 16);
                    traits = new List<(TraitDef, int)>(traitCount);
                    for (int i = 0; i < traitCount; i++)
                    {
                        var tDef = Lookup<TraitDef>(r.ReadString());
                        int degree = r.ReadByte() - 128;
                        if (tDef != null) traits.Add((tDef, degree));
                    }
                    int skillCount = Count(ref r, 32);
                    skills = new List<(SkillDef, int, byte, float)>(skillCount);
                    for (int i = 0; i < skillCount; i++)
                    {
                        var sDef = Lookup<SkillDef>(r.ReadString());
                        int level = r.ReadVarInt32();
                        byte passion = r.ReadByte();
                        float xp = r.ReadSingle();
                        if (sDef != null) skills.Add((sDef, level, passion, xp));
                    }
                }

                int trainCount = Count(ref r, 16);
                var trainings = new List<(TrainableDef Def, byte Steps, byte Flags)>(trainCount);
                for (int i = 0; i < trainCount; i++)
                {
                    var td = Lookup<TrainableDef>(r.ReadString());
                    byte st = r.ReadByte();
                    byte fl = r.ReadByte();
                    if (td != null) trainings.Add((td, st, fl));
                }

                if (Lookup<PawnKindDef>(kindDef) is { } kd && p.kindDef != kd) p.kindDef = kd;
                Faction? targetFaction = factionMode switch
                {
                    1 => Faction.OfPlayer,
                    2 => ReplicaHostility.GetShadowFaction(fDef, fName, (FactionRelationKind)Math.Min((int)relByte, 2)),
                    _ => null
                };
                ReplicaHostility.ApplyPawnFaction(p.Map, p, targetFaction,
                    isPrisoner: (guestFlags & 1) != 0, isSlave: (guestFlags & 2) != 0);
                if (guestFlags != 0 && r.Remaining > 0) ApplyCaptivity(binding, ref r);
                if (r.Remaining > 0 && p.RaceProps.Humanlike && (factionMode == 1 || p.IsPrisonerOfColony))
                    ApplyAssignments(binding, ref r);
                if (ReplicaClientManager.TryGetPuppetState(p, out var pState) && factionMode != 0)
                {
                    bool shouldBeHostile = factionMode == 2 && relByte == (byte)FactionRelationKind.Hostile && (guestFlags & 1) == 0;
                    if (shouldBeHostile) pState.Flags |= ReplicaHostilityFlags.Hostile;
                    else pState.Flags = (byte)(pState.Flags & ~ReplicaHostilityFlags.Hostile);
                }

                bool uiDirty = false;
                if (targetName != null && targetName.IsValid && !SameName(p.Name, targetName))
                {
                    p.Name = targetName;
                    if (ReplicaClientManager.TryGetPuppetState(p, out var nameState))
                        nameState.DisplayName = p.LabelShortCap;
                    uiDirty = true;
                }
                else if (clearNonHumanName && p.Name != null)
                {
                    p.Name = null;
                    uiDirty = true;
                }
                if (extVer == 2 && p.story != null && (p.story.title ?? "") != customTitle)
                {
                    p.story.title = customTitle.Length > 0 ? customTitle : null;
                    uiDirty = true;
                }

                if (gender <= 2 && (byte)p.gender != gender)
                {
                    p.gender = (Gender)gender;
                    uiDirty = true;
                }
                if (ageTicks >= 0 && p.ageTracker != null)
                {
                    var prevStage = p.DevelopmentalStage;
                    int prevLife = p.ageTracker.CurLifeStageIndex;
                    int prevYears = p.ageTracker.AgeBiologicalYears;
                    // Animals can advance at a fraction of a year. The game
                    // recomputes their growth in the biological age setter.
                    if (hasExactAge
                        ? (p.IsAnimal && p.ageTracker.AgeBiologicalTicks != ageTicks) ||
                            Math.Abs(p.ageTracker.AgeBiologicalTicks - ageTicks) >= 2500 || prevYears != ageTicks / 3600000L
                        : p.ageTracker.AgeBiologicalTicks / 60000 != ageTicks / 60000)
                        p.ageTracker.AgeBiologicalTicks = ageTicks;
                    if (hasExactAge) p.ageTracker.BirthAbsTicks = birthTicks;
                    if (p.ageTracker.AgeBiologicalYears != prevYears) uiDirty = true;
                    if (p.DevelopmentalStage != prevStage || p.ageTracker.CurLifeStageIndex != prevLife)
                    {
                        if (p.RaceProps.Humanlike && p.story != null && p.DevelopmentalStage.Baby())
                        {
                            p.story.bodyType = BodyTypeDefOf.Baby;
                            p.story.Adulthood = null;
                        }
                        try { p.Drawer?.renderer?.SetAllGraphicsDirty(); }
                        catch { }
                        uiDirty = true;
                    }
                }

                if (extVer == 2 && p.RaceProps.Humanlike && p.genes != null &&
                    Lookup<XenotypeDef>(xenoName) is { } xd && p.genes.Xenotype != xd)
                {
                    p.genes.SetXenotype(xd);
                    try { p.Drawer?.renderer?.SetAllGraphicsDirty(); }
                    catch { }
                    uiDirty = true;
                }

                if (p.story != null)
                {
                    bool storyChanged = false;
                    if (childhood.Length > 0 && Lookup<BackstoryDef>(childhood) is { } ch && p.story.Childhood != ch)
                    {
                        p.story.Childhood = ch;
                        storyChanged = true;
                    }
                    else if (childhood.Length == 0 && p.DevelopmentalStage.Baby() && p.story.Childhood != null)
                    {
                        p.story.Childhood = null;
                        storyChanged = true;
                    }
                    if (adulthood.Length > 0)
                    {
                        if (Lookup<BackstoryDef>(adulthood) is { } ad && p.story.Adulthood != ad)
                        {
                            p.story.Adulthood = ad;
                            storyChanged = true;
                        }
                    }
                    else if (extVer == 2 && p.story.Adulthood != null)
                    {
                        p.story.Adulthood = null;
                        storyChanged = true;
                    }
                    if (storyChanged)
                    {
                        try { p.Notify_DisabledWorkTypesChanged(); }
                        catch { }
                    }
                }

                if (traits != null && p.RaceProps.Humanlike && p.story?.traits?.allTraits != null)
                {
                    var existing = p.story.traits.allTraits;
                    bool sameTraits = existing.Count == traits.Count;
                    for (int i = 0; sameTraits && i < traits.Count; i++)
                        sameTraits = existing[i].def == traits[i].Def && existing[i].Degree == traits[i].Degree;
                    if (!sameTraits)
                    {
                        existing.Clear();
                        foreach (var (tDef, deg) in traits)
                            existing.Add(new Trait(tDef, deg));
                        try { p.Notify_DisabledWorkTypesChanged(); }
                        catch { }
                    }
                }

                if (skills is { Count: > 0 } && p.skills != null)
                {
                    foreach (var (sDef, level, passion, xp) in skills)
                    {
                        if (p.skills.GetSkill(sDef) is not { } sk) continue;
                        sk.levelInt = Math.Clamp(level, 0, 100);
                        if (passion <= 2) sk.passion = (Passion)passion;
                        if (float.IsFinite(xp)) sk.xpSinceLastLevel = xp;
                    }
                }

                if (p.RaceProps.Animal && p.Faction == Faction.OfPlayer)
                {
                    p.playerSettings ??= new Pawn_PlayerSettings(p);
                    p.training ??= new Pawn_TrainingTracker(p);
                    var stepsMap = ProfileFields.TrainSteps(p.training);
                    var learnedMap = ProfileFields.TrainLearned(p.training);
                    var wantedMap = ProfileFields.TrainWanted(p.training);
                    if (stepsMap != null && learnedMap != null && wantedMap != null)
                    {
                        foreach (var td in DefDatabase<TrainableDef>.AllDefsListForReading)
                        {
                            // Only learned skills affect native column visibility.
                            // Rebuild once per batch, including forgotten skills
                            // omitted from the sparse profile.
                            byte steps = 0, flags = 0;
                            foreach (var entry in trainings)
                                if (entry.Def == td) { steps = entry.Steps; flags = entry.Flags; break; }
                            bool learned = (flags & 1) != 0;
                            animalTableDirty |= learnedMap[td] != learned;
                            stepsMap[td] = steps;
                            learnedMap[td] = learned;
                            wantedMap[td] = (flags & 2) != 0;
                        }
                    }
                    animalTableDirty |= uiDirty;
                    if (r.Remaining > 0) ReadAnimalState(binding, ref r);
                }
                else if (binding.Animal != null) ClearAnimalLinks(binding);

                if (uiDirty)
                {
                    try
                    {
                        PortraitsCache.SetDirty(p);
                        if (Find.UIRoot is UIRoot_Play play) play.mapUI?.colonistBar?.MarkColonistsDirty();
                    }
                    catch { }
                }
            }
        }

        static bool SameName(Name? a, Name? b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a is NameSingle sa && b is NameSingle sb) return sa.Name == sb.Name && sa.Numerical == sb.Numerical;
            if (a is NameTriple ta && b is NameTriple tb) return ta.First == tb.First && ta.Nick == tb.Nick && ta.Last == tb.Last;
            return false;
        }

        static float Value(float v) => float.IsFinite(v) && v >= 0 ? v : -1;
    }

    // Native health tabs query these totals. Local traits or an unavailable
    // implant mod must not make the replica invent a different prognosis.
    [HarmonyPatch(typeof(PawnCapacitiesHandler), nameof(PawnCapacitiesHandler.GetLevel))]
    private static class CapacityReadout
    {
        private static bool Prefix(Pawn ___pawn, PawnCapacityDef __0, ref float __result)
        {
            if (Bindings.Count == 0 || ___pawn == null || !Bindings.TryGetValue(___pawn, out var b) ||
                b.Capacities == null || !b.Capacities.TryGetValue(__0, out float level)) return true;
            __result = level;
            return false;
        }
    }

    [HarmonyPatch(typeof(HediffSet), nameof(HediffSet.PainTotal), MethodType.Getter)]
    private static class PainReadout
    {
        private static bool Prefix(HediffSet __instance, ref float __result)
        {
            if (Bindings.Count == 0 || __instance.pawn == null ||
                !Bindings.TryGetValue(__instance.pawn, out var b) || b.Pain < 0) return true;
            __result = b.Pain;
            return false;
        }
    }

    [HarmonyPatch(typeof(HediffSet), nameof(HediffSet.BleedRateTotal), MethodType.Getter)]
    private static class BleedReadout
    {
        private static bool Prefix(HediffSet __instance, ref float __result)
        {
            if (Bindings.Count == 0 || __instance.pawn == null ||
                !Bindings.TryGetValue(__instance.pawn, out var b) || b.Bleed < 0) return true;
            __result = b.Bleed;
            return false;
        }
    }
}
