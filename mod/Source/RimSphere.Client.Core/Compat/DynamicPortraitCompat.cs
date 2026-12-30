using System.Reflection;
using Verse;

namespace RimSphere.Client.Compat;

// The 1.6 portrait add-on looks up the original assembly name in its static
// initializer. The 1.7 mood bar kept the type and method but renamed the DLL.
// Resolve only this failed lookup from that caller, using already loaded code.
internal static class DynamicPortraitCompat
{
    private static Assembly? portrait;
    private static Assembly? moodBar;

    internal static void Install()
    {
        if (portrait != null) return;
        if (!ModsConfig.IsActive("nals.dynamicportraits") ||
            !ModsConfig.IsActive("crashm.colorcodedmoodbar.11")) return;
        try
        {
            var loaded = AppDomain.CurrentDomain.GetAssemblies();
            if (loaded.Any(a => a.GetName().Name == "CMColoredMoodBar")) return;
            var source = loaded.FirstOrDefault(a => a.GetName().Name == "DynamicPortrait");
            var target = loaded.FirstOrDefault(a => a.GetName().Name == "ColoredMoodBar17");
            if (source?.GetType("DynamicPortrait.HarmonyPatches") == null ||
                target?.GetType("ColoredMoodBar13.MoodPatch")?.GetMethod("DrawColonist",
                    BindingFlags.Static | BindingFlags.Public) == null) return;
            portrait = source;
            moodBar = target;
            AppDomain.CurrentDomain.AssemblyResolve += ResolveMoodBar;
        }
        catch (Exception e)
        {
            Log.WarningOnce($"[RimSphere] 动态头像与心情条兼容检查失败：{e.Message}", 506339);
        }
    }

    private static Assembly? ResolveMoodBar(object? sender, ResolveEventArgs e) =>
        ReferenceEquals(e.RequestingAssembly, portrait) &&
        (e.Name == "CMColoredMoodBar" || e.Name.StartsWith("CMColoredMoodBar,", StringComparison.Ordinal))
            ? moodBar : null;
}
