using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RimSphere.Protocol;

namespace RimSphere.Server;

/// <summary>
/// Built-in, zero-dependency authenticated HTTP/1.1 Web Admin Panel for headless/CLI and GUI servers.
/// Uses raw TcpListener (no HttpListener/URLACL/admin required) so it runs identically on Windows and Linux.
/// </summary>
public sealed class WebAdminServer : IAsyncDisposable
{
    private const int MaxHeaderBytes = 16384;
    private const int MaxBodyBytes = 65536;
    private const int MaxConcurrentConnections = 48;
    private const int MaxLoginFailuresPerWindow = 8;
    private static readonly TimeSpan LoginWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SessionTtl = TimeSpan.FromHours(12);
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private sealed class LoginTracker
    {
        public DateTimeOffset WindowStart;
        public int Failures;
    }

    private sealed class AdminSession
    {
        public required string Username { get; init; }
        public DateTimeOffset ExpiresAt { get; set; }
    }

    private readonly RimSphereServerHost _host;
    private readonly TcpListener _listener;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _concurrency = new(MaxConcurrentConnections, MaxConcurrentConnections);
    private readonly object _authGate = new();
    private readonly Dictionary<string, AdminSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LoginTracker> _loginFailures = new(StringComparer.Ordinal);
    private Task? _acceptTask;

    public int BoundPort { get; private set; }

    public WebAdminServer(RimSphereServerHost host, string bindAddress, int port, Action<string>? log = null)
    {
        _host = host;
        _log = log ?? (_ => { });
        IPAddress ip = IPAddress.TryParse(bindAddress, out var parsed) ? parsed : IPAddress.Any;
        _listener = new TcpListener(ip, port);
    }

    public void Start()
    {
        _listener.Start();
        BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _log($"[RimSphere.WebPanel] 管理面板已启动：http://{((IPEndPoint)_listener.LocalEndpoint).Address}:{BoundPort}");
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                if (!_concurrency.Wait(0))
                {
                    client.Dispose();
                    continue;
                }
                _ = Task.Run(async () =>
                {
                    try { await HandleClientAsync(client, ct).ConfigureAwait(false); }
                    finally
                    {
                        client.Dispose();
                        _concurrency.Release();
                    }
                }, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { _log($"[RimSphere.WebPanel] Accept error: {ex.Message}"); }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        client.ReceiveTimeout = 5000;
        client.SendTimeout = 5000;
        string remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
        await using NetworkStream stream = client.GetStream();
        try
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(TimeSpan.FromSeconds(8));

            var (method, rawPath, headers, body) = await ReadHttpRequestAsync(stream, readCts.Token).ConfigureAwait(false);
            if (string.IsNullOrEmpty(method)) return;

            int qIdx = rawPath.IndexOf('?');
            string path = qIdx >= 0 ? rawPath[..qIdx] : rawPath;
            string query = qIdx >= 0 ? rawPath[(qIdx + 1)..] : string.Empty;

            if (method == "GET" && (path == "/" || path == "/index.html"))
            {
                await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", IndexHtmlBytes, null, readCts.Token).ConfigureAwait(false);
                return;
            }
            if (method == "GET" && path == "/health")
            {
                await WriteJsonAsync(stream, 200, new { ok = true }, null, readCts.Token).ConfigureAwait(false);
                return;
            }
            if (method == "POST" && path == "/api/login")
            {
                var (code, obj, cookie) = HandleLogin(remoteIp, body);
                await WriteJsonAsync(stream, code, obj, cookie, readCts.Token).ConfigureAwait(false);
                return;
            }
            if (method == "POST" && path == "/api/logout")
            {
                if (!HasCsrfHeader(headers))
                {
                    await WriteJsonAsync(stream, 403, new { ok = false, message = "请求被拒绝（缺少安全请求头）。" }, null, readCts.Token).ConfigureAwait(false);
                    return;
                }
                string? tok = ReadSessionCookie(headers);
                if (tok != null)
                {
                    lock (_authGate) _sessions.Remove(tok);
                }
                await WriteJsonAsync(stream, 200, new { ok = true },
                    "rs_session=; HttpOnly; SameSite=Strict; Path=/; Max-Age=0", readCts.Token).ConfigureAwait(false);
                return;
            }

            string? user = ValidateSession(headers);
            if (user == null)
            {
                await WriteJsonAsync(stream, 401, new { ok = false, message = "请先登录管理面板。" }, null, readCts.Token).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && !HasCsrfHeader(headers))
            {
                await WriteJsonAsync(stream, 403, new { ok = false, message = "请求被拒绝（缺少安全请求头）。" }, null, readCts.Token).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path == "/api/me")
            {
                await WriteJsonAsync(stream, 200, new { ok = true, username = user }, null, readCts.Token).ConfigureAwait(false);
                return;
            }
            if (method == "GET" && path == "/api/overview")
            {
                long afterChat = ParseQueryLong(query, "afterChat");
                var adminNames = _host.GetAdministratorNames();
                var payload = new
                {
                    metrics = _host.GetMetricsSnapshot(),
                    chat = _host.GetRecentChat(afterChat),
                    logs = _host.GetRecentLogs(160),
                    config = _host.Config.ToLiveDto(_host.GetKnownPlayersSnapshot(), _host.IsWorldInitialized, _host.FormatWorldSummary()),
                    mods = _host.GetOnlinePlayerModsSnapshot(),
                    adminNames,
                    admins = adminNames.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()
                };
                await WriteJsonAsync(stream, 200, payload, null, readCts.Token).ConfigureAwait(false);
                return;
            }
            if (method == "POST" && path == "/api/chat")
            {
                var doc = JsonSerializer.Deserialize<JsonElement>(body, JsonOpts);
                string text = doc.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                bool announce = doc.TryGetProperty("announce", out var a) && a.ValueKind == JsonValueKind.True;
                bool ok = _host.SendServerChat(text, "服务器", announce);
                await WriteJsonAsync(stream, ok ? 200 : 400, new { ok, message = ok ? (announce ? "已发布全服公告。" : "已发送聊天。") : "内容不能为空。" }, null, readCts.Token).ConfigureAwait(false);
                return;
            }
            if (method == "POST" && path == "/api/player/action")
            {
                var doc = JsonSerializer.Deserialize<JsonElement>(body, JsonOpts);
                string action = doc.TryGetProperty("action", out var ac) ? (ac.GetString() ?? "").ToLowerInvariant() : "";
                string pid = doc.TryGetProperty("playerId", out var p) ? (p.GetString() ?? "").Trim() : "";
                var (ok, msg) = action switch
                {
                    "kick" => _host.KickPlayer(pid, "被管理员从 Web 面板踢出。") ? (true, $"已踢出 {pid}。") : (false, $"玩家 {pid} 不在线。"),
                    "grant_admin" => _host.SetPlayerAdminRole(pid, true, $"WEB:{user}"),
                    "revoke_admin" => _host.SetPlayerAdminRole(pid, false, $"WEB:{user}"),
                    "reset_token" => _host.Database.ResetPlayerAuthToken(pid) ? (true, $"已重置 {pid} 的登录令牌。") : (false, $"未找到玩家 {pid}。"),
                    "ban" => _host.Admin.Execute(PlayerRole.SuperAdmin, $"WEB:{user}", $"/ban {pid} -1 管理员封禁"),
                    _ => (false, "未知操作。")
                };
                await WriteJsonAsync(stream, ok ? 200 : 400, new { ok, message = msg }, null, readCts.Token).ConfigureAwait(false);
                return;
            }
            if (method == "POST" && path == "/api/mods/sync-required")
            {
                var doc = JsonSerializer.Deserialize<JsonElement>(body, JsonOpts);
                string pid = doc.TryGetProperty("playerId", out var p) ? (p.GetString() ?? "") : "";
                var core = _host.GetPlayerCoreMods(pid);
                var dto = _host.Config.ToLiveDto();
                dto.UpdateRequiredMods = true;
                dto.RequiredMods = core;
                var (ok, msg) = _host.ApplyLiveConfigUpdate(dto, $"WEB:{user}");
                await WriteJsonAsync(stream, ok ? 200 : 400, new { ok, message = $"已同步 {core.Count} 个核心模组：{msg}" }, null, readCts.Token).ConfigureAwait(false);
                return;
            }
            if (method == "POST" && path == "/api/mods/clear-required")
            {
                var dto = _host.Config.ToLiveDto();
                dto.UpdateRequiredMods = true;
                dto.RequiredMods = new();
                var (ok, msg) = _host.ApplyLiveConfigUpdate(dto, $"WEB:{user}");
                await WriteJsonAsync(stream, ok ? 200 : 400, new { ok, message = msg }, null, readCts.Token).ConfigureAwait(false);
                return;
            }
            if (method == "POST" && path is "/api/mods/ban" or "/api/mods/unban" or "/api/mods/allow" or "/api/mods/unallow")
            {
                var doc = JsonSerializer.Deserialize<JsonElement>(body, JsonOpts);
                string pkg = doc.TryGetProperty("packageId", out var pk) ? (pk.GetString() ?? "").Trim().ToLowerInvariant() : "";
                string players = doc.TryGetProperty("players", out var pl) ? (pl.GetString() ?? "").Trim() : "";
                string cmd = path switch
                {
                    "/api/mods/ban" => string.IsNullOrEmpty(players) ? $"/modban add {pkg}" : $"/modban add {pkg} {players}",
                    "/api/mods/unban" => string.IsNullOrEmpty(players) ? $"/modban remove {pkg}" : $"/modban remove {pkg} {players}",
                    "/api/mods/allow" => $"/modallow add {pkg}",
                    _ => $"/modallow remove {pkg}"
                };
                var (ok, msg) = _host.Admin.Execute(PlayerRole.SuperAdmin, $"WEB:{user}", cmd);
                await WriteJsonAsync(stream, ok ? 200 : 400, new { ok, message = msg }, null, readCts.Token).ConfigureAwait(false);
                return;
            }
            if (method == "POST" && path == "/api/config")
            {
                var dto = JsonSerializer.Deserialize<ServerLiveConfigDto>(body, JsonOpts);
                if (dto == null)
                {
                    await WriteJsonAsync(stream, 400, new { ok = false, message = "配置格式无效。" }, null, readCts.Token).ConfigureAwait(false);
                    return;
                }
                var (ok, msg) = _host.ApplyLiveConfigUpdate(dto, $"WEB:{user}");
                await WriteJsonAsync(stream, ok ? 200 : 400, new { ok, message = msg }, null, readCts.Token).ConfigureAwait(false);
                return;
            }
            if (method == "POST" && path == "/api/world/reset")
            {
                var (ok, msg) = _host.ResetWorldAndSaveData($"WEB:{user}");
                await WriteJsonAsync(stream, ok ? 200 : 400, new { ok, message = msg }, null, readCts.Token).ConfigureAwait(false);
                return;
            }
            if (method == "POST" && path == "/api/command")
            {
                var doc = JsonSerializer.Deserialize<JsonElement>(body, JsonOpts);
                string cmdLine = doc.TryGetProperty("command", out var c) ? c.GetString() ?? "" : "";
                var (ok, output) = _host.Admin.Execute(PlayerRole.SuperAdmin, $"WEB:{user}", cmdLine);
                await WriteJsonAsync(stream, 200, new { ok, output }, null, readCts.Token).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(stream, 404, new { ok = false, message = "Not found" }, null, readCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception ex)
        {
            try { await WriteJsonAsync(stream, 400, new { ok = false, message = ex.Message }, null, CancellationToken.None).ConfigureAwait(false); }
            catch { }
        }
    }

    private (int Code, object Body, string? SetCookie) HandleLogin(string remoteIp, string body)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_authGate)
        {
            if (_loginFailures.TryGetValue(remoteIp, out var tracker))
            {
                if (now - tracker.WindowStart > LoginWindow)
                {
                    tracker.WindowStart = now;
                    tracker.Failures = 0;
                }
                else if (tracker.Failures >= MaxLoginFailuresPerWindow)
                {
                    return (429, new { ok = false, message = "尝试次数过多，请 5 分钟后再试。" }, null);
                }
            }
        }

        string configuredUser = (_host.Config.WebPanelUsername ?? string.Empty).Trim();
        string configuredPass = _host.Config.WebPanelPassword ?? string.Empty;
        if (string.IsNullOrEmpty(configuredUser) || string.IsNullOrEmpty(configuredPass))
            return (403, new { ok = false, message = "管理面板尚未配置密码。" }, null);

        string reqUser = "", reqPass = "";
        try
        {
            var doc = JsonSerializer.Deserialize<JsonElement>(body, JsonOpts);
            reqUser = doc.TryGetProperty("username", out var u) ? u.GetString() ?? "" : "";
            reqPass = doc.TryGetProperty("password", out var p) ? p.GetString() ?? "" : "";
        }
        catch { return (400, new { ok = false, message = "请求体无效。" }, null); }

        bool ok = FixedEquals(reqUser, configuredUser) & FixedEquals(reqPass, configuredPass);
        lock (_authGate)
        {
            if (!ok)
            {
                if (!_loginFailures.TryGetValue(remoteIp, out var tracker) || now - tracker.WindowStart > LoginWindow)
                    _loginFailures[remoteIp] = new LoginTracker { WindowStart = now, Failures = 1 };
                else
                    tracker.Failures++;
                return (401, new { ok = false, message = "用户名或密码错误。" }, null);
            }

            _loginFailures.Remove(remoteIp);
            PruneExpiredSessionsLocked(now);
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            _sessions[token] = new AdminSession { Username = configuredUser, ExpiresAt = now + SessionTtl };
            return (200, new { ok = true, username = configuredUser },
                $"rs_session={token}; HttpOnly; SameSite=Strict; Path=/; Max-Age={(int)SessionTtl.TotalSeconds}");
        }
    }

    private string? ValidateSession(Dictionary<string, string> headers)
    {
        string? token = ReadSessionCookie(headers);
        if (token == null) return null;
        var now = DateTimeOffset.UtcNow;
        lock (_authGate)
        {
            if (!_sessions.TryGetValue(token, out var session)) return null;
            if (session.ExpiresAt <= now)
            {
                _sessions.Remove(token);
                return null;
            }
            session.ExpiresAt = now + SessionTtl;
            return session.Username;
        }
    }

    private void PruneExpiredSessionsLocked(DateTimeOffset now)
    {
        var expired = _sessions.Where(kv => kv.Value.ExpiresAt <= now).Select(kv => kv.Key).ToList();
        foreach (var k in expired) _sessions.Remove(k);
    }

    private static string? ReadSessionCookie(Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue("cookie", out string? raw) || string.IsNullOrWhiteSpace(raw)) return null;
        foreach (var part in raw.Split(';'))
        {
            var trimmed = part.Trim();
            if (trimmed.StartsWith("rs_session=", StringComparison.Ordinal))
            {
                string val = trimmed["rs_session=".Length..].Trim();
                return val.Length > 0 ? val : null;
            }
        }
        return null;
    }

    private static bool HasCsrfHeader(Dictionary<string, string> headers) =>
        headers.TryGetValue("x-requested-with", out string? v) &&
        string.Equals(v.Trim(), "RimSphere", StringComparison.OrdinalIgnoreCase);

    private static bool FixedEquals(string a, string b)
    {
        byte[] ba = SHA256.HashData(Encoding.UTF8.GetBytes(a));
        byte[] bb = SHA256.HashData(Encoding.UTF8.GetBytes(b));
        return CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private static long ParseQueryLong(string query, string key)
    {
        if (string.IsNullOrEmpty(query)) return 0;
        foreach (var part in query.Split('&'))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            if (string.Equals(part[..eq], key, StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(part[(eq + 1)..], out long val))
                return val;
        }
        return 0;
    }

    private static async Task<(string Method, string Path, Dictionary<string, string> Headers, string Body)>
        ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[2048];
        int headerEnd = -1;
        while (buffer.Length < MaxHeaderBytes)
        {
            int n = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (n == 0) return ("", "", new(), "");
            buffer.Write(chunk, 0, n);
            var arr = buffer.ToArray();
            headerEnd = FindHeaderEnd(arr);
            if (headerEnd >= 0) break;
        }
        if (headerEnd < 0) return ("", "", new(), "");

        byte[] all = buffer.ToArray();
        string headerText = Encoding.ASCII.GetString(all, 0, headerEnd);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0) return ("", "", new(), "");
        string[] reqLine = lines[0].Split(' ');
        if (reqLine.Length < 2) return ("", "", new(), "");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }

        int contentLength = 0;
        if (headers.TryGetValue("content-length", out string? clStr) && int.TryParse(clStr, out int parsedCl))
            contentLength = Math.Clamp(parsedCl, 0, MaxBodyBytes);

        int bodyOffset = headerEnd + 4;
        int alreadyHave = Math.Max(0, all.Length - bodyOffset);
        var bodyBuf = new byte[contentLength];
        if (alreadyHave > 0 && contentLength > 0)
            Array.Copy(all, bodyOffset, bodyBuf, 0, Math.Min(alreadyHave, contentLength));

        int totalRead = Math.Min(alreadyHave, contentLength);
        while (totalRead < contentLength)
        {
            int n = await stream.ReadAsync(bodyBuf.AsMemory(totalRead, contentLength - totalRead), ct).ConfigureAwait(false);
            if (n == 0) break;
            totalRead += n;
        }

        string body = totalRead > 0 ? Encoding.UTF8.GetString(bodyBuf, 0, totalRead) : string.Empty;
        return (reqLine[0].ToUpperInvariant(), reqLine[1], headers, body);
    }

    private static int FindHeaderEnd(byte[] bytes)
    {
        for (int i = 0; i <= bytes.Length - 4; i++)
            if (bytes[i] == '\r' && bytes[i + 1] == '\n' && bytes[i + 2] == '\r' && bytes[i + 3] == '\n')
                return i;
        return -1;
    }

    private static Task WriteJsonAsync(NetworkStream stream, int statusCode, object payload, string? setCookie, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOpts);
        return WriteResponseAsync(stream, statusCode, "application/json; charset=utf-8", bytes, setCookie, ct);
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream, int statusCode, string contentType, byte[] body, string? setCookie, CancellationToken ct)
    {
        string reason = statusCode switch
        {
            200 => "OK",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            429 => "Too Many Requests",
            _ => "Error"
        };
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {statusCode} {reason}\r\n");
        sb.Append($"Content-Type: {contentType}\r\n");
        sb.Append($"Content-Length: {body.Length}\r\n");
        sb.Append("Connection: close\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        sb.Append("X-Frame-Options: DENY\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        if (!string.IsNullOrEmpty(setCookie))
            sb.Append($"Set-Cookie: {setCookie}\r\n");
        sb.Append("\r\n");
        byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (body.Length > 0) await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        if (_acceptTask != null)
        {
            try { await _acceptTask.ConfigureAwait(false); } catch { }
        }
        _concurrency.Dispose();
        _cts.Dispose();
    }

    private static readonly byte[] IndexHtmlBytes = Encoding.UTF8.GetBytes("""
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>星环共境 · 服务端管理面板</title>
<style>
:root{--bg:#0f141d;--card:#18202c;--line:#2a3547;--text:#e6edf7;--muted:#93a1b5;--accent:#4ea1ff;--ok:#4ade80;--warn:#fbbf24;--bad:#f87171}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--text);font:14px/1.5 -apple-system,BlinkMacSystemFont,"Segoe UI","Microsoft YaHei",sans-serif}
.wrap{max-width:1180px;margin:0 auto;padding:16px}
.card{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:14px;margin-bottom:12px}
.row{display:flex;gap:10px;align-items:center;flex-wrap:wrap}.between{justify-content:space-between}
.grid{display:grid;gap:10px;grid-template-columns:repeat(auto-fit,minmax(170px,1fr))}
.kpi .lbl{color:var(--muted);font-size:12px}.kpi .val{font-size:20px;font-weight:700;margin-top:4px}
.tabs{display:flex;gap:6px;margin-bottom:12px;flex-wrap:wrap}
button,input,textarea{font:inherit;color:var(--text);background:#101722;border:1px solid var(--line);border-radius:6px;padding:7px 11px}
button{cursor:pointer;background:#223047}button:hover{background:#2d405f}button.primary{background:#2563eb;border-color:#2563eb}button.danger{background:#7f1d1d;border-color:#991b1b}button.active{background:var(--accent);color:#08101c;border-color:var(--accent);font-weight:600}
table{width:100%;border-collapse:collapse;font-size:13px}th,td{padding:7px 8px;border-bottom:1px solid var(--line);text-align:left;vertical-align:middle}th{color:var(--muted);font-weight:500}
.scroll{max-height:330px;overflow:auto}.muted{color:var(--muted);font-size:12px}.ok{color:var(--ok)}.bad{color:var(--bad)}.warn{color:var(--warn)}
.hide{display:none!important}.login{max-width:360px;margin:12vh auto}
pre{margin:0;white-space:pre-wrap;word-break:break-word;font:12px/1.45 Consolas,monospace;background:#0b0f17;padding:10px;border-radius:6px;max-height:280px;overflow:auto}
.two{display:grid;grid-template-columns:1.15fr 1fr;gap:12px}@media(max-width:860px){.two{grid-template-columns:1fr}}
label.field{display:grid;grid-template-columns:160px 1fr;gap:8px;align-items:center;margin-bottom:8px}
</style>
</head>
<body>
<div id="loginBox" class="card login">
  <h2 style="margin:0 0 10px">星环共境管理面板</h2>
  <div style="margin-bottom:8px"><input id="lu" placeholder="管理员用户名" style="width:100%" value="admin"></div>
  <div style="margin-bottom:10px"><input id="lp" type="password" placeholder="管理员密码" style="width:100%"></div>
  <button class="primary" style="width:100%" onclick="doLogin()">登录</button>
  <div id="lerr" class="bad" style="margin-top:8px;font-size:13px"></div>
</div>
<div id="app" class="wrap hide">
  <div class="card row between">
    <div><strong id="srvTitle" style="font-size:18px">星环共境</strong> <span id="srvSub" class="muted"></span></div>
    <div class="row"><span id="toast" class="muted"></span><button onclick="doLogout()">退出登录</button></div>
  </div>
  <div class="tabs">
    <button class="active" data-tab="monitor" onclick="showTab('monitor')">运行监控</button>
    <button data-tab="players" onclick="showTab('players')">玩家与聊天</button>
    <button data-tab="colonies" onclick="showTab('colonies')">殖民地</button>
    <button data-tab="mods" onclick="showTab('mods')">模组与管理员</button>
    <button data-tab="config" onclick="showTab('config')">配置与控制台</button>
  </div>
  <section id="tab-monitor">
    <div class="grid" id="kpis"></div>
    <div class="card">
      <div class="row between" style="margin-bottom:6px"><strong>实时网络流量趋势（最近 60 次采样）</strong><span id="bwLegend" class="muted"></span></div>
      <svg id="bwChart" viewBox="0 0 800 160" style="width:100%;height:160px;background:#0b0f17;border-radius:6px"></svg>
    </div>
    <div class="card row between">
      <div><strong>当前世界：</strong><span id="worldInfo"></span></div>
      <button id="rstBtn" class="danger" onclick="resetWorld()">清空世界存档</button>
    </div>
  </section>
  <section id="tab-players" class="hide">
    <div class="card">
      <strong>在线玩家</strong>
      <div class="scroll"><table><thead><tr><th>玩家</th><th>身份</th><th>延迟</th><th>上传/下载</th><th>累计</th><th>模组</th><th>操作</th></tr></thead><tbody id="playerRows"></tbody></table></div>
    </div>
    <div class="card">
      <strong>实时聊天</strong>
      <pre id="chatLog" style="height:230px;margin:8px 0"></pre>
      <div class="row">
        <input id="chatText" placeholder="输入消息..." style="flex:1" onkeydown="if(event.key==='Enter')sendChat(false)">
        <button onclick="sendChat(false)">发送聊天</button>
        <button class="primary" onclick="sendChat(true)">发全服公告</button>
      </div>
    </div>
  </section>
  <section id="tab-colonies" class="hide">
    <div class="card"><strong>世界殖民地</strong><div class="scroll"><table><thead><tr><th>名称</th><th>房主</th><th>人口</th><th>财富</th><th>天数</th><th>共管</th><th>状态</th></tr></thead><tbody id="colonyRows"></tbody></table></div></div>
  </section>
  <section id="tab-mods" class="hide">
    <div class="card row between">
      <div id="reqModStat">核心模组清单：0</div>
      <div class="row"><button onclick="syncReqMods()">同步在线核心模组</button><button class="danger" onclick="clearReqMods()">清空必装清单</button></div>
    </div>
    <div class="two">
      <div class="card">
        <div class="row between" style="margin-bottom:6px"><strong>在线玩家上报模组</strong><input id="modSearch" placeholder="搜索名称 / ID / 工坊 ID" oninput="renderMods()"></div>
        <div class="scroll"><table><thead><tr><th>名称</th><th>ID / 工坊</th><th>操作</th></tr></thead><tbody id="modRows"></tbody></table></div>
      </div>
      <div>
        <div class="card"><strong>禁用模组</strong><div id="banTags" style="margin:6px 0"></div><div class="row"><input id="banAdd" placeholder="PackageId" style="flex:1"><button onclick="modAct('ban',$('banAdd').value)">添加</button></div></div>
        <div class="card"><strong>允许的可选模组</strong><div id="allowTags" style="margin:6px 0"></div><div class="row"><input id="allowAdd" placeholder="PackageId" style="flex:1"><button onclick="modAct('allow',$('allowAdd').value)">添加</button></div></div>
        <div class="card"><strong>管理员列表</strong><div id="adminTags" style="margin:6px 0"></div><div class="row"><input id="admAdd" placeholder="SteamID 或 PlayerId" style="flex:1"><button onclick="playerAct('grant_admin',$('admAdd').value)">添加</button></div></div>
      </div>
    </div>
  </section>
  <section id="tab-config" class="hide">
    <div class="two">
      <div class="card">
        <strong>基础配置</strong><div style="height:8px"></div>
        <label class="field">服务器名称<input id="cName"></label>
        <label class="field">服务器介绍<input id="cDesc"></label>
        <label class="field">最大人数<input id="cMax" type="number"></label>
        <label class="field">公网地址<input id="cPub" placeholder="play.example.com"></label>
        <label class="field">新密码（可选）<input id="cPwd" type="password" placeholder="不改留空"></label>
        <div class="row" style="margin:6px 0">
          <label><input id="cLan" type="checkbox"> 局域网发现</label>
          <label><input id="cPubOn" type="checkbox"> 公开到公网列表</label>
          <label><input id="cDev" type="checkbox"> 禁止普通玩家开发者模式</label>
          <label><input id="cMod" type="checkbox"> 核对核心模组</label>
        </div>
        <button class="primary" onclick="saveCfg()">保存并实时生效</button>
      </div>
      <div class="card">
        <strong>实时日志与控制台</strong>
        <pre id="srvLog" style="height:240px;margin:8px 0"></pre>
        <div class="row"><input id="cmdIn" placeholder="输入管理命令，例如 /status" style="flex:1" onkeydown="if(event.key==='Enter')runCmd()"><button onclick="runCmd()">执行</button></div>
      </div>
    </div>
  </section>
</div>
<script>
const $=id=>document.getElementById(id);
let timer=null,lastData=null,cfgDirty=false,rstArmed=0,histUp=[],histDown=[];
const fmtRate=b=>b>=1048576?(b/1048576).toFixed(2)+' MB/s':b>=1024?(b/1024).toFixed(1)+' KB/s':Math.round(b)+' B/s';
const fmtSize=b=>b>=1048576?(b/1048576).toFixed(2)+' MB':(b/1024).toFixed(1)+' KB';
const fmtUp=s=>{const h=Math.floor(s/3600),m=Math.floor((s%3600)/60),ss=s%60;return h+'h '+m+'m '+ss+'s'};
const esc=s=>String(s??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
function toast(m,bad){const t=$('toast');t.textContent=m;t.className=bad?'bad':'ok';setTimeout(()=>{if(t.textContent===m)t.textContent=''},4000)}
async function api(url,body){const opt=body===undefined?{}:{method:'POST',headers:{'Content-Type':'application/json','X-Requested-With':'RimSphere'},body:JSON.stringify(body)};const r=await fetch(url,opt);const d=await r.json().catch(()=>({}));if(r.status===401&&url!=='/api/login'){showLogin();throw new Error('unauth')}return{ok:r.ok,status:r.status,data:d}}
function showLogin(){if(timer){clearInterval(timer);timer=null}$('app').classList.add('hide');$('loginBox').classList.remove('hide')}
function showApp(){$('loginBox').classList.add('hide');$('app').classList.remove('hide');refresh();if(!timer)timer=setInterval(refresh,2000)}
async function doLogin(){$('lerr').textContent='';try{const r=await api('/api/login',{username:$('lu').value,password:$('lp').value});if(!r.ok){$('lerr').textContent=r.data.message||'登录失败';return}showApp()}catch(e){$('lerr').textContent='连接失败'}}
async function doLogout(){try{await api('/api/logout',{})}catch{}showLogin()}
function showTab(t){document.querySelectorAll('.tabs button').forEach(b=>b.classList.toggle('active',b.dataset.tab===t));['monitor','players','colonies','mods','config'].forEach(k=>$('tab-'+k).classList.toggle('hide',k!==t));if(t==='config'&&lastData&&!cfgDirty)fillCfg(lastData.config)}
function drawChart(){const svg=$('bwChart');const max=Math.max(1024,...histUp,...histDown);const pts=a=>a.map((v,i)=>`${(i*800/Math.max(1,a.length-1)).toFixed(1)},${(150-(v/max)*135).toFixed(1)}`).join(' ');svg.innerHTML=`<polyline fill="none" stroke="#4ea1ff" stroke-width="2" points="${pts(histUp)}"/><polyline fill="none" stroke="#4ade80" stroke-width="2" points="${pts(histDown)}"/>`;$('bwLegend').textContent=`上传 ${fmtRate(histUp[histUp.length-1]||0)}（蓝） · 下载 ${fmtRate(histDown[histDown.length-1]||0)}（绿） · 峰值 ${fmtRate(max)}`}
function fillCfg(c){$('cName').value=c.serverName||'';$('cDesc').value=c.serverDescription||'';$('cMax').value=c.maxPlayers||32;$('cPub').value=c.publicAddress||'';$('cLan').checked=!!c.enableLanDiscovery;$('cPubOn').checked=!!c.advertiseToPublicDirectory;$('cDev').checked=!!c.blockDevMode;$('cMod').checked=!!c.enforceModPolicy}
function renderMods(){if(!lastData)return;const q=($('modSearch').value||'').trim().toLowerCase();const rows=(lastData.mods||[]).filter(m=>!q||(m.name||'').toLowerCase().includes(q)||(m.packageId||'').toLowerCase().includes(q)||String(m.workshopId||'').includes(q));$('modRows').innerHTML=rows.slice(0,200).map(m=>`<tr><td>${esc(m.name||m.packageId)}</td><td class="muted">${esc(m.packageId)}${m.workshopId>0?' · 工坊 '+m.workshopId:''}</td><td><button onclick="modAct('ban','${esc(m.packageId)}')">禁用</button> <button onclick="modAct('allow','${esc(m.packageId)}')">允许</button></td></tr>`).join('')||'<tr><td colspan="3" class="muted">暂无上报模组</td></tr>'}
function render(){const d=lastData;const m=d.metrics;$('srvTitle').textContent=m.serverName||'星环共境';$('srvSub').textContent=`端口 ${m.gamePort} · 在线 ${m.onlinePlayers}/${m.maxPlayers}`+(m.advertisingPublic?' · 公网已公开':'');$('kpis').innerHTML=[['在线玩家',`${m.onlinePlayers} / ${m.maxPlayers}`],['上传速率',fmtRate(m.totalSentBytesPerSec)],['下载速率',fmtRate(m.totalRecvBytesPerSec)],['累计收发',`${fmtSize(m.totalWireSent)} / ${fmtSize(m.totalWireReceived)}`],['内存占用',`${m.memoryMb} MB`],['运行时长',fmtUp(m.uptimeSeconds)],['殖民地数',m.settlementCount],['镜像观看',m.activeReplicaViewers]].map(([l,v])=>`<div class="card kpi"><div class="lbl">${l}</div><div class="val">${v}</div></div>`).join('');histUp.push(m.totalSentBytesPerSec);histDown.push(m.totalRecvBytesPerSec);if(histUp.length>60){histUp.shift();histDown.shift()}drawChart();$('worldInfo').textContent=m.worldSummary;$('playerRows').innerHTML=(m.players||[]).map(p=>`<tr><td><strong>${esc(p.displayName)}</strong><div class="muted">${esc(p.playerId)}</div></td><td>${esc(p.role)}</td><td>${p.pingMs} ms</td><td>${fmtRate(p.sentBytesPerSec)} / ${fmtRate(p.recvBytesPerSec)}</td><td class="muted">${fmtSize(p.totalWireSent)} / ${fmtSize(p.totalWireReceived)}</td><td>${p.modCount}</td><td><button onclick="playerAct('grant_admin','${esc(p.playerId)}')">设为管理</button> <button onclick="playerAct('revoke_admin','${esc(p.playerId)}')">撤销</button> <button class="danger" onclick="playerAct('kick','${esc(p.playerId)}')">踢出</button></td></tr>`).join('')||'<tr><td colspan="7" class="muted">当前无在线玩家</td></tr>';$('colonyRows').innerHTML=(m.settlements||[]).map(s=>`<tr><td>${esc(s.settlementName)}</td><td>${esc(s.ownerName)}</td><td>${s.colonistCount}</td><td>${s.wealth}</td><td>${s.daysPassed}</td><td>${s.coopOpen?'开放':'关闭'}</td><td>${s.underRaid?'<span class="bad">遇袭</span>':'<span class="ok">正常</span>'}</td></tr>`).join('')||'<tr><td colspan="7" class="muted">暂无殖民地</td></tr>';$('chatLog').textContent=(d.chat||[]).map(c=>`[${new Date(c.unixTime*1000).toLocaleTimeString()}] [${c.channel}] ${c.senderName}${c.targetName?'→'+c.targetName:''}: ${c.text}`).join('\n');$('chatLog').scrollTop=$('chatLog').scrollHeight;$('reqModStat').textContent=`核心模组清单：${m.requiredModsCount} 个`;$('banTags').innerHTML=(d.config.blockedModIds||[]).map(id=>`<span class="row" style="margin-bottom:4px"><code>${esc(id)}</code><button onclick="modAct('unban','${esc(id)}')">移除</button></span>`).join('')||'<span class="muted">无</span>';$('allowTags').innerHTML=(d.config.clientOptionalAllowlist||[]).map(id=>`<span class="row" style="margin-bottom:4px"><code>${esc(id)}</code><button onclick="modAct('unallow','${esc(id)}')">移除</button></span>`).join('')||'<span class="muted">无</span>';$('adminTags').innerHTML=(d.admins||[]).map(id=>`<span class="row" style="margin-bottom:4px"><strong>${esc(d.adminNames?.[id] || "尚未登录")}</strong><code>${esc(id)}</code><button data-player="${esc(id)}" onclick="playerAct('revoke_admin',this.dataset.player)">撤销</button></span>`).join('')||'<span class="muted">无</span>';renderMods();$('srvLog').textContent=(d.logs||[]).join('\n');$('srvLog').scrollTop=$('srvLog').scrollHeight}
async function refresh(){try{const r=await api('/api/overview');if(r.ok){lastData=r.data;render()}}catch{}}
async function sendChat(ann){const txt=$('chatText').value.trim();if(!txt)return;const r=await api('/api/chat',{text:txt,announce:ann});toast(r.data.message||'完成',!r.ok);if(r.ok){$('chatText').value='';refresh()}}
async function playerAct(action,playerId){if(!playerId)return;const r=await api('/api/player/action',{action,playerId});toast(r.data.message||'完成',!r.ok);if(r.ok)refresh()}
async function modAct(op,pkg){pkg=(pkg||'').trim();if(!pkg)return;const r=await api('/api/mods/'+op,{packageId:pkg});toast(r.data.message||'完成',!r.ok);if(r.ok){$('banAdd').value='';$('allowAdd').value='';refresh()}}
async function syncReqMods(){const r=await api('/api/mods/sync-required',{});toast(r.data.message||'完成',!r.ok);refresh()}
async function clearReqMods(){const r=await api('/api/mods/clear-required',{});toast(r.data.message||'完成',!r.ok);refresh()}
async function saveCfg(){const c=Object.assign({},lastData.config,{serverName:$('cName').value,serverDescription:$('cDesc').value,maxPlayers:Number($('cMax').value)||32,publicAddress:$('cPub').value,enableLanDiscovery:$('cLan').checked,advertiseToPublicDirectory:$('cPubOn').checked,blockDevMode:$('cDev').checked,enforceModPolicy:$('cMod').checked});const pwd=$('cPwd').value;if(pwd){c.changePassword=true;c.password=pwd}const r=await api('/api/config',c);toast(r.data.message||'完成',!r.ok);if(r.ok){cfgDirty=false;$('cPwd').value='';refresh()}}
async function resetWorld(){const now=Date.now();if(now>rstArmed){rstArmed=now+5000;$('rstBtn').textContent='再次点击确认清空';setTimeout(()=>{if(Date.now()>rstArmed)$('rstBtn').textContent='清空世界存档'},5200);return}rstArmed=0;$('rstBtn').textContent='清空世界存档';const r=await api('/api/world/reset',{});toast(r.data.message||'完成',!r.ok);refresh()}
async function runCmd(){const cmd=$('cmdIn').value.trim();if(!cmd)return;$('cmdIn').value='';const r=await api('/api/command',{command:cmd});toast(r.data.output||'已执行',!r.data.ok);refresh()}
['cName','cDesc','cMax','cPub','cPwd','cLan','cPubOn','cDev','cMod'].forEach(id=>$(id).addEventListener('change',()=>cfgDirty=true));
api('/api/me').then(r=>{if(r.ok)showApp()}).catch(()=>showLogin());
</script>
</body>
</html>
""");
}
