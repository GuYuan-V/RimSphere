using System.Reflection;
using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Compat.Api;
using Verse;

namespace RimSphere.Client.Compat.BuiltInAdapters;

/// <summary>
/// Mirrors "yc's Faction Editor" (FactionGearGameComponent.activePresetName) from Host
/// and guards PureCoop replicas against wiping the active preset name.
/// Note: saved preset libraries remain machine-local in Config/Mod_3670833973_FactionGearCustomizerMod.xml.
/// </summary>
internal sealed class FactionEditorCompatModule : IRimSphereCompatModule
{
    public string ModuleId => "rimsphere.builtin.factioneditor";
    public string TargetModPackageId => "";

    public sealed record StateDto(string ActivePresetName, bool UseCustomSettings);

    private static Type? _compType;
    private static FieldInfo? _presetField;
    private static FieldInfo? _useCustomField;
    private static bool _active;

    public void Initialize(IRimSphereCompatHost host)
    {
        _compType = AccessTools.TypeByName("FactionGearCustomizer.Core.FactionGearGameComponent");
        if (_compType == null) return;
        _presetField = _compType.GetField("activePresetName", BindingFlags.Public | BindingFlags.Instance);
        _useCustomField = _compType.GetField("useCustomSettings", BindingFlags.Public | BindingFlags.Instance);
        _active = _presetField != null;
        if (!_active) return;

        host.MirrorGlobal<StateDto>("preset", Read, Apply, version: 1);
    }

    private static object? GetComp() =>
        Current.Game?.components?.FirstOrDefault(c => c != null && _compType!.IsInstanceOfType(c));

    private static StateDto Read()
    {
        object? comp = GetComp();
        if (!_active || comp == null) return new StateDto(string.Empty, false);
        string name = _presetField?.GetValue(comp) as string ?? string.Empty;
        bool custom = _useCustomField?.GetValue(comp) is true;
        return new StateDto(name.Length > 128 ? name[..128] : name, custom);
    }

    private static void Apply(StateDto dto)
    {
        if (!_active || !ReplicaClientManager.ShouldIsolatePureCoopReplica) return;
        object? comp = GetComp();
        if (comp == null) return;
        _presetField?.SetValue(comp, string.IsNullOrEmpty(dto.ActivePresetName) ? null : dto.ActivePresetName);
        _useCustomField?.SetValue(comp, dto.UseCustomSettings);
    }
}
