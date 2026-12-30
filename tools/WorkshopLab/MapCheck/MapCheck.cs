using System;
using System.IO;
using System.Linq;
using Verse;

namespace LocalRegression;

public sealed class MapCheck : GameComponent
{
    private bool enabled;
    private int firstTick = -1;

    public MapCheck(Game game)
    {
        var args = Environment.GetCommandLineArgs();
        var profile = new DirectoryInfo(GenFilePaths.SaveDataFolderPath);
        enabled = args.Contains("-quicktest") && profile.Name == "Owner"
            && profile.Parent?.Name.StartsWith("Probe-") == true
            && profile.Parent.Name.EndsWith("-Control")
            && args.Any(a => string.Equals(a, "-savedatafolder=" + profile.FullName, StringComparison.OrdinalIgnoreCase))
            && !ModsConfig.IsActive("rimsphere.multiplayer") && !ModsConfig.IsActive("rimsphere.localprobe");
    }

    public override void GameComponentUpdate()
    {
        if (!enabled || Current.ProgramState != ProgramState.Playing) return;
        var map = Find.AnyPlayerHomeMap;
        if (map == null || map.mapPawns.FreeColonistsSpawnedCount < 1) return;
        var tick = Find.TickManager.TicksGame;
        if (firstTick == -1)
        {
            firstTick = tick;
            Log.Message($"[MapCheck] home={map.uniqueID} colonists={map.mapPawns.FreeColonistsSpawnedCount} tick={tick}");
        }
        if (tick - firstTick < 120) return;
        enabled = false;
        Log.Message($"[MapCheck] advanced home={map.uniqueID} colonists={map.mapPawns.FreeColonistsSpawnedCount} tick={tick}");
        UnityEngine.Application.Quit();
    }
}
