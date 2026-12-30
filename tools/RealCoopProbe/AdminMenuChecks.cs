using System.Text.Json;
using HarmonyLib;
using RimSphere.Protocol;
using Verse;
using Client = RimSphere.Client.RimSphereRuntime;

namespace RimSphereLab;

internal static partial class Trial
{
    private static IEnumerator<bool>? adminMenuRun;
    private static AdminResponsePacket? adminMenuReply;

    // Observe replies after the game has handled them. Never log configuration
    // payloads or manufacture a successful result for either player.
    private static void ObserveAdminMenuReply(AdminResponsePacket __0)
    {
        if (__0.RequestId.StartsWith("cfg_", StringComparison.Ordinal) ||
            __0.RequestId.StartsWith("orders-admin-", StringComparison.Ordinal))
            adminMenuReply = __0;
    }

    // Check the controls visible to an administrator.
    private static IEnumerable<bool> CheckAdminMenu()
    {
        var dialog = typeof(Client).Assembly.GetType("RimSphere.Client.UI.ServerSettingsDialog", true)!;
        var policy = AccessTools.Field(WorkType("HomeClock"), "_policy");
        Window? Editor() => Find.WindowStack.Windows.SingleOrDefault(w => w.GetType() == dialog);
        void Require(bool ok, string reason)
        {
            if (ok) return;
            Log("ADMIN_MENU_FAILED " + reason);
            throw new InvalidOperationException(reason);
        }
        void Open()
        {
            Require(Client.IsConnected && Editor() == null, "unexpected initial window or connection");
            adminMenuReply = null;
            AccessTools.Method(dialog, "Open").Invoke(null, null);
        }
        void Send(string id, string command)
        {
            adminMenuReply = null;
            Require(Client.Transport.Send(new AdminCommandPacket { RequestId = id, CommandLine = command }), "send");
        }

        Require(checkOrders && !independent && Path.GetFileName(run).StartsWith("Probe-", StringComparison.Ordinal) &&
            endpoint.StartsWith("127.0.0.1:", StringComparison.Ordinal), "expected isolated orders trial");
        new Harmony("rimsphere.localprobe.admin").Patch(AccessTools.Method(dialog, "TryHandleResponse"),
            postfix: new HarmonyMethod(typeof(Trial), nameof(ObserveAdminMenuReply)));
        if (!owner)
        {
            Require(Client.LocalRole < PlayerRole.Admin && policy.GetValue(null) is "pause", "guest role or default clock");
            Open();
            Require(Editor() == null, "guest opened admin window");
            Send("orders-admin-read", "/config get");
            while (adminMenuReply == null) yield return false;
            Require(adminMenuReply is { RequestId: "orders-admin-read", Ok: false }, "guest read config");
            Log("ADMIN_MENU_GUEST_DENIED");
            File.WriteAllText(FileFor("admin-ready"), "1");
            foreach (string value in new[] { "normal", "keep", "pause" })
            {
                while (!Equals(policy.GetValue(null), value)) yield return false;
                Require(Client.LocalRole < PlayerRole.Admin && Editor() == null, "guest role changed");
                Log("ADMIN_MENU_GUEST_CLOCK " + value);
                File.WriteAllText(FileFor("admin-" + value), "1");
            }
            while (!Seen("admin-done")) yield return false;
            Open();
            Require(Editor() == null && Client.LocalRole < PlayerRole.Admin, "guest opened window after changes");
            Log("ADMIN_MENU_GUEST_UNCHANGED");
            yield break;
        }

        while (!Seen("admin-ready")) yield return false;
        Require(Client.LocalRole >= PlayerRole.Admin, "expected independent owner admin");
        string? baseline = null;
        foreach (string expected in new[] { "pause", "normal", "keep", "pause" })
        {
            Open();
            var window = Editor();
            Require(window != null && window.IsOpen, "missing admin window");
            object? Read(string field) => AccessTools.Field(dialog, field).GetValue(window);
            bool Shows(string value) => Equals(Read("_homeClock"), value) &&
                Read("_pendingHomeClock") == null && Equals(policy.GetValue(null), value);
            while (adminMenuReply == null) yield return false;
            Require(adminMenuReply.Ok && adminMenuReply.RequestId.StartsWith("cfg_get_", StringComparison.Ordinal) &&
                Read("_loading") is false && Shows(expected), "dialog readback " + expected);
            var cfg = JsonSerializer.Deserialize<ServerLiveConfigDto>(adminMenuReply.Output,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            Require(cfg.HomeClock == expected && cfg.MaxPlayers == 2 && !cfg.HasPassword &&
                !cfg.EnableLanDiscovery && !cfg.AdvertiseToPublicDirectory && !cfg.EnablePublicDirectoryHost &&
                cfg.ServerName == "本机双端测试" && Equals(Read("_serverName"), cfg.ServerName), "unexpected lab config");
            // Exclude live presence and progress. Compare every other returned
            // setting across all reads without saving the JSON to disk.
            cfg.KnownPlayers.Clear();
            cfg.WorldSummary = "";
            cfg.WorldInitialized = false;
            cfg.HomeClock = null;
            string settings = JsonSerializer.Serialize(cfg);
            baseline ??= settings;
            Require(settings == baseline, "unrelated settings changed");
            Log("ADMIN_MENU_READBACK " + expected);
            if (expected == "pause" && Seen("admin-pause"))
            {
                Find.WindowStack.TryRemove(window!, false);
                break;
            }

            string next = expected switch { "pause" => "normal", "normal" => "keep", _ => "pause" };
            if (expected == "normal")
            {
                // Change the live room outside the open dialog, then save the
                // still-open editor with no clock selection. It must not revert.
                cfg.HomeClock = next;
                Send("orders-admin-external", "/config set " + JsonSerializer.Serialize(cfg));
                while (adminMenuReply == null || !Seen("admin-keep")) yield return false;
                Require(adminMenuReply is { RequestId: "orders-admin-external", Ok: true } &&
                    Editor() == window && Shows(next), "external update not reflected");
                Log("ADMIN_MENU_EXTERNAL_REFRESH");
            }
            else
            {
                // The owner can be running without rendering. Use the button's
                // pending value and the actual dialog save path, not a GUI click.
                AccessTools.Field(dialog, "_pendingHomeClock").SetValue(window, next);
            }
            adminMenuReply = null;
            AccessTools.Method(dialog, "Save").Invoke(window, null);
            Require(Read("_saving") is true, "save not submitted");
            while (adminMenuReply == null || !Seen("admin-" + next)) yield return false;
            Require(adminMenuReply.Ok && adminMenuReply.RequestId.StartsWith("cfg_set_", StringComparison.Ordinal) &&
                Read("_saving") is false && Shows(next), "save response " + next);
            Find.WindowStack.TryRemove(window!, false);
            Log("ADMIN_MENU_SAVE " + next);
        }
        Require(Editor() == null && Client.LocalRole >= PlayerRole.Admin, "owner role or window");
        Log("ADMIN_MENU_RESTORED");
        File.WriteAllText(FileFor("admin-done"), "1");
    }
}
