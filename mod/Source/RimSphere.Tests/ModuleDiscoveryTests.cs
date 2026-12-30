using System.Reflection;
using RimSphere.Compat.Api;
using Xunit;

namespace RimSphere.Tests;

public sealed class ModuleDiscoveryTests
{
    private const string Api = "RimSphere.Compat.Api";

    public abstract class Base : IRimSphereCompatModule
    {
        public string ModuleId => "rs.test.discovery";
        public string TargetModPackageId => "rs.test";
        public void Initialize(IRimSphereCompatHost host) { }
    }

    public sealed class Example : Base;
    public sealed class Probe : Base;
    public sealed class OpenGeneric<T> : Base;

    private sealed class Fake(string name, params string[] references) : Assembly
    {
        internal Type[] Types = [];
        internal bool Dynamic, NoNames, NoReferences, Partial, NoTypes;
        internal int Enumerations;
        public override bool IsDynamic => Dynamic;
        public override AssemblyName GetName() => NoNames ? throw new NotSupportedException() : new(name);
        public override AssemblyName[] GetReferencedAssemblies() => NoReferences ? throw new NotSupportedException()
            : references.Select(r => new AssemblyName(r)).ToArray();
        public override Type[] GetTypes()
        {
            Enumerations++;
            if (NoTypes) throw new TypeLoadException();
            if (Partial) throw new ReflectionTypeLoadException([null, .. Types], [new TypeLoadException()]);
            return Types;
        }
    }

    [Fact]
    public void OnlyCandidatesEnumerateTypesEvenInLargeCollections()
    {
        var common = new Fake("Shared.Common", "Assembly-CSharp", "UnityEngine.CoreModule");
        var others = Enumerable.Range(1, 1183).Select(i => new Fake($"Other{i}", "Shared.Common", "System.Runtime")).ToArray();
        var direct = new Fake("RimSphereExample.QuickSync", Api, "Shared.Common") { Types = [typeof(Example)] };
        var probe = new Fake("RimSphereLab", Api, "Assembly-CSharp") { Types = [typeof(Probe)] };
        Assert.Equal([typeof(Example), typeof(Probe)],
            ModuleDiscovery.Find([common, .. others, direct, probe]).ToArray());
        Assert.Equal(0, common.Enumerations);
        Assert.All(others, item => Assert.Equal(0, item.Enumerations));
        Assert.Equal(1, direct.Enumerations);
        Assert.Equal(1, probe.Enumerations);
    }

    [Fact]
    public void InheritedAdaptersResolveInOriginalOrderAcrossCyclesAndCaseDifferences()
    {
        var derived = new Fake("Mod.Feature", "base.bridge") { Types = [typeof(Example)] };
        var bridge = new Fake("Base.Bridge", "Common", "Mod.Feature");
        var root = new Fake("Common", Api) { Types = [typeof(Base), typeof(OpenGeneric<>), typeof(Probe)] };
        var unrelated = new Fake("Other", "Other2");
        var other = new Fake("Other2", "Other");
        Assert.Equal([typeof(Example), typeof(Probe)],
            ModuleDiscovery.Find([derived, bridge, unrelated, root, other]).ToArray());
        Assert.Equal(0, unrelated.Enumerations + other.Enumerations);
        Assert.Equal(1, bridge.Enumerations);
    }

    [Fact]
    public void MetadataFallbackSurvivesDynamicMissingAndPartiallyLoadableTypes()
    {
        var lazyBase = new Fake("LazyMod", "NotLoadedYet") { Partial = true, Types = [typeof(Example), typeof(string)] };
        var badName = new Fake("Unknown") { NoNames = true, NoTypes = true };
        var dynamicBase = new Fake("DynamicStub") { Dynamic = true, NoReferences = true };
        var indirect = new Fake("Unity.Custom", "DynamicStub") { Types = [typeof(Probe)] };
        var noRefs = new Fake("MissingMetadata") { NoReferences = true, Types = [typeof(Example)] };
        Assert.Equal([typeof(Example), typeof(Probe), typeof(Example)],
            ModuleDiscovery.Find([lazyBase, badName, dynamicBase, indirect, noRefs]).ToArray());
        Assert.Equal(1, badName.Enumerations);
        Assert.Equal(1, dynamicBase.Enumerations);
    }

    [Fact]
    public void RealAssemblyMetadataFindsOnlyConcreteClosedAdapters()
    {
        var found = ModuleDiscovery.Find([typeof(Example).Assembly, typeof(IRimSphereCompatModule).Assembly]).ToList();
        Assert.Contains(typeof(Example), found);
        Assert.Contains(typeof(Probe), found);
        Assert.DoesNotContain(typeof(OpenGeneric<>), found);
        Assert.DoesNotContain(typeof(Base), found);
    }
}
