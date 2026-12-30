using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using RimSphere.Protocol;

namespace RimSphere.Server;

public sealed partial class ServerDatabase
{
    // v6 already persisted open lots and transfers. Only new purchases have a linked
    // delivery: the old server paid the seller immediately and they must not be paid twice.
    private void InitializeCommerce()
    {
        using var tx = _conn.BeginTransaction();
        void AddColumn(string table, string column, string specification)
        {
            using var cmd = Sql(tx, $"SELECT count(*) FROM pragma_table_info('{table}') WHERE name=$col", ("$col", column));
            if ((long)cmd.ExecuteScalar()! != 0) return;
            cmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {specification}";
            cmd.ExecuteNonQuery();
        }
        AddColumn("exchange_offers", "target_player_id", "TEXT NOT NULL DEFAULT ''");
        AddColumn("exchange_offers", "pawn_uid", "TEXT NOT NULL DEFAULT ''");
        AddColumn("exchange_offers", "delivery_id", "TEXT NOT NULL DEFAULT ''");
        AddColumn("escrow_transfers", "returnable", "INTEGER NOT NULL DEFAULT 0");
        AddColumn("pawn_registry", "host_player_id", "TEXT NOT NULL DEFAULT ''");
        AddColumn("pawn_registry", "recalled_from_key", "TEXT NOT NULL DEFAULT ''");
        using var init = Sql(tx, """
            CREATE INDEX IF NOT EXISTS idx_offers_delivery ON exchange_offers(delivery_id) WHERE delivery_id <> '';
            CREATE INDEX IF NOT EXISTS idx_transfers_from_time ON escrow_transfers(from_player_id,updated_at);
            CREATE INDEX IF NOT EXISTS idx_transfers_to_time ON escrow_transfers(to_player_id,updated_at);
            CREATE INDEX IF NOT EXISTS idx_revoked_host_uid ON revoked_pawns(host_player_id,pawn_uid);
            CREATE TABLE IF NOT EXISTS exchange_receipts (
                actor TEXT NOT NULL, action INTEGER NOT NULL, nonce TEXT NOT NULL, succeeded INTEGER NOT NULL,
                offer TEXT NOT NULL, message TEXT NOT NULL, refund INTEGER NOT NULL, PRIMARY KEY(actor,action,nonce)
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS transfer_rejections (
                actor TEXT NOT NULL, kind INTEGER NOT NULL, nonce TEXT NOT NULL, reason TEXT NOT NULL,
                PRIMARY KEY(actor,kind,nonce)
            ) WITHOUT ROWID;
            """);
        init.ExecuteNonQuery();
        tx.Commit();
    }

    internal string? RecallHost(string key)
    {
        lock (_dbLock) return GetSettlementLocked(key)?.OwnerPlayerId;
    }

    // A retry can arrive after the host has logged back in. Only an explicit
    // emergency release for this home can be replayed; the next reservation
    // clears recalled_from_key even if a later sale or trip is cancelled.
    internal (List<string> Hosted, List<string> Released) AuthorizeReturn(string owner, string host,
        PawnReturnRequestPacket request, bool offline)
    {
        List<string> hosted = [], released = [];
        if (request.PawnUids.Count is 0 or > 512 || owner == host || string.IsNullOrWhiteSpace(request.SettlementKey))
            return (hosted, released);
        lock (_dbLock)
        {
            if (GetSettlementLocked(request.SettlementKey)?.OwnerPlayerId != host) return (hosted, released);
            var requested = request.PawnUids.ToHashSet(StringComparer.Ordinal);
            using (var query = Sql(null, """
                SELECT pawn_uid, location_state FROM pawn_registry WHERE owner_player_id=$owner AND
                    ((location_state=$away AND host_settlement_key=$key AND (host_player_id='' OR host_player_id=$host))
                    OR ($retry AND location_state=$home AND active_transfer_id='' AND
                        recalled_from_key=$key AND host_player_id=$host))
                """, ("$owner", owner), ("$host", host), ("$key", request.SettlementKey),
                ("$away", (int)PawnLocationState.AtRemoteHost), ("$home", (int)PawnLocationState.Home),
                ("$retry", request.IsEmergencyOfflineRecall)))
            using (var r = query.ExecuteReader())
            {
                while (r.Read())
                {
                    var uid = r.GetString(0);
                    if (uid.Length > 128 || !requested.Contains(uid)) continue;
                    if ((PawnLocationState)r.GetInt32(1) == PawnLocationState.Home) released.Add(uid);
                    else hosted.Add(uid);
                }
            }
            if (offline && request.IsEmergencyOfflineRecall && hosted.Count > 0)
            {
                released.AddRange(EmergencyRecallAndQueueRevocations(owner, host, request.SettlementKey, hosted,
                    "Owner triggered emergency offline recall."));
                hosted.Clear();
            }
            return (hosted, released);
        }
    }

    private SqliteCommand Sql(SqliteTransaction? tx, string sql, params (string Key, object Value)[] args)
    {
        var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var pair in args) cmd.Parameters.AddWithValue(pair.Key, pair.Value);
        return cmd;
    }

    public LogisticsHistoryPacket GetLogisticsHistory(string playerId)
    {
        lock (_dbLock)
        {
            var result = new LogisticsHistoryPacket();
            using var cmd = Sql(null, """
                SELECT t.transfer_id, substr(t.summary,1,250), t.state, t.kind, t.from_player_id=$player,
                       substr(CASE WHEN t.from_player_id=$player THEN coalesce(p.display_name,t.to_player_id)
                       ELSE t.from_player_name END,1,80), t.updated_at
                FROM escrow_transfers t LEFT JOIN players p ON p.player_id=t.to_player_id
                WHERE t.from_player_id=$player OR t.to_player_id=$player
                ORDER BY t.updated_at DESC, t.rowid DESC LIMIT 30
                """, ("$player", playerId));
            using var r = cmd.ExecuteReader();
            while (r.Read())
                result.Rows.Add(new()
                {
                    TransferId = r.GetString(0), Summary = r.GetString(1), State = (TransferState)r.GetInt32(2),
                    Kind = (TransferKind)r.GetInt32(3), Outgoing = r.GetBoolean(4), Peer = r.GetString(5),
                    UpdatedAt = r.GetInt64(6)
                });
            return result;
        }
    }

    internal bool RegisteredRecipient(string id)
    {
        lock (_dbLock)
        {
            using var cmd = Sql(null, "SELECT 1 FROM players WHERE player_id=$id", ("$id", id));
            return cmd.ExecuteScalar() != null;
        }
    }

    private string? TransferDenial(string sender, TransferPreparePacket request)
    {
        using var cmd = Sql(null, """
            SELECT reason FROM transfer_rejections WHERE actor=$sender AND kind=$kind AND nonce=$nonce
            """, ("$sender", sender), ("$kind", (int)request.Kind), ("$nonce", request.ClientNonce));
        return cmd.ExecuteScalar() as string;
    }

    internal TransferResultPacket? ExistingTransfer(string sender, TransferPreparePacket request)
    {
        lock (_dbLock)
        {
            if (TransferDenial(sender, request) is { } denied)
                return new() { ClientNonce = request.ClientNonce, State = TransferState.Rejected, Reason = denied };
            using var cmd = Sql(null, """
                SELECT transfer_id,state FROM escrow_transfers
                WHERE from_player_id=$sender AND kind=$kind AND client_nonce=$nonce
                """, ("$sender", sender), ("$kind", (int)request.Kind), ("$nonce", request.ClientNonce));
            using var r = cmd.ExecuteReader();
            return r.Read() ? new TransferResultPacket
            {
                TransferId = r.GetString(0), State = (TransferState)r.GetInt32(1), ClientNonce = request.ClientNonce,
                Reason = "服务器已有此运单，无需再次发货。"
            } : null;
        }
    }

    // Rejection can refund a local reservation. Once recorded, a queued retry
    // cannot later become an accepted shipment when the destination comes online.
    internal TransferResultPacket DenyTransfer(string sender, TransferPreparePacket request, string reason)
    {
        lock (_dbLock)
        {
            if (ExistingTransfer(sender, request) is { } prior) return prior;
            if (!string.IsNullOrWhiteSpace(request.ClientNonce) && request.ClientNonce.Length <= 128)
            {
                using var cmd = Sql(null, """
                    INSERT INTO transfer_rejections (actor,kind,nonce,reason) VALUES ($actor,$kind,$nonce,$reason)
                    """, ("$actor", sender), ("$kind", (int)request.Kind), ("$nonce", request.ClientNonce), ("$reason", reason));
                cmd.ExecuteNonQuery();
            }
            return new() { ClientNonce = request.ClientNonce, State = TransferState.Rejected, Reason = reason };
        }
    }

    // Mark as dispatched before placing bytes on the connection. Only the original
    // receiver may settle it now. A reconnect reuses the same delivery ID, even if
    // the previous enqueue succeeded and only the final receipt was lost.
    internal bool BeginDelivery(string id, string recipient, bool resume = false)
    {
        lock (_dbLock)
        {
            using var cmd = Sql(null, """
                UPDATE escrow_transfers SET state=$sent,updated_at=$now
                WHERE transfer_id=$id AND to_player_id=$recipient AND
                    (state=$locked OR ($resume AND state=$sent))
                """, ("$sent", (int)TransferState.Delivered), ("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                ("$id", id), ("$recipient", recipient), ("$locked", (int)TransferState.Locked), ("$resume", resume));
            return cmd.ExecuteNonQuery() == 1;
        }
    }

    public bool AbortTransferByAdmin(string transferId, string reason) =>
        AbortUndispatched(transferId, reason) != null;

    internal DeliveryAck? AbortUndispatched(string transferId, string reason)
    {
        lock (_dbLock)
        {
            using var query = Sql(null, """
                SELECT to_player_id FROM escrow_transfers WHERE transfer_id=$id AND state=$locked
                """, ("$id", transferId), ("$locked", (int)TransferState.Locked));
            if (query.ExecuteScalar() is not string receiver) return null;
            var decision = ResolveDelivery(transferId, receiver, false);
            if (decision != null)
                WriteAuditLocked("WARN", "TRANSFER_ABORT", "ADMIN", $"Aborted transfer {transferId}: {reason}");
            return decision;
        }
    }

    // A reconnect can resubmit a pending debit. Save the decision in the same commit
    // as the offer or purchase so loss of the first reply never generates a second debit/refund.
    private ExchangeActionResultPacket? Receipt(SqliteTransaction? tx, string player, PacketType action, string nonce)
    {
        using var cmd = Sql(tx, """
            SELECT succeeded, offer, message, refund FROM exchange_receipts
            WHERE actor=$who AND action=$act AND nonce=$n
            """, ("$who", player), ("$act", (int)action), ("$n", nonce));
        using var r = cmd.ExecuteReader();
        return !r.Read() ? null : new()
        {
            ClientNonce = nonce, Success = r.GetBoolean(0), OfferId = r.GetString(1),
            Message = r.GetString(2), RefundSilver = r.GetInt32(3)
        };
    }

    private void CommitDecision(SqliteTransaction tx, string player, PacketType action,
        string nonce, bool success, string offerId, string message, int refund = 0)
    {
        using var cmd = Sql(tx, """
            INSERT INTO exchange_receipts(actor, action, nonce, succeeded, offer, message, refund)
            VALUES ($who,$act,$n,$ok,$id,$msg,$silver)
            """, ("$who", player), ("$act", (int)action), ("$n", nonce), ("$ok", success),
            ("$id", offerId), ("$msg", message), ("$silver", refund));
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    internal ExchangeActionResultPacket DenyExchange(string player, IPacket packet, string reason)
    {
        var buy = packet as ExchangeBuyPacket;
        string nonce = buy?.ClientNonce ?? (packet as ExchangePostPacket)?.ClientNonce ?? "";
        var result = new ExchangeActionResultPacket
        {
            ClientNonce = nonce, Message = reason, OfferId = buy?.OfferId ?? "",
            RefundSilver = Math.Clamp(buy?.PriceSilver ?? 0, 0, 10_000_000)
        };
        if (string.IsNullOrWhiteSpace(nonce) || nonce.Length > 128) return result;
        lock (_dbLock)
        {
            using var tx = _conn.BeginTransaction();
            if (Receipt(tx, player, packet.Type, nonce) is { } prior) return prior;
            CommitDecision(tx, player, packet.Type, nonce, false, result.OfferId, reason, result.RefundSilver);
            return result;
        }
    }

    // Reserve the offer against the seller's colony.
    public (bool Ok, string OfferId, string Message) TryPostExchangeOffer(
        string sellerPlayerId, string sellerName, ExchangePostPacket post,
        int maxOffersPerPlayer, int maxMarketValue)
    {
        var nonce = post.ClientNonce;
        if (string.IsNullOrWhiteSpace(nonce) || nonce.Length > 128)
            return (false, "", "无效的挂单编号。");
        lock (_dbLock)
        {
            using var tx = _conn.BeginTransaction();
            if (Receipt(tx, sellerPlayerId, PacketType.ExchangePost, nonce) is { } prior)
                return (prior.Success, prior.OfferId, prior.Message);
            (bool, string, string) Reject(string message)
            {
                CommitDecision(tx, sellerPlayerId, PacketType.ExchangePost, nonce, false, "", message);
                return (false, "", message);
            }

            string target = post.TargetPlayerId.Trim();
            string uid = post.PawnUid;
            if (post.PriceSilver is < 0 or > 10_000_000 || (post.PriceSilver == 0 && target.Length == 0))
                return Reject("公开挂单须定价，零银赠送请选择指定收件人。");
            if (post.MarketValue < 0 || post.MarketValue > maxMarketValue)
                return Reject($"市值超过服务器限制（{maxMarketValue}）。");
            if (post.PayloadBlob.Length is 0 or > ProtocolConstants.MaxControlPayloadBytes ||
                post.PayloadBlob.AsSpan().StartsWith("SILVER:"u8) ||
                uid.Length > 128 || (uid.Length != 0 && string.IsNullOrWhiteSpace(uid)) ||
                Encoding.UTF8.GetByteCount(post.Summary) > 640)
                return Reject("挂单内容无效或摘要过长。");
            if (target.Length != 0)
            {
                using var player = Sql(tx, "SELECT player_id FROM players WHERE player_id=$id", ("$id", target));
                if (target == sellerPlayerId || player.ExecuteScalar() == null)
                    return Reject("收件人必须是其他已注册玩家。");
            }
            using (var dup = Sql(tx, "SELECT 1 FROM exchange_offers WHERE client_nonce=$n", ("$n", nonce)))
                if (dup.ExecuteScalar() != null) return Reject("挂单编号已被使用。");
            using (var count = Sql(tx, "SELECT COUNT(*) FROM exchange_offers WHERE seller_player_id=$s AND status=0",
                       ("$s", sellerPlayerId)))
                if ((long)count.ExecuteScalar()! >= maxOffersPerPlayer)
                    return Reject("挂单数量已达到服务器上限。");

            string offerId = "ex_" + Guid.NewGuid().ToString("N");
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (uid.Length != 0)
            {
                using var busy = Sql(tx, """
                    SELECT 1 FROM pawn_registry WHERE pawn_uid=$uid AND
                        (owner_player_id<>$seller OR location_state<>$home OR active_transfer_id<>'')
                    """, ("$uid", uid), ("$seller", sellerPlayerId), ("$home", (int)PawnLocationState.Home));
                if (busy.ExecuteScalar() != null) return Reject("人物或动物不属于你，或已在其他交易和派遣中。");
                UpsertPawnStateLocked(tx, uid, sellerPlayerId, PawnLocationState.InTransit, "", offerId, now);
            }
            using var insert = Sql(tx, """
                INSERT INTO exchange_offers(offer_id,client_nonce,seller_player_id,seller_name,summary,price_silver,
                    market_value,payload_blob,status,created_at,updated_at,target_player_id,pawn_uid)
                VALUES ($id,$n,$s,$name,$sum,$price,$mv,$blob,0,$now,$now,$target,$uid)
                """, ("$id", offerId), ("$n", nonce), ("$s", sellerPlayerId), ("$name", sellerName),
                ("$sum", post.Summary), ("$price", post.PriceSilver), ("$mv", post.MarketValue),
                ("$blob", post.PayloadBlob), ("$now", now), ("$target", target), ("$uid", uid));
            insert.ExecuteNonQuery();
            string message = target.Length > 0 ? "已托管，仅指定玩家可领取或购买。" : "交易所已托管该挂单。";
            CommitDecision(tx, sellerPlayerId, PacketType.ExchangePost, nonce, true, offerId, message);
            return (true, offerId, message);
        }
    }

    public List<ExchangeOfferDto> GetOpenExchangeOffers(string playerId = "")
    {
        lock (_dbLock)
        {
            var list = new List<ExchangeOfferDto>();
            using var cmd = Sql(null, """
                SELECT offer_id, seller_player_id, seller_name, summary, price_silver, market_value, created_at,
                       target_player_id, pawn_uid FROM exchange_offers WHERE status=0 AND
                       (target_player_id='' OR target_player_id=$player OR seller_player_id=$player)
                ORDER BY (seller_player_id=$player) DESC, (target_player_id=$player) DESC, created_at DESC, rowid DESC
                LIMIT 200
                """, ("$player", playerId));
            int bytes = 0;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var row = new ExchangeOfferDto
                {
                    OfferId = r.GetString(0), SellerPlayerId = r.GetString(1), SellerName = r.GetString(2),
                    Summary = r.GetString(3), PriceSilver = r.GetInt32(4), MarketValue = r.GetInt32(5),
                    CreatedAtUnix = r.GetInt64(6), TargetPlayerId = r.GetString(7), PawnUid = r.GetString(8)
                };
                bytes += 64 + Encoding.UTF8.GetByteCount(row.Summary) + Encoding.UTF8.GetByteCount(row.SellerName) +
                    Encoding.UTF8.GetByteCount(row.OfferId) + Encoding.UTF8.GetByteCount(row.SellerPlayerId) +
                    Encoding.UTF8.GetByteCount(row.TargetPlayerId) + Encoding.UTF8.GetByteCount(row.PawnUid);
                if (bytes >= ProtocolConstants.MaxControlPayloadBytes) break;
                list.Add(row);
            }
            return list;
        }
    }

    private sealed record Offer(string Seller, string SellerName, string Summary, int Price, int Status,
        byte[] Blob, string Target, string Uid);

    internal string? GetSellerForPurchase(string buyerId, string offerId)
    {
        lock (_dbLock)
        {
            using var cmd = Sql(null, """
                SELECT seller_player_id FROM exchange_offers
                WHERE offer_id=$id AND status=0 AND (target_player_id='' OR target_player_id=$buyer)
                """, ("$id", offerId), ("$buyer", buyerId));
            return cmd.ExecuteScalar() as string;
        }
    }

    private Offer? ReadOffer(SqliteTransaction tx, string id)
    {
        using var cmd = Sql(tx, """
            SELECT seller_player_id,seller_name,summary,price_silver,status,payload_blob,target_player_id,pawn_uid
            FROM exchange_offers WHERE offer_id=$id
            """, ("$id", id));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4),
            (byte[])r[5], r.GetString(6), r.GetString(7)) : null;
    }

    private PendingDeliveryRecord QueueDelivery(SqliteTransaction tx, TransferKind kind, string sender, string senderName,
        string recipient, string summary, byte[] payload, long now, List<string>? pawnUids = null, string reservation = "")
    {
        var id = "tx_" + Guid.NewGuid().ToString("N");
        var uids = pawnUids ?? [];
        InsertEscrowDeliveryLocked(tx, id, "sys_" + id, kind, sender, senderName, recipient, summary, payload, now, uids);
        foreach (var uid in uids)
        {
            using var move = Sql(tx, """
                UPDATE pawn_registry SET active_transfer_id=$id, updated_at=$now,location_state=$next
                WHERE pawn_uid=$uid AND active_transfer_id=$reservation AND location_state=$transit
                """, ("$id", id), ("$now", now), ("$uid", uid), ("$reservation", reservation),
                ("$next", (int)(kind == TransferKind.PawnReturn ? PawnLocationState.Returning : PawnLocationState.InTransit)),
                ("$transit", (int)PawnLocationState.InTransit));
            if (move.ExecuteNonQuery() != 1) throw new InvalidOperationException("交易所托管记录与人物登记不一致。");
        }
        return new(id, kind, sender, senderName, summary, uids, payload);
    }

    public ExchangeBuyOutcome TryBuyExchangeOffer(string buyerPlayerId, string buyerName, string offerId,
        string clientNonce, int? priceSilver = null)
    {
        if (string.IsNullOrWhiteSpace(clientNonce) || clientNonce.Length > 128)
            return new(false, "无效的交易编号。", 0, null, null, "");
        lock (_dbLock)
        {
            using var tx = _conn.BeginTransaction();
            if (Receipt(tx, buyerPlayerId, PacketType.ExchangeBuy, clientNonce) is { } prior)
                return new(prior.Success, prior.Message, prior.RefundSilver, null, null, "");
            var offer = ReadOffer(tx, offerId);
            ExchangeBuyOutcome Reject(string message)
            {
                int debit = Math.Clamp(priceSilver ?? offer?.Price ?? 0, 0, 10_000_000);
                CommitDecision(tx, buyerPlayerId, PacketType.ExchangeBuy, clientNonce, false, offerId, message, debit);
                return new(false, message, debit, null, null, "");
            }

            if (offer == null || offer.Target != "" && offer.Target != buyerPlayerId)
                return Reject("未找到可购买的挂单。");
            if (offer.Seller == buyerPlayerId) return Reject("不能购买自己的挂单。");
            if (offer.Status != 0) return Reject("挂单已被购买或撤销。");
            if (priceSilver != null && offer.Price != priceSilver) return Reject("价格与订单不一致，已取消交易。");

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var delivery = QueueDelivery(tx, offer.Uid == "" ? TransferKind.ExchangeLot : TransferKind.ExchangePawn,
                offer.Seller, offer.SellerName, buyerPlayerId, offer.Summary, offer.Blob, now,
                offer.Uid == "" ? [] : [offer.Uid], offerId);
            // Status 3 reserves the single lot. No silver leaves escrow until the buyer signs for delivery.
            using var sale = Sql(tx, """
                UPDATE exchange_offers SET status=3,buyer_player_id=$buyer,delivery_id=$delivery,updated_at=$now
                WHERE offer_id=$id AND status=0
                """, ("$buyer", buyerPlayerId), ("$delivery", delivery.TransferId), ("$now", now), ("$id", offerId));
            if (sale.ExecuteNonQuery() != 1) throw new InvalidOperationException("交付前挂单状态改变。");
            const string message = "交易所已发货，签收后结算。";
            CommitDecision(tx, buyerPlayerId, PacketType.ExchangeBuy, clientNonce, true, offerId, message);
            return new(true, message, 0, delivery, null, offer.Seller);
        }
    }

    public (bool Ok, string Message, PendingDeliveryRecord? ReturnDelivery) TryCancelExchangeOffer(
        string sellerPlayerId, string offerId)
    {
        lock (_dbLock)
        {
            using var tx = _conn.BeginTransaction();
            var offer = ReadOffer(tx, offerId);
            if (offer == null || offer.Seller != sellerPlayerId || offer.Status != 0)
                return (false, "未找到可撤销的挂单。", null);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using var cancel = Sql(tx, "UPDATE exchange_offers SET status=2,updated_at=$now WHERE offer_id=$id AND status=0",
                ("$now", now), ("$id", offerId));
            if (cancel.ExecuteNonQuery() != 1) return (false, "挂单已变更。", null);
            var refund = QueueDelivery(tx, offer.Uid == "" ? TransferKind.ExchangeLot : TransferKind.ExchangePawn,
                "EXCHANGE", "全服交易所", sellerPlayerId, "撤单退回 " + offer.Summary, offer.Blob, now,
                offer.Uid == "" ? [] : [offer.Uid], offerId);
            tx.Commit();
            return (true, "挂单已撤销，原货将通过空投送回。", refund);
        }
    }

    internal sealed record DeliveryAck(string Sender, string Receiver, TransferResultPacket? Result,
        List<(string Recipient, PendingDeliveryRecord Delivery)> FollowUps);

    public bool AckTransfer(string transferId, string receiverPlayerId, bool accepted) =>
        ResolveDelivery(transferId, receiverPlayerId, accepted) != null;

    // Resolve a delivery for its intended recipient.
    internal DeliveryAck? ResolveDelivery(string transferId, string receiverPlayerId, bool accepted, bool requireDispatched = false)
    {
        lock (_dbLock)
        {
            using var tx = _conn.BeginTransaction();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            TransferKind kind;
            string sender, targetKey, nonce, summary;
            List<string> pawnUids;
            bool returnable, purchase;
            byte[] payload;
            int price;
            using (var query = Sql(tx, """
                SELECT t.kind,t.from_player_id,t.target_settlement_key,t.pawn_uids_json,t.client_nonce,
                       t.returnable,t.summary,t.payload_blob,e.price_silver
                FROM escrow_transfers t LEFT JOIN exchange_offers e
                    ON e.delivery_id=t.transfer_id AND e.status=3 AND e.buyer_player_id=t.to_player_id
                WHERE t.transfer_id=$id AND t.to_player_id=$receiver AND t.state IN ($locked,$delivered)
                """, ("$id", transferId), ("$receiver", receiverPlayerId), ("$locked", requireDispatched ? -1 : (int)TransferState.Locked),
                ("$delivered", (int)TransferState.Delivered)))
            using (var r = query.ExecuteReader())
            {
                if (!r.Read()) return null;
                kind = (TransferKind)r.GetInt32(0);
                sender = r.GetString(1);
                targetKey = r.GetString(2);
                pawnUids = JsonSerializer.Deserialize<List<string>>(r.GetString(3)) ?? [];
                nonce = r.GetString(4);
                returnable = r.GetBoolean(5);
                summary = r.GetString(6);
                payload = accepted ? [] : (byte[])r[7];
                purchase = !r.IsDBNull(8);
                price = purchase ? r.GetInt32(8) : 0;
            }

            // Returned goods, already settled v6 sales, and server-issued silver are
            // final deliveries. If unloading fails they stay queued for reconnect.
            if (!accepted && !purchase && !returnable &&
                kind is TransferKind.ExchangePawn or TransferKind.ExchangeLot or TransferKind.GiftItems or TransferKind.PawnReturn)
                return null;

            var next = accepted ? TransferState.Committed : TransferState.Aborted;
            using var change = Sql(tx, """
                UPDATE escrow_transfers SET state=$state,updated_at=$now WHERE transfer_id=$id
                """, ("$state", (int)next), ("$now", now), ("$id", transferId));
            change.ExecuteNonQuery();
            var followUps = new List<(string, PendingDeliveryRecord)>();
            if (purchase)
            {
                using var settle = Sql(tx, """
                    UPDATE exchange_offers SET status=$state,updated_at=$now WHERE delivery_id=$id AND status=3
                    """, ("$state", accepted ? 1 : 2), ("$id", transferId), ("$now", now));
                if (settle.ExecuteNonQuery() != 1) throw new InvalidOperationException("挂单与托管状态不符。");
                if (price > 0)
                {
                    var beneficiary = accepted ? sender : receiverPlayerId;
                    var note = (accepted ? "交易所货款 " : "拒收退款 ") + price + " 白银（" + summary + "）";
                    var silver = QueueDelivery(tx, TransferKind.GiftItems, "EXCHANGE", "全服交易所", beneficiary,
                        note, Encoding.UTF8.GetBytes($"SILVER:{price}"), now);
                    followUps.Add((beneficiary, silver));
                }
            }

            if (!accepted && (returnable || purchase))
            {
                var returnKind = kind is TransferKind.VisitSupportPawns or TransferKind.RaidReinforcePawns
                    ? TransferKind.PawnReturn : kind;
                var returned = QueueDelivery(tx, returnKind, "EXCHANGE", "退回服务", sender, "拒收退回 " + summary,
                    payload, now, pawnUids, transferId);
                followUps.Add((sender, returned));
            }
            else
            {
                var location = accepted && kind is not (TransferKind.PawnReturn or TransferKind.ExchangePawn)
                    ? PawnLocationState.AtRemoteHost : PawnLocationState.Home;
                foreach (string uid in pawnUids)
                {
                    using var move = Sql(tx, """
                        UPDATE pawn_registry SET location_state=$state,host_settlement_key=$target,
                          active_transfer_id='',updated_at=$now,host_player_id=$host,
                          owner_player_id=CASE WHEN $permanent THEN $receiver ELSE owner_player_id END
                        WHERE pawn_uid=$uid AND active_transfer_id=$id
                        """, ("$state", (int)location), ("$target", location == PawnLocationState.AtRemoteHost ? targetKey : ""),
                        ("$host", location == PawnLocationState.AtRemoteHost ? receiverPlayerId : ""),
                        ("$now", now), ("$permanent", kind == TransferKind.ExchangePawn), ("$receiver", receiverPlayerId),
                        ("$uid", uid), ("$id", transferId));
                    if (move.ExecuteNonQuery() != 1 && kind == TransferKind.ExchangePawn)
                        throw new InvalidOperationException("人物托管状态异常，暂缓结算。");
                }
            }
            tx.Commit();
            TransferResultPacket? result = returnable ? new()
            {
                TransferId = transferId, ClientNonce = nonce, State = next,
                Reason = accepted ? "对方已签收。" : "对方未能签收，已安排退回。"
            } : null;
            return new(sender, receiverPlayerId, result, followUps);
        }
    }
}
