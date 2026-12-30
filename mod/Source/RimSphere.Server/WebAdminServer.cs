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
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed class LoginTracker
    {
        public DateTimeOffset WindowStart;
        public int Failures;
    }

    private sealed class AdminSession
    {
        public required string Username { get; init; }
        public required long AccountRevision { get; init; }
        public int FailedConfirmations { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
    }

    private readonly RimSphereServerHost _host;
    private readonly TcpListener _listener;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _concurrency = new(MaxConcurrentConnections, MaxConcurrentConnections);
    private object _authGate => _host.Config.SettingsGate;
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

    // Handle a single web console connection.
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
            if (method == "GET" && path == "/api/saves")
            {
                var rows = _host.Database.SaveVersions().Select(v => new
                {
                    v.Version, v.PlayerId, v.Name, v.Tick, v.Bytes, v.Created, v.Approved, v.Held
                });
                var counts = _host.SaveCounts;
                await WriteJsonAsync(stream, 200, new { strict = _host.Config.StrictSaves, quotaMiB = _host.Config.SaveQuotaMiB,
                    slots = _host.Config.SaveUploadSlots, active = counts.Active, waiting = counts.Waiting, versions = rows },
                    null, readCts.Token).ConfigureAwait(false);
                return;
            }
            if (method == "POST" && path == "/api/saves")
            {
                (bool ok, string message) = (false, "请确认所选操作及版本。");
                try
                {
                    var data = JsonSerializer.Deserialize<SaveAction>(body, JsonOpts);
                    if (data is { Confirm: true, Action: "mode", Enabled: not null })
                        (ok, message) = _host.SetStrictSaves(data.Enabled.Value, $"WEB:{user}");
                    else if (data is { Confirm: true, Action: "slots" })
                        (ok, message) = _host.SetUploadSlots(data.Slots, $"WEB:{user}");
                    else if (data is { Confirm: true, Action: "quota" })
                        (ok, message) = _host.SetSaveQuota(data.QuotaMiB, $"WEB:{user}");
                    else if (data is { Confirm: true, Version: > 0, PlayerId.Length: > 0,
                                      Action: "approve" or "reject" or "restore" or "hold" })
                        (ok, message) = _host.ManageSave(data.PlayerId, data.Version, data.Action, data.Target, $"WEB:{user}");
                }
                catch (JsonException) { }
                catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException)
                { message = "存档写入失败，请检查磁盘空间。"; }
                await WriteJsonAsync(stream, ok ? 200 : 400, new { ok, message }, null, readCts.Token).ConfigureAwait(false);
                return;
            }
            if (method == "POST" && path == "/api/account")
            {
                var (code, message) = ChangeAccount(headers, body);
                await WriteJsonAsync(stream, code, new { ok = code == 200, message },
                    code == 200 ? "rs_session=; HttpOnly; SameSite=Strict; Path=/; Max-Age=0" : null,
                    readCts.Token).ConfigureAwait(false);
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

        string reqUser = "", reqPass = "";
        try
        {
            var doc = JsonSerializer.Deserialize<JsonElement>(body, JsonOpts);
            reqUser = doc.TryGetProperty("username", out var u) ? u.GetString() ?? "" : "";
            reqPass = doc.TryGetProperty("password", out var p) ? p.GetString() ?? "" : "";
        }
        catch { return (400, new { ok = false, message = "请求体无效。" }, null); }

        lock (_authGate)
        {
            string configuredUser = _host.Config.WebPanelUsername.Trim();
            string configuredPass = _host.Config.WebPanelPassword;
            if (string.IsNullOrEmpty(configuredUser) || string.IsNullOrEmpty(configuredPass))
                return (403, new { ok = false, message = "管理面板尚未配置密码。" }, null);
            bool ok = FixedEquals(reqUser, configuredUser) & FixedEquals(reqPass, configuredPass);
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
            _sessions[token] = new AdminSession { Username = configuredUser, ExpiresAt = now + SessionTtl,
                AccountRevision = _host.Config.PanelAccountRevision };
            return (200, new { ok = true, username = configuredUser },
                $"rs_session={token}; HttpOnly; SameSite=Strict; Path=/; Max-Age={(int)SessionTtl.TotalSeconds}");
        }
    }

    private (int Code, string Message) ChangeAccount(Dictionary<string, string> headers, string body)
    {
        string user, current, password, confirm;
        try
        {
            using var doc = JsonDocument.Parse(body);
            string Read(string key) => doc.RootElement.TryGetProperty(key, out var v) ? v.GetString() ?? "" : "";
            user = Read("username").Trim();
            current = Read("currentPassword");
            password = Read("newPassword");
            confirm = Read("confirmPassword");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return (400, "账户表单格式无效。");
        }
        if (user.Length is < 1 or > 64 || user.Any(char.IsControl))
            return (400, "用户名需为 1 至 64 个字符，不能含控制字符。");
        if (password != confirm) return (400, "两次输入的新密码不一致。");
        if (password.Length != 0 && (password.Length > 256 || string.IsNullOrWhiteSpace(password) || password.Any(char.IsControl)))
            return (400, "新密码不能全是空格、包含控制字符或超过 256 个字符。");
        lock (_authGate)
        {
            if (ValidateSession(headers) == null) return (401, "请重新登录。");
            string token = ReadSessionCookie(headers)!;
            var cfg = _host.Config;
            if (!FixedEquals(current, cfg.WebPanelPassword))
            {
                if (++_sessions[token].FailedConfirmations >= MaxLoginFailuresPerWindow)
                {
                    _sessions.Remove(token);
                    return (401, "确认失败次数过多，请重新登录。");
                }
                return (403, "当前密码不正确。");
            }
            if (password.Length == 0) password = cfg.WebPanelPassword;
            if (user == cfg.WebPanelUsername && FixedEquals(password, cfg.WebPanelPassword))
                return (400, "用户名和密码均未更改。");
            if (!cfg.SavePanelAccount(user, password))
                return (500, "保存失败，原账户仍有效。请检查服务端配置文件的写入权限。");
            _sessions.Clear();
            _loginFailures.Clear();
            return (200, "账户已更新，所有设备已退出。请使用新账户信息登录。");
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
            if (session.ExpiresAt <= now || session.AccountRevision != _host.Config.PanelAccountRevision)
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

    private sealed record SaveAction(string Action, bool Confirm, bool? Enabled, string PlayerId, long Version, long Target, int QuotaMiB, int Slots);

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

    // Keep the standalone and embedded servers self-contained, even behind a path prefix.
    private static readonly byte[] IndexHtmlBytes = LoadPanel();

    private static byte[] LoadPanel()
    {
        static string Read(string name)
        {
            using var stream = typeof(WebAdminServer).Assembly.GetManifestResourceStream("RimSphere.Panel." + name)
                ?? throw new InvalidOperationException($"Missing embedded panel asset: {name}");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        return Encoding.UTF8.GetBytes(Read("index.html")
            .Replace("/* panel.css */", Read("panel.css"))
            .Replace("/* panel.js */", Read("panel.js")));
    }
}
