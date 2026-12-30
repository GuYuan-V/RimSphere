using System.Security.Cryptography;
using RimSphere.Protocol;
using RimSphere.Transport;
using static RimSphere.Protocol.ManagedSavePacket;

namespace RimSphere.Server;

internal sealed class SaveSession
{
    internal bool Required;
    internal bool DeferDeliveries;
    internal volatile bool Ready;
    internal volatile bool NoSaveYet;
    internal long Version, LastTick, UploadFloor;
    internal long ChallengeVersion;
    internal string ChallengeDigest = "";
    internal byte[]? ChallengeNonce;
    internal int Position;
    internal string Digest = "";
    internal byte[]? Download;
    internal MemoryStream? Upload;
    internal int Expected;
    internal readonly TokenBucketRateLimiter Starts = new(0.1, 3);
    internal readonly TokenBucketRateLimiter Queries = new(0.5, 3);
    internal void Reset()
    {
        Download = null;
        Upload?.Dispose();
        Upload = null;
        Expected = Position = 0;
        Digest = "";
    }
    internal void ClearChallenge()
    {
        ChallengeVersion = 0;
        ChallengeDigest = "";
        ChallengeNonce = null;
    }
}

public sealed partial class RimSphereServerHost
{
    private readonly SaveQueue _saveQueue = new();
    private readonly SemaphoreSlim _saveDecoders = new(2);
    private static void SaveReply(ClientSession session, SaveOp op, string message = "",
        long version = 0, int offset = 0, int total = 0, string digest = "", byte[]? data = null)
    {
        if (!session.Connection.TryEnqueue(new ManagedSavePacket
        {
            Op = op,
            Message = message,
            Version = version,
            Offset = offset,
            Total = total,
            Digest = digest,
            Data = data ?? []
        })) session.Connection.Close();
    }

    private void SendSaveStatus(ClientSession session)
    {
        lock (_streamChanges)
        {
            var head = Database.SaveVersions(session.PlayerId).FirstOrDefault();
            session.Saves.NoSaveYet = head == null;
            if (head == null)
            {
                session.Saves.ClearChallenge();
                SaveReply(session, SaveOp.Empty);
            }
            else if (head is { Approved: true, Held: false })
            {
                byte[] nonce = RandomNumberGenerator.GetBytes(ChallengeLength);
                session.Saves.ChallengeVersion = head.Version;
                session.Saves.ChallengeDigest = head.Digest;
                session.Saves.ChallengeNonce = nonce;
                SaveReply(session, SaveOp.Available, version: head.Version, total: head.Bytes, digest: head.Digest, data: nonce);
            }
            else
            {
                session.Saves.ClearChallenge();
                SaveReply(session, head.Held ? SaveOp.Review : SaveOp.Pending,
                    version: head.Version, total: head.Bytes, digest: head.Digest);
            }
        }
    }

    internal (int Active, int Waiting) SaveCounts => _saveQueue.Counts;
    public (bool Ok, string Message) SetUploadSlots(int slots, string actor)
    {
        if (slots is < 1 or > 256) return (false, "同时上传人数应为 1 到 256。");
        lock (Config.SettingsGate)
        {
            int old = Config.SaveUploadSlots;
            Config.SaveUploadSlots = slots;
            try { Config.SaveIfBound(); }
            catch
            {
                Config.SaveUploadSlots = old;
                return (false, "未保存，原并发设置保持不变。");
            }
        }
        Database.WriteAudit("INFO", "SAVE_SLOTS", actor, $"uploads={slots}");
        return (true, $"已设为同时上传 {slots} 人，正在传输的存档不会中断。");
    }

    public (bool Ok, string Message) SetSaveQuota(int mib, string actor)
    {
        if (mib is < 0 or > 131072) return (false, "请输入 0 至 131072 MiB 的整数，0 为不限。");
        lock (_streamChanges)
            lock (Config.SettingsGate)
            {
                long bytes = (long)mib << 20;
                if (bytes > 0 && bytes < Database.SaveUsage()) return (false, "不能低于已使用空间。");
                int old = Config.SaveQuotaMiB;
                Config.SaveQuotaMiB = mib;
                try { Config.SaveIfBound(); }
                catch
                {
                    Config.SaveQuotaMiB = old;
                    return (false, "无法持久化配额。");
                }
                Database.SaveQuota = bytes;
                Database.WriteAudit("INFO", "SAVE_QUOTA", actor, $"MiB={mib}");
                return (true, "已更新压缩存档配额。");
            }
    }

    public (bool Ok, string Message) SetStrictSaves(bool enabled, string actor)
    {
        lock (_streamChanges)
        {
            if (enabled == Config.StrictSaves) return (true, "存档模式未变化。");
            if (!_sessionsByPlayerId.IsEmpty) return (false, "切换模式前请让所有玩家断开连接。");
            if (enabled && Config.DatabasePath == ":memory:") return (false, "严格模式需要持久化数据库。");
            lock (Config.SettingsGate)
            {
                Config.StrictSaves = enabled;
                try { Config.SaveIfBound(); }
                catch
                {
                    Config.StrictSaves = !enabled;
                    return (false, "无法保存配置，已恢复原模式。");
                }
            }
            Database.WriteAudit("INFO", "SAVE_POLICY", actor, $"strict={enabled}");
            return (true, enabled ? "已开启严格模式。" : "已切换为自由模式。联机版本继续保留。");
        }
    }

    public (bool Ok, string Message) ManageSave(string owner, long expected, string action, long target, string actor)
    {
        lock (_streamChanges)
        {
            if (!Config.StrictSaves) return (false, "请先启用严格模式。");
            if (_sessionsByPlayerId.TryGetValue(owner, out var peer) &&
                (action == "restore" || peer.Saves.Ready || peer.Saves.Upload != null))
                return (false, "请等待该玩家断开后操作。");
            bool ok = Database.ReviewSave(owner, expected, action, target, actor);
            if (ok && peer?.Saves.Required == true) SendSaveStatus(peer);
            return (ok, ok ? "联机存档已更新。" : "版本或审核状态已变化，请刷新。");
        }
    }

    private void HoldSave(ClientSession session, string reason)
    {
        var s = session.Saves;
        lock (_streamChanges)
        {
            if (!_sessionsByPlayerId.TryGetValue(session.PlayerId, out var live) || live != session) return;
            if (s.Ready) Database.ReviewSave(session.PlayerId, s.Version, "hold", 0, "SERVER");
            s.Ready = false;
            s.Reset();
            s.ClearChallenge();
            RetireColony(session);
            SaveReply(session, SaveOp.Review, reason);
            session.Connection.CloseAfterFlush();
        }
    }

    private bool BlockedBySavePolicy(ClientSession session, IPacket packet)
    {
        if (packet is ChatSendPacket or AdminCommandPacket) return false;
        var state = session.Saves;
        if (!_sessionsByPlayerId.TryGetValue(session.PlayerId, out var current) || current != session) return true;
        // A first-time player has to pick a site before a save can exist. Allow
        // just the ephemeral pointer after joining the land directory. The relay
        // still authenticates the sender, validates coordinates and rate-limits.
        if (packet is WorldPointerPacket && state.Required && state.NoSaveYet && state.Upload == null &&
            session.Mode == PlayMode.Independent && session.WantsLand && session.Hosting == null) return false;
        if (state.Required && state.Ready && packet is ColonyStatsHeartbeatPacket stats && session.Hosting?.Key == stats.SettlementKey)
        {
            if (stats.SaveTicksGame < state.LastTick - 600)
            {
                HoldSave(session, "游戏时间异常回退，已暂停联机交互，请联系服主审核。");
                return true;
            }
            state.LastTick = Math.Max(state.LastTick, stats.SaveTicksGame);
        }
        bool blocked = state.Required ? !state.Ready :
            packet is SettlementRegisterPacket or ColonyStatsHeartbeatPacket or TransferPreparePacket or TransferAckPacket
                or ExchangePostPacket or ExchangeBuyPacket or ExchangeCancelPacket or PawnReturnRequestPacket
                or WarAttackRequestPacket or WarSettlementReportPacket or RansomActionPacket or RaidHelpAlertPacket;
        // Offline mail is safe for approved saves only. A held or pending save is
        // never a valid fallback, and visitors or fighters still need a live host.
        bool ReadyOrApproved(string id) =>
            _sessionsByPlayerId.TryGetValue(id, out var peer) && peer.Saves.Ready ||
            Database.SaveVersions(id).FirstOrDefault() is { Approved: true, Held: false };
        if (!blocked && packet is TransferPreparePacket send)
            blocked = send.Kind is TransferKind.GiftItems or TransferKind.PawnReturn
                ? !ReadyOrApproved(send.TargetPlayerId)
                : !_sessionsByPlayerId.TryGetValue(send.TargetPlayerId, out var other) || !other.Saves.Ready;
        if (!blocked && packet is ExchangeBuyPacket buy)
        {
            string? seller = Database.GetSellerForPurchase(session.PlayerId, buy.OfferId);
            if (seller != null && !ReadyOrApproved(seller)) blocked = true;
        }
        if (!blocked) return false;
        const string reason = "请先载入审核通过的联机档。离线物资收件方或卖家须有未被暂停的已审核存档。";
        if (packet is TransferPreparePacket tx)
            session.Connection.TryEnqueue(Database.DenyTransfer(session.PlayerId, tx, reason));
        else if (packet is ExchangeBuyPacket or ExchangePostPacket or ExchangeCancelPacket)
            session.Connection.TryEnqueue(Database.DenyExchange(session.PlayerId, packet, reason));
        else if (packet is not ColonyStatsHeartbeatPacket and not WorldPointerPacket and not TravelStatePacket)
            session.Connection.TryEnqueue(new ServerNoticePacket { Code = "SAVE_REQUIRED", Message = reason, IsWarning = true });
        return true;
    }

    // Route managed saves through the authenticated player's record.
    private void HandleManagedSave(ClientSession session, ManagedSavePacket p)
    {
        var s = session.Saves;
        string id = session.PlayerId;
        void Deny(string reason)
        {
            s.Reset();
            _saveQueue.Release(session);
            SaveReply(session, SaveOp.Denied, reason);
        }
        try
        {
            if (!Config.StrictSaves || !_sessionsByPlayerId.TryGetValue(id, out var live) || live != session) return;
            if (p.Op == SaveOp.Cancel)
            {
                _saveQueue.Release(session);
                s.Reset();
                return;
            }
            if (p.Op is SaveOp.Reserve or SaveOp.Automatic)
            {
                if (!s.Queries.TryConsume()) return;
                var last = Database.SaveVersions(id).FirstOrDefault();
                if (s.Ready ? last?.Version != s.Version || p.Version != s.Version
                            : last != null || p.Version != 0 || p.Op == SaveOp.Automatic)
                {
                    _saveQueue.Release(session);
                    if (!s.Ready) SendSaveStatus(session);
                    else Deny("版本变化，请重连。");
                    return;
                }
                int place = _saveQueue.Request(session, p.Op == SaveOp.Automatic,
                    _sessionsByPlayerId.Values.Count(peer => peer.Saves.Ready), Config.SaveUploadSlots);
                SaveReply(session, place == 0 ? SaveOp.Granted : SaveOp.Queued, offset: place);
                return;
            }
            if (p.Op is SaveOp.Upload or SaveOp.Chunk && !_saveQueue.Renew(session))
            { Deny("上传时段已过，请重新排队。"); return; }
            if (p.Op == SaveOp.Query)
            {
                if (!s.Ready && s.Queries.TryConsume()) SendSaveStatus(session);
                return;
            }
            if (p.Op == SaveOp.Download && !s.Ready)
            {
                if (p.Offset == 0)
                {
                    if (!s.Starts.TryConsume()) { Deny("操作频繁，请稍后再试。"); return; }
                    s.Reset();
                    var h = Database.SaveVersions(id).FirstOrDefault();
                    if (h is not { Approved: true, Held: false } || p.Version != h.Version)
                    { SendSaveStatus(session); return; }
                    s.Download = Database.ReadSave(id, h.Version);
                    s.Digest = h.Digest;
                    s.Version = h.Version;
                }
                var bytes = s.Download;
                if (bytes == null || p.Offset != s.Position || p.Version != s.Version || s.Position >= bytes.Length)
                { Deny("下载顺序异常，请重新读取。"); return; }
                int end = Math.Min(bytes.Length, s.Position + ChunkSize);
                SaveReply(session, SaveOp.Chunk, version: s.Version, offset: s.Position, total: bytes.Length,
                    digest: s.Digest, data: bytes[s.Position..end]);
                s.Position = end;
                if (end == bytes.Length) s.Download = null;
                return;
            }
            if (p.Op == SaveOp.Loaded && !s.Ready)
            {
                bool cacheHit = false;
                if (p.Data.Length == ProofLength && s.Upload == null && s.Position == 0)
                {
                    if (!s.Starts.TryConsume()) { Deny("操作频繁，请稍后再试。"); return; }
                    byte[]? nonce;
                    long challengeVersion;
                    string challengeDigest;
                    lock (_streamChanges)
                    {
                        nonce = s.ChallengeNonce;
                        challengeVersion = s.ChallengeVersion;
                        challengeDigest = s.ChallengeDigest;
                    }
                    if (nonce is { Length: ChallengeLength } && challengeVersion == p.Version && challengeDigest == p.Digest)
                    {
                        var stored = Database.ReadSave(id, p.Version);
                        if (stored != null && stored.Length > 0 && Hash(stored) == p.Digest)
                        {
                            var expected = ComputeCacheProof(nonce, stored);
                            cacheHit = CryptographicOperations.FixedTimeEquals(expected, p.Data);
                        }
                    }
                }
                lock (_streamChanges)
                {
                    var h = Database.SaveVersions(id).FirstOrDefault();
                    bool downloadedOk = h != null && s.Position == h.Bytes && s.Digest == h.Digest && s.Version == h.Version;
                    bool cacheOk = h != null && cacheHit && s.ChallengeNonce != null &&
                        s.ChallengeVersion == h.Version && s.ChallengeDigest == h.Digest;
                    if (h is not { Approved: true, Held: false } || p.Version != h.Version || p.Digest != h.Digest
                        || (!downloadedOk && !cacheOk) || s.Upload != null ||
                        !_sessionsByPlayerId.TryGetValue(id, out live) || live != session)
                    {
                        s.ClearChallenge();
                        Deny("载入版本未确认，请重连。");
                        return;
                    }
                    s.Reset();
                    s.ClearChallenge();
                    s.Version = h.Version;
                    s.LastTick = h.Tick;
                    Database.SetLoadedSave(id, h.Guid, h.Tick);
                    s.Ready = true;
                    SaveReply(session, SaveOp.Ready, version: s.Version);
                    ResumeDeliveries(session);
                }
                return;
            }
            if (p.Op == SaveOp.Upload)
            {
                if (!s.Starts.TryConsume() || p.Total < 1 || p.Digest.Length != 64)
                { Deny("上传参数无效或操作过于频繁。"); return; }
                s.Reset();
                var head = Database.SaveVersions(id).FirstOrDefault();
                if (s.Ready ? head is not { Approved: true, Held: false } || head.Version != s.Version || p.Version != s.Version
                            : head != null || p.Version != 0)
                {
                    if (s.Ready) HoldSave(session, "存档版本冲突，需服主审核。");
                    else { _saveQueue.Release(session); SendSaveStatus(session); }
                    return;
                }
                s.Upload = new MemoryStream();
                s.Expected = p.Total;
                s.Digest = p.Digest;
                s.Version = p.Version;
                s.UploadFloor = s.LastTick;
                SaveReply(session, SaveOp.Next, version: s.Version);
                return;
            }
            if (p.Op != SaveOp.Chunk || s.Upload == null || p.Version != s.Version || p.Offset != s.Upload.Length ||
                p.Data.Length != Math.Min(ChunkSize, s.Expected - p.Offset) || p.Data.Length == 0)
            { Deny("上传顺序或数据长度异常。"); return; }
            s.Upload.Write(p.Data);
            if (s.Upload.Length < s.Expected)
            {
                SaveReply(session, SaveOp.Next, version: s.Version, offset: (int)s.Upload.Length);
                return;
            }
            var packed = s.Upload.ToArray();
            if (Hash(packed) != s.Digest) { Deny("文件校验失败，服务器原档未变。"); return; }
            if (!_saveDecoders.Wait(TimeSpan.FromSeconds(20))) { Deny("服务端正在处理其他存档，请稍后重试。"); return; }
            (string Guid, long Tick) meta;
            try { meta = Inspect(packed); }
            finally { _saveDecoders.Release(); }
            lock (_streamChanges)
            {
                if (!Config.StrictSaves || !_sessionsByPlayerId.TryGetValue(id, out live) || live != session || !session.Connection.IsConnected)
                    return;
                var h = Database.SaveVersions(id).FirstOrDefault();
                if (s.Ready && (meta.Guid != h?.Guid || meta.Tick < s.UploadFloor - 600 || meta.Tick < h!.Tick))
                { HoldSave(session, "联机档标识或时间异常，原版本已保留，需服主审核。"); return; }
                Database.WriteSave(id, s.Version, meta.Guid, meta.Tick, s.Digest, packed);
                s.NoSaveYet = false;
                s.Reset();
                s.Version = Database.SaveVersions(id)[0].Version;
                _saveQueue.Release(session);
                string warning = Database.SaveQuota > 0 && Database.SaveUsage() * 10 >= Database.SaveQuota * 8
                    ? "联机存档空间已用 80% 或以上，请通知服主扩容。" : "";
                SaveReply(session, s.Ready ? SaveOp.Saved : SaveOp.Pending, warning, version: s.Version);
            }
        }
        catch (SaveSpaceException)
        {
            Database.WriteAudit("WARN", "SAVE_QUOTA", id, "upload rejected");
            Deny("服务器存档配额不足，请让服主在联机存档页扩容后重试。");
        }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Xml.XmlException or Microsoft.Data.Sqlite.SqliteException)
        {
            Deny("存档格式、存储空间或版本校验失败。已保留原版本。");
        }
    }
}
