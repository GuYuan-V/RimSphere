using RimWorld;
using UnityEngine;
using Verse;
using Verse.Profile;

namespace RimSphere.Client.UI;

internal sealed class HomeSavePicker
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly Task<LocalColonySave[]> _search;
    private Vector2 _scroll;

    internal HomeSavePicker(string endpoint, string player)
    {
        string folder = Path.GetDirectoryName(GenFilePaths.FilePathForSavedGame("RimSphere"))!;
        _search = Task.Run(() => LocalColonySave.FindMatches(folder, endpoint, player, _cancel.Token));
    }

    internal void Cancel() => _cancel.Cancel();

    // Read local saves for the return to the home colony.
    internal void Load(LocalColonySave entry)
    {
        if (RimSphereRuntime.HomeSaves != this || !RimSphereRuntime.IsConnected || Current.ProgramState != ProgramState.Entry) return;
        try
        {
            var file = new FileInfo(GenFilePaths.FilePathForSavedGame(entry.Name));
            if (!file.Exists || file.LastWriteTimeUtc != entry.Updated || file.Length != entry.Length)
            {
                RimSphereRuntime.ShowHomeSaves();
                Messages.Message(RimText.Get("存档已变化，请重新选择。"), MessageTypeDefOf.RejectInput, false);
                return;
            }
            GameDataSaveLoader.CheckVersionAndLoadGame(entry.Name);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Messages.Message(RimText.Get("无法读取该存档，请选择其他存档。"), MessageTypeDefOf.RejectInput, false);
        }
    }

    // Present available saves before starting the map transition.
    internal void Draw(Rect rect)
    {
        bool strict = RimSphereRuntime.OnlineSave != null;
        Text.Font = GameFont.Medium;
        Widgets.Label(new Rect(0, 0, rect.width - 30, 34), strict ? RimText.Get("首次导入联机档") : RimText.Get("继续我的殖民地"));
        Text.Font = GameFont.Small;
        Widgets.Label(new Rect(0, 42, rect.width, 28), RimSphereRuntime.ServerName.Truncate(rect.width));
        Widgets.Label(new Rect(0, 76, rect.width, 56), strict
            ? RimText.Get("严格模式 · 服务器还没有你的联机档。可以载入本地存档或新建，进图确认上传后等服主审核。")
            : RimText.Get("自由模式 · 从本机保存的进度继续。下方按保存时间列出本服存档，包括自动存档。"));
        Rect panel = new(0, 140, rect.width, rect.height - 278);
        if (!_search.IsCompleted)
            Widgets.Label(panel, RimText.Get("正在查找本服存档…"));
        else
        {
            bool failed = !_search.IsCompletedSuccessfully;
            if (failed) _ = _search.Exception;
            LocalColonySave[] saves = failed ? [] : _search.Result;
            if (saves.Length == 0)
                Widgets.Label(panel, failed ? RimText.Get("自动查找失败，可手动选择本地存档。") :
                    RimText.Get("没有找到本服存档。旧版存档、换过地址或换过账号时，请手动选择本地存档。"));
            else
            {
                Rect view = new(0, 0, panel.width - 18, Math.Max(panel.height, saves.Length * 66f));
                Widgets.BeginScrollView(panel, ref _scroll, view);
                for (int i = 0; i < saves.Length; i++)
                {
                    var save = saves[i];
                    var row = new Rect(0, i * 66f, view.width, 62);
                    if (i % 2 == 0) Widgets.DrawLightHighlight(row);
                    float width = row.width - 122;
                    string label = string.IsNullOrWhiteSpace(save.Colony) ? save.Name : save.Colony + "  ·  " + save.Name;
                    Widgets.Label(new Rect(8, row.y + 6, width, 25), label.Truncate(width));
                    Widgets.Label(new Rect(8, row.y + 31, width, 25),
                        $"{save.Updated.ToLocalTime():yyyy-MM-dd HH:mm}   ·   {save.Length / 1048576f:0.0} MiB");
                    if (Widgets.ButtonText(new Rect(row.xMax - 104, row.y + 10, 98, 42), strict ? RimText.Get("载入") : RimText.Get("继续")))
                        Load(save);
                }
                Widgets.EndScrollView();
            }
        }
        float y = rect.height - 124;
        if (Widgets.ButtonText(new Rect(0, y, rect.width, 36), RimText.Get("手动选择本地存档")))
            Find.WindowStack.Add(new Dialog_SaveFileList_Load());
        if (Widgets.ButtonText(new Rect(0, y + 44, rect.width, 36), RimText.Get("新建殖民地")))
            RimSphereRuntime.StartLockedWorldCreationFlow();
        if (Widgets.ButtonText(new Rect(0, y + 88, rect.width, 36), RimText.Get("断开连接")))
            RimSphereRuntime.Disconnect();
    }
}
