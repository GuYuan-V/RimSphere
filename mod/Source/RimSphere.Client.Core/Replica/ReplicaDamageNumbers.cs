using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// Show host damage at the impact cell, falling back to injury deltas for
/// older hosts and hits dropped by the per-frame visual budget.
/// </summary>
internal static class ReplicaDamageNumbers
{
    private readonly struct Entry(Vector3 worldPos, string text, Color color, float spawnTime, float xOffset)
    {
        public readonly Vector3 WorldPos = worldPos;
        public readonly string Text = text;
        public readonly Color Color = color;
        public readonly float SpawnTime = spawnTime;
        public readonly float XOffset = xOffset;
    }

    private const float DurationSec = 1.15f;
    private const int MaxEntries = 64;
    private static readonly List<Entry> Entries = new();
    private static readonly Dictionary<int, float> DirectEmitTimes = new();
    private static int _seq;

    internal static void Emit(Pawn pawn, float damage)
    {
        if (!RimSphereMod.Settings.ShowReplicaDamageNumbers || !float.IsFinite(damage) || damage < 0.5f ||
            pawn == null || !pawn.Spawned || !ReplicaClientManager.IsReplicaMap(pawn.Map))
            return;
        // A single health row aggregates all hits since the previous update.
        // Consume the match once, so a later unrelated wound can still be shown.
        bool bound = ReplicaClientManager.TryGetPuppetState(pawn, out var st);
        if (bound && DirectEmitTimes.Remove(st.RemoteThingId, out float last) && Time.realtimeSinceStartup - last < 1.5f)
            return;

        if (!pawn.Position.Fogged(pawn.Map))
            Add(bound ? st.CurrentDrawPos : pawn.DrawPos, pawn, pawn.thingIDNumber, damage);
    }

    internal static void EmitFromVisual(RimSphere.Protocol.CombatVisualEvent fx)
    {
        if (!RimSphereMod.Settings.ShowReplicaDamageNumbers || !float.IsFinite(fx.Value) || fx.Value < 0.5f ||
            ReplicaClientManager.ActiveMap is not { } map || !ReplicaClientManager.IsReplicaMap(map))
            return;

        IntVec3 cell = new((int)MathF.Floor(fx.TargetX), 0, (int)MathF.Floor(fx.TargetZ));
        if (!cell.InBounds(map)) return;

        // Spawning the puppet can be delayed, and fatal hits can arrive after
        // despawn. Neither the pulse nor its matching key depends on a local pawn.
        if (fx.SourceThingId > 0)
        {
            if (DirectEmitTimes.Count >= 512) DirectEmitTimes.Clear();
            DirectEmitTimes[fx.SourceThingId] = Time.realtimeSinceStartup;
        }
        if (cell.Fogged(map)) return;
        Pawn? pawn = fx.SourceThingId > 0 && ReplicaClientManager.TryResolveRemoteThing(fx.SourceThingId, out var thing)
            ? thing as Pawn
            : null;
        Add(new Vector3(fx.TargetX, 0f, fx.TargetZ), pawn, fx.SourceThingId, fx.Value);
    }

    private static void Add(Vector3 pos, Pawn? pawn, int seed, float damage)
    {
        string label = Math.Max(1, (int)MathF.Round(damage)).ToString();
        Color color = pawn?.Faction == Faction.OfPlayer
            ? new Color(1f, 0.36f, 0.30f)
            : new Color(1f, 0.96f, 0.84f);
        float xOff = (((seed * 37 + _seq++) & 7) - 3.5f) * 0.14f;
        if (Entries.Count >= MaxEntries) Entries.RemoveAt(0);
        Entries.Add(new Entry(pos, label, color, Time.realtimeSinceStartup, xOff));
    }

    internal static void Draw()
    {
        if (Entries.Count == 0 || Find.CurrentMap is not { } map ||
            !ReplicaClientManager.IsReplicaMap(map) || Find.Camera == null)
            return;

        float now = Time.realtimeSinceStartup;
        GameFont prevFont = Text.Font;
        TextAnchor prevAnchor = Text.Anchor;
        Color prevColor = GUI.color;
        try
        {
            Text.Font = GameFont.Medium;
            Text.Anchor = TextAnchor.MiddleCenter;
            for (int i = Entries.Count - 1; i >= 0; i--)
            {
                var e = Entries[i];
                float age = now - e.SpawnTime;
                IntVec3 cell = e.WorldPos.ToIntVec3();
                if (age >= DurationSec || !cell.InBounds(map) || cell.Fogged(map))
                {
                    Entries.RemoveAt(i);
                    continue;
                }
                Vector3 worldPos = e.WorldPos + new Vector3(e.XOffset, 0f, 0.55f + age * 1.05f);
                Vector3 screen = Find.Camera.WorldToScreenPoint(worldPos);
                if (screen.z <= 0f) continue;

                float sx = screen.x / Prefs.UIScale;
                float sy = Verse.UI.screenHeight - (screen.y / Prefs.UIScale);
                float alpha = age > 0.70f ? Mathf.Clamp01(1f - (age - 0.70f) / 0.45f) : 1f;
                Rect rect = new(sx - 36f, sy - 14f, 72f, 28f);

                GUI.color = new Color(0f, 0f, 0f, 0.85f * alpha);
                Widgets.Label(new Rect(rect.x + 1f, rect.y + 1f, rect.width, rect.height), e.Text);
                GUI.color = new Color(e.Color.r, e.Color.g, e.Color.b, alpha);
                Widgets.Label(rect, e.Text);
            }
        }
        finally
        {
            Text.Font = prevFont;
            Text.Anchor = prevAnchor;
            GUI.color = prevColor;
        }
    }

    internal static void Clear()
    {
        Entries.Clear();
        DirectEmitTimes.Clear();
    }
}
