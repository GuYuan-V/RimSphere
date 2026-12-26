namespace RimSphere.Compat.Api;

/// <summary>
/// Stable extension contract for third-party / L3 mod compatibility adapters.
/// Adapters register dynamically without modifying RimSphere core assemblies.
/// </summary>
public interface IRimSphereCompatModule
{
    string ModuleId { get; }
    string TargetModPackageId { get; }
    void Initialize(IRimSphereCompatHost host);
}

public interface IRimSphereCompatHost
{
    /// <summary>Declares a mod packageId as safe client-only UI/visual/localization so it never triggers core mod mismatch.</summary>
    void RegisterClientOptionalMod(string packageId);

    /// <summary>Registers a gizmo type name or prefix to ignore or map during remote gizmo projection.</summary>
    void RegisterGizmoProjectionRule(string typeOrKeyPrefix, bool allowRemoteTrigger);

    /// <summary>Registers a cross-save Scribe node name to scrub when transferring pawns between colonies.</summary>
    void RegisterPawnTransferScrubNode(string xmlNodeName);

    void LogInfo(string message);
    void LogWarning(string message);
}

public sealed class CompatRegistry : IRimSphereCompatHost
{
    private readonly List<IRimSphereCompatModule> _loadedModules = new();
    private readonly HashSet<string> _extraClientOptionalMods = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _gizmoRules = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _scrubNodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Action<string>? _infoSink;
    private readonly Action<string>? _warnSink;

    public CompatRegistry(Action<string>? infoSink = null, Action<string>? warnSink = null)
    {
        _infoSink = infoSink;
        _warnSink = warnSink;
    }

    public IReadOnlyList<IRimSphereCompatModule> LoadedModules => _loadedModules;
    public IReadOnlyCollection<string> ExtraClientOptionalMods => _extraClientOptionalMods;
    public IReadOnlyDictionary<string, bool> GizmoRules => _gizmoRules;
    public IReadOnlyCollection<string> PawnTransferScrubNodes => _scrubNodes;

    public bool TryRegisterModule(IRimSphereCompatModule module, Func<string, bool> isModActive)
    {
        try
        {
            if (!string.IsNullOrEmpty(module.TargetModPackageId) && !isModActive(module.TargetModPackageId))
                return false;

            module.Initialize(this);
            _loadedModules.Add(module);
            LogInfo($"Loaded compat adapter '{module.ModuleId}' for '{module.TargetModPackageId}'.");
            return true;
        }
        catch (Exception ex)
        {
            LogWarning($"Compat adapter '{module.ModuleId}' failed safely and was skipped: {ex.Message}");
            return false;
        }
    }

    public void RegisterClientOptionalMod(string packageId)
    {
        if (!string.IsNullOrWhiteSpace(packageId))
            _extraClientOptionalMods.Add(packageId.Trim().ToLowerInvariant());
    }

    public void RegisterGizmoProjectionRule(string typeOrKeyPrefix, bool allowRemoteTrigger)
    {
        if (!string.IsNullOrWhiteSpace(typeOrKeyPrefix))
            _gizmoRules[typeOrKeyPrefix.Trim()] = allowRemoteTrigger;
    }

    public void RegisterPawnTransferScrubNode(string xmlNodeName)
    {
        if (!string.IsNullOrWhiteSpace(xmlNodeName))
            _scrubNodes.Add(xmlNodeName.Trim());
    }

    public void LogInfo(string message) => _infoSink?.Invoke("[RimSphere.Compat] " + message);
    public void LogWarning(string message) => _warnSink?.Invoke("[RimSphere.Compat] " + message);
}
