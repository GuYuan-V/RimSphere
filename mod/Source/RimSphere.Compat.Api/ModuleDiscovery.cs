using System.Reflection;

namespace RimSphere.Compat.Api;

// Only an assembly that depends on this API can implement an adapter. Build
// reverse edges once so inherited adapters are included even if their base
// class is in a different, later-loaded assembly. Keep registration order.
internal static class ModuleDiscovery
{
    private static readonly string Api = typeof(IRimSphereCompatModule).Assembly.GetName().Name!;

    private static bool Framework(string name) =>
        name is "mscorlib" or "netstandard" or "System" or "Assembly-CSharp" or "UnityStubs" or "UnityEngine" ||
        name.StartsWith("System.", StringComparison.Ordinal) ||
        name.StartsWith("Microsoft.", StringComparison.Ordinal) ||
        name.StartsWith("UnityEngine.", StringComparison.Ordinal) ||
        name.StartsWith("Unity.", StringComparison.Ordinal);

    // Search loaded assemblies for module entry points.
    internal static IEnumerable<Type> Find(Assembly[] loaded)
    {
        var names = new string?[loaded.Length];
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Api };
        var dependents = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var inspect = new bool[loaded.Length];
        var pending = new Queue<string>();
        pending.Enqueue(Api);

        void Include(int i)
        {
            if (inspect[i]) return;
            inspect[i] = true;
            if (names[i] is { Length: > 0 } name) pending.Enqueue(name);
        }

        for (int i = 0; i < loaded.Length; i++)
        {
            try
            {
                names[i] = loaded[i].GetName().Name;
                if (names[i] is { Length: > 0 } name) known.Add(name);
                else Include(i);
            }
            catch { Include(i); }
        }

        for (int i = 0; i < loaded.Length; i++)
        {
            if (inspect[i]) continue;
            try
            {
                var asm = loaded[i];
                if (asm.IsDynamic) { Include(i); continue; }
                if (names[i] == Api || names[i] is "Assembly-CSharp" or "UnityStubs" or "System.Private.CoreLib") continue;
                foreach (var reference in asm.GetReferencedAssemblies())
                {
                    if (reference.Name is not { Length: > 0 } name) { Include(i); break; }
                    // A base library may load lazily. Let GetTypes resolve it
                    // as before, without eagerly loading every workshop DLL.
                    if (!known.Contains(name))
                    {
                        if (Framework(name)) continue;
                        Include(i);
                        break;
                    }
                    if (!dependents.TryGetValue(name, out var list)) dependents[name] = list = [];
                    list.Add(i);
                }
            }
            catch { Include(i); }
        }

        while (pending.TryDequeue(out var name))
            if (dependents.Remove(name, out var list))
                foreach (int i in list) Include(i);

        for (int i = 0; i < loaded.Length; i++)
        {
            if (!inspect[i]) continue;
            Type?[] types;
            try { types = loaded[i].GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types; }
            catch { continue; }
            foreach (var type in types)
            {
                try
                {
                    if (type == null || type.IsAbstract || type.IsInterface || type.ContainsGenericParameters ||
                        !typeof(IRimSphereCompatModule).IsAssignableFrom(type)) continue;
                }
                catch { continue; }
                yield return type;
            }
        }
    }
}
