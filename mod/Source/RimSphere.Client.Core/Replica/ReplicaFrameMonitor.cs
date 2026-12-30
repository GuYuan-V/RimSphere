using System.Diagnostics;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

// Main thread only. Measure between consecutive calls, even if no packet arrives
// for a long time. Do not blame a gap between callbacks on the next packet.
internal static class ReplicaFrameMonitor
{
    private static LiveReplicaMapParent? _session;
    private static long _begin, _drain, _playback, _end, _lastReport;
    private static double _sumMs, _resMs, _itmMs, _pwnMs, _fldMs, _envMs, _extMs;
    private static TimeSpan _paused;
    private static int _gen2;
    private static bool _focused, _loading;

    internal static void Begin()
    {
        var session = ReplicaClientManager.ActiveParent;
        if (session == null || ReplicaClientManager.ActiveMap is not { Disposed: false })
        {
            _session = null;
            return;
        }

        long now = Stopwatch.GetTimestamp();
        TimeSpan paused = GC.GetTotalPauseDuration();
        int gen2 = GC.CollectionCount(2);
        bool focused = Application.isFocused;
        bool loading = LongEventHandler.AnyEventNowOrWaiting;
        if (!ReferenceEquals(_session, session))
        {
            _session = session;
            _lastReport = 0;
        }
        else if (now - _begin >= Stopwatch.Frequency / 8 &&
                 (_lastReport == 0 || now - _lastReport >= 5 * Stopwatch.Frequency ||
                  now - _begin >= 2 * Stopwatch.Frequency))
        {
            _lastReport = now;
            double gap = Milliseconds(_begin, now);
            string phases = _drain >= _begin && _playback >= _drain && _end >= _playback
                ? $"同步内 {Milliseconds(_begin, _end):0.0} ms（收件与应用 {Milliseconds(_begin, _drain):0.0}，地图与移动 {Milliseconds(_drain, _playback):0.0}，其余 {Milliseconds(_playback, _end):0.0}），回调外 {Milliseconds(_end, now):0.0} ms"
                : "上一轮同步未完整结束";
            string breakdown = Milliseconds(_begin, _drain) >= 80.0
                ? $"，细分[汇总 {_sumMs:0.0}，研究 {_resMs:0.0}，物品 {_itmMs:0.0}，人物 {_pwnMs:0.0}，建筑 {_fldMs:0.0}，环境货箱 {_envMs:0.0}，扩展 {_extMs:0.0}]"
                : string.Empty;
            RimSphereLog.Diagnostic("REPLICA", $"客机长帧 {gap:0} ms，{phases}{breakdown}，焦点 {_focused}→{focused}，后台运行 {Application.runInBackground}，{FocusHistory()}加载 {_loading}→{loading}，GC 暂停 {(paused - _paused).TotalMilliseconds:0.0} ms，二代回收 {gen2 - _gen2} 次。");
            // Do not count optional engine diagnostics or the log's stack trace as packet work.
            now = Stopwatch.GetTimestamp();
        }

        _begin = now;
        _drain = _playback = _end = 0;
        _sumMs = _resMs = _itmMs = _pwnMs = _fldMs = _envMs = _extMs = 0;
        _paused = paused;
        _gen2 = gen2;
        _focused = focused;
        _loading = loading;
    }

    internal static void RecordApplyPhases(long t0, long tSum, long tRes, long tItm, long tPwn, long tFld, long tEnv, long tExt)
    {
        if (_session == null) return;
        _sumMs += Milliseconds(t0, tSum);
        _resMs += Milliseconds(tSum, tRes);
        _itmMs += Milliseconds(tRes, tItm);
        _pwnMs += Milliseconds(tItm, tPwn);
        _fldMs += Milliseconds(tPwn, tFld);
        _envMs += Milliseconds(tFld, tEnv);
        _extMs += Milliseconds(tEnv, tExt);
    }

    internal static void AfterDrain() { if (_session != null) _drain = Stopwatch.GetTimestamp(); }
    internal static void AfterPlayback() { if (_session != null) _playback = Stopwatch.GetTimestamp(); }
    internal static void End() { if (_session != null) _end = Stopwatch.GetTimestamp(); }

    private static double Milliseconds(long from, long to) => (to - from) * (1000d / Stopwatch.Frequency);

    // With background updates disabled the engine may skip every callback while
    // unfocused. Both samples can then say "focused". Read its optional public
    // focus history only on a hitch, without requiring Waylith on other runtimes.
    private static string FocusHistory()
    {
        try
        {
            var type = Type.GetType("Waylith.EngineApplication, Waylith", throwOnError: false);
            if (type?.GetProperty("Instance")?.GetValue(null) is { } app &&
                type.GetProperty("FocusDescription")?.GetValue(app) is string description)
                return $"引擎焦点 {description}，";
        }
        catch (Exception) { /* Optional diagnostics must not block playback. */ }
        return string.Empty;
    }
}
