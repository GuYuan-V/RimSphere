using HarmonyLib;
using RimSphere.Client.Combat;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

// A visit displays a remote map inside the visitor's own Game. Override the
// tick gate and effective rate only, so a save, reconnect, or map switch can
// never serialize the server policy as the visitor's selected speed.
internal static class HomeClock
{
    private static string _policy = "pause";
    private static bool _fire;
    private static long _nextFireCheck;
    internal static string Alert { get; private set; } = "";

    internal static void SetPolicy(string policy) =>
        _policy = policy is "normal" or "keep" ? policy : "pause";

    internal static bool Applies => ReplicaClientManager.IsViewingReplicaMap &&
        !ReplicaClientManager.ShouldIsolatePureCoopReplica && !WarClientManager.IsLocalDefenderInActiveBattle &&
        UI.CoopAccess.IsManagingColony(ReplicaClientManager.ActiveSettlementKey);

    internal static bool Frozen => _policy == "pause" && Applies;
    internal static string Description => _policy switch
    {
        "normal" => RimText.Get("后台一倍速，已暂停则保持暂停"),
        "keep" => RimText.Get("后台保持原速"),
        _ => RimText.Get("自动暂停")
    };

    // TickManager.Paused is consulted outside the tick loop as well (including
    // by other mods). Do not interfere with the no-pause rule in a PvP battle.
    [HarmonyPatch(typeof(TickManager), nameof(TickManager.Paused), MethodType.Getter)]
    private static class EffectivePause
    {
        private static void Postfix(ref bool __result)
        {
            if (!__result && Frozen) __result = true;
        }
    }

    [HarmonyPatch(typeof(TickManager), nameof(TickManager.TickRateMultiplier), MethodType.Getter)]
    private static class EffectiveRate
    {
        private static void Postfix(ref float __result)
        {
            if (__result <= 0 || _policy == "keep" || !Applies) return;
            __result = _policy == "pause" ? 0f : 1f;
        }
    }

    private static void Warn(string text)
    {
        Alert = text;
        Messages.Message(RimText.Get("自家告急 · ") + text + RimText.Get("，请切回自己基地查看。"), MessageTypeDefOf.ThreatBig, false);
    }

    // The guest is looking at the remote mailbox; their own originals stay
    // in the local stack. Notify once on actual delivery, never on a snapshot.
    [HarmonyPatch(typeof(LetterStack), nameof(LetterStack.ReceiveLetter),
        new[] { typeof(Letter), typeof(string), typeof(int), typeof(bool) })]
    private static class UrgentMail
    {
        private static void Postfix(LetterStack __instance, Letter __0, int __2)
        {
            if (__2 > 0 || __0?.def == null || !Applies || !ReferenceEquals(Find.LetterStack, __instance) ||
                !__instance.LettersListForReading.Contains(__0)) return;
            if (__0.def != LetterDefOf.ThreatBig && __0.def != LetterDefOf.ThreatSmall &&
                __0.def != LetterDefOf.NegativeEvent && __0.def != LetterDefOf.Death &&
                __0.def != LetterDefOf.GameEnded) return;
            try
            {
                if (!ReplicaClientManager.IsReplicaMap(__0.lookTargets?.PrimaryTarget.Map))
                    Warn(__0.Label.Resolve());
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[RimSphere] 无法显示自家警报 {ex.GetType().Name}", 8673510);
            }
        }
    }

    internal static void CheckHome()
    {
        if (!Applies)
        {
            Alert = "";
            _nextFireCheck = 0;
            _fire = false;
            return;
        }
        long now = Environment.TickCount64;
        if (now < _nextFireCheck) return;
        _nextFireCheck = now + 1000;
        // Home-area fire is a native alert, usually without an arrival letter.
        bool burning = false;
        foreach (var map in Find.Maps)
        {
            if (map == null || map.Disposed || ReplicaClientManager.IsReplicaMap(map) || !map.IsPlayerHome ||
                map.areaManager?.Home is not { } area || map.listerThings == null) continue;
            foreach (var fire in map.listerThings.ThingsOfDef(ThingDefOf.Fire))
            {
                if (!fire.Spawned || !fire.Position.InBounds(map) || !area[fire.Position] || fire.Position.Fogged(map)) continue;
                burning = true;
                break;
            }
            if (burning) break;
        }
        if (burning && !_fire) Warn(RimText.Get("家园区域起火"));
        _fire = burning;
    }
}
