using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RimSphere.Compat.Api;

/// <summary>A setting or one-shot action. On a replica, true means queued for authority validation.</summary>
public interface IModRequest<in T, in V> where T : class
{
    bool TryRequest(T target, V value);
}

/// <summary>For global actions, true on a replica means queued for host validation.</summary>
public interface IGlobalModRequest<in V>
{
    bool TryRequest(V value);
}

/// <summary>Call during IRimSphereCompatModule.Initialize. Targets stay local. Values use bounded JSON.</summary>
public static class SyncExtensions
{
    /// <summary>
    /// A bidirectional setting. Keep apply a simple assignment. For effects or authority-only
    /// game rules, supply a separate trySet. Both read and filter must be side-effect free.
    /// </summary>
    public static IModRequest<T, V> Sync<T, V>(this IRimSphereCompatHost host, string key, Func<T, V> read,
        Action<T, V> apply, Func<V, bool>? valid = null, Func<T, V, bool>? trySet = null,
        Func<T, bool>? filter = null, int version = 1) where T : class
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(apply);
        return Registry(host).Bind(key, version, read, apply, valid, trySet ?? ((t, v) => { apply(t, v); return true; }), filter);
    }

    /// <summary>Authority to replicas only. No command is accepted for this channel.</summary>
    public static void Mirror<T, V>(this IRimSphereCompatHost host, string key, Func<T, V> read,
        Action<T, V> apply, Func<T, bool>? filter = null, int version = 1) where T : class
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(apply);
        Registry(host).Bind(key, version, read, apply, null, null, filter);
    }

    /// <summary>A request only. Check the target's current game rules inside execute before changing it.</summary>
    public static IModRequest<T, V> On<T, V>(this IRimSphereCompatHost host, string key,
        Func<T, V, bool> execute, Func<V, bool>? valid = null, Func<T, bool>? filter = null,
        int version = 1) where T : class
    {
        ArgumentNullException.ThrowIfNull(execute);
        return Registry(host).Bind(key, version, null, null, valid, execute, filter);
    }

    /// <summary>
    /// Bidirectional global colony/world state (GameComponent, WorldComponent, static settings).
    /// Supports up to 16 KB UTF-8 JSON with automatic change deduplication (0 bytes when idle).
    /// </summary>
    public static IGlobalModRequest<V> SyncGlobal<V>(this IRimSphereCompatHost host, string key,
        Func<V> read, Action<V> apply, Func<V, bool>? valid = null, Func<V, bool>? trySet = null,
        int version = 1)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(apply);
        return Registry(host).BindGlobal(key, version, read, apply, valid, trySet ?? (v => { apply(v); return true; }));
    }

    /// <summary>Authority-to-replica read-only global colony/world mirror (up to 16 KB UTF-8 JSON).</summary>
    public static void MirrorGlobal<V>(this IRimSphereCompatHost host, string key,
        Func<V> read, Action<V> apply, int version = 1)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(apply);
        Registry(host).BindGlobal(key, version, read, apply, null, null);
    }

    /// <summary>Global one-shot host command (up to 16 KB UTF-8 JSON). Validate game rules inside execute.</summary>
    public static IGlobalModRequest<V> OnGlobal<V>(this IRimSphereCompatHost host, string key,
        Func<V, bool> execute, Func<V, bool>? valid = null, int version = 1)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return Registry(host).BindGlobal(key, version, null, null, valid, execute);
    }

    private static CompatRegistry Registry(IRimSphereCompatHost host) => host as CompatRegistry ??
        throw new NotSupportedException("RimSphere sync channels require a compatible host.");
}

internal interface ISyncTransport
{
    bool Supports(Type target);
    bool CanRequest { get; }
    bool Request(SyncChannel channel, object target, string value);
    bool RequestGlobal(SyncChannel channel, string value) => false;
}

public sealed partial class CompatRegistry
{
    internal ISyncTransport? SyncTransport { get; init; }
    private readonly Dictionary<string, SyncChannel> _channels = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, SyncChannel[]> _readers = [];
    internal bool HasMirrors { get; private set; }
    internal SyncChannel? Channel(string schema) => _channels.GetValueOrDefault(schema);
    internal IEnumerable<SyncChannel> Channels => _channels.Values;

    internal SyncChannel[] ReadersFor(Type type)
    {
        if (!_readers.TryGetValue(type, out var readers))
            _readers.Add(type, readers = _channels.Values.Where(c => c.CanRead && c.TargetType.IsAssignableFrom(type)).ToArray());
        return readers;
    }

    internal IModRequest<T, V> Bind<T, V>(string key, int version, Func<T, V>? read, Action<T, V>? apply,
        Func<V, bool>? valid, Func<T, V, bool>? execute, Func<T, bool>? filter) where T : class
    {
        static bool Name(string name) => name is { Length: > 0 and <= 80 } &&
            name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
        var scope = _pending ?? throw new InvalidOperationException("Register only during Initialize.");
        if (SyncTransport == null || !SyncTransport.Supports(typeof(T)))
            throw new NotSupportedException("Expected Map, MapComponent, a supported Thing or ThingComp.");
        if (typeof(V) == typeof(object) || typeof(V).IsInterface || typeof(V).IsAbstract ||
            typeof(Delegate).IsAssignableFrom(typeof(V)) || SyncTransport.Supports(typeof(V)))
            throw new NotSupportedException("Use a simple concrete JSON value, not a game reference.");
        if (!Name(scope.Id) || (scope.Target.Length > 0 && !Name(scope.Target)) || !Name(key) || version is < 1 or > 65535)
            throw new ArgumentException("Invalid module, package, channel name or version.");
        var channel = new SyncChannel<T, V>(this, scope.Id, scope.Target, key, version, read, apply, valid, execute, filter);
        if (scope.Channels.Count >= 32 || _channels.Count + scope.Channels.Count >= 256 ||
            _channels.ContainsKey(channel.Schema) ||
            scope.Channels.Any(c => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase) || c.Schema == channel.Schema))
            throw new InvalidOperationException($"Duplicate channel or registration limit reached ({key}).");
        scope.Channels.Add(channel);
        return channel;
    }

    internal IGlobalModRequest<V> BindGlobal<V>(string key, int version, Func<V>? read, Action<V>? apply,
        Func<V, bool>? valid, Func<V, bool>? execute)
    {
        static bool Name(string name) => name is { Length: > 0 and <= 80 } &&
            name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
        var scope = _pending ?? throw new InvalidOperationException("Register only during Initialize.");
        if (SyncTransport == null)
            throw new NotSupportedException("RimSphere sync transport is unavailable.");
        if (typeof(V) == typeof(object) || typeof(V).IsInterface || typeof(V).IsAbstract ||
            typeof(Delegate).IsAssignableFrom(typeof(V)) || SyncTransport.Supports(typeof(V)))
            throw new NotSupportedException("Use a simple concrete JSON value, not a game reference.");
        if (!Name(scope.Id) || (scope.Target.Length > 0 && !Name(scope.Target)) || !Name(key) || version is < 1 or > 65535)
            throw new ArgumentException("Invalid module, package, channel name or version.");
        var channel = new SyncChannel<object, V>(
            this, scope.Id, scope.Target, key, version,
            read == null ? null : _ => read(),
            apply == null ? null : (_, v) => apply(v),
            valid,
            execute == null ? null : (_, v) => execute(v),
            null,
            isGlobal: true,
            maxBytes: 16384);
        if (scope.Channels.Count >= 32 || _channels.Count + scope.Channels.Count >= 256 ||
            _channels.ContainsKey(channel.Schema) ||
            scope.Channels.Any(c => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase) || c.Schema == channel.Schema))
            throw new InvalidOperationException($"Duplicate channel or registration limit reached ({key}).");
        scope.Channels.Add(channel);
        return new GlobalRequestAdapter<V>(channel);
    }

    private sealed class GlobalRequestAdapter<V>(SyncChannel<object, V> inner) : IGlobalModRequest<V>
    {
        public bool TryRequest(V value) => inner.TryRequestGlobal(SyncChannel.GlobalTargetToken, value);
    }
}

// Wire data can only select a registered local callback. No reflected methods,
// type names, field paths, or code are supplied by a peer.
internal abstract class SyncChannel
{
    internal readonly string Key, Schema;
    internal readonly Type TargetType;
    internal readonly bool CanRead, CanWrite, IsGlobal;
    internal readonly int MaxBytes;
    internal bool Published;
    protected readonly CompatRegistry Registry;
    [ThreadStatic] protected static bool InCallback;
    private bool _warned;
    protected static readonly JsonSerializerOptions Options = new()
    {
        // This JSON is a UTF-8 packet value, never embedded in HTML. Preserve
        // multibyte text so the same limit applies in both directions.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        MaxDepth = 8, IncludeFields = true, RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    protected static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    protected SyncChannel(CompatRegistry registry, string module, string package, string key, int version,
        Type target, Type value, bool canRead, bool canWrite, bool isGlobal = false, int maxBytes = 1024)
    {
        Registry = registry;
        Key = key;
        TargetType = target;
        CanRead = canRead;
        CanWrite = canWrite;
        IsGlobal = isGlobal;
        MaxBytes = maxBytes;
        string signature = FormattableString.Invariant(
            $"rs2:{module.ToLowerInvariant()}:{package.ToLowerInvariant()}:{key.ToLowerInvariant()}:{version}:{target.Assembly.GetName().Name}:{target.FullName}:{value.Assembly.GetName().Name}:{value.FullName}:{canRead}:{canWrite}:{(isGlobal ? "g" : "e")}");
        Schema = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature)).AsSpan(0, 16));
    }

    protected bool Failed(Exception e)
    {
        if (!_warned)
        {
            _warned = true;
            Registry.LogWarning($"Sync channel '{Key}' failed safely ({e.GetType().Name}).");
        }
        return false;
    }

    internal bool TryRead(object target, out string value) => TrySample(target, out value, out _);
    internal bool TryReadGlobal(out string value) => TrySample(GlobalTarget.Instance, out value, out _);
    internal bool TryExecuteGlobal(string value) => TryExecute(GlobalTarget.Instance, value);
    internal bool TryApplyGlobal(string value) => TryApply(GlobalTarget.Instance, value);
    internal abstract bool TrySample(object target, out string value, out bool filtered);
    internal abstract bool TryExecute(object target, string value);
    internal abstract bool TryApply(object target, string value);
    internal static readonly object GlobalTargetToken = GlobalTarget.Instance;
    private sealed class GlobalTarget { public static readonly GlobalTarget Instance = new(); }
}

internal sealed class SyncChannel<T, V>(CompatRegistry registry, string module, string package, string key, int version,
    Func<T, V>? read, Action<T, V>? apply, Func<V, bool>? valid, Func<T, V, bool>? execute, Func<T, bool>? filter,
    bool isGlobal = false, int maxBytes = 1024)
    : SyncChannel(registry, module, package, key, version, typeof(T), typeof(V), read != null, execute != null, isGlobal, maxBytes),
      IModRequest<T, V> where T : class
{
    private bool Accept(V value) => value != null &&
        (value is not Enum e || Enum.IsDefined(e.GetType(), e)) && (valid == null || valid(value));

    private bool Bounded(string json) => json is { Length: > 0 } && json.Length <= MaxBytes && Utf8.GetByteCount(json) <= MaxBytes;

    private bool Encode(V value, out string json)
    {
        json = "";
        int strMax = Math.Max(0, MaxBytes - 2);
        if (!Accept(value) || (value is string s && (s.Length > strMax || Utf8.GetByteCount(s) > strMax))) return false;
        string text = JsonSerializer.Serialize(value, Options);
        if (!Bounded(text)) return false;
        json = text;
        return true;
    }

    public bool TryRequest(T target, V value)
    {
        if (!Published || !CanWrite || InCallback || Registry.SyncTransport is not { CanRequest: true } transport) return false;
        try
        {
            InCallback = true;
            if (target == null || filter?.Invoke(target) == false || !Encode(value, out string json)) return false;
            InCallback = false; // Local play enters TryExecute synchronously.
            return transport.Request(this, target, json);
        }
        catch (Exception e) { return Failed(e); }
        finally { InCallback = false; }
    }

    internal bool TryRequestGlobal(T dummyTarget, V value)
    {
        if (!Published || !CanWrite || !IsGlobal || InCallback || Registry.SyncTransport is not { CanRequest: true } transport) return false;
        try
        {
            InCallback = true;
            if (!Encode(value, out string json)) return false;
            InCallback = false;
            return transport.RequestGlobal(this, json);
        }
        catch (Exception e) { return Failed(e); }
        finally { InCallback = false; }
    }

    internal override bool TrySample(object target, out string value, out bool filtered)
    {
        filtered = false;
        value = "";
        if (!Published || read == null || InCallback || target is not T typed) return false;
        try
        {
            InCallback = true;
            if (filter?.Invoke(typed) == false)
            {
                filtered = true;
                return false;
            }
            return Encode(read(typed), out value);
        }
        catch (Exception e) { return Failed(e); }
        finally { InCallback = false; }
    }

    internal override bool TryExecute(object target, string value) => CanWrite && Dispatch(target, value, true);
    internal override bool TryApply(object target, string value) => CanRead && Dispatch(target, value, false);

    private bool Dispatch(object target, string json, bool authority)
    {
        if (!Published || InCallback || target is not T typed) return false;
        try
        {
            InCallback = true;
            if (!Bounded(json) || filter?.Invoke(typed) == false) return false;
            var value = JsonSerializer.Deserialize<V>(json, Options);
            if (value == null || !Accept(value)) return false;
            if (authority) return execute!(typed, value);
            apply!(typed, value);
            return true;
        }
        catch (JsonException) { return false; }
        catch (Exception e) { return Failed(e); }
        finally { InCallback = false; }
    }
}
