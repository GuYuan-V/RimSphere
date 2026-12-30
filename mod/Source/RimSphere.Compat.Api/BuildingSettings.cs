using System.Globalization;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("RimSphere")]
[assembly: InternalsVisibleTo("RimSphere.Tests")]

namespace RimSphere.Compat.Api;

/// <summary>Optional API for a bounded, synchronous setting on a player's building.</summary>
public interface IBuildingSettingsHost : IRimSphereCompatHost
{
    /// <summary>
    /// Register during Initialize, using the exact ThingComp type. Read must be
    /// side-effect free. TrySet runs on the authority and must check game rules.
    /// ApplyReplica updates display state only. Use 0..1 for a switch.
    /// </summary>
    IBuildingSetting<T> RegisterBuildingSetting<T>(string key, int version, int min, int max,
        Func<T, int> read, Func<T, int, bool> trySet, Action<T, int> applyReplica) where T : class;
}

public interface IBuildingSetting<in T> where T : class
{
    /// <summary>
    /// Call on the game thread. True means applied locally on the authority,
    /// or enqueued on the replica. Never fall back to a local write on failure.
    /// </summary>
    bool TryRequest(T component, int desired);
}

internal interface IBuildingSettingTransport
{
    bool Supports(Type componentType);
    bool Request(BuildingSetting setting, object component, int desired);
}

public sealed partial class CompatRegistry
{
    private sealed class Registration(string id, string target)
    {
        internal readonly string Id = id;
        internal readonly string Target = target;
        internal readonly HashSet<string> Optional = [];
        internal readonly HashSet<string> Nodes = [];
        internal readonly Dictionary<string, bool> Rules = new(StringComparer.OrdinalIgnoreCase);
        internal readonly List<BuildingSetting> Settings = [];
        internal readonly List<SyncChannel> Channels = [];
    }

    private Registration? _pending;
    private int _settingCount;
    private readonly Dictionary<Type, List<BuildingSetting>> _settings = [];
    internal IBuildingSettingTransport? BuildingTransport { get; init; }
    internal bool HasBuildingSettings => _settingCount != 0;
    internal List<BuildingSetting>? SettingsFor(Type type) => _settings.GetValueOrDefault(type);

    public IBuildingSetting<T> RegisterBuildingSetting<T>(string key, int version, int min, int max,
        Func<T, int> read, Func<T, int, bool> trySet, Action<T, int> applyReplica) where T : class
    {
        static bool Valid(string name) => name is { Length: > 0 and <= 80 } &&
            name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
        var scope = _pending ?? throw new InvalidOperationException("Register only during Initialize.");
        if (BuildingTransport == null || !BuildingTransport.Supports(typeof(T)))
            throw new NotSupportedException("A concrete ThingComp type is required.");
        if (!Valid(scope.Id) || !Valid(scope.Target) || !Valid(key) || version is < 1 or > 65535 || min >= max)
            throw new ArgumentException("Invalid module, package, key, version or setting range.");
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(trySet);
        ArgumentNullException.ThrowIfNull(applyReplica);
        if (scope.Settings.Count >= 8 || _settingCount + scope.Settings.Count >= 256 ||
            (SettingsFor(typeof(T))?.Count ?? 0) + scope.Settings.Count(s => s.ComponentType == typeof(T)) >= 12 ||
            scope.Settings.Any(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Duplicate setting or registration limit reached ({key}).");
        var setting = new BuildingSetting<T>(this, scope.Id.ToLowerInvariant(), scope.Target.ToLowerInvariant(),
            key.ToLowerInvariant(), version, min, max, read, trySet, applyReplica);
        scope.Settings.Add(setting);
        return setting;
    }
}

// A packet can only select an already registered local callback. It cannot name
// a CLR member, supply executable code or reach an unregistered subtype.
internal abstract class BuildingSetting
{
    internal const string Prefix = "rs1:";
    internal abstract Type ComponentType { get; }
    internal readonly string Key;
    protected readonly string Module;
    private readonly int _min, _max;
    internal bool Published;
    private readonly long _schema;

    protected BuildingSetting(Type component, string module, string target, string key, int version, int min, int max)
    {
        Key = key;
        Module = module;
        _min = min;
        _max = max;
        string signature = FormattableString.Invariant(
            $"rs1:{target}:{module}:{key}:{version}:{min}:{max}:{component.Assembly.GetName().Name}:{component.FullName}");
        _schema = Tag(1469598103934665603L, signature);
    }

    // Stable schema discriminator shared with ComponentSyncDef. Not an authorization token.
    internal static long Tag(long seed, string text)
    {
        foreach (char ch in text) seed = unchecked((seed ^ ch) * 1099511628211L);
        return unchecked(seed * 1099511628211L);
    }

    internal long Schema(string defName) => Tag(_schema, defName);
    protected bool Valid(int value) => value >= _min && value <= _max;
    internal string Command(byte slot, string defName) =>
        string.Create(CultureInfo.InvariantCulture, $"{Prefix}{slot}:{Schema(defName):X16}");

    internal static bool TryGetSlot(string command, out byte slot)
    {
        slot = 0;
        if (!command.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var suffix = command.AsSpan(Prefix.Length);
        int separator = suffix.Length - 17;
        return separator is >= 1 and <= 3 && suffix[separator] == ':' &&
            (separator == 1 || suffix[0] != '0') &&
            byte.TryParse(suffix[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out slot);
    }

    internal abstract bool TryRead(object component, out int value);
    internal abstract bool TrySet(object component, int desired);
    internal abstract bool ApplyReplica(object component, int value);
}

internal sealed class BuildingSetting<T>(CompatRegistry registry, string module, string target, string key,
    int version, int min, int max, Func<T, int> read, Func<T, int, bool> trySet, Action<T, int> applyReplica)
    : BuildingSetting(typeof(T), module, target, key, version, min, max), IBuildingSetting<T> where T : class
{
    internal override Type ComponentType => typeof(T);
    private bool _busy, _warned;
    private bool Ready(object component) => Published && !_busy && component?.GetType() == typeof(T);

    private bool Fail(Exception ex)
    {
        if (!_warned) registry.LogWarning($"{Module}.{Key} failed: {ex.GetBaseException().Message}");
        _warned = true;
        return false;
    }

    public bool TryRequest(T component, int desired) =>
        Ready(component) && Valid(desired) && registry.BuildingTransport!.Request(this, component, desired);

    internal override bool TryRead(object component, out int value)
    {
        value = 0;
        if (!Ready(component)) return false;
        _busy = true;
        try { value = read((T)component); return Valid(value); }
        catch (Exception e) { return Fail(e); }
        finally { _busy = false; }
    }

    internal override bool TrySet(object component, int desired) => Set(component, desired, replica: false);
    internal override bool ApplyReplica(object component, int value) => Set(component, value, replica: true);

    private bool Set(object component, int value, bool replica)
    {
        if (!Ready(component) || !Valid(value)) return false;
        _busy = true;
        try
        {
            var comp = (T)component;
            if (read(comp) == value) return true;
            if (replica) applyReplica(comp, value);
            else if (!trySet(comp, value)) return false;
            return read(comp) == value;
        }
        catch (Exception e) { return Fail(e); }
        finally { _busy = false; }
    }
}
