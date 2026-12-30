using System.Reflection;
using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Compat.Api;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimSphere.Client.Compat.BuiltInAdapters;

/// <summary>
/// Full bidirectional sync for "Character Development" (WantsAndQuirks):
/// - Mirrors colony counters + center reward bubbles (State.rewardNodes).
/// - Mirrors per-pawn active wants, quirks, and pawn-specific points (PawnWantsData).
/// - Routes reward bubble claims from replica back to Host via OnGlobal("claim").
/// - Guards replica against generating local random wants/bubbles.
/// Zero hard dependency on WantsAndQuirks.
/// </summary>
internal sealed class WantsAndQuirksCompatModule : IRimSphereCompatModule
{
    public string ModuleId => "rimsphere.builtin.wantsandquirks";
    public string TargetModPackageId => "";

    public sealed record RewardNodeDto(string D, string I, int P, float X, float Y, bool V);
    public sealed record StateDto(int CP, int ND, int RP, int QC, List<RewardNodeDto> Nodes);

    public sealed record WantDto(string D, string TD, string TT, int P, float B, int AT, int RC, bool V);
    public sealed record QuirkDto(string D, string I, int P, int L);
    public sealed record PawnDto(int Id, int CP, int ND, int RP, List<WantDto> W, List<QuirkDto> Q);
    public sealed record PawnsDto(List<PawnDto> Pawns);

    public sealed record ClaimDto(int Index, string Def, string Item, int PawnTargetId, int RecipientId);

    private static Type? _stateType;
    private static Type? _rewardNodeType;
    private static Type? _rewardDefType;
    private static Type? _wantDefType;
    private static Type? _activeWantType;
    private static Type? _activeWantTargetType;
    private static Type? _activeWantPawnType;
    private static Type? _activeWantBaselineType;
    private static Type? _quirkType;
    private static Type? _utilityType;
    private static Type? _mainTabType;
    private static Type? _dialogBestowType;
    private static Type? _modType;

    private static FieldInfo? _charPts;
    private static FieldInfo? _needed;
    private static FieldInfo? _rewardPts;
    private static FieldInfo? _counter;
    private static FieldInfo? _rewardNodes;

    private static FieldInfo? _nodeDef;
    private static FieldInfo? _nodeItem;
    private static FieldInfo? _nodePawn;
    private static FieldInfo? _nodePos;
    private static FieldInfo? _nodeDrawPos;
    private static FieldInfo? _nodeViewed;

    private static FieldInfo? _pwdWants;
    private static FieldInfo? _pwdQuirks;
    private static FieldInfo? _pwdRewardPts;
    private static FieldInfo? _pwdCharPts;
    private static FieldInfo? _pwdNeeded;

    private static FieldInfo? _wantDef;
    private static FieldInfo? _wantAssigned;
    private static FieldInfo? _wantReroll;
    private static FieldInfo? _wantViewed;
    private static FieldInfo? _wantTargetDef;
    private static FieldInfo? _wantTargetPawn;
    private static FieldInfo? _wantBaseline;

    private static FieldInfo? _quirkDef;
    private static FieldInfo? _quirkItem;
    private static FieldInfo? _quirkPawn;
    private static FieldInfo? _quirkLoadId;

    private static MethodInfo? _getWantsData;
    private static MethodInfo? _tryGetWantsData;
    private static MethodInfo? _addQuirk;
    private static MethodInfo? _genGlobalBubbles;
    private static MethodInfo? _genSingleBubble;
    private static MethodInfo? _initPhysics;

    private static FieldInfo? _settingsField;
    private static FieldInfo? _settingPawnSpecificRp;
    private static FieldInfo? _settingRerollOnSelect;

    private static IGlobalModRequest<ClaimDto>? _claimRequest;
    private static ulong _lastStateHash;
    private static ulong _lastPawnsHash;
    private static bool _active;

    // Register pawn preferences and reward actions.
    public void Initialize(IRimSphereCompatHost host)
    {
        _stateType = AccessTools.TypeByName("WantsAndQuirks.State");
        _rewardNodeType = AccessTools.TypeByName("WantsAndQuirks.RewardNode");
        _rewardDefType = AccessTools.TypeByName("WantsAndQuirks.RewardDef");
        _wantDefType = AccessTools.TypeByName("WantsAndQuirks.WantDef");
        _activeWantType = AccessTools.TypeByName("WantsAndQuirks.ActiveWant");
        _activeWantTargetType = AccessTools.TypeByName("WantsAndQuirks.ActiveWantWithTarget");
        _activeWantPawnType = AccessTools.TypeByName("WantsAndQuirks.ActiveWantWithPawnTarget");
        _activeWantBaselineType = AccessTools.TypeByName("WantsAndQuirks.ActiveWantWithRecordBaseline");
        _quirkType = AccessTools.TypeByName("WantsAndQuirks.Quirk");
        _utilityType = AccessTools.TypeByName("WantsAndQuirks.WantsAndQuirksUtility");
        _mainTabType = AccessTools.TypeByName("WantsAndQuirks.MainTabWindow_Characters");
        _dialogBestowType = AccessTools.TypeByName("WantsAndQuirks.Dialog_BestowReward");
        _modType = AccessTools.TypeByName("WantsAndQuirks.WantsAndQuirksMod");
        var pwdType = AccessTools.TypeByName("WantsAndQuirks.PawnWantsData");

        if (_stateType == null || _rewardNodeType == null || _rewardDefType == null) return;
        _charPts = _stateType.GetField("characterPoints", BindingFlags.Public | BindingFlags.Static);
        _needed = _stateType.GetField("currentCharacterPointsNeeded", BindingFlags.Public | BindingFlags.Static);
        _rewardPts = _stateType.GetField("rewardPoints", BindingFlags.Public | BindingFlags.Static);
        _counter = _stateType.GetField("quirkLoadIDCounter", BindingFlags.Public | BindingFlags.Static);
        _rewardNodes = _stateType.GetField("rewardNodes", BindingFlags.Public | BindingFlags.Static);
        if (_charPts == null || _rewardPts == null) return;

        _nodeDef = _rewardNodeType.GetField("def", BindingFlags.Public | BindingFlags.Instance);
        _nodeItem = _rewardNodeType.GetField("item", BindingFlags.Public | BindingFlags.Instance);
        _nodePawn = _rewardNodeType.GetField("pawnTarget", BindingFlags.Public | BindingFlags.Instance);
        _nodePos = _rewardNodeType.GetField("pos", BindingFlags.Public | BindingFlags.Instance);
        _nodeDrawPos = _rewardNodeType.GetField("drawPos", BindingFlags.Public | BindingFlags.Instance);
        _nodeViewed = _rewardNodeType.GetField("hasBeenViewed", BindingFlags.Public | BindingFlags.Instance);

        if (pwdType != null)
        {
            _pwdWants = pwdType.GetField("activeWants", BindingFlags.Public | BindingFlags.Instance);
            _pwdQuirks = pwdType.GetField("quirks", BindingFlags.Public | BindingFlags.Instance);
            _pwdRewardPts = pwdType.GetField("rewardPoints", BindingFlags.Public | BindingFlags.Instance);
            _pwdCharPts = pwdType.GetField("characterPoints", BindingFlags.Public | BindingFlags.Instance);
            _pwdNeeded = pwdType.GetField("currentCharacterPointsNeeded", BindingFlags.Public | BindingFlags.Instance);
        }
        if (_activeWantType != null)
        {
            _wantDef = _activeWantType.GetField("def", BindingFlags.Public | BindingFlags.Instance);
            _wantAssigned = _activeWantType.GetField("assignedTick", BindingFlags.Public | BindingFlags.Instance);
            _wantReroll = _activeWantType.GetField("rerollCount", BindingFlags.Public | BindingFlags.Instance);
            _wantViewed = _activeWantType.GetField("hasBeenViewed", BindingFlags.Public | BindingFlags.Instance);
        }
        _wantTargetDef = _activeWantTargetType?.GetField("targetDef", BindingFlags.Public | BindingFlags.Instance);
        _wantTargetPawn = _activeWantPawnType?.GetField("targetPawn", BindingFlags.Public | BindingFlags.Instance);
        _wantBaseline = _activeWantBaselineType?.GetField("baselineValue", BindingFlags.Public | BindingFlags.Instance);

        if (_quirkType != null)
        {
            _quirkDef = _quirkType.GetField("def", BindingFlags.Public | BindingFlags.Instance);
            _quirkItem = _quirkType.GetField("item", BindingFlags.Public | BindingFlags.Instance);
            _quirkPawn = _quirkType.GetField("pawnTarget", BindingFlags.Public | BindingFlags.Instance);
            _quirkLoadId = _quirkType.GetField("loadID", BindingFlags.Public | BindingFlags.Instance);
        }
        if (_utilityType != null)
        {
            _getWantsData = _utilityType.GetMethod("GetWantsData", BindingFlags.Public | BindingFlags.Static, null, [typeof(Pawn)], null);
            _tryGetWantsData = _utilityType.GetMethod("TryGetWantsData", BindingFlags.Public | BindingFlags.Static);
            _addQuirk = _utilityType.GetMethod("AddQuirk", BindingFlags.Public | BindingFlags.Static);
            _genGlobalBubbles = _utilityType.GetMethod("GenerateGlobalRewardBubbles", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            _genSingleBubble = _utilityType.GetMethod("GenerateSingleRewardBubble", BindingFlags.Public | BindingFlags.Static);
        }
        _initPhysics = _mainTabType?.GetMethod("InitPhysics", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        _settingsField = _modType?.GetField("settings", BindingFlags.Public | BindingFlags.Static);
        if (_settingsField?.FieldType is { } st)
        {
            _settingPawnSpecificRp = st.GetField("pawnSpecificRewardPoints", BindingFlags.Public | BindingFlags.Instance);
            _settingRerollOnSelect = st.GetField("rerollBubblesOnSelection", BindingFlags.Public | BindingFlags.Instance);
        }

        _active = true;
        host.MirrorGlobal<StateDto>("state", ReadState, ApplyState, version: 2);
        if (_tryGetWantsData != null && _wantDef != null && _quirkDef != null)
            host.MirrorGlobal<PawnsDto>("pawns", ReadPawns, ApplyPawns, version: 1);
        if (_addQuirk != null && _rewardNodes != null)
            _claimRequest = host.SyncGlobal<ClaimDto>("claim", () => new ClaimDto(-1, "", "", 0, 0), _ => { },
                valid: c => c.Index >= 0 && !string.IsNullOrEmpty(c.Def) && c.RecipientId > 0,
                trySet: ExecuteClaim, version: 1);
    }

    private static Def? LookupDef(Type? defType, string? defName) =>
        defType == null || string.IsNullOrEmpty(defName) ? null : GenDefDatabase.GetDefSilentFail(defType, defName, false);

    private static Pawn? ResolvePawn(Map? map, int id, bool isReplica)
    {
        if (id <= 0 || map == null || map.Disposed) return null;
        if (isReplica)
            return ReplicaClientManager.TryResolveRemoteThing(id, out var t) ? t as Pawn : null;
        foreach (var p in map.mapPawns.AllPawnsSpawned)
            if (p.thingIDNumber == id) return p;
        return null;
    }

    private static int GetPawnWireId(Pawn? p, bool isReplica)
    {
        if (p == null) return 0;
        if (isReplica) return ReplicaClientManager.TryGetRemoteId(p, out int rid) ? rid : 0;
        return p.thingIDNumber;
    }

    private static Map? ActiveMap()
    {
        var cur = Find.CurrentMap;
        if (cur != null && !cur.Disposed) return cur;
        return Current.Game?.AnyPlayerHomeMap;
    }

    private static StateDto ReadState()
    {
        var nodes = new List<RewardNodeDto>();
        if (!_active) return new StateDto(0, 0, 0, 0, nodes);
        if (_rewardNodes?.GetValue(null) is System.Collections.IList list)
        {
            for (int i = 0; i < list.Count && nodes.Count < 48; i++)
            {
                object? n = list[i];
                if (n == null) continue;
                string def = (_nodeDef?.GetValue(n) as Def)?.defName ?? string.Empty;
                if (def.Length == 0) continue;
                string item = (_nodeItem?.GetValue(n) as ThingDef)?.defName ?? string.Empty;
                int pId = (_nodePawn?.GetValue(n) as Pawn)?.thingIDNumber ?? 0;
                Vector2 pos = _nodePos?.GetValue(n) is Vector2 v ? v : Vector2.zero;
                bool viewed = _nodeViewed?.GetValue(n) is true;
                nodes.Add(new RewardNodeDto(def, item, pId,
                    float.IsFinite(pos.x) ? MathF.Round(pos.x, 1) : 0f,
                    float.IsFinite(pos.y) ? MathF.Round(pos.y, 1) : 0f,
                    viewed));
            }
        }
        return new StateDto(
            _charPts?.GetValue(null) is int cp ? cp : 0,
            _needed?.GetValue(null) is int nd ? nd : 0,
            _rewardPts?.GetValue(null) is int rp ? rp : 0,
            _counter?.GetValue(null) is int cc ? cc : 0,
            nodes);
    }

    private static ulong HashState(StateDto dto)
    {
        ulong h = 14695981039346656037UL;
        void Mix(ulong v) { h = (h ^ v) * 1099511628211UL; }
        void MixStr(string s) { for (int i = 0; i < s.Length; i++) Mix(s[i]); Mix(0xFF); }
        Mix((ulong)dto.CP); Mix((ulong)dto.ND); Mix((ulong)dto.RP); Mix((ulong)dto.QC);
        if (dto.Nodes != null)
        {
            Mix((ulong)dto.Nodes.Count);
            foreach (var n in dto.Nodes)
            {
                MixStr(n.D); MixStr(n.I); Mix((ulong)n.P);
                Mix((ulong)BitConverter.SingleToInt32Bits(n.X));
                Mix((ulong)BitConverter.SingleToInt32Bits(n.Y));
                Mix(n.V ? 1UL : 0UL);
            }
        }
        return h;
    }

    private static void ApplyState(StateDto dto)
    {
        if (!_active || !ReplicaClientManager.ShouldIsolatePureCoopReplica) return;
        _charPts?.SetValue(null, dto.CP);
        _needed?.SetValue(null, dto.ND);
        _rewardPts?.SetValue(null, dto.RP);
        _counter?.SetValue(null, dto.QC);

        ulong hash = HashState(dto);
        if (_rewardNodes?.GetValue(null) is not System.Collections.IList list) return;
        bool nodesChanged = hash != _lastStateHash || list.Count != (dto.Nodes?.Count ?? 0);
        if (!nodesChanged) return;

        var map = ActiveMap();
        list.Clear();
        if (dto.Nodes != null)
        {
            foreach (var nd in dto.Nodes)
            {
                var rDef = LookupDef(_rewardDefType, nd.D);
                if (rDef == null) continue;
                var node = Activator.CreateInstance(_rewardNodeType!);
                if (node == null) continue;
                _nodeDef?.SetValue(node, rDef);
                if (nd.I.Length > 0 && DefDatabase<ThingDef>.GetNamedSilentFail(nd.I) is { } td)
                    _nodeItem?.SetValue(node, td);
                if (nd.P > 0 && ResolvePawn(map, nd.P, isReplica: true) is { } tp)
                    _nodePawn?.SetValue(node, tp);
                var pos = new Vector2(nd.X, nd.Y);
                _nodePos?.SetValue(node, pos);
                _nodeDrawPos?.SetValue(node, pos);
                _nodeViewed?.SetValue(node, nd.V);
                list.Add(node);
            }
        }
        _lastStateHash = hash;
        RefreshOpenWindow();
    }

    private static PawnsDto ReadPawns()
    {
        var rows = new List<PawnDto>();
        var map = ActiveMap();
        if (!_active || map == null || map.Disposed || _tryGetWantsData == null)
            return new PawnsDto(rows);

        foreach (var p in map.mapPawns.FreeColonistsSpawned)
        {
            if (p == null || rows.Count >= 48) continue;
            object?[] args = [p, null];
            if (_tryGetWantsData.Invoke(null, args) is not true || args[1] is not { } pwd) continue;
            var wants = new List<WantDto>();
            if (_pwdWants?.GetValue(pwd) is System.Collections.IList wl)
            {
                for (int i = 0; i < wl.Count && wants.Count < 16; i++)
                {
                    object? w = wl[i];
                    if (w == null) continue;
                    string def = (_wantDef?.GetValue(w) as Def)?.defName ?? string.Empty;
                    if (def.Length == 0) continue;
                    string tDefName = string.Empty, tDefType = string.Empty;
                    int pTarget = 0;
                    float baseline = 0f;
                    if (_activeWantTargetType?.IsInstanceOfType(w) == true && _wantTargetDef?.GetValue(w) is Def td)
                    {
                        tDefName = td.defName ?? string.Empty;
                        tDefType = td.GetType().FullName ?? string.Empty;
                    }
                    if (_activeWantPawnType?.IsInstanceOfType(w) == true && _wantTargetPawn?.GetValue(w) is Pawn tp)
                        pTarget = tp.thingIDNumber;
                    if (_activeWantBaselineType?.IsInstanceOfType(w) == true && _wantBaseline?.GetValue(w) is float bv && float.IsFinite(bv))
                        baseline = bv;
                    wants.Add(new WantDto(
                        def, tDefName, tDefType, pTarget, baseline,
                        _wantAssigned?.GetValue(w) is int at ? at : 0,
                        _wantReroll?.GetValue(w) is int rc ? rc : 0,
                        _wantViewed?.GetValue(w) is true));
                }
            }
            var quirks = new List<QuirkDto>();
            if (_pwdQuirks?.GetValue(pwd) is System.Collections.IList ql)
            {
                for (int i = 0; i < ql.Count && quirks.Count < 24; i++)
                {
                    object? q = ql[i];
                    if (q == null) continue;
                    string def = (_quirkDef?.GetValue(q) as Def)?.defName ?? string.Empty;
                    if (def.Length == 0) continue;
                    string item = (_quirkItem?.GetValue(q) as ThingDef)?.defName ?? string.Empty;
                    int pTarget = (_quirkPawn?.GetValue(q) as Pawn)?.thingIDNumber ?? 0;
                    int lid = _quirkLoadId?.GetValue(q) is int l ? l : 0;
                    quirks.Add(new QuirkDto(def, item, pTarget, lid));
                }
            }
            rows.Add(new PawnDto(
                p.thingIDNumber,
                _pwdCharPts?.GetValue(pwd) is int cp ? cp : 0,
                _pwdNeeded?.GetValue(pwd) is int nd ? nd : 0,
                _pwdRewardPts?.GetValue(pwd) is int rp ? rp : 0,
                wants, quirks));
        }
        rows.Sort((a, b) => a.Id.CompareTo(b.Id));
        return new PawnsDto(rows);
    }

    private static ulong HashPawns(PawnsDto dto)
    {
        ulong h = 14695981039346656037UL;
        void Mix(ulong v) { h = (h ^ v) * 1099511628211UL; }
        void MixStr(string s) { for (int i = 0; i < s.Length; i++) Mix(s[i]); Mix(0xFF); }
        if (dto.Pawns != null)
        {
            Mix((ulong)dto.Pawns.Count);
            foreach (var p in dto.Pawns)
            {
                Mix((ulong)p.Id); Mix((ulong)p.CP); Mix((ulong)p.ND); Mix((ulong)p.RP);
                if (p.W != null)
                {
                    Mix((ulong)p.W.Count);
                    foreach (var w in p.W) { MixStr(w.D); MixStr(w.TD); Mix((ulong)w.P); Mix((ulong)w.RC); }
                }
                if (p.Q != null)
                {
                    Mix((ulong)p.Q.Count);
                    foreach (var q in p.Q) { MixStr(q.D); MixStr(q.I); Mix((ulong)q.P); Mix((ulong)q.L); }
                }
            }
        }
        return h;
    }

    // Apply preferences after matching the host roster.
    private static void ApplyPawns(PawnsDto dto)
    {
        if (!_active || !ReplicaClientManager.ShouldIsolatePureCoopReplica || _getWantsData == null || dto.Pawns == null)
            return;
        ulong hash = HashPawns(dto);
        if (hash == _lastPawnsHash) return;
        var map = ActiveMap();
        if (map == null || map.Disposed) return;

        foreach (var pr in dto.Pawns)
        {
            var pawn = ResolvePawn(map, pr.Id, isReplica: true);
            if (pawn == null) continue;
            object? pwd = _getWantsData.Invoke(null, [pawn]);
            if (pwd == null) continue;
            _pwdCharPts?.SetValue(pwd, pr.CP);
            _pwdNeeded?.SetValue(pwd, pr.ND);
            _pwdRewardPts?.SetValue(pwd, pr.RP);

            if (_pwdWants?.GetValue(pwd) is System.Collections.IList wl && pr.W != null)
            {
                wl.Clear();
                foreach (var wd in pr.W)
                {
                    var wDef = LookupDef(_wantDefType, wd.D);
                    if (wDef == null) continue;
                    object? inst = null;
                    if (wd.TD.Length > 0 && wd.TT.Length > 0 && _activeWantTargetType != null)
                    {
                        var tt = GenTypes.GetTypeInAnyAssembly(wd.TT);
                        var tDef = tt != null ? GenDefDatabase.GetDefSilentFail(tt, wd.TD, false) : null;
                        if (tDef != null)
                        {
                            inst = Activator.CreateInstance(_activeWantTargetType);
                            _wantTargetDef?.SetValue(inst, tDef);
                        }
                    }
                    else if (wd.P > 0 && _activeWantPawnType != null)
                    {
                        var tp = ResolvePawn(map, wd.P, isReplica: true);
                        if (tp != null)
                        {
                            inst = Activator.CreateInstance(_activeWantPawnType);
                            _wantTargetPawn?.SetValue(inst, tp);
                        }
                    }
                    else if (wd.B != 0f && _activeWantBaselineType != null)
                    {
                        inst = Activator.CreateInstance(_activeWantBaselineType);
                        _wantBaseline?.SetValue(inst, wd.B);
                    }
                    else if (_activeWantType != null)
                    {
                        inst = Activator.CreateInstance(_activeWantType);
                    }
                    if (inst == null) continue;
                    _wantDef?.SetValue(inst, wDef);
                    _wantAssigned?.SetValue(inst, wd.AT);
                    _wantReroll?.SetValue(inst, wd.RC);
                    _wantViewed?.SetValue(inst, wd.V);
                    wl.Add(inst);
                }
            }

            if (_pwdQuirks?.GetValue(pwd) is System.Collections.IList ql && pr.Q != null && _quirkType != null)
            {
                ql.Clear();
                foreach (var qd in pr.Q)
                {
                    var rDef = LookupDef(_rewardDefType, qd.D);
                    if (rDef == null) continue;
                    var q = Activator.CreateInstance(_quirkType);
                    if (q == null) continue;
                    _quirkDef?.SetValue(q, rDef);
                    if (qd.I.Length > 0 && DefDatabase<ThingDef>.GetNamedSilentFail(qd.I) is { } td)
                        _quirkItem?.SetValue(q, td);
                    if (qd.P > 0 && ResolvePawn(map, qd.P, isReplica: true) is { } tp)
                        _quirkPawn?.SetValue(q, tp);
                    _quirkLoadId?.SetValue(q, qd.L);
                    ql.Add(q);
                }
            }
        }
        _lastPawnsHash = hash;
    }

    // Check the selected reward on the owning game.
    private static bool ExecuteClaim(ClaimDto claim)
    {
        if (!_active || ReplicaClientManager.ShouldIsolatePureCoopReplica || _rewardNodes?.GetValue(null) is not System.Collections.IList list)
            return false;
        var map = ActiveMap();
        var recipient = ResolvePawn(map, claim.RecipientId, isReplica: false);
        if (recipient == null || recipient.Dead || recipient.Faction != Faction.OfPlayer) return false;

        object? targetNode = null;
        if (claim.Index >= 0 && claim.Index < list.Count)
        {
            var cand = list[claim.Index];
            if (cand != null && ((_nodeDef?.GetValue(cand) as Def)?.defName ?? "") == claim.Def)
                targetNode = cand;
        }
        if (targetNode == null)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var cand = list[i];
                if (cand != null && ((_nodeDef?.GetValue(cand) as Def)?.defName ?? "") == claim.Def &&
                    ((_nodeItem?.GetValue(cand) as ThingDef)?.defName ?? "") == claim.Item)
                {
                    targetNode = cand;
                    break;
                }
            }
        }
        if (targetNode == null) return false;

        object? settings = _settingsField?.GetValue(null);
        bool pawnSpecific = settings != null && _settingPawnSpecificRp?.GetValue(settings) is true;
        if (pawnSpecific)
        {
            object? pwd = _getWantsData?.Invoke(null, [recipient]);
            int rp = _pwdRewardPts?.GetValue(pwd) is int v ? v : 0;
            if (pwd == null || rp <= 0) return false;
            _pwdRewardPts?.SetValue(pwd, rp - 1);
        }
        else
        {
            int rp = _rewardPts?.GetValue(null) is int v ? v : 0;
            if (rp <= 0) return false;
            _rewardPts?.SetValue(null, rp - 1);
        }

        var def = _nodeDef?.GetValue(targetNode);
        var item = _nodeItem?.GetValue(targetNode);
        var pTarget = _nodePawn?.GetValue(targetNode);
        _addQuirk?.Invoke(null, [recipient, def, item, pTarget]);

        bool reroll = settings != null && _settingRerollOnSelect?.GetValue(settings) is true;
        if (reroll && _genGlobalBubbles != null)
        {
            _genGlobalBubbles.Invoke(null, null);
        }
        else
        {
            list.Remove(targetNode);
            if (_genSingleBubble?.Invoke(null, [list]) is { } replacement)
                list.Add(replacement);
        }
        RefreshOpenWindow();
        if (map != null) ReplicaHostSampler.RequestPanelRefresh(map);
        return true;
    }

    private static void RefreshOpenWindow()
    {
        if (_mainTabType == null || _initPhysics == null || Find.WindowStack == null) return;
        foreach (var win in Find.WindowStack.Windows)
            if (_mainTabType.IsInstanceOfType(win))
                try { _initPhysics.Invoke(win, null); } catch { }
    }

    // Expose programmatic claim helper for probe verification as well as Dialog hook.
    internal static bool RequestClaimReward(int nodeIndex, string rewardDef, string itemDef, int pawnTargetId, int recipientRemoteId) =>
        _active && _claimRequest != null && ReplicaClientManager.ShouldIsolatePureCoopReplica &&
        _claimRequest.TryRequest(new ClaimDto(nodeIndex, rewardDef, itemDef, pawnTargetId, recipientRemoteId));

    [HarmonyPatch]
    private static class TickWantsGuard
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("WantsAndQuirks.WantsAndQuirksUtility")
                ?.GetMethod("TickWants", BindingFlags.Public | BindingFlags.Static, null, [typeof(Pawn)], null);
        private static bool Prepare() => TargetMethod() != null;
        private static bool Prefix() => !ReplicaClientManager.ShouldIsolatePureCoopReplica;
    }

    [HarmonyPatch]
    private static class DialogBestowClaimHook
    {
        private static MethodBase? TargetMethod() =>
            AccessTools.TypeByName("WantsAndQuirks.AddQuirk") == null
                ? AccessTools.TypeByName("WantsAndQuirks.WantsAndQuirksUtility")
                    ?.GetMethod("AddQuirk", BindingFlags.Public | BindingFlags.Static)
                : null;
        private static bool Prepare() => TargetMethod() != null;
        private static bool Prefix(Pawn __0, Def __1, ThingDef __2, Pawn __3)
        {
            if (!ReplicaClientManager.ShouldIsolatePureCoopReplica || _claimRequest == null ||
                _rewardNodes?.GetValue(null) is not System.Collections.IList list)
                return true;
            if (!ReplicaClientManager.TryGetRemoteId(__0, out int recipientId)) return false;
            string wantDef = __1?.defName ?? string.Empty;
            string wantItem = __2?.defName ?? string.Empty;
            int wantTarget = GetPawnWireId(__3, isReplica: true);
            int idx = -1;
            for (int i = 0; i < list.Count; i++)
            {
                var n = list[i];
                if (n != null && ((_nodeDef?.GetValue(n) as Def)?.defName ?? "") == wantDef &&
                    ((_nodeItem?.GetValue(n) as ThingDef)?.defName ?? "") == wantItem)
                {
                    idx = i;
                    break;
                }
            }
            if (idx >= 0)
            {
                SoundStarter.PlayOneShotOnCamera(SoundDefOf.Quest_Succeded, null);
                _claimRequest.TryRequest(new ClaimDto(idx, wantDef, wantItem, wantTarget, recipientId));
            }
            return false;
        }
    }
}
