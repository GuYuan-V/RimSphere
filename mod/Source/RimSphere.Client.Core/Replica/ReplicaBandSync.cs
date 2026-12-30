using System.Reflection;
using System.Xml.Linq;
using RimSphere.Protocol;
using RimWorld;
using Verse;

namespace RimSphere.Client.Replica;

/// <summary>
/// Optional zero-dependency reflection bridge syncing multi-floor band layout
/// (As Above, So Below's ABBandMap) onto Live Replica maps before FinalizeInit,
/// enabling identical active-floor minimaps, camera clamping, and stacked-floor rendering.
/// </summary>
internal static class ReplicaBandSync
{
    internal const string ComponentTypeName = "AsAboveSoBelow.ABBandMap";

    internal readonly record struct BandLayout(
        int BandCount,
        int BandHeight,
        int SurfaceBand,
        int ViewBand,
        string BasementBiomeDef,
        string DefaultTopRockDef,
        List<int> OpenedBands);

    private static bool _resolved;
    private static Type? _bandMapType;
    private static FieldInfo? _fBandCount;
    private static FieldInfo? _fBandHeight;
    private static FieldInfo? _fSurfaceBand;
    private static FieldInfo? _fViewBand;
    private static FieldInfo? _fBasementBiome;
    private static FieldInfo? _fDefaultTopRock;
    private static FieldInfo? _fOpenedBands;
    private static FieldInfo? _fFogVerdict;
    private static PropertyInfo? _pBanded;
    private static PropertyInfo? _pSlot;
    private static MethodInfo? _mSetup;
    private static MethodInfo? _mOpen;
    private static MethodInfo? _mDirtySeeBelow;
    private static MethodInfo? _mBandOf;
    private static MethodInfo? _mOnMapFogged;
    private static MethodInfo? _mSetBand;

    private static void EnsureResolved()
    {
        if (_resolved) return;
        _resolved = true;
        try
        {
            var asm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "AsAboveSoBelow", StringComparison.Ordinal));
            if (asm == null) return;

            var tMap = asm.GetType(ComponentTypeName, throwOnError: false);
            if (tMap == null) return;

            const BindingFlags anyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            _bandMapType = tMap;
            _fBandCount = tMap.GetField("bandCount", anyInst);
            _fBandHeight = tMap.GetField("bandHeight", anyInst);
            _fSurfaceBand = tMap.GetField("surfaceBand", anyInst);
            _fViewBand = tMap.GetField("viewBand", anyInst);
            _fBasementBiome = tMap.GetField("basementBiome", anyInst);
            _fDefaultTopRock = tMap.GetField("defaultTopRock", anyInst);
            _fOpenedBands = tMap.GetField("openedBands", anyInst);
            _fFogVerdict = tMap.GetField("fogVerdict", anyInst);
            _pBanded = tMap.GetProperty("Banded", anyInst);
            _pSlot = tMap.GetProperty("Slot", anyInst);
            _mSetup = tMap.GetMethod("Setup", anyInst, null, [typeof(int), typeof(int), typeof(int)], null);
            _mOpen = tMap.GetMethod("Open", anyInst, null, [typeof(int)], null);
            _mDirtySeeBelow = tMap.GetMethod("DirtySeeBelowCache", anyInst, null, Type.EmptyTypes, null);
            _mBandOf = tMap.GetMethod("BandOf", anyInst, null, [typeof(IntVec3)], null);
            _mOnMapFogged = tMap.GetMethod("OnMapFogged", anyInst, null, Type.EmptyTypes, null);

            var tView = asm.GetType("AsAboveSoBelow.ABBandView", throwOnError: false);
            _mSetBand = tView?.GetMethod("SetBand", BindingFlags.Static | BindingFlags.Public, null,
                [typeof(Map), typeof(int), typeof(bool)], null);
        }
        catch (Exception ex)
        {
            _bandMapType = null;
            RimSphereLog.Warn("COMPAT", $"初始化多楼层同步桥接失败，已忽略：{ex.Message}");
        }
    }

    private static MapComponent? FindBandComp(Map? map)
    {
        EnsureResolved();
        if (_bandMapType == null || map?.components == null) return null;
        for (int i = 0; i < map.components.Count; i++)
        {
            var c = map.components[i];
            if (c != null && _bandMapType.IsInstanceOfType(c))
                return c;
        }
        return null;
    }

    private static bool IsBanded(MapComponent comp)
    {
        if (_pBanded?.GetValue(comp) is bool b) return b;
        return false;
    }

    internal static int GetBandSlot(Map? map)
    {
        try
        {
            var comp = FindBandComp(map);
            if (comp == null || !IsBanded(comp)) return 0;
            return _pSlot?.GetValue(comp) is int slot && slot > 0 ? slot : 0;
        }
        catch
        {
            return 0;
        }
    }

    internal static string SerializeLayout(BandLayout layout)
    {
        var el = new XElement("ABBandLayout",
            new XAttribute("bc", layout.BandCount),
            new XAttribute("bh", layout.BandHeight),
            new XAttribute("sb", layout.SurfaceBand),
            new XAttribute("vb", layout.ViewBand),
            new XAttribute("bb", layout.BasementBiomeDef ?? string.Empty),
            new XAttribute("tr", layout.DefaultTopRockDef ?? string.Empty),
            new XAttribute("ob", string.Join(",", layout.OpenedBands)));
        return el.ToString(SaveOptions.DisableFormatting);
    }

    internal static bool TryParseLayout(string? xml, out BandLayout layout)
    {
        layout = default;
        if (string.IsNullOrWhiteSpace(xml)) return false;
        try
        {
            var el = XElement.Parse(xml);
            if (!string.Equals(el.Name.LocalName, "ABBandLayout", StringComparison.Ordinal)) return false;
            if (!int.TryParse(el.Attribute("bc")?.Value, out int bc) || bc < 2) return false;
            if (!int.TryParse(el.Attribute("bh")?.Value, out int bh) || bh <= 0) return false;
            int sb = int.TryParse(el.Attribute("sb")?.Value, out int parsedSb) ? parsedSb : 0;
            int vb = int.TryParse(el.Attribute("vb")?.Value, out int parsedVb) ? parsedVb : sb;
            string bb = el.Attribute("bb")?.Value ?? string.Empty;
            string tr = el.Attribute("tr")?.Value ?? string.Empty;
            var opened = new List<int>();
            string obRaw = el.Attribute("ob")?.Value ?? string.Empty;
            if (obRaw.Length > 0)
            {
                foreach (var part in obRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (int.TryParse(part, out int band) && band >= 0 && band < bc && !opened.Contains(band))
                        opened.Add(band);
                }
            }
            layout = new BandLayout(bc, bh, sb, vb, bb, tr, opened);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static ulong HashFnv1a(string text)
    {
        ulong h = 14695981039346656037UL;
        for (int i = 0; i < text.Length; i++)
        {
            h ^= text[i];
            h *= 1099511628211UL;
        }
        return h;
    }

    internal static ReplicaModMapComponent? Capture(Map map, bool initial, Dictionary<string, ulong> sentHashes)
    {
        try
        {
            var comp = FindBandComp(map);
            if (comp == null || !IsBanded(comp)) return null;

            int bc = _fBandCount?.GetValue(comp) is int bcv ? bcv : 1;
            int bh = _fBandHeight?.GetValue(comp) is int bhv ? bhv : 0;
            if (bc < 2 || bh <= 0) return null;

            int sb = _fSurfaceBand?.GetValue(comp) is int sbv ? sbv : 0;
            int vb = _fViewBand?.GetValue(comp) is int vbv ? vbv : sb;
            string bb = (_fBasementBiome?.GetValue(comp) as Def)?.defName ?? string.Empty;
            string tr = (_fDefaultTopRock?.GetValue(comp) as Def)?.defName ?? string.Empty;
            var opened = new List<int>();
            if (_fOpenedBands?.GetValue(comp) is List<int> list)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    int b = list[i];
                    if (b >= 0 && b < bc && !opened.Contains(b))
                        opened.Add(b);
                }
                opened.Sort();
            }

            string xml = SerializeLayout(new BandLayout(bc, bh, sb, vb, bb, tr, opened));
            ulong hash = HashFnv1a(xml);
            if (!initial && sentHashes.TryGetValue(ComponentTypeName, out ulong prev) && prev == hash)
                return null;

            sentHashes[ComponentTypeName] = hash;
            return new ReplicaModMapComponent(ComponentTypeName, xml);
        }
        catch (Exception ex)
        {
            Log.WarningOnce($"[RimSphere] 读取多楼层结构失败：{ex.Message}", 509711);
            return null;
        }
    }

    internal static bool ApplyBeforeFinalizeInit(Map map, MapSnapshotData snap)
    {
        try
        {
            var comps = snap.ColonyStatus?.Environment?.MapComponents;
            if (comps == null || comps.Count == 0) return false;

            ReplicaModMapComponent? entry = null;
            for (int i = 0; i < comps.Count; i++)
            {
                if (string.Equals(comps[i].TypeName, ComponentTypeName, StringComparison.Ordinal))
                {
                    entry = comps[i];
                    break;
                }
            }
            if (entry == null || !TryParseLayout(entry.XmlPayload, out var layout)) return false;
            if (map.Size.z / layout.BandCount < layout.BandHeight) return false;

            var comp = FindBandComp(map);
            if (comp == null || _mSetup == null) return false;

            _mSetup.Invoke(comp, [layout.BandCount, layout.BandHeight, layout.SurfaceBand]);

            if (!string.IsNullOrEmpty(layout.BasementBiomeDef) && _fBasementBiome != null)
            {
                var biome = DefDatabase<BiomeDef>.GetNamedSilentFail(layout.BasementBiomeDef);
                if (biome != null) _fBasementBiome.SetValue(comp, biome);
            }
            if (!string.IsNullOrEmpty(layout.DefaultTopRockDef) && _fDefaultTopRock != null)
            {
                var rock = DefDatabase<ThingDef>.GetNamedSilentFail(layout.DefaultTopRockDef);
                if (rock != null) _fDefaultTopRock.SetValue(comp, rock);
            }
            if (_mOpen != null)
            {
                for (int i = 0; i < layout.OpenedBands.Count; i++)
                    _mOpen.Invoke(comp, [layout.OpenedBands[i]]);
            }
            int targetView = layout.ViewBand >= 0 && layout.ViewBand < layout.BandCount
                ? layout.ViewBand
                : layout.SurfaceBand;
            _fViewBand?.SetValue(comp, targetView);
            _mDirtySeeBelow?.Invoke(comp, null);

            RimSphereLog.Info("COMPAT", $"已同步多楼层地图结构（{layout.BandCount} 层 × {layout.BandHeight} 格，地表层 {layout.SurfaceBand}）。");
            return true;
        }
        catch (Exception ex)
        {
            RimSphereLog.Warn("COMPAT", $"同步镜像多楼层结构失败：{ex.Message}");
            return false;
        }
    }

    internal static void ApplyLive(Map map, string xml)
    {
        try
        {
            var comp = FindBandComp(map);
            if (comp == null || !IsBanded(comp) || !TryParseLayout(xml, out var layout)) return;

            if (_mOpen != null)
            {
                for (int i = 0; i < layout.OpenedBands.Count; i++)
                    _mOpen.Invoke(comp, [layout.OpenedBands[i]]);
            }
            _mDirtySeeBelow?.Invoke(comp, null);
        }
        catch (Exception ex)
        {
            Log.WarningOnce($"[RimSphere] 实时同步多楼层状态失败：{ex.Message}", 509712);
        }
    }

    internal static void NotifyFogChanged(Map? map)
    {
        try
        {
            var comp = FindBandComp(map);
            if (comp == null || !IsBanded(comp)) return;

            if (_mOnMapFogged != null)
                _mOnMapFogged.Invoke(comp, null);
            else if (_fFogVerdict?.GetValue(comp) is byte[] verdict)
                Array.Clear(verdict, 0, verdict.Length);

            _mDirtySeeBelow?.Invoke(comp, null);
        }
        catch { }
    }

    internal static void DirtySeeBelow(Map? map)
    {
        try
        {
            var comp = FindBandComp(map);
            if (comp == null || !IsBanded(comp)) return;
            _mDirtySeeBelow?.Invoke(comp, null);
        }
        catch { }
    }

    internal static void SyncCameraBand(Map? map, IntVec3 focusCell)
    {
        try
        {
            if (map == null || !focusCell.InBounds(map)) return;
            var comp = FindBandComp(map);
            if (comp == null || !IsBanded(comp) || _mBandOf == null) return;

            int band = (int)_mBandOf.Invoke(comp, [focusCell])!;
            _mOpen?.Invoke(comp, [band]);
            if (_mSetBand != null)
                _mSetBand.Invoke(null, [map, band, false]);
            else
                _fViewBand?.SetValue(comp, band);
        }
        catch (Exception ex)
        {
            Log.WarningOnce($"[RimSphere] 对齐镜像镜头楼层失败：{ex.Message}", 509713);
        }
    }
}
