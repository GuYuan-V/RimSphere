using System.Collections;
using System.Reflection;
using HarmonyLib;
using RimSphere.Client.Replica;
using RimSphere.Compat.Api;
using UnityEngine;
using Verse;

namespace RimSphere.Client.Compat.BuiltInAdapters;

/// <summary>
/// Bidirectional synchronization for "To-do List" (ToDoMod.ToDoGameComponent.toDolist)
/// via SyncGlobal with zero hard dependency and immediate UI write-back.
/// </summary>
internal sealed class ToDoListCompatModule : IRimSphereCompatModule
{
    public string ModuleId => "rimsphere.builtin.todolist";
    public string TargetModPackageId => "";

    public sealed record TaskDto(bool Check, string Text);
    public sealed record ListDto(string Name, bool Pinned, List<TaskDto> Tasks);
    public sealed record SnapshotDto(List<ListDto> Lists);

    private static Type? _compType;
    private static Type? _todoType;
    private static Type? _taskType;
    private static FieldInfo? _listField;
    private static FieldInfo? _nameField;
    private static FieldInfo? _pinnedField;
    private static FieldInfo? _tasksField;
    private static FieldInfo? _checkField;
    private static FieldInfo? _textField;
    private static IGlobalModRequest<SnapshotDto>? _request;
    private static ulong _lastAppliedHash;
    private static float _nextPushAt;
    private static bool _active;

    public void Initialize(IRimSphereCompatHost host)
    {
        _compType = AccessTools.TypeByName("ToDoMod.ToDoGameComponent");
        _todoType = AccessTools.TypeByName("ToDoMod.ToDo");
        _taskType = AccessTools.TypeByName("ToDoMod.Task");
        if (_compType == null || _todoType == null || _taskType == null) return;
        _listField = _compType.GetField("toDolist", BindingFlags.Public | BindingFlags.Instance);
        _nameField = _todoType.GetField("name", BindingFlags.Public | BindingFlags.Instance);
        _pinnedField = _todoType.GetField("pinned", BindingFlags.Public | BindingFlags.Instance);
        _tasksField = _todoType.GetField("tasks", BindingFlags.Public | BindingFlags.Instance);
        _checkField = _taskType.GetField("check", BindingFlags.Public | BindingFlags.Instance);
        _textField = _taskType.GetField("text", BindingFlags.Public | BindingFlags.Instance);
        if (_listField == null || _nameField == null || _tasksField == null || _textField == null) return;
        _active = true;

        _request = host.SyncGlobal<SnapshotDto>("lists", Read, Apply, valid: Validate, trySet: TrySet, version: 1);
    }

    internal static bool PushFromLocal() => _active && _request != null && _request.TryRequest(Read());

    private static object? GetComp() =>
        Current.Game?.components?.FirstOrDefault(c => c != null && _compType!.IsInstanceOfType(c));

    private static bool Validate(SnapshotDto s) => s.Lists != null && s.Lists.Count <= 64;

    private static ulong Hash(SnapshotDto s)
    {
        ulong h = 14695981039346656037UL;
        foreach (var l in s.Lists)
        {
            h = MixStr(h, l.Name);
            h = (h ^ (ulong)(l.Pinned ? 1 : 0)) * 1099511628211UL;
            if (l.Tasks != null)
                foreach (var t in l.Tasks)
                {
                    h = (h ^ (ulong)(t.Check ? 1 : 0)) * 1099511628211UL;
                    h = MixStr(h, t.Text);
                }
        }
        return h;
    }

    private static ulong MixStr(ulong h, string? s)
    {
        if (string.IsNullOrEmpty(s)) return (h ^ 0UL) * 1099511628211UL;
        for (int i = 0; i < s.Length; i++) h = (h ^ s[i]) * 1099511628211UL;
        return h;
    }

    internal static SnapshotDto Read()
    {
        var outLists = new List<ListDto>();
        object? comp = GetComp();
        if (!_active || comp == null || _listField?.GetValue(comp) is not IEnumerable lists)
            return new SnapshotDto(outLists);

        foreach (var item in lists)
        {
            if (item == null || outLists.Count >= 64) continue;
            string name = _nameField?.GetValue(item) as string ?? string.Empty;
            bool pinned = _pinnedField?.GetValue(item) is true;
            var taskDtos = new List<TaskDto>();
            if (_tasksField?.GetValue(item) is IEnumerable tasks)
            {
                foreach (var t in tasks)
                {
                    if (t == null || taskDtos.Count >= 128) continue;
                    bool chk = _checkField?.GetValue(t) is true;
                    string txt = _textField?.GetValue(t) as string ?? string.Empty;
                    taskDtos.Add(new TaskDto(chk, txt.Length > 256 ? txt[..256] : txt));
                }
            }
            outLists.Add(new ListDto(name.Length > 80 ? name[..80] : name, pinned, taskDtos));
        }
        return new SnapshotDto(outLists);
    }

    private static void Apply(SnapshotDto snap)
    {
        object? comp = GetComp();
        if (!_active || comp == null || snap.Lists == null || _listField?.GetValue(comp) is not IList target)
            return;

        target.Clear();
        foreach (var ld in snap.Lists)
        {
            object? todo = Activator.CreateInstance(_todoType!);
            if (todo == null) continue;
            _nameField?.SetValue(todo, ld.Name ?? string.Empty);
            _pinnedField?.SetValue(todo, ld.Pinned);
            var taskList = _tasksField?.GetValue(todo) as IList;
            if (taskList == null && _tasksField != null)
            {
                taskList = Activator.CreateInstance(_tasksField.FieldType) as IList;
                if (taskList != null) _tasksField.SetValue(todo, taskList);
            }
            if (taskList != null)
            {
                taskList.Clear();
                if (ld.Tasks != null)
                {
                    foreach (var td in ld.Tasks)
                    {
                        object? task = Activator.CreateInstance(_taskType!);
                        if (task == null) continue;
                        _checkField?.SetValue(task, td.Check);
                        _textField?.SetValue(task, td.Text ?? string.Empty);
                        taskList.Add(task);
                    }
                }
            }
            target.Add(todo);
        }
        _lastAppliedHash = Hash(snap);
    }

    private static bool TrySet(SnapshotDto snap)
    {
        if (ReplicaClientManager.ShouldIsolatePureCoopReplica) return false;
        Apply(snap);
        return true;
    }

    internal static bool PushIfChanged()
    {
        if (!_active || _request == null || !ReplicaClientManager.ShouldIsolatePureCoopReplica ||
            !ReplicaClientManager.CurrentReplica(Find.CurrentMap))
            return false;
        float now = Time.realtimeSinceStartup;
        if (now < _nextPushAt) return false;
        var cur = Read();
        ulong hash = Hash(cur);
        if (hash == _lastAppliedHash) return false;
        _nextPushAt = now + 0.2f;
        _lastAppliedHash = hash;
        return _request.TryRequest(cur);
    }

    [HarmonyPatch]
    private static class ToDoWindowHook
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var name in new[] { "ToDoMod.ToDoModWindow", "ToDoMod.PinnedListWindow" })
            {
                var m = AccessTools.TypeByName(name)
                    ?.GetMethod("DoWindowContents", BindingFlags.Public | BindingFlags.Instance, null, [typeof(Rect)], null);
                if (m != null) yield return m;
            }
        }

        private static bool Prepare() => TargetMethods().Any();

        private static void Postfix()
        {
            var ev = Event.current;
            if (ev != null && ev.rawType is EventType.MouseDown or EventType.MouseUp or EventType.KeyDown or EventType.ScrollWheel)
                PushIfChanged();
        }
    }
}
