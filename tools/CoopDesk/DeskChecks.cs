#if DEBUG
using System.Net.Sockets;
using System.Text.Json;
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
            throw new InvalidOperationException($"{name}: {Online.Text}, {OwnerState.Text}, {FriendState.Text}, {Notice.Text}, {Profile.Text}, {Hint.Text}");
        }
        RimSphereClientTransport Peer(string name, int port, PlayMode mode, WelcomePacket? rejoin = null)
        {
            var peer = new RimSphereClientTransport();
            peer.Connect("127.0.0.1", port, new HelloPacket { GameVersion = "1.7.5041",
                PlayerId = rejoin?.AssignedPlayerId ?? "", AuthToken = rejoin?.IssuedAuthToken ?? "",
                DisplayName = name, RequestedMode = mode, SupportsRoomInfo = true });
            return peer;
        }
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Screenshot("");
            Check(Launch.IsEnabled && !Gap.IsEnabled && _server?.BoundPort == _ownerPort && _link?.Port == _friendPort
                && _ownerPort != _friendPort && _ownerPort >= 40000 && _friendPort >= 40000, $"Startup {_ownerPort}, {_friendPort}");
            foreach (var modRadio in new[] { ModeCoreOnly, ModeAllMods, ModeMinimal, ModeLastFixed })
            {
                modRadio.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                var expected = Enum.Parse<ModLaunchMode>((string)modRadio.Tag);
                Check(_modMode == expected && modRadio.IsChecked == true &&
                    new[] { ModeLastFixed, ModeCoreOnly, ModeAllMods, ModeMinimal }.Count(r => r.IsChecked == true) == 1 &&
                    ModModeNote.Text.Contains(ModProfileBuilder.ModeDisplayName(expected)),
                    "Mod mode " + expected);
            }
            // Verify ModProfileBuilder filtering avoids false positives and preserves dependencies.
            Check(!ModProfileBuilder.IsUiOrCosmeticMod(new InstalledModInfo("andromeda.helpmebuild", "Help me build", "", [], true, false, false, false)), "Filter keeps Help me build");
            Check(!ModProfileBuilder.IsUiOrCosmeticMod(new InstalledModInfo("aelanna.getoutofmychair", "Get Out Of My Chair!", "", [], true, false, false, false)), "Filter keeps Get Out Of My Chair");
            Check(!ModProfileBuilder.IsUiOrCosmeticMod(new InstalledModInfo("foxesnosuicide.velcroboy333", "Foxes Aren't Suicidal", "", [], false, false, true, false)), "Filter keeps Foxes Aren't Suicidal");
            Check(ModProfileBuilder.IsUiOrCosmeticMod(new InstalledModInfo("author.somemod.zh", "某某模组汉化", "", [], false, false, false, false)), "Filter excludes translation pack");
            Check(ModProfileBuilder.IsUiOrCosmeticMod(new InstalledModInfo("author.hdretexture", "HD Apparel Retexture", "", [], false, true, false, false)), "Filter excludes retexture pack");
            Check(ModProfileBuilder.IsUiOrCosmeticMod(new InstalledModInfo("author.hairpack", "Fancy Hair Pack", "", [], false, true, false, true)), "Filter excludes visual-only def pack");
            var fakeInstalled = new Dictionary<string, InstalledModInfo>(StringComparer.OrdinalIgnoreCase)
            {
                ["author.framework"] = new("author.framework", "UI Core Lib", "", [], true, false, false, false),
                ["author.gameplay"] = new("author.gameplay", "Cool Gameplay", "", ["author.framework"], true, true, false, false)
            };
            int pulledBack = ModProfileBuilder.EnsureDependencies(["author.gameplay"], fakeInstalled,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), out var depResult);
            Check(pulledBack == 1 && depResult.Contains("author.framework", StringComparer.OrdinalIgnoreCase), "Dependency closure restores required prerequisite");
            var config = _server!.Config;
            Check(config.ServerName == "本机双端测试" && config.ServerDescription == "", "Default room");
            Check(config.HomeClock == "pause" && HomePause.IsChecked == true &&
                HomeClockNote.Text.Contains("自动暂停"), "Default home clock");
            RoomNameBox.Text = " <> ";
            Check(config.ServerName == "本机双端测试", "Empty filtered room name falls back");
            RoomNameBox.Text = new string('名', RoomNameBox.MaxLength + 1);
            RoomDescBox.Text = new string('文', RoomDescBox.MaxLength + 1);
            Check(config.ServerName.Length == PublicRoomListing.NameLimit && config.ServerDescription.Length == PublicRoomListing.DescriptionLimit
                && RoomNameBox.MaxLength == PublicRoomListing.NameLimit && RoomDescBox.MaxLength == PublicRoomListing.DescriptionLimit, "Room length limits");
            RoomNameBox.Text = " <自定义测试房> ";
            RoomDescBox.Text = " 房间介绍验证 ";
            Check(config.ServerName == "自定义测试房" && config.ServerDescription == "房间介绍验证", "Room info live update");
            Check(Online.Text.Contains("0 / 2") && Profile.Text == "模拟未生效" && !OwnerAdminBtn.IsEnabled && !FriendAdminBtn.IsEnabled, "No login");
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
            // In a disposable desk session, independent owners are admins by default.
            await Expect(() => Online.Text.Contains("1 / 2") && !Gap.IsEnabled && OwnerState.Text == "管理" &&
                OwnerAdminBtn.IsEnabled && !FriendAdminBtn.IsEnabled, "Owner only");
            using (var direct = Peer("Test-B", _ownerPort, PlayMode.PureCoop))
                await Expect(() => Online.Text.Contains("2 / 2") && !Gap.IsEnabled && FriendState.Text == "直连" && Notice.Text.Contains("绕过"), "Two direct");
            await Expect(() => Online.Text.Contains("1 / 2"), "Direct guest left");
            using var guest = Peer("Test-C", _friendPort, PlayMode.PureCoop);
            async Task ExpectBoth(Func<IPacket, bool, bool> match, string label)
            {
                bool onOwner = false, onGuest = false;
                await Expect(() =>
                {
                    owner.DrainEvents(e => onOwner |= e.PacketData != null && match(e.PacketData, true));
                    guest.DrainEvents(e => onGuest |= e.PacketData != null && match(e.PacketData, false));
                    return onOwner && onGuest;
                }, label);
            }
            await Expect(() => Online.Text.Contains("2 / 2") && Gap.IsEnabled && FriendState.Text == "玩家" &&
                FriendAdminBtn.IsEnabled && Hint.Text.Contains("无快传"), "Guest logged in without UDP");
            await ExpectBoth((packet, isOwner) => packet is WelcomePacket { ServerName: "自定义测试房", ServerDescription: "房间介绍验证",
                ServerCapacity: 2, ServerAllowPvpWar: true, ServerBlockDevMode: false } welcome &&
                welcome.Role == (isOwner ? PlayerRole.SuperAdmin : PlayerRole.Player), "Both handshakes include room, roles and policies");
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
            await Expect(() => Online.Text.Contains("已共管") && FriendState.Text == "共管", "Both managing one settlement");
            Screenshot("-both");
            var ownerId = _server.GetOnlinePlayersSnapshot().Single(p => p.Mode == PlayMode.Independent).PlayerId;
            async Task Roles(Button button, bool ownerAdmin, bool guestAdmin)
            {
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                bool Matches(IEnumerable<PlayerInfoDto> players) =>
                    players.Any(p => p.PlayerId == ownerId && (p.Role >= PlayerRole.Admin) == ownerAdmin) &&
                    players.Any(p => p.PlayerId == guestId && (p.Role >= PlayerRole.Admin) == guestAdmin);
                string label = $"Admin owner={ownerAdmin} guest={guestAdmin}";
                Check(Matches(_server.GetOnlinePlayersSnapshot()) && Online.Text.Contains("已共管") &&
                    OwnerState.Text == (ownerAdmin ? "管理" : "玩家") && FriendState.Text == (guestAdmin ? "管理" : "共管") &&
                    OwnerAdminBtn.Content.ToString() == (ownerAdmin ? "撤销管理" : "设为管理") &&
                    FriendAdminBtn.Content.ToString() == (guestAdmin ? "撤销管理" : "设为管理"), label);
                await ExpectBoth((p, _) => p is PlayerListPacket list && Matches(list.Players), label + " on both peers");
            }
            async Task Policy(CheckBox control, bool allow, string code, string value, string note)
            {
                control.IsChecked = allow;
                control.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                Check(config.BlockDevMode == !AllowDevMode.IsChecked && config.AllowPvpWar == AllowPvpCheck.IsChecked &&
                    DevPolicyNote.Text.Contains(note), note);
                await ExpectBoth((p, _) => p is ServerNoticePacket n && n.Code == code && n.Message == value, $"{code}={value} on both peers");
            }
            await Policy(AllowDevMode, false, "DEVMODE_POLICY", "1", "仅管理开发者");
            await Roles(FriendAdminBtn, true, true);
            await Roles(OwnerAdminBtn, false, true);
            await Roles(FriendAdminBtn, false, false);
            await Roles(OwnerAdminBtn, true, false);
            await Policy(AllowDevMode, true, "DEVMODE_POLICY", "0", "允许开发者");
            await Policy(AllowPvpCheck, false, "PVP_POLICY", "0", "和平模式");
            await Policy(AllowPvpCheck, true, "PVP_POLICY", "1", "允许敌对");
            foreach (var clock in new[] { HomeNormal, HomeKeep, HomePause })
            {
                string value = (string)clock.Tag;
                clock.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                Check(config.HomeClock == value && clock.IsChecked == true &&
                    HomeClockNote.Text.Contains((string)clock.Content) &&
                    new[] { HomeNormal, HomeKeep, HomePause }.Count(c => c.IsChecked == true) == 1,
                    "Desk clock " + value);
                await ExpectBoth((p, _) => p is ServerNoticePacket { Code: "HOME_CLOCK" } n &&
                    n.Message == value, "HOME_CLOCK=" + value + " on both peers");
            }
            // Simulate an in-game administrator saving while the test desk remains open.
            var settings = config.ToLiveDto();
            settings.HomeClock = "keep";
            owner.Send(new AdminCommandPacket { RequestId = "clock-keep",
                CommandLine = "/config set " + JsonSerializer.Serialize(settings) });
            await ExpectBoth((p, _) => p is ServerNoticePacket { Code: "HOME_CLOCK", Message: "keep" },
                "Admin clock update reached both peers");
            await Expect(() => HomeKeep.IsChecked == true && HomeClockNote.Text.Contains("保持原速") &&
                config.MaxPlayers == 2 && config.ServerName == "自定义测试房" && config.AllowPvpWar && !config.BlockDevMode,
                "Desk reflects admin clock, preserves room and policies");
            Screenshot("-clock");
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
            await Expect(() => !_link.GuestConnected && !Gap.IsEnabled && Profile.Text.Contains("未生效") &&
                OwnerAdminBtn.IsEnabled && !FriendAdminBtn.IsEnabled, "Disconnect");

            // A second independent login also starts as an admin. Revocation must survive
            // reconnecting with the same account in this in-memory session.
            WelcomePacket? identity = null;
            using (var friend = Peer("Friend", _friendPort, PlayMode.Independent))
            {
                bool gotClock = false;
                await Expect(() =>
                {
                    friend.DrainEvents(e =>
                    {
                        identity ??= e.PacketData as WelcomePacket;
                        gotClock |= e.PacketData is ServerNoticePacket { Code: "HOME_CLOCK", Message: "keep" };
                    });
                    return gotClock && identity is { Role: PlayerRole.SuperAdmin, IssuedAuthToken.Length: > 0 } &&
                        Online.Text.Contains("双独立殖民地") && OwnerState.Text == "管理" && FriendState.Text == "管理" && Gap.IsEnabled;
                }, "Dual independent admins, new login received home clock");
                FriendAdminBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(OwnerState.Text == "管理" && FriendState.Text == "玩家" &&
                    _server.GetOnlinePlayersSnapshot().Single(p => p.PlayerId == identity!.AssignedPlayerId).Role == PlayerRole.Player,
                    "Revoke independent friend only");
            }
            await Expect(() => !_link.GuestConnected && !FriendAdminBtn.IsEnabled, "Independent friend left");
            RoomNameBox.Text = "重连测试房";
            RoomDescBox.Text = "";
            using (var rejoined = Peer("Friend", _friendPort, PlayMode.Independent, identity))
            {
                WelcomePacket? current = null;
                await Expect(() =>
                {
                    rejoined.DrainEvents(e => current ??= e.PacketData as WelcomePacket);
                    return current is { Role: PlayerRole.Player, ServerName: "重连测试房", ServerDescription: "" } &&
                        current.AssignedPlayerId == identity!.AssignedPlayerId && Online.Text.Contains("双独立殖民地") &&
                        OwnerState.Text == "管理" && FriendState.Text == "玩家";
                }, "Independent rejoin keeps revocation and reads updated room");
            }
            Check(!_savePending, "No persistent options");
            checks.Add("PASS");
        }
        catch (Exception ex)
        {
            Application.Current.Exit += (_, e) => e.ApplicationExitCode = 1;
            checks.Add(ex.ToString());
        }
        finally
        {
            File.WriteAllLines(prefix + ".txt", checks);
            _savePending = false;
            Close();
        }
    }
}
#endif
