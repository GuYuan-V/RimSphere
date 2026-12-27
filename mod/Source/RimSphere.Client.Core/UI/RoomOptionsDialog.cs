using RimSphere.Transport;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimSphere.Client.UI;

// All three hosting paths share the same visibility controls. Steam exposure
// always requires a fresh opt-in; only local discovery is saved in server.json.
internal sealed class RoomOptionsDialog : Window
{
    private readonly Action<string>? _started;
    private readonly bool _autoConnect, _newWorld;
    private string _name, _description, _port, _address = "";
    private bool _lan, _steam, _blockDevMode;
    private bool Existing => _started == null;
    public override Vector2 InitialSize => new(580f, Existing ? 344f : 524f);

    internal static void Host(Action<string> started, bool autoConnect = true, bool newWorld = false)
    {
        try
        {
            var options = RimSphereRuntime.ReadHostOptions();
            Find.WindowStack.Add(new RoomOptionsDialog(options, started, autoConnect, newWorld));
        }
        catch
        {
            Messages.Message("无法读取服务端设置，请检查 Server/server.json。原文件已保留。", MessageTypeDefOf.RejectInput, false);
        }
    }

    internal static void ToggleListing()
    {
        if (SteamRoomDirectory.IsAdvertising) { SteamRoomDirectory.Stop(); return; }
        if (!RimSphereRuntime.CanAdvertiseRoom) return;
        Find.WindowStack.Add(new RoomOptionsDialog(new(RimSphereRuntime.RoomName,
            RimSphereRuntime.RoomDescription, 0, RimSphereRuntime.LanVisible, null), null, true, false));
    }

    private RoomOptionsDialog(RimSphereRuntime.HostOptions options, Action<string>? started, bool autoConnect, bool newWorld)
    {
        _name = options.Name;
        _description = options.Description;
        _port = options.Port.ToString();
        _lan = options.Lan;
        _blockDevMode = options.BlockDevMode;
        _started = started;
        _autoConnect = autoConnect;
        _newWorld = newWorld;
        if (Existing && PublicRoomListing.TryEndpoint(RimSphereRuntime.ConnectionAddress, out _, out _))
            _address = RimSphereRuntime.ConnectionAddress;
        _steam = Existing;
        doCloseX = true;
        closeOnAccept = false;
        absorbInputAroundWindow = true;
    }

    public override void DoWindowContents(Rect rect)
    {
        var list = new Listing_Standard();
        list.Begin(rect);
        Text.Font = GameFont.Medium;
        list.Label(Existing ? "在 Steam 公开服务器" : "开启服务端");
        Text.Font = GameFont.Small;
        list.GapLine();
        if (Existing)
        {
            list.Label(_name.Truncate(rect.width));
            list.Label(_description.Truncate(rect.width));
        }
        else
        {
            _name = list.TextEntryLabeled("服务器名称", _name);
            _description = list.TextEntryLabeled("服务器介绍", _description);
            _port = list.TextEntryLabeled("游戏端口", _port);
            list.GapLine();
            list.CheckboxLabeled("在局域网服务器列表中显示", ref _lan);
            list.CheckboxLabeled("禁止普通玩家使用开发者模式（防独立服刷物资）", ref _blockDevMode);
            if (_autoConnect) list.CheckboxLabeled("在 Steam 公网列表中显示本次房间", ref _steam);
        }
        list.Gap(8f);
        if (_steam)
        {
            _address = list.TextEntryLabeled("公网域名或 IP 和端口", _address);
            list.Label("例如 play.example.com:25670。其他玩家能看到名称、介绍和填写的地址。请确认该地址可以从外网连接。");
        }
        else
            list.Label(_lan ? "同一局域网的玩家可以搜索到房间。外网玩家可以使用地址直连。"
                : "房间不出现在服务器列表中。知道地址的玩家仍可直连。");
        list.End();
        if (Widgets.ButtonText(new Rect(0, rect.height - 38f, 126f, 36f), "取消")) Close();
        if (!Widgets.ButtonText(new Rect(rect.width - 184f, rect.height - 38f, 184f, 36f),
                Existing ? "公开到 Steam" : "开启服务端")) return;
        if (_steam && !PublicRoomListing.TryEndpoint(_address, out _, out _))
        { Reject("请输入可从外网连接的域名或公网 IP，可附加端口。"); return; }
        if (Existing)
        {
            if (!RimSphereRuntime.CanAdvertiseRoom || RimSphereRuntime.RoomName != _name)
            { Reject("服务器已变更，请重新选择。"); return; }
            RimSphereRuntime.Advertise(_address);
            Close();
            return;
        }
        if (_name.Trim().Length == 0 || _name.Trim() != PublicRoomListing.Text(_name, PublicRoomListing.NameLimit))
        { Reject("请填写 1 到 48 个字符的服务器名称，不要使用尖括号。"); return; }
        if (_description.Trim() != PublicRoomListing.Text(_description, PublicRoomListing.DescriptionLimit))
        { Reject("介绍最多 160 个字符，不要使用尖括号。"); return; }
        if (!int.TryParse(_port, out int port) || port is < 1 or > 65535)
        { Reject("端口范围为 1 到 65535。"); return; }
        var choice = new RimSphereRuntime.HostOptions(_name.Trim(), _description.Trim(), port, _lan, _steam ? _address.Trim() : null, _blockDevMode);
        if (!RimSphereRuntime.LaunchConfigured(out string msg, _autoConnect, _newWorld, choice))
        { Reject(msg); return; }
        Close();
        _started!(RimSphereRuntime.GetHostLocalConnectAddress());
        Messages.Message(msg, MessageTypeDefOf.NeutralEvent, false);
    }

    private static void Reject(string message) => Messages.Message(message, MessageTypeDefOf.RejectInput, false);
}

internal sealed class RoomPasswordDialog(string name, Action<string> connect) : Window
{
    private string _password = "";
    public override Vector2 InitialSize => new(464f, 182f);
    public override void DoWindowContents(Rect rect)
    {
        Widgets.Label(new Rect(0, 0, rect.width, 30f), $"进入「{name}」需要房间密码".Truncate(rect.width));
        _password = GUI.PasswordField(new Rect(0, 36f, rect.width, 32f), _password, '*');
        if (Widgets.ButtonText(new Rect(0, 88f, 120f, 34f), "取消")) Close();
        if (Widgets.ButtonText(new Rect(rect.width - 144f, 88f, 144f, 34f), "连接") && _password.Length > 0)
        {
            Close();
            connect(_password);
        }
    }
}
