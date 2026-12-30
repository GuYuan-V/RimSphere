using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Viewer = RimSphere.Client.Replica.ReplicaClientManager;

namespace RimSphereLab;

internal static partial class Trial
{
    // Run after the animal-table checks on the isolated independent client.
    // The host is waiting for guest-ready-capture. No row, action button,
    // mod-defined worker or menu command is clicked.
    private static bool TickNativeTabs(Map map) => NativeTabs.Tick(map);

    private static class NativeTabs
    {
        private static readonly Harmony Observer = new("rimsphere.localprobe.native-tabs");
        private static readonly HashSet<MethodBase> Hooked = new();
        private static readonly Queue<MainButtonDef> Remaining = new();
        private static readonly List<string> Failed = new();
        private static readonly HashSet<string> Drawn = new();
        private static MainButtonDef? current;
        private static MethodBase? method, themedMethod;
        private static Window? themedWindow;
        private static int themedFrame = -1, themedPaints;
        private static long started, opened;
        private static int paints, replaced, skipped;
        private static bool restored;

        private static void TabPaint(MainTabWindow __instance, MethodBase __originalMethod, bool __runOriginal)
        {
            if (current == null || method != __originalMethod || Event.current?.type != EventType.Repaint ||
                __instance.def != current || Find.MainTabsRoot.OpenTab != current ||
                !Find.WindowStack.Windows.Contains(__instance) || !Viewer.IsViewingReplicaMap) return;
            if (__runOriginal) paints++;
            else if (themedFrame == Time.frameCount && themedWindow == __instance) themedPaints++;
            else replaced++;
            themedWindow = null;
        }

        // The replacement must *finish* the corresponding Draw and report
        // success in the same repaint of this exact window. A false Harmony
        // prefix, a previous opening or a suppressed original proves nothing.
        private static void ThemePaint(Window __0, bool __result, MethodBase __originalMethod, bool __runOriginal)
        {
            if (__runOriginal && __result && themedMethod == __originalMethod &&
                Event.current?.type == EventType.Repaint && current?.TabWindow == __0)
            {
                themedWindow = __0;
                themedFrame = Time.frameCount;
            }
        }

        private static void ObserveTheme(MainButtonDef tab)
        {
            themedMethod = null;
            themedWindow = null;
            themedFrame = -1;
            themedPaints = 0;
            string name = tab.defName == "Ideos" ? "Ideology" : tab.defName;
            if (!ModsConfig.IsActive("lazyfridaystudio.uirethemed." + name.ToLowerInvariant())) return;
            var type = AccessTools.TypeByName($"UIRethemed.{name}.{name}Tab");
            if (type == null) return;
            var draw = AccessTools.DeclaredMethod(type, "Draw");
            if (draw?.ReturnType != typeof(bool) || draw.GetParameters() is not [var window, _] ||
                !typeof(Window).IsAssignableFrom(window.ParameterType)) return;
            themedMethod = draw;
            if (Hooked.Add(draw))
                Observer.Patch(draw, postfix: new HarmonyMethod(typeof(NativeTabs), nameof(ThemePaint))
                    { priority = Priority.Last });
        }

        private static void WorldPaint(bool __runOriginal)
        {
            if (current == MainButtonDefOf.World && __runOriginal && Event.current?.type == EventType.Repaint &&
                WorldRendererUtility.WorldSelected && Find.WorldCamera.gameObject.activeInHierarchy)
                paints++;
        }

        private static void Skip(MainButtonDef tab, string reason)
        {
            skipped++;
            Log($"NATIVE_TAB_SKIP tab={tab.defName} reason={reason}");
        }

        private static void Fail(MainButtonDef tab, string reason)
        {
            Failed.Add(tab.defName);
            Log($"NATIVE_TAB_FAIL tab={tab.defName} reason={reason}");
        }

        private static void Restore(Map map)
        {
            if (current != null && Find.MainTabsRoot.OpenTab == current)
                Find.MainTabsRoot.EscapeCurrentTab(false);
            current = null;
            if (WorldRendererUtility.WorldSelected) CameraJumper.TryHideWorld();
            if (Find.CurrentMap != map && Viewer.ActiveMap == map) Viewer.SwitchToReplicaMap();
        }

        internal static bool Tick(Map map)
        {
            if (started == 0)
            {
                started = Now;
                if (!independent || owner || Find.CurrentMap != map || !Viewer.IsViewingReplicaMap)
                    throw new InvalidOperationException("tab sweep requires an independent client viewing a replica");
                foreach (var tab in DefDatabase<MainButtonDef>.AllDefsListForReading
                    .Where(t => t.modContentPack?.IsOfficialMod == true || t.defName == "RimSphere_MainButton")
                    .OrderBy(t => t == MainButtonDefOf.World).ThenBy(t => t.order))
                    Remaining.Enqueue(tab);
                Log($"NATIVE_TAB_BEGIN defs={Remaining.Count} map={map.uniqueID}");
            }

            if (current != null)
            {
                if (paints > 0)
                {
                    Drawn.Add(current.defName);
                    Log($"NATIVE_TAB_PAINT tab={current.defName} repaints={paints} method={method?.DeclaringType?.Name} ms={Now - opened}");
                }
                else if (themedPaints > 0)
                {
                    Drawn.Add(current.defName);
                    Log($"THEMED_TAB_PAINT tab={current.defName} repaints={themedPaints} method={themedMethod!.DeclaringType!.FullName}.Draw ms={Now - opened}");
                }
                else if (replaced > 0 && themedMethod == null)
                    Skip(current, "another patch suppressed native drawing");
                else if (Now - opened < 1600 && Now - started < 9000) return false;
                else Fail(current, "no completed repaint");
                Restore(map);
            }

            while (Remaining.TryDequeue(out var next))
            {
                // Inspect is selected by clicking a pawn, not a visible bottom tab.
                if (next.defName is "Menu" or "Inspect")
                {
                    Skip(next, next.defName == "Menu" ? "session controls excluded" : "selection-only");
                    continue;
                }
                try
                {
                    if (!next.Worker.Visible) { Skip(next, "hidden for this colony or DLC"); continue; }
                    if (next.Worker.Disabled) { Skip(next, "disabled by game"); continue; }
                    if (Now - started >= 9000) { Fail(next, "sweep exceeded 9 seconds"); continue; }
                    bool world = next == MainButtonDefOf.World;
                    if (!world && next.TabWindow == null) { Skip(next, "no tab window"); continue; }
                    method = world
                        ? AccessTools.Method(typeof(WorldInterface), nameof(WorldInterface.WorldInterfaceOnGUI))
                        : AccessTools.Method(next.TabWindow.GetType(), nameof(Window.DoWindowContents));
                    // Assign and Wildlife inherit the pawn-table implementation.
                    // Harmony needs the declaring type, not the reflected subtype.
                    if (method.ReflectedType != method.DeclaringType)
                        method = AccessTools.DeclaredMethod(method.DeclaringType, method.Name,
                            method.GetParameters().Select(p => p.ParameterType).ToArray());
                    if (Hooked.Add(method))
                        Observer.Patch(method, postfix: new HarmonyMethod(typeof(NativeTabs),
                            world ? nameof(WorldPaint) : nameof(TabPaint)) { priority = Priority.Last });
                    ObserveTheme(next);
                    current = next;
                    paints = replaced = 0;
                    opened = Now;
                    if (world) next.Worker.InterfaceTryActivate();
                    else Find.MainTabsRoot.SetCurrentTab(next, false);
                    return false;
                }
                catch (Exception ex)
                {
                    Fail(next, ex.GetBaseException().Message);
                    Restore(map);
                }
            }
            // Let the world camera and map camera complete a real frame after hiding the planet.
            if (!restored)
            {
                Restore(map);
                restored = true;
                return false;
            }
            if (Find.CurrentMap != map || Viewer.ActiveMap != map || WorldRendererUtility.WorldSelected ||
                Find.MainTabsRoot.OpenTab != null || !Viewer.IsViewingReplicaMap)
                throw new InvalidOperationException("tab sweep did not restore replica");
            Log($"NATIVE_TAB_END painted={Drawn.Count} skipped={skipped} failed={Failed.Count} restored={map.uniqueID} ms={Now - started}");
            if (Failed.Count > 0 || !Drawn.Contains("Animals") || !Drawn.Contains("RimSphere_MainButton") || !Drawn.Contains("World"))
                throw new InvalidOperationException("native tab sweep incomplete: " + string.Join(",", Failed));
            return true;
        }
    }
}
