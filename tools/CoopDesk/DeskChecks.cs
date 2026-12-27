#if DEBUG
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalCoopLab;
using RimSphere.Protocol;
using RimSphere.Transport;

namespace CoopDesk;

public partial class MainWindow
{
    // Exercise the actual controls and both local ports without launching any game.
    private async Task RunChecks()
    {
        string prefix = App.CheckPrefix;
        var checks = new List<string>();
        _timer.Stop();
        void Check(bool ok, string what)
        {
            if (!ok) throw new InvalidOperationException(what);
            checks.Add(what);
        }
        void Screenshot(string name)
        {
            var view = (FrameworkElement)Content;
            view.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(view);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var target = File.Create(prefix + name + ".png");
            png.Save(target);
        }
        async Task Expect(Func<bool> test, string name)
        {
            for (int n = 0; n < 160; n++)
            {
                RefreshStatus();
                if (test()) { checks.Add(name); return; }
                await Task.Delay(25);
            }
            throw new InvalidOperationException($"{name}: {Online.Text}, {Profile.Text}, {Hint.Text}");
        }
        RimSphereClientTransport Peer(string name, int port, PlayMode mode)
        {
            var peer = new RimSphereClientTransport();
            peer.Connect("127.0.0.1", port, new HelloPacket { GameVersion = "1.7.5041",
                DisplayName = name, RequestedMode = mode });
            return peer;
        }
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Screenshot("");
            Check(Launch.IsEnabled && !Gap.IsEnabled && _server?.BoundPort == _ownerPort && _link?.Port == _friendPort
                && _ownerPort != _friendPort && _ownerPort >= 40000 && _friendPort >= 40000, $"Startup {_ownerPort}, {_friendPort}");
            RoomNameBox.Text = "自定义测试房";
            RoomDescBox.Text = "房间介绍验证";
            Check(_server!.Config.ServerName == "自定义测试房" && _server.Config.ServerDescription == "房间介绍验证", "Room info live update");
            Check(Online.Text.Contains("0 / 2") && Profile.Text == "模拟未生效", "No login");
            ShowConnection([], false, true, true, true, Environment.TickCount64);
            Check(Notice.Text.Contains("25670") && !Profile.Text.Contains('+'), "Default port warning");
            Screenshot("-wrong");
            using (var client = new TcpClient())
            {
                await client.ConnectAsync("127.0.0.1", _friendPort);
                await Expect(() => _link!.GuestConnected && !Gap.IsEnabled && Profile.Text.Contains("未生效"), "TCP only");
            }
            await Expect(() => !_link!.GuestConnected, "TCP close");
            using var owner = Peer("Test-A", _ownerPort, PlayMode.Independent);
            await Expect(() => Online.Text.Contains("1 / 2") && !Gap.IsEnabled && OwnerState.Text == "已登录", "Owner only");
            using (var direct = Peer("Test-B", _ownerPort, PlayMode.PureCoop))
                await Expect(() => Online.Text.Contains("2 / 2") && !Gap.IsEnabled && Notice.Text.Contains("绕过"), "Two direct");
            await Expect(() => Online.Text.Contains("1 / 2"), "Direct guest left");
            using var guest = Peer("Test-C", _friendPort, PlayMode.PureCoop);
            await Expect(() => Online.Text.Contains("2 / 2") && Gap.IsEnabled && Hint.Text.Contains("无快传"), "Guest logged in without UDP");
            await Expect(() => Profile.Text.Contains("实测往返"), "Measured latency");
            var guestId = _server!.GetOnlinePlayersSnapshot().Single(p => p.Mode == PlayMode.PureCoop).PlayerId;
            owner.Send(new SettlementRegisterPacket { SettlementKey = "home", SettlementName = "Test", TileId = 2, CoopOpen = true });
            bool listed = false, requested = false;
            await Expect(() =>
            {
                guest.DrainEvents(e =>
                {
                    if (e.PacketData is SettlementListPacket list &&
                        list.Settlements.Any(s => s.SettlementKey == "home" && s.CoopOpen)) listed = true;
                });
                return listed;
            }, "Colony listed");
            guest.Send(new CoopJoinRequestPacket { TargetSettlementKey = "home" });
            await Expect(() =>
            {
                owner.DrainEvents(e =>
                {
                    if (e.PacketData is CoopJoinRequestPacket request && request.RequesterPlayerId == guestId &&
                        request.TargetSettlementKey == "home") requested = true;
                });
                return requested;
            }, "Guest requested access");
            owner.Send(new CoopJoinDecisionPacket { RequesterPlayerId = guestId, TargetSettlementKey = "home", Approved = true });
            await Expect(() => Online.Text.Contains("已共管"), "Both managing one settlement");
            Screenshot("-both");
            foreach (var mode in new[] { Bad, Normal, Clean, Weak })
            {
                mode.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(_link!.Settings == Profiles[int.Parse((string)mode.Tag)], mode.Content.ToString()!);
            }
            Up.Bar.Value = 0;
            Down.Bar.Value = Down.Bar.Maximum;
            Delay.Bar.Value = 275;
            Jitter.Bar.Value = 55;
            Loss.Bar.Value = 100;
            Check(_link!.Settings == new LinkSettings(275, 55, 100, 64, 0), "Five sliders");
            Check(!Weak.IsChecked!.Value && Profile.Text.Contains("自定义"), "Custom profile");
            Check(((System.Windows.Controls.Primitives.Track)Loss.Bar.Template.FindName("PART_Track", Loss.Bar)).Value == 100, "Slider binding");
            Up.Number.Text = "351";
            Up.Number.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, Up.Number, Down.Number)
                { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
            Check(_link.Settings.Kbps == 351, "Typed rate");
            Down.Number.Text = "2";
            Down.Number.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, Down.Number, Loss.Number)
                { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
            Check(_link.Settings.DownloadKbps == 0 && Down.Number.Text == "0", "Invalid rate");
            Gap.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(!Gap.IsEnabled && _resume > Environment.TickCount64, "Interrupt");
            Clean.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(Gap.IsEnabled && _resume == 0 && _link.Settings.LossPercent == 0 && Profile.Text.Contains("原速"), "Recover");
            Check(_link.UploadBytes > 1 && _link.DownloadBytes > 1, "Bidirectional traffic");
            guest.Disconnect("done");
            await Expect(() => !_link.GuestConnected && !Gap.IsEnabled && Profile.Text.Contains("未生效"), "Disconnect");
            Check(!_savePending, "No persistent options");
            checks.Add("PASS");
        }
        catch (Exception ex) { checks.Add(ex.ToString()); }
        finally
        {
            File.WriteAllLines(prefix + ".txt", checks);
            _savePending = false;
            Close();
        }
    }
}
#endif
