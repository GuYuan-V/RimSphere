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
    /// <summary>Declare a client-only UI, visual or language package.</summary>
    void RegisterClientOptionalMod(string packageId);

    /// <summary>Registers a gizmo type name or prefix to ignore or map during remote gizmo projection.</summary>
    void RegisterGizmoProjectionRule(string typeOrKeyPrefix, bool allowRemoteTrigger);

    /// <summary>Registers a cross-save Scribe node name to scrub when transferring pawns between colonies.</summary>
    void RegisterPawnTransferScrubNode(string xmlNodeName);

    void LogInfo(string message);
    void LogWarning(string message);
}

public sealed partial class CompatRegistry : IBuildingSettingsHost
{
    private readonly HashSet<string> _moduleIds = new(StringComparer.OrdinalIgnoreCase);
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
        if (_pending != null) return false;
        string id = "?";
        try
        {
            id = module.ModuleId.Trim();
            string target = module.TargetModPackageId?.Trim() ?? "";
            if (target.Length != 0 && !isModActive(target))
                return false;
            if (id.Length == 0 || _moduleIds.Contains(id))
                throw new InvalidOperationException("Missing or duplicate adapter ID.");

            var pending = _pending = new Registration(id, target);
            module.Initialize(this);
            _pending = null;
            // Publish atomically after Initialize. A failed adapter must not leave
            // working command handles, mod exemptions or transfer rules behind.
            _extraClientOptionalMods.UnionWith(pending.Optional);
            _scrubNodes.UnionWith(pending.Nodes);
            foreach (var pair in pending.Rules) _gizmoRules[pair.Key] = pair.Value;
            foreach (var setting in pending.Settings)
            {
                if (!_settings.TryGetValue(setting.ComponentType, out var list))
                    _settings.Add(setting.ComponentType, list = []);
                list.Add(setting);
                setting.Published = true;
                _settingCount++;
            }
            foreach (var channel in pending.Channels)
            {
                _channels.Add(channel.Schema, channel);
                channel.Published = true;
                if (channel.CanRead) HasMirrors = true;
            }
            if (pending.Channels.Count != 0) _readers.Clear();
            _moduleIds.Add(id);
            _loadedModules.Add(module);
            return true;
        }
        catch (Exception ex)
        {
            LogWarning($"Compat adapter '{id}' failed safely and was skipped: {ex.Message}");
            return false;
        }
        finally { _pending = null; }
    }

    public void RegisterClientOptionalMod(string packageId)
    {
        if (!string.IsNullOrWhiteSpace(packageId))
            (_pending?.Optional ?? _extraClientOptionalMods).Add(packageId.Trim().ToLowerInvariant());
    }

    public void RegisterGizmoProjectionRule(string typeOrKeyPrefix, bool allowRemoteTrigger)
    {
        if (!string.IsNullOrWhiteSpace(typeOrKeyPrefix))
            (_pending?.Rules ?? _gizmoRules)[typeOrKeyPrefix.Trim()] = allowRemoteTrigger;
    }

    public void RegisterPawnTransferScrubNode(string xmlNodeName)
    {
        if (!string.IsNullOrWhiteSpace(xmlNodeName))
            (_pending?.Nodes ?? _scrubNodes).Add(xmlNodeName.Trim());
    }

    public void LogInfo(string message) => _infoSink?.Invoke("[RimSphere.Compat] " + message);
    public void LogWarning(string message) => _warnSink?.Invoke("[RimSphere.Compat] " + message);
}
