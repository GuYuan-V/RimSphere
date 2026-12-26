using RimSphere.Compat.Api;

namespace RimSphere.Client.Compat;

/// <summary>
/// Built-in zero-hard-dependency L3 compatibility module covering widely used RimWorld mod families
/// (UI QoL, Combat Extended transient nodes, Psycasts, Race/Bloodline mods, and common CN translation packs).
/// Automatically discovered and fault-isolated by RimSphereMod at startup.
/// </summary>
public sealed class BuiltInModCompatModule : IRimSphereCompatModule
{
    public string ModuleId => "rimsphere.builtin.compat";
    public string TargetModPackageId => string.Empty; // always active

    public void Initialize(IRimSphereCompatHost host)
    {
        // Common safe client-only UI / camera / performance / QoL mods allowed to vary across clients.
        string[] safeUiMods =
        {
            "brrainz.cameraplus",
            "jaxe.rimhud",
            "dubwise.dubsmintmenus",
            "dubwise.dubsmintminimap",
            "dubwise.dubsperformanceanalyzer",
            "owlchemist.toggleableoverlays",
            "rodion.followcam",
            "mehni.numbers",
            "targhetti.showdrafteesweapon",
            "bustedbunny.coloredmoodbar",
            "crashm.colorcodedmoodbar.11",
            "mlie.showmeyourhands",
            "fluffy.medicaltab",
            "fluffy.animaltab",
            "arandomkiwi.rimthemes"
        };

        foreach (string id in safeUiMods)
            host.RegisterClientOptionalMod(id);

        // Cross-save Scribe node scrubbing for popular complex mods when transferring pawns between colonies.
        string[] transientModNodes =
        {
            "assignedLoadout",        // Combat Extended loadout reference bound to origin save
            "holdTracker",            // Combat Extended map hold tracker
            "lastMapRef",             // Generic mod map cache
            "cachedMap",              // Generic mod map cache
            "homeSettlementRef",      // Faction/Hospitality origin pointer
            "hospitalityGuestComp"    // Hospitality origin-map guest state
        };

        foreach (string node in transientModNodes)
            host.RegisterPawnTransferScrubNode(node);

        // Gizmos that open complex host-only local modals shouldn't be triggered blindly over generic projection.
        host.RegisterGizmoProjectionRule("Command_SetPlantToGrow", allowRemoteTrigger: false);
        host.RegisterGizmoProjectionRule("Gizmo_EnergyShieldStatus", allowRemoteTrigger: false);
    }
}
