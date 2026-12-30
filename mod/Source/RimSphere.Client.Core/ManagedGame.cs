using RimSphere.Protocol;
using RimWorld;
using Verse;
using Verse.Profile;
using static RimSphere.Protocol.ManagedSavePacket;

namespace RimSphere.Client;

// One instance belongs to exactly one authenticated connection. Background tasks never touch Verse.
internal sealed class ManagedGame
{
    private sealed record RestoreResult(bool ReadyToLoad, string Name, string Guid, byte[]? Proof);
    private enum Phase { Waiting, Import, Review, Offer, Receiving, Checking, Loading, Confirm, Idle, Queue, Capture, Packing, Sending }
    private Phase _phase;
    private long _version, _lastTick, _snapshotTick, _due, _poll, _deadline;
    private long _transfers, _capturedTransfers;
    internal void MarkTransfer()
    {
        _transfers++;
        if (_phase == Phase.Idle) _due = Math.Min(_due, Now + 5000);
    }
    private string _digest = "", _status = RimText.Get("正在查询服务器存档…");
    private string _expectedGuid = "";
    private int _expectedTotal;
    private byte[]? _bytes;
    private byte[]? _challengeNonce, _cacheProof;
    private bool _loadedFromCache;
    private int _offset;
    private bool _automatic, _prompt, _manual;
    private Task<(byte[] Bytes, string Digest)>? _pack;
    private Task<RestoreResult>? _unpack;
    private Task? _cacheWrite;
    private volatile RimSphereGameComponent? _init;
    private RimSphereGameComponent? _bound;
    private static long Now => Environment.TickCount64;
    private static RimSphereGameComponent? CurrentSave => Current.Game?.GetComponent<RimSphereGameComponent>();
    private bool Live => RimSphereRuntime.OnlineSave == this && RimSphereRuntime.IsConnected;
    private static bool InGame => Current.ProgramState == ProgramState.Playing && Current.Game != null;
    internal bool Ready => _bound != null && _bound == CurrentSave && _phase != Phase.Confirm;
    private static string Recovery => Path.Combine(GenFilePaths.SaveDataFolderPath, "RimSphere", "Recovery");
    private static string CacheDir => Path.Combine(GenFilePaths.SaveDataFolderPath, "RimSphere", "Cache");
    private static string CacheFileName() =>
        ManagedSaveCache.SlotFileName(RimSphereRuntime.ConnectionAddress + "/" + RimSphereRuntime.LocalPlayerId);

    private void QueueCacheWrite(byte[] packed)
    {
        string dir = CacheDir;
        string name = CacheFileName();
        _cacheWrite = Task.Run(() => ManagedSaveCache.WriteAtomic(dir, name, packed));
    }

    private void BeginDownload(long version)
    {
        _phase = Phase.Receiving;
        _status = RimText.Get("正在下载联机档…");
        _bytes = null;
        _offset = 0;
        _cacheProof = null;
        _loadedFromCache = false;
        Send(new() { Op = SaveOp.Download, Version = version });
    }

    private static RestoreResult TryPrepareFromCache(string cacheDir, string slot, long version, int total,
        string digest, byte[] nonce, Task? pendingWrite)
    {
        if (pendingWrite != null)
        {
            try { pendingWrite.GetAwaiter().GetResult(); }
            catch { }
        }
        if (!ManagedSaveCache.TryReadVerified(cacheDir, slot, total, digest, out var packed) || packed == null)
            return new RestoreResult(false, "", "", null);
        string name = "RimSphere-Online-" + version + "-" + Guid.NewGuid().ToString("N")[..10];
        string file = GenFilePaths.FilePathForSavedGame(name);
        try
        {
            byte[] proof = ComputeCacheProof(nonce, packed);
            using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var meta = Inspect(packed, output);
            return new RestoreResult(true, name, meta.Guid, proof);
        }
        catch
        {
            try { if (File.Exists(file)) File.Delete(file); }
            catch { }
            return new RestoreResult(false, "", "", null);
        }
    }

    internal void Finalized(RimSphereGameComponent comp) => _init = comp;

    private void Notify(string text, bool bad = false)
    {
        _status = text;
        Messages.Message(text, bad ? MessageTypeDefOf.RejectInput : MessageTypeDefOf.NeutralEvent, false);
    }

    private void Send(ManagedSavePacket packet)
    {
        _deadline = Now + 60000;
        if (!RimSphereRuntime.Transport.Send(packet)) throw new IOException(RimText.Get("连接中断"));
    }

    private void Failed(string reason)
    {
        if (!Live) return;
        _pack = null;
        _unpack = null;
        _bytes = null;
        _cacheProof = null;
        _loadedFromCache = false;
        _due = Now + 60000;
        _prompt = false;
        _phase = _bound != null ? Phase.Idle : _version == 0 ? Phase.Import : Phase.Offer;
        RimSphereRuntime.Transport.Send(new ManagedSavePacket { Op = SaveOp.Cancel });
        Notify(RimText.Get("未能确认同步。") + reason + RimText.Get(" 请在联机面板核对版本后重试。"), true);
    }

    internal void Draw(Listing_Standard list)
    {
        list.Label(RimText.Get("严格联机档") + (_version > 0 ? $"  ·  #{_version}" : ""));
        list.Label(_status);
        if (_phase == Phase.Idle && list.ButtonText(RimText.Get("立即保存到服务器"))) Request(false);
        if (_phase is Phase.Import or Phase.Offer && list.ButtonText(_phase == Phase.Import ? RimText.Get("申请导入当前殖民地") : RimText.Get("载入服务器版本")))
            _prompt = true;
        if (_phase == Phase.Queue && list.ButtonText(RimText.Get("取消排队")))
        {
            RimSphereRuntime.Transport.Send(new ManagedSavePacket { Op = SaveOp.Cancel });
            _phase = Ready ? Phase.Idle : Phase.Import;
            _due = Now + 300000;
            _status = RimText.Get("已取消本次排队。");
        }
        if (_phase == Phase.Idle) list.Label(RimText.Get("每 5 分钟轮流备份有进展的存档。退出前请等待保存成功。"));
        list.GapLine();
    }

    private bool CanCapture => InGame && CurrentSave != null && !GameDataSaveLoader.SavingIsTemporarilyDisabled &&
        Replica.Patch_NeverSaveReplicaMap.CanSaveHome;
    private void Request(bool automatic)
    {
        if (!Live || _phase is not (Phase.Import or Phase.Idle)) return;
        if (World.LandClient.LocalConflict() is { } conflict)
        {
            _due = Now + 15000;
            if (!automatic) Notify(conflict, true);
            return;
        }
        if (!CanCapture)
        {
            _due = Now + 15000;
            if (!automatic) Notify(RimText.Get("请先载入自己的殖民地并关闭阻止存档的窗口。"), true);
            return;
        }
        _automatic = automatic;
        _manual = !automatic;
        _phase = Phase.Queue;
        _poll = 0;
        _status = RimText.Get("正在申请上传时段…");
    }

    private void Prompt()
    {
        _prompt = false;
        bool first = _phase == Phase.Import;
        long version = _version;
        var game = Current.Game;
        string server = RimSphereRuntime.ServerName;
        string text = first ?
            string.Format(RimText.Get("「{0}」使用严格联机档。是否上传当前完整游戏存档供服主审核？存档可能包含模组数据。请只向可信服务器提交。审核后从服务器版本继续，离线进度不会合并。"), server) :
            string.Format(RimText.Get("是否从「{0}」载入联机档 #{1}？仅载入可信服主保存的版本。离线进度不会合并。"), server, version) +
            (InGame ? RimText.Get("当前游戏将先另存为本地副本。") : "");
        Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(text, () =>
        {
            if (!Live || _version != version || Current.Game != game) return;
            if (first) { Request(false); return; }
            if (_phase != Phase.Offer) return;
            if (_challengeNonce is { Length: ChallengeLength } nonce && _expectedTotal > 0 && _digest.Length == 64)
            {
                _phase = Phase.Checking;
                _status = RimText.Get("正在校验本地存档缓存…");
                _deadline = Now + 60000;
                string dir = CacheDir;
                string slot = CacheFileName();
                string digest = _digest;
                int total = _expectedTotal;
                Task? pending = _cacheWrite;
                _unpack = Task.Run(() => TryPrepareFromCache(dir, slot, version, total, digest, nonce, pending));
                return;
            }
            BeginDownload(version);
        }));
    }

    private void Capture()
    {
        if (!CanCapture) { Failed(RimText.Get("当前无法保存游戏。")); return; }
        var comp = CurrentSave!;
        comp.BindCurrentServer();
        if (UI.ColonyName.FindLocalHomeParent() is { } home && home.Tile.Valid)
            comp.EnsureSettlementKey(home.Tile.tileId);
        _snapshotTick = Find.TickManager.TicksGame;
        _capturedTransfers = _transfers;
        Directory.CreateDirectory(Recovery);
        string identity = RimSphereRuntime.ConnectionAddress + "/" + RimSphereRuntime.LocalPlayerId;
        string path = Path.Combine(Recovery, Hash(System.Text.Encoding.UTF8.GetBytes(identity))[..20] + ".rws");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Game target = Current.Game;
        string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        SafeSaver.Save(pending, "savegame", () =>
        {
            ScribeMetaHeaderUtility.WriteMetaHeader();
            Scribe_Deep.Look(ref target, "game");
        });
        if (new FileInfo(pending).Length == 0) throw new IOException(RimText.Get("快照写入失败"));
        File.Move(pending, path, overwrite: true);
        RimSphereLog.Info("SAVE", $"联机快照写入 {watch.ElapsedMilliseconds} ms");
        _phase = Phase.Packing;
        _status = RimText.Get("正在后台压缩联机档…");
        _pack = Task.Run(() =>
        {
            var packed = Pack(path);
            return (packed, Hash(packed));
        });
    }

    // Drive save transfers from the game thread.
    internal void Tick()
    {
        try
        {
            if (_bound != null && (_bound != CurrentSave || _init != null) && InGame)
            {
                RimSphereRuntime.Disconnect(RimText.Get("已切换本地游戏，请重新连接并载入联机档。"));
                return;
            }
            if (_phase is Phase.Queue or Phase.Review && Now >= _poll)
            {
                _poll = Now + (_phase == Phase.Queue ? 2500 : 10000);
                Send(new() { Op = _phase == Phase.Review ? SaveOp.Query : _automatic ? SaveOp.Automatic : SaveOp.Reserve, Version = _version });
            }
            if (_phase == Phase.Import && InGame && _init != null)
            {
                _init = null;
                _prompt = true;
            }
            if (_prompt && Find.WindowStack != null && (_phase == Phase.Offer || (_phase == Phase.Import && InGame)))
                Prompt();
            if (_phase == Phase.Idle && Now >= _due && InGame &&
                (Find.TickManager.TicksGame > _lastTick || _capturedTransfers != _transfers))
                Request(true);
            if (_phase == Phase.Capture) Capture();
            if (_phase == Phase.Packing && _pack!.IsCompleted)
            {
                (_bytes, _digest) = _pack.GetAwaiter().GetResult();
                _pack = null;
                _offset = 0;
                _phase = Phase.Sending;
                Send(new() { Op = SaveOp.Upload, Version = _version, Digest = _digest, Total = _bytes.Length });
            }
            if (_phase == Phase.Checking && _unpack!.IsCompleted)
            {
                var restored = _unpack.GetAwaiter().GetResult();
                _unpack = null;
                if (!restored.ReadyToLoad)
                {
                    RimSphereLog.Info("SAVE", $"本地缓存未命中联机档 #{_version}，开始从服务器下载。");
                    BeginDownload(_version);
                    return;
                }
                if (InGame)
                {
                    if (!CanCapture) { Failed(RimText.Get("当前无法备份本地游戏。")); return; }
                    string copy = "RimSphere-Offline-" + Guid.NewGuid().ToString("N")[..12];
                    GameDataSaveLoader.SaveGame(copy);
                    if (!File.Exists(GenFilePaths.FilePathForSavedGame(copy))) throw new IOException();
                }
                _init = null;
                _phase = Phase.Loading;
                _expectedGuid = restored.Guid;
                _cacheProof = restored.Proof;
                _loadedFromCache = restored.Proof != null;
                _status = _loadedFromCache ? RimText.Get("本地缓存一致，正在直接载入…") : RimText.Get("正在载入服务器版本…");
                if (_loadedFromCache) RimSphereLog.Info("SAVE", $"联机档 #{_version} 命中本地缓存，跳过下载。");
                _deadline = Now + 180000;
                RimSphereRuntime.PendingWorldCreationFlow = false;
                GameDataSaveLoader.CheckVersionAndLoadGame(restored.Name);
            }
            if (_phase == Phase.Loading && InGame && _init is { } loaded)
            {
                if (loaded != CurrentSave || loaded.SaveGuid != _expectedGuid)
                {
                    RimSphereRuntime.Disconnect(RimText.Get("载入的存档与服务器不一致。"));
                    return;
                }
                _init = null;
                _bound = loaded;
                _phase = Phase.Confirm;
                Send(new() { Op = SaveOp.Loaded, Version = _version, Digest = _digest, Data = _cacheProof ?? [] });
            }
            if (_phase is Phase.Sending or Phase.Receiving or Phase.Checking or Phase.Confirm or Phase.Loading && Now >= _deadline)
            {
                if (_phase == Phase.Confirm) RimSphereRuntime.Disconnect(RimText.Get("无法确认联机档，请重连。"));
                else Failed(RimText.Get("等待存档传输或载入超时。"));
            }
        }
        catch (Exception ex)
        {
            RimSphereLog.Warn("SAVE", "处理联机档失败 " + ex.GetType().Name);
            Failed(RimText.Get("读写或校验失败，已生成的副本保留在本机。"));
        }
    }

    // Match server replies to the active save operation.
    internal void Receive(ManagedSavePacket p)
    {
        try
        {
            _deadline = Now + 60000;
            switch (p.Op)
            {
                case SaveOp.Empty:
                    if (_bound != null) break;
                    _version = 0;
                    _phase = Phase.Import;
                    _status = RimText.Get("首次使用需确认上传，等待服主批准。");
                    if (!InGame && RimSphereRuntime.PendingWorldCreationFlow)
                        RimSphereRuntime.ShowHomeSaves();
                    _prompt = InGame;
                    break;
                case SaveOp.Pending:
                case SaveOp.Review:
                    RimSphereRuntime.ClearHomeSaves();
                    bool wasSending = _phase == Phase.Sending;
                    bool changed = _phase != Phase.Review || _version != p.Version;
                    _version = p.Version;
                    _phase = Phase.Review;
                    _poll = Now + 10000;
                    if (wasSending && _bytes != null && p.Op == SaveOp.Pending)
                        QueueCacheWrite(_bytes);
                    _bytes = null;
                    _status = p.Op == SaveOp.Pending ? RimText.Get("首次导入待服主审核。批准后需重新载入，等待期间的进度不会合并。") : RimText.Get("存档已暂停，请联系服主。");
                    if (changed) Notify(_status);
                    if (p.Message.Length > 0) Notify(RimText.Received(p.Message), true);
                    break;
                case SaveOp.Available:
                    RimSphereRuntime.ClearHomeSaves();
                    if (_bound != null || (_version == p.Version && _phase is Phase.Receiving or Phase.Checking or Phase.Loading)) break;
                    _version = p.Version;
                    _digest = p.Digest;
                    _expectedTotal = p.Total;
                    _challengeNonce = p.Data.Length == ChallengeLength ? p.Data : null;
                    _cacheProof = null;
                    _loadedFromCache = false;
                    _phase = Phase.Offer;
                    _status = RimText.Get("请载入服务器确认的联机档。");
                    _prompt = true;
                    break;
                case SaveOp.Queued when _phase == Phase.Queue:
                    _status = string.Format(RimText.Get("正在排队，第 {0} 位。可以继续游玩。"), p.Offset);
                    break;
                case SaveOp.Granted when _phase == Phase.Queue:
                    _phase = Phase.Capture;
                    break;
                case SaveOp.Next when _phase == Phase.Sending:
                    if (_bytes == null || p.Version != _version || p.Offset != _offset || _offset >= _bytes.Length)
                        throw new InvalidDataException();
                    int end = Math.Min(_bytes.Length, _offset + ChunkSize);
                    Send(new() { Op = SaveOp.Chunk, Version = _version, Offset = _offset, Data = _bytes[_offset..end] });
                    _offset = end;
                    _status = string.Format(RimText.Get("正在上传 {0}%"), end * 100L / _bytes.Length);
                    break;
                case SaveOp.Chunk when _phase == Phase.Receiving:
                    if (p.Total == 0 || p.Offset != _offset || p.Version != _version || p.Digest != _digest ||
                        p.Data.Length != Math.Min(ChunkSize, p.Total - p.Offset)) throw new InvalidDataException();
                    _bytes ??= new byte[p.Total];
                    if (_bytes.Length != p.Total) throw new InvalidDataException();
                    p.Data.CopyTo(_bytes, _offset);
                    _offset += p.Data.Length;
                    _status = string.Format(RimText.Get("正在下载 {0}%"), _offset * 100L / _bytes.Length);
                    if (_offset < p.Total) Send(new() { Op = SaveOp.Download, Version = _version, Offset = _offset });
                    else
                    {
                        _phase = Phase.Checking;
                        byte[] packed = _bytes;
                        _bytes = null;
                        string digest = _digest;
                        string dir = CacheDir;
                        string slot = CacheFileName();
                        string name = "RimSphere-Online-" + _version + "-" + Guid.NewGuid().ToString("N")[..10];
                        string file = GenFilePaths.FilePathForSavedGame(name);
                        _unpack = Task.Run(() =>
                        {
                            if (Hash(packed) != digest) throw new InvalidDataException();
                            ManagedSaveCache.WriteAtomic(dir, slot, packed);
                            using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                            var meta = Inspect(packed, output);
                            return new RestoreResult(true, name, meta.Guid, null);
                        });
                    }
                    break;
                case SaveOp.Ready when _phase == Phase.Confirm && p.Version == _version:
                    _phase = Phase.Idle;
                    _due = Now + 300000;
                    _lastTick = Find.TickManager.TicksGame;
                    _bound!.BindCurrentServer();
                    RimSphereRuntime.RegisterOrSyncLocalHomeSettlement();
                    bool fromCache = _loadedFromCache;
                    _loadedFromCache = false;
                    _cacheProof = null;
                    _challengeNonce = null;
                    Notify(fromCache
                        ? string.Format(RimText.Get("本地存档与服务器一致，已免下载载入联机档 #{0}，每 5 分钟自动排队备份。"), _version)
                        : string.Format(RimText.Get("已载入联机档 #{0}，每 5 分钟自动排队备份。"), _version));
                    break;
                case SaveOp.Saved when _phase == Phase.Sending:
                    if (_bytes != null) QueueCacheWrite(_bytes);
                    _bytes = null;
                    _version = p.Version;
                    _phase = Phase.Idle;
                    _lastTick = _snapshotTick;
                    _due = Now + (_capturedTransfers == _transfers ? 300000 : 5000);
                    _status = string.Format(RimText.Get("已同步 · {0}"), DateTime.Now.ToString("HH:mm:ss"));
                    if (_manual) Notify(_status);
                    if (p.Message.Length > 0) Notify(RimText.Received(p.Message), true);
                    break;
                case SaveOp.Denied:
                    if (_phase == Phase.Confirm) RimSphereRuntime.Disconnect(p.Message);
                    else Failed(p.Message + RimText.Get(" 本地已写入的快照在 RimSphere/Recovery。"));
                    break;
            }
        }
        catch (Exception) { Failed(RimText.Get("联机数据校验失败。")); }
    }
}
