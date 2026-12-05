using Microsoft.Data.Sqlite;
using WhatsApp.Protocol.Abstractions;
using WhatsApp.Protocol.HistorySync;

namespace WhatsApp.Storage.Sqlite;

internal sealed class SqliteHistoryStore : IMessageHistoryStore
{
    private const string HistoryAction = "history";

    private readonly SqliteRunner _runner;
    private readonly int _deviceId;

    public SqliteHistoryStore(SqliteRunner runner, int deviceId)
    {
        _runner = runner;
        _deviceId = deviceId;
    }

    public ValueTask UpsertBatchAsync(HistorySyncBatch batch, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(batch);

        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            if (batch.LidMappings.Count > 0)
            {
                await UpsertLidMappingsInternalAsync(conn, batch.LidMappings, now, token).ConfigureAwait(false);
            }

            if (batch.Pushnames.Count > 0)
            {
                await UpsertPushnamesInternalAsync(conn, batch.Pushnames, now, token).ConfigureAwait(false);
            }

            if (batch.InlineContacts.Count > 0)
            {
                await UpsertInlineContactsInternalAsync(conn, batch.InlineContacts, now, token).ConfigureAwait(false);
            }

            if (batch.Conversations.Count > 0)
            {
                bool applyPinAndMute = batch.SyncType is global::Whatsapp.HistorySync.Types.HistorySyncType.InitialBootstrap
                    or global::Whatsapp.HistorySync.Types.HistorySyncType.Recent;
                await UpsertConversationsInternalAsync(conn, batch.Conversations, applyPinAndMute, now, token).ConfigureAwait(false);
            }

            if (batch.CallLogRecords is { Count: > 0 } callLogs)
            {
                await UpsertCallLogsInternalAsync(conn, callLogs, now, token).ConfigureAwait(false);
            }

            if (batch.LidMappings.Count > 0 || batch.Conversations.Count > 0)
            {
                await ConsolidateDuplicateLidPnChatsInternalAsync(conn, token).ConfigureAwait(false);
            }
        }, ct));
    }

    public ValueTask SaveMessageAsync(MessageRecord message, CancellationToken ct = default) =>
        SaveMessageAsync(message, incrementUnread: false, ct);

    public ValueTask SaveMessageAsync(MessageRecord message, bool incrementUnread, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentException.ThrowIfNullOrEmpty(message.Id);
        ArgumentException.ThrowIfNullOrEmpty(message.RemoteJid);

        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string targetChatJid = await ResolveTargetChatJidAsync(conn, message.RemoteJid, token).ConfigureAwait(false);
            MessageRecord targetMessage = string.Equals(targetChatJid, message.RemoteJid, StringComparison.Ordinal)
                ? message
                : message with { RemoteJid = targetChatJid };

            bool isVisibleMessage = targetMessage.Type != MessageType.Protocol
                || targetMessage.IsRevoked
                || (!string.IsNullOrEmpty(targetMessage.Text)
                    && (targetMessage.Text.StartsWith("[Voice call", StringComparison.Ordinal)
                        || targetMessage.Text.StartsWith("[Video call", StringComparison.Ordinal)));

            int unreadDelta = 0;
            if (incrementUnread && !targetMessage.FromMe && isVisibleMessage)
            {
                using var readRangeCmd = conn.CreateCommand();
                readRangeCmd.CommandText = "SELECT max_timestamp FROM active_message_ranges WHERE device_id = $deviceId AND chat_jid = $chatJid AND action = 'read' LIMIT 1;";
                readRangeCmd.Parameters.AddWithValue("$deviceId", _deviceId);
                readRangeCmd.Parameters.AddWithValue("$chatJid", targetChatJid);
                object? maxReadObj = await readRangeCmd.ExecuteScalarAsync(token).ConfigureAwait(false);
                long maxReadTs = maxReadObj is long l ? l : (maxReadObj is not null && maxReadObj != DBNull.Value ? Convert.ToInt64(maxReadObj) : 0L);

                if (unchecked((long)targetMessage.Timestamp) > maxReadTs)
                {
                    using var existsCmd = conn.CreateCommand();
                    existsCmd.CommandText = "SELECT 1 FROM messages WHERE device_id = $deviceId AND chat_jid = $chatJid AND id = $id LIMIT 1;";
                    existsCmd.Parameters.AddWithValue("$deviceId", _deviceId);
                    existsCmd.Parameters.AddWithValue("$chatJid", targetChatJid);
                    existsCmd.Parameters.AddWithValue("$id", targetMessage.Id);
                    if (await existsCmd.ExecuteScalarAsync(token).ConfigureAwait(false) is null)
                    {
                        unreadDelta = 1;
                    }
                }
            }

            using (var chatCmd = conn.CreateCommand())
            {
                chatCmd.CommandText = """
                    INSERT INTO chats (id, device_id, name, unread_count, last_msg_timestamp, archived, updated_at)
                    VALUES ($id, $deviceId, NULL, $unreadDelta, $lastTs, 0, $updatedAt)
                    ON CONFLICT(id, device_id) DO UPDATE SET
                        unread_count = CASE
                            WHEN $clearUnread = 1 AND excluded.last_msg_timestamp >= chats.last_msg_timestamp THEN 0
                            ELSE chats.unread_count + $unreadDelta
                        END,
                        unread_mention_count = CASE
                            WHEN $clearUnread = 1 AND excluded.last_msg_timestamp >= chats.last_msg_timestamp THEN 0
                            ELSE chats.unread_mention_count
                        END,
                        last_msg_timestamp = MAX(chats.last_msg_timestamp, excluded.last_msg_timestamp),
                        updated_at = excluded.updated_at;
                    """;
                bool clearUnreadOnSelfSend = incrementUnread && targetMessage.FromMe && isVisibleMessage;
                chatCmd.Parameters.AddWithValue("$id", targetChatJid);
                chatCmd.Parameters.AddWithValue("$deviceId", _deviceId);
                chatCmd.Parameters.AddWithValue("$unreadDelta", unreadDelta);
                chatCmd.Parameters.AddWithValue("$clearUnread", clearUnreadOnSelfSend ? 1 : 0);
                chatCmd.Parameters.AddWithValue("$lastTs", isVisibleMessage ? unchecked((long)targetMessage.Timestamp) : 0L);
                chatCmd.Parameters.AddWithValue("$updatedAt", now);
                await chatCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            if (incrementUnread && targetMessage.FromMe && isVisibleMessage && targetMessage.Timestamp > 0)
            {
                using var readRangeCmd = conn.CreateCommand();
                readRangeCmd.CommandText = """
                    INSERT INTO active_message_ranges (chat_jid, action, device_id, min_timestamp, max_timestamp)
                    VALUES ($chatJid, 'read', $deviceId, 0, $readTs)
                    ON CONFLICT(chat_jid, action, device_id) DO UPDATE SET
                        max_timestamp = MAX(active_message_ranges.max_timestamp, excluded.max_timestamp);
                    """;
                readRangeCmd.Parameters.AddWithValue("$chatJid", targetChatJid);
                readRangeCmd.Parameters.AddWithValue("$deviceId", _deviceId);
                readRangeCmd.Parameters.AddWithValue("$readTs", unchecked((long)targetMessage.Timestamp));
                await readRangeCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            using var msgCmd = CreateUpsertMessageCommand(conn);
            BindMessageParameters(msgCmd, targetMessage);
            await msgCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct));
    }

    public ValueTask<int> GetMessageCountAsync(string? chatJid = null, CancellationToken ct = default)
    {
        return new(_runner.RunReadAsync(async (conn, token) =>
        {
            using var cmd = conn.CreateCommand();
            if (string.IsNullOrWhiteSpace(chatJid))
            {
                cmd.CommandText = "SELECT COUNT(*) FROM messages WHERE device_id = $deviceId;";
            }
            else
            {
                IReadOnlyList<string> candidates = await ResolveChatJidCandidatesAsync(conn, chatJid, token).ConfigureAwait(false);
                string chatFilter = AddChatJidFilter(cmd, "chat_jid", candidates);
                cmd.CommandText = $"SELECT COUNT(*) FROM messages WHERE device_id = $deviceId{chatFilter};";
            }
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            object? scalar = await cmd.ExecuteScalarAsync(token).ConfigureAwait(false);
            return scalar is long l ? checked((int)l) : 0;
        }, ct));
    }

    public ValueTask<IReadOnlyList<MessageRecord>> GetMessagesAsync(
        string chatJid,
        ulong? beforeTimestamp,
        int limit,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        if (limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be positive.");
        }

        return new(_runner.RunReadAsync<IReadOnlyList<MessageRecord>>(async (conn, token) =>
        {
            var results = new List<MessageRecord>();
            IReadOnlyList<string> candidates = await ResolveChatJidCandidatesAsync(conn, chatJid, token).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            string chatFilter = AddChatJidFilter(cmd, "chat_jid", candidates);
            string beforeFilter = beforeTimestamp.HasValue ? " AND timestamp < $beforeTs" : string.Empty;
            cmd.CommandText = $"""
                SELECT id, chat_jid, sender_jid, from_me, timestamp, type, text, mime_type, direct_path, media_key, file_hash, file_enc_hash,
                       quoted_message_id, quoted_sender_jid, quoted_text, edited_timestamp, is_revoked, file_length, reactions_json, interactive_json, status, is_starred
                FROM messages
                WHERE device_id = $deviceId{chatFilter}{beforeFilter}
                ORDER BY timestamp DESC, id DESC
                LIMIT $limit;
                """;

            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            if (beforeTimestamp.HasValue)
            {
                cmd.Parameters.AddWithValue("$beforeTs", unchecked((long)beforeTimestamp.Value));
            }
            cmd.Parameters.AddWithValue("$limit", limit);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                results.Add(ReadMessageRecord(reader));
            }

            return results;
        }, ct));
    }


    public ValueTask<MessageRecord?> GetMessageByIdAsync(
        string messageId,
        string? chatJid = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(messageId);

        return new(_runner.RunReadAsync<MessageRecord?>(async (conn, token) =>
        {
            using var cmd = conn.CreateCommand();
            string chatFilter = string.Empty;
            if (!string.IsNullOrWhiteSpace(chatJid))
            {
                IReadOnlyList<string> candidates = await ResolveChatJidCandidatesAsync(conn, chatJid, token).ConfigureAwait(false);
                chatFilter = AddChatJidFilter(cmd, "chat_jid", candidates);
            }
            cmd.CommandText = $"""
                SELECT id, chat_jid, sender_jid, from_me, timestamp, type, text, mime_type, direct_path, media_key, file_hash, file_enc_hash,
                       quoted_message_id, quoted_sender_jid, quoted_text, edited_timestamp, is_revoked, file_length, reactions_json, interactive_json, status, is_starred
                FROM messages
                WHERE device_id = $deviceId AND id = $id{chatFilter}
                ORDER BY timestamp DESC
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            cmd.Parameters.AddWithValue("$id", messageId);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            return await reader.ReadAsync(token).ConfigureAwait(false) ? ReadMessageRecord(reader) : null;
        }, ct));
    }

    private static string BuildSenderShortNameSql(string senderJidExpr) => $"""
        COALESCE(
            NULLIF((SELECT CASE
                WHEN NULLIF(co.first_name, '') IS NOT NULL THEN co.first_name
                WHEN NULLIF(co.name, '') IS NOT NULL THEN
                    CASE WHEN instr(trim(co.name), ' ') > 1
                          AND lower(trim(co.name)) NOT LIKE 'dr.%'
                          AND lower(trim(co.name)) NOT LIKE 'mr.%'
                          AND lower(trim(co.name)) NOT LIKE 'mrs.%'
                          AND lower(trim(co.name)) NOT LIKE 'ms.%'
                          AND lower(trim(co.name)) NOT LIKE 'prof.%'
                         THEN substr(trim(co.name), 1, instr(trim(co.name), ' ') - 1)
                         ELSE trim(co.name) END
                ELSE NULL END
                FROM contacts co WHERE co.jid = {senderJidExpr} AND co.device_id = c.device_id LIMIT 1), ''),
            NULLIF((SELECT CASE
                WHEN NULLIF(co2.first_name, '') IS NOT NULL THEN co2.first_name
                WHEN NULLIF(co2.name, '') IS NOT NULL THEN
                    CASE WHEN instr(trim(co2.name), ' ') > 1
                          AND lower(trim(co2.name)) NOT LIKE 'dr.%'
                          AND lower(trim(co2.name)) NOT LIKE 'mr.%'
                          AND lower(trim(co2.name)) NOT LIKE 'mrs.%'
                          AND lower(trim(co2.name)) NOT LIKE 'ms.%'
                          AND lower(trim(co2.name)) NOT LIKE 'prof.%'
                         THEN substr(trim(co2.name), 1, instr(trim(co2.name), ' ') - 1)
                         ELSE trim(co2.name) END
                ELSE NULL END
                FROM lid_pn_mapping lm JOIN contacts co2 ON co2.device_id = c.device_id AND co2.jid = CASE WHEN lm.lid = {senderJidExpr} THEN lm.phone_number ELSE lm.lid END WHERE lm.device_id = c.device_id AND (lm.lid = {senderJidExpr} OR lm.phone_number = {senderJidExpr}) AND NULLIF(co2.name, '') IS NOT NULL LIMIT 1), ''),
            NULLIF((SELECT '~' || co.pushname FROM contacts co WHERE co.jid = {senderJidExpr} AND co.device_id = c.device_id AND NULLIF(co.pushname, '') IS NOT NULL LIMIT 1), ''),
            NULLIF((SELECT '~' || co2.pushname FROM lid_pn_mapping lm JOIN contacts co2 ON co2.device_id = c.device_id AND co2.jid = CASE WHEN lm.lid = {senderJidExpr} THEN lm.phone_number ELSE lm.lid END WHERE lm.device_id = c.device_id AND (lm.lid = {senderJidExpr} OR lm.phone_number = {senderJidExpr}) AND NULLIF(co2.pushname, '') IS NOT NULL LIMIT 1), ''),
            NULLIF((SELECT '+' || substr(lm.phone_number, 1, CASE WHEN instr(lm.phone_number, ':') > 0 THEN instr(lm.phone_number, ':') - 1 ELSE instr(lm.phone_number, '@') - 1 END) FROM lid_pn_mapping lm WHERE lm.device_id = c.device_id AND lm.lid = {senderJidExpr} AND instr(lm.phone_number, '@') > 1 LIMIT 1), ''),
            CASE WHEN {senderJidExpr} LIKE '%@s.whatsapp.net' OR {senderJidExpr} LIKE '%@c.us' THEN '+' || substr({senderJidExpr}, 1, instr({senderJidExpr}, '@') - 1) END
        )
        """;

    public ValueTask<IReadOnlyList<ChatSummary>> GetChatsAsync(
        int limit = 50,
        int offset = 0,
        bool? archived = null,
        CancellationToken ct = default)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be positive.");
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset), "Offset cannot be negative.");

        return new(_runner.RunReadAsync<IReadOnlyList<ChatSummary>>(async (conn, token) =>
        {
            var results = new List<ChatSummary>();
            using var cmd = conn.CreateCommand();
            string archiveFilter = archived.HasValue ? " AND c.archived = $archived" : string.Empty;
            string senderNameSql = BuildSenderShortNameSql("m.sender_jid");
            string reactorNameSql = BuildSenderShortNameSql("c.last_reaction_sender");
            cmd.CommandText = $"""
                SELECT c.id,
                       COALESCE(
                           NULLIF((SELECT g.subject FROM groups g WHERE g.group_jid = c.id AND g.device_id = c.device_id LIMIT 1), ''),
                           NULLIF((SELECT co.name FROM contacts co WHERE co.jid = c.id AND co.device_id = c.device_id LIMIT 1), ''),
                           NULLIF((SELECT co2.name FROM lid_pn_mapping lm JOIN contacts co2 ON co2.device_id = c.device_id AND co2.jid = CASE WHEN lm.lid = c.id THEN lm.phone_number ELSE lm.lid END WHERE lm.device_id = c.device_id AND (lm.lid = c.id OR lm.phone_number = c.id) AND NULLIF(co2.name, '') IS NOT NULL LIMIT 1), ''),
                           CASE WHEN c.name IS NOT NULL AND c.name <> '' AND c.name NOT LIKE '%∙%' THEN c.name END,
                           NULLIF((SELECT co.pushname FROM contacts co WHERE co.jid = c.id AND co.device_id = c.device_id LIMIT 1), ''),
                           NULLIF((SELECT co2.pushname FROM lid_pn_mapping lm JOIN contacts co2 ON co2.device_id = c.device_id AND co2.jid = CASE WHEN lm.lid = c.id THEN lm.phone_number ELSE lm.lid END WHERE lm.device_id = c.device_id AND (lm.lid = c.id OR lm.phone_number = c.id) AND NULLIF(co2.pushname, '') IS NOT NULL LIMIT 1), ''),
                           NULLIF((SELECT d.push_name FROM device d WHERE d.id = c.device_id AND ((CASE WHEN instr(d.lid, ':') > 0 THEN substr(d.lid, 1, instr(d.lid, ':') - 1) || substr(d.lid, instr(d.lid, '@')) ELSE d.lid END) = c.id OR (CASE WHEN instr(d.pn, ':') > 0 THEN substr(d.pn, 1, instr(d.pn, ':') - 1) || substr(d.pn, instr(d.pn, '@')) ELSE d.pn END) = c.id) LIMIT 1), ''),
                           NULLIF((SELECT '+' || substr(lm.phone_number, 1, CASE WHEN instr(lm.phone_number, ':') > 0 THEN instr(lm.phone_number, ':') - 1 ELSE instr(lm.phone_number, '@') - 1 END) FROM lid_pn_mapping lm WHERE lm.device_id = c.device_id AND lm.lid = c.id AND instr(lm.phone_number, '@') > 1 LIMIT 1), '')
                       ) AS display_name,
                       c.unread_count,
                       COALESCE(m.timestamp, CASE WHEN NOT EXISTS (SELECT 1 FROM messages ma WHERE ma.chat_jid = c.id AND ma.device_id = c.device_id) THEN c.last_msg_timestamp ELSE 0 END) AS effective_ts,
                       c.archived, c.pinned,
                       c.mute_end_timestamp, c.draft_text, c.draft_timestamp_ms,
                       m.text, m.type, c.is_favorite,
                       COALESCE(m.from_me, 0), COALESCE(m.is_revoked, 0),
                       COALESCE(
                           NULLIF((SELECT co.first_name FROM contacts co WHERE co.jid = c.id AND co.device_id = c.device_id LIMIT 1), ''),
                           NULLIF((SELECT co2.first_name FROM lid_pn_mapping lm JOIN contacts co2 ON co2.device_id = c.device_id AND co2.jid = CASE WHEN lm.lid = c.id THEN lm.phone_number ELSE lm.lid END WHERE lm.device_id = c.device_id AND (lm.lid = c.id OR lm.phone_number = c.id) AND NULLIF(co2.first_name, '') IS NOT NULL LIMIT 1), '')
                       ) AS first_name,
                       CASE WHEN EXISTS (
                           SELECT 1 FROM contacts co WHERE co.jid = c.id AND co.device_id = c.device_id AND NULLIF(co.name, '') IS NOT NULL
                       ) OR EXISTS (
                           SELECT 1 FROM lid_pn_mapping lm JOIN contacts co2 ON co2.device_id = c.device_id AND co2.jid = CASE WHEN lm.lid = c.id THEN lm.phone_number ELSE lm.lid END WHERE lm.device_id = c.device_id AND (lm.lid = c.id OR lm.phone_number = c.id) AND NULLIF(co2.name, '') IS NOT NULL
                       ) THEN 1 ELSE 0 END AS has_addr_book,
                       (SELECT lm.lid FROM lid_pn_mapping lm WHERE lm.device_id = c.device_id AND lm.phone_number = c.id AND lm.lid LIKE '%@lid' LIMIT 1) AS color_jid,
                       CASE WHEN EXISTS (
                           SELECT 1 FROM device d
                           WHERE d.id = c.device_id
                             AND (
                                 (CASE WHEN instr(d.lid, ':') > 0 THEN substr(d.lid, 1, instr(d.lid, ':') - 1) || substr(d.lid, instr(d.lid, '@')) ELSE d.lid END) = c.id
                                 OR (CASE WHEN instr(d.pn, ':') > 0 THEN substr(d.pn, 1, instr(d.pn, ':') - 1) || substr(d.pn, instr(d.pn, '@')) ELSE d.pn END) = c.id
                             )
                       ) THEN 1 ELSE 0 END AS is_self,
                       COALESCE(m.status, -1) AS last_msg_status,
                       CASE WHEN c.id LIKE '%@g.us' AND COALESCE(m.from_me, 0) = 0 AND NULLIF(m.sender_jid, '') IS NOT NULL
                            THEN {senderNameSql}
                            ELSE NULL END AS last_msg_sender_name,
                       CASE WHEN NULLIF(c.last_reaction_emoji, '') IS NOT NULL
                             AND c.last_reaction_timestamp >= COALESCE(m.timestamp, 0)
                             AND mr.id IS NOT NULL
                             AND COALESCE(mr.is_revoked, 0) = 0
                             AND (c.last_reaction_from_me = 1 OR COALESCE(mr.from_me, 0) = 1)
                            THEN c.last_reaction_emoji
                            ELSE NULL END AS last_reaction_emoji,
                       CASE WHEN NULLIF(c.last_reaction_emoji, '') IS NOT NULL
                             AND c.last_reaction_timestamp >= COALESCE(m.timestamp, 0)
                             AND mr.id IS NOT NULL
                             AND COALESCE(mr.is_revoked, 0) = 0
                             AND COALESCE(c.last_reaction_from_me, 0) = 0
                             AND NULLIF(c.last_reaction_sender, '') IS NOT NULL
                             AND (c.id NOT LIKE '%@g.us' OR COALESCE(mr.from_me, 0) = 1)
                            THEN {reactorNameSql}
                            ELSE NULL END AS last_reaction_sender_name,
                       COALESCE(c.last_reaction_from_me, 0) AS last_reaction_from_me,
                       mr.type AS last_reaction_target_type,
                       mr.text AS last_reaction_target_text,
                       c.unread_mention_count,
                       g.parent_group_jid,
                       COALESCE(
                           NULLIF(pg.subject, ''),
                           NULLIF((SELECT cp.name FROM chats cp WHERE cp.id = g.parent_group_jid AND cp.device_id = c.device_id LIMIT 1), '')
                       ) AS parent_group_name,
                       COALESCE(g.is_parent_group, 0) AS is_parent_group
                FROM chats c
                LEFT JOIN groups g ON g.group_jid = c.id AND g.device_id = c.device_id
                LEFT JOIN groups pg ON pg.group_jid = g.parent_group_jid AND pg.device_id = c.device_id
                LEFT JOIN messages m ON m.chat_jid = c.id AND m.device_id = c.device_id
                  AND m.rowid = (
                      SELECT m2.rowid FROM messages m2
                      WHERE m2.chat_jid = c.id
                        AND m2.device_id = c.device_id
                        AND (
                            m2.type != 6
                            OR m2.is_revoked = 1
                            OR m2.text LIKE '[Voice call%'
                            OR m2.text LIKE '[Video call%'
                        )
                        AND (m2.type != 7 OR NULLIF(m2.text, '') IS NOT NULL)
                      ORDER BY m2.timestamp DESC, m2.id DESC
                      LIMIT 1
                  )
                LEFT JOIN messages mr ON mr.chat_jid = c.id AND mr.device_id = c.device_id AND mr.id = c.last_reaction_msg_id
                WHERE c.device_id = $deviceId{archiveFilter}
                  AND c.id NOT LIKE '%@newsletter'
                  AND c.id <> 'status@broadcast'
                  AND (
                      c.pinned = 1
                      OR NULLIF(c.draft_text, '') IS NOT NULL
                      OR NOT EXISTS (
                          SELECT 1 FROM messages ma
                          WHERE ma.chat_jid = c.id AND ma.device_id = c.device_id
                      )
                      OR EXISTS (
                          SELECT 1 FROM messages mv
                          WHERE mv.chat_jid = c.id
                            AND mv.device_id = c.device_id
                            AND (
                                (
                                    mv.type != 6
                                    OR mv.is_revoked = 1
                                    OR mv.text LIKE '[Voice call%'
                                    OR mv.text LIKE '[Video call%'
                                )
                                AND (mv.type != 7 OR NULLIF(mv.text, '') IS NOT NULL)
                            )
                      )
                  )
                ORDER BY (c.pinned > 0) DESC,
                         c.pinned DESC,
                         MAX(effective_ts, COALESCE(c.draft_timestamp_ms / 1000, 0)) DESC,
                         c.id ASC
                LIMIT $limit OFFSET $offset;
                """;
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            if (archived.HasValue) cmd.Parameters.AddWithValue("$archived", archived.Value ? 1 : 0);
            cmd.Parameters.AddWithValue("$limit", limit);
            cmd.Parameters.AddWithValue("$offset", offset);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                string? lastReactionEmoji = reader.IsDBNull(20) ? null : reader.GetString(20);
                results.Add(new ChatSummary(
                    ChatJid: reader.GetString(0),
                    Name: reader.IsDBNull(1) ? null : reader.GetString(1),
                    UnreadCount: unchecked((uint)Math.Max(0, reader.GetInt64(2))),
                    LastMsgTimestamp: unchecked((ulong)Math.Max(0, reader.GetInt64(3))),
                    Archived: reader.GetInt64(4) != 0,
                    Pinned: reader.GetInt64(5) != 0,
                    MuteEndTimestamp: reader.IsDBNull(6) ? null : reader.GetInt64(6),
                    DraftText: reader.IsDBNull(7) ? null : reader.GetString(7),
                    DraftTimestampMs: reader.IsDBNull(8) ? null : reader.GetInt64(8),
                    LastMessageText: reader.IsDBNull(9) ? null : reader.GetString(9),
                    LastMessageType: reader.IsDBNull(10) ? MessageType.Unknown : (MessageType)reader.GetInt32(10),
                    IsFavorite: reader.GetInt64(11) != 0,
                    LastMessageFromMe: reader.GetInt64(12) != 0,
                    LastMessageIsRevoked: reader.GetInt64(13) != 0,
                    FirstName: reader.IsDBNull(14) ? null : reader.GetString(14),
                    HasAddressBookName: reader.GetInt64(15) != 0,
                    ColorJid: reader.IsDBNull(16) ? null : reader.GetString(16),
                    IsSelfChat: reader.GetInt64(17) != 0,
                    LastMessageStatus: (MessageStatus)reader.GetInt32(18),
                    LastMessageSenderName: reader.IsDBNull(19) ? null : reader.GetString(19),
                    LastReactionEmoji: lastReactionEmoji,
                    LastReactionSenderName: lastReactionEmoji is null || reader.IsDBNull(21) ? null : reader.GetString(21),
                    LastReactionFromMe: lastReactionEmoji is not null && reader.GetInt64(22) != 0,
                    LastReactionTargetType: lastReactionEmoji is null || reader.IsDBNull(23) ? MessageType.Unknown : (MessageType)reader.GetInt32(23),
                    LastReactionTargetText: lastReactionEmoji is null || reader.IsDBNull(24) ? null : reader.GetString(24),
                    PinnedTimestamp: Math.Max(0L, reader.GetInt64(5)),
                    UnreadMentionCount: unchecked((uint)Math.Max(0, reader.GetInt64(25))),
                    ParentGroupJid: reader.IsDBNull(26) ? null : reader.GetString(26),
                    ParentGroupName: reader.IsDBNull(27) ? null : reader.GetString(27),
                    IsParentGroup: !reader.IsDBNull(28) && reader.GetInt64(28) != 0));
            }
            if (results.Count > 0)
            {
                await ResolveMentionsInChatsAsync(conn, results, token).ConfigureAwait(false);
            }
            return results;
        }, ct));
    }


    private static readonly System.Text.RegularExpressions.Regex MentionTokenRegex =
        new(@"@(\d{5,20})\b", System.Text.RegularExpressions.RegexOptions.Compiled);

    private async Task ResolveMentionsInChatsAsync(
        SqliteConnection conn,
        List<ChatSummary> chats,
        CancellationToken ct)
    {
        var mentionedDigits = new HashSet<string>(StringComparer.Ordinal);
        foreach (ChatSummary chat in chats)
        {
            CollectMentionDigits(chat.LastMessageText, mentionedDigits);
            CollectMentionDigits(chat.LastReactionTargetText, mentionedDigits);
        }

        if (mentionedDigits.Count == 0)
        {
            return;
        }

        var resolvedByDigits = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string digits in mentionedDigits)
        {
            string lidJid = $"{digits}@lid";
            string pnJid = $"{digits}@s.whatsapp.net";

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT COALESCE(
                    NULLIF((SELECT NULLIF(trim(co.name), '') FROM contacts co WHERE co.device_id = $deviceId AND co.jid IN ($lidJid, $pnJid) AND NULLIF(trim(co.name), '') IS NOT NULL LIMIT 1), ''),
                    NULLIF((SELECT NULLIF(trim(co2.name), '') FROM lid_pn_mapping lm JOIN contacts co2 ON co2.device_id = $deviceId AND co2.jid = CASE WHEN lm.lid IN ($lidJid, $pnJid) THEN lm.phone_number ELSE lm.lid END WHERE lm.device_id = $deviceId AND (lm.lid IN ($lidJid, $pnJid) OR lm.phone_number IN ($lidJid, $pnJid)) AND NULLIF(trim(co2.name), '') IS NOT NULL LIMIT 1), ''),
                    NULLIF((SELECT NULLIF(trim(co.pushname), '') FROM contacts co WHERE co.device_id = $deviceId AND co.jid IN ($lidJid, $pnJid) AND NULLIF(trim(co.pushname), '') IS NOT NULL LIMIT 1), ''),
                    NULLIF((SELECT NULLIF(trim(co2.pushname), '') FROM lid_pn_mapping lm JOIN contacts co2 ON co2.device_id = $deviceId AND co2.jid = CASE WHEN lm.lid IN ($lidJid, $pnJid) THEN lm.phone_number ELSE lm.lid END WHERE lm.device_id = $deviceId AND (lm.lid IN ($lidJid, $pnJid) OR lm.phone_number IN ($lidJid, $pnJid)) AND NULLIF(trim(co2.pushname), '') IS NOT NULL LIMIT 1), ''),
                    NULLIF((SELECT '+' || substr(lm.phone_number, 1, CASE WHEN instr(lm.phone_number, ':') > 0 THEN instr(lm.phone_number, ':') - 1 ELSE instr(lm.phone_number, '@') - 1 END) FROM lid_pn_mapping lm WHERE lm.device_id = $deviceId AND lm.lid = $lidJid AND instr(lm.phone_number, '@') > 1 LIMIT 1), '')
                );
                """;
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            cmd.Parameters.AddWithValue("$lidJid", lidJid);
            cmd.Parameters.AddWithValue("$pnJid", pnJid);

            object? obj = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (obj is string name && !string.IsNullOrWhiteSpace(name))
            {
                resolvedByDigits[digits] = name;
            }
        }

        if (resolvedByDigits.Count == 0)
        {
            return;
        }

        for (int i = 0; i < chats.Count; i++)
        {
            ChatSummary chat = chats[i];
            string? nextLast = ReplaceMentionDigits(chat.LastMessageText, resolvedByDigits);
            string? nextTarget = ReplaceMentionDigits(chat.LastReactionTargetText, resolvedByDigits);
            if (!ReferenceEquals(nextLast, chat.LastMessageText) || !ReferenceEquals(nextTarget, chat.LastReactionTargetText))
            {
                chats[i] = chat with
                {
                    LastMessageText = nextLast,
                    LastReactionTargetText = nextTarget
                };
            }
        }
    }

    private static void CollectMentionDigits(string? text, HashSet<string> target)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('@', StringComparison.Ordinal))
        {
            return;
        }
        foreach (System.Text.RegularExpressions.Match m in MentionTokenRegex.Matches(text))
        {
            target.Add(m.Groups[1].Value);
        }
    }

    private static string? ReplaceMentionDigits(string? text, Dictionary<string, string> resolvedByDigits)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('@', StringComparison.Ordinal))
        {
            return text;
        }
        return MentionTokenRegex.Replace(text, m =>
            resolvedByDigits.TryGetValue(m.Groups[1].Value, out string? name)
                ? $"@{name}"
                : m.Value);
    }

    public ValueTask<int> GetChatCountAsync(CancellationToken ct = default)
    {
        return new(_runner.RunReadAsync<int>(async (conn, token) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM chats WHERE device_id = $deviceId AND id NOT LIKE '%@newsletter' AND id <> 'status@broadcast';";
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(token).ConfigureAwait(false));
        }, ct));
    }

    public ValueTask<IReadOnlyList<MessageRecord>> SearchMessagesAsync(
        string query,
        string? chatJid = null,
        int limit = 50,
        CancellationToken ct = default)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be positive.");
        string matchExpr = BuildFtsMatchExpression(query);
        if (string.IsNullOrEmpty(matchExpr))
        {
            return new(Array.Empty<MessageRecord>());
        }

        return new(_runner.RunReadAsync<IReadOnlyList<MessageRecord>>(async (conn, token) =>
        {
            var results = new List<MessageRecord>();
            using var cmd = conn.CreateCommand();
            string chatFilter = string.Empty;
            if (!string.IsNullOrEmpty(chatJid))
            {
                IReadOnlyList<string> candidates = await ResolveChatJidCandidatesAsync(conn, chatJid, token).ConfigureAwait(false);
                chatFilter = AddChatJidFilter(cmd, "m.chat_jid", candidates);
            }
            cmd.CommandText = $"""
                SELECT m.id, m.chat_jid, m.sender_jid, m.from_me, m.timestamp, m.type, m.text, m.mime_type,
                       m.direct_path, m.media_key, m.file_hash, m.file_enc_hash,
                       m.quoted_message_id, m.quoted_sender_jid, m.quoted_text, m.edited_timestamp,
                       m.is_revoked, m.file_length, m.reactions_json, m.interactive_json, m.status, m.is_starred
                FROM messages_fts f
                JOIN messages m ON m.rowid = f.rowid
                WHERE m.device_id = $deviceId AND messages_fts MATCH $match{chatFilter}
                ORDER BY m.timestamp DESC, m.id DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            cmd.Parameters.AddWithValue("$match", matchExpr);
            cmd.Parameters.AddWithValue("$limit", limit);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                results.Add(ReadMessageRecord(reader));
            }
            return results;
        }, ct));
    }

    public ValueTask<ContactRecord?> GetContactAsync(string contactJid, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(contactJid);
        return new(_runner.RunReadAsync<ContactRecord?>(async (conn, token) =>
        {
            IReadOnlyList<string> candidates = await ResolveChatJidCandidatesAsync(conn, contactJid, token).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            string jidFilter = AddChatJidFilter(cmd, "jid", candidates);
            cmd.CommandText = $"""
                SELECT jid, name, pushname, phone_number, is_address_book, first_name
                FROM contacts
                WHERE device_id = $deviceId{jidFilter}
                ORDER BY is_address_book DESC, CASE WHEN NULLIF(name, '') IS NOT NULL THEN 0 ELSE 1 END
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false))
            {
                return null;
            }

            return new ContactRecord(
                Jid: reader.GetString(0),
                Name: reader.IsDBNull(1) ? null : reader.GetString(1),
                Pushname: reader.IsDBNull(2) ? null : reader.GetString(2),
                PhoneNumber: reader.IsDBNull(3) ? null : reader.GetString(3),
                IsAddressBookContact: reader.GetInt64(4) != 0,
                FirstName: reader.IsDBNull(5) ? null : reader.GetString(5));
        }, ct));
    }

    public ValueTask<IReadOnlyList<ContactRecord>> SearchContactsAsync(
        string query,
        int limit = 50,
        CancellationToken ct = default)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be positive.");
        string pattern = string.IsNullOrWhiteSpace(query) ? "%" : $"%{query.Trim()}%";

        return new(_runner.RunReadAsync<IReadOnlyList<ContactRecord>>(async (conn, token) =>
        {
            var results = new List<ContactRecord>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT jid, name, pushname, phone_number, is_address_book, first_name
                FROM contacts
                WHERE device_id = $deviceId
                  AND (jid LIKE $pattern OR name LIKE $pattern OR pushname LIKE $pattern OR phone_number LIKE $pattern)
                ORDER BY is_address_book DESC, COALESCE(NULLIF(name, ''), NULLIF(pushname, ''), jid) ASC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            cmd.Parameters.AddWithValue("$pattern", pattern);
            cmd.Parameters.AddWithValue("$limit", limit);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                results.Add(new ContactRecord(
                    Jid: reader.GetString(0),
                    Name: reader.IsDBNull(1) ? null : reader.GetString(1),
                    Pushname: reader.IsDBNull(2) ? null : reader.GetString(2),
                    PhoneNumber: reader.IsDBNull(3) ? null : reader.GetString(3),
                    IsAddressBookContact: reader.GetInt64(4) != 0,
                    FirstName: reader.IsDBNull(5) ? null : reader.GetString(5)));
            }
            return results;
        }, ct));
    }


    public ValueTask UpsertContactAsync(ContactRecord contact, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(contact);
        ArgumentException.ThrowIfNullOrEmpty(contact.Jid);

        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO contacts (jid, device_id, name, first_name, pushname, phone_number, is_address_book, updated_at)
                VALUES ($jid, $deviceId, $name, $firstName, $pushname, $phoneNumber, $isAddressBook, $updatedAt)
                ON CONFLICT(jid, device_id) DO UPDATE SET
                    name = CASE WHEN COALESCE(excluded.name, '') <> '' THEN excluded.name ELSE contacts.name END,
                    first_name = CASE WHEN COALESCE(excluded.first_name, '') <> '' THEN excluded.first_name ELSE contacts.first_name END,
                    pushname = CASE WHEN COALESCE(excluded.pushname, '') <> '' THEN excluded.pushname ELSE contacts.pushname END,
                    phone_number = CASE WHEN COALESCE(excluded.phone_number, '') <> '' THEN excluded.phone_number ELSE contacts.phone_number END,
                    is_address_book = MAX(contacts.is_address_book, excluded.is_address_book),
                    updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$jid", contact.Jid);
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            cmd.Parameters.AddWithValue("$name", (object?)contact.Name ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$firstName", (object?)contact.FirstName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pushname", (object?)contact.Pushname ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$phoneNumber", (object?)contact.PhoneNumber ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$isAddressBook", contact.IsAddressBookContact ? 1 : 0);
            cmd.Parameters.AddWithValue("$updatedAt", now);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct));
    }

    public ValueTask RemoveContactAsync(string contactJid, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(contactJid);

        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE contacts
                SET name = NULL,
                    first_name = NULL,
                    is_address_book = 0,
                    updated_at = $updatedAt
                WHERE device_id = $deviceId AND jid = $jid;
                """;
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            cmd.Parameters.AddWithValue("$jid", contactJid);
            cmd.Parameters.AddWithValue("$updatedAt", now);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct));
    }

    public ValueTask UpdateChatStateAsync(
        string chatJid,
        bool? pinned = null,
        bool? archived = null,
        long? muteEndTimestamp = null,
        bool clearMute = false,
        CancellationToken ct = default) =>
        UpdateChatStateAsync(chatJid, pinned, archived, muteEndTimestamp, clearMute, pinTimestamp: null, ct);

    public ValueTask UpdateChatStateAsync(
        string chatJid,
        bool? pinned,
        bool? archived,
        long? muteEndTimestamp,
        bool clearMute,
        long? pinTimestamp,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);

        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long normalizedPinTs = pinTimestamp is long pt && pt > 0
                ? (pt > 10_000_000_000L ? pt / 1000L : pt)
                : now;
            IReadOnlyList<string> candidates = await ResolveChatJidCandidatesAsync(conn, chatJid, token).ConfigureAwait(false);
            string targetChatJid = await ResolveTargetChatJidAsync(conn, chatJid, token).ConfigureAwait(false);
            var updateJids = new HashSet<string>(candidates, StringComparer.Ordinal) { targetChatJid };

            foreach (string jid in updateJids)
            {
                using var updCmd = conn.CreateCommand();
                updCmd.CommandText = """
                    UPDATE chats
                    SET pinned = CASE WHEN $hasPinned = 1 THEN COALESCE($pinned, 0) ELSE pinned END,
                        archived = CASE WHEN $hasArchived = 1 THEN COALESCE($archived, 0) ELSE archived END,
                        mute_end_timestamp = CASE WHEN $hasMute = 1 THEN $muteEnd ELSE mute_end_timestamp END,
                        updated_at = $now
                    WHERE device_id = $deviceId AND id = $chatJid;
                    """;
                updCmd.Parameters.AddWithValue("$chatJid", jid);
                updCmd.Parameters.AddWithValue("$deviceId", _deviceId);
                updCmd.Parameters.AddWithValue("$hasPinned", pinned.HasValue ? 1 : 0);
                updCmd.Parameters.AddWithValue("$pinned", pinned.HasValue ? (pinned.Value ? normalizedPinTs : 0L) : DBNull.Value);
                updCmd.Parameters.AddWithValue("$hasArchived", archived.HasValue ? 1 : 0);
                updCmd.Parameters.AddWithValue("$archived", archived.HasValue ? (archived.Value ? 1 : 0) : DBNull.Value);
                updCmd.Parameters.AddWithValue("$hasMute", (clearMute || muteEndTimestamp.HasValue) ? 1 : 0);
                updCmd.Parameters.AddWithValue("$muteEnd", clearMute || !muteEndTimestamp.HasValue ? DBNull.Value : muteEndTimestamp.Value);
                updCmd.Parameters.AddWithValue("$now", now);
                int rows = await updCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                if (rows == 0 && string.Equals(jid, targetChatJid, StringComparison.Ordinal))
                {
                    using var insCmd = conn.CreateCommand();
                    insCmd.CommandText = """
                        INSERT OR IGNORE INTO chats (id, device_id, name, unread_count, last_msg_timestamp, archived, updated_at, pinned, mute_end_timestamp)
                        VALUES ($chatJid, $deviceId, NULL, 0, 0, COALESCE($archived, 0), $now, COALESCE($pinned, 0), $muteEnd);
                        """;
                    insCmd.Parameters.AddWithValue("$chatJid", targetChatJid);
                    insCmd.Parameters.AddWithValue("$deviceId", _deviceId);
                    insCmd.Parameters.AddWithValue("$pinned", pinned.HasValue ? (pinned.Value ? normalizedPinTs : 0L) : DBNull.Value);
                    insCmd.Parameters.AddWithValue("$archived", archived.HasValue ? (archived.Value ? 1 : 0) : DBNull.Value);
                    insCmd.Parameters.AddWithValue("$muteEnd", clearMute || !muteEndTimestamp.HasValue ? DBNull.Value : muteEndTimestamp.Value);
                    insCmd.Parameters.AddWithValue("$now", now);
                    await insCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            }
        }, ct));
    }

    public ValueTask UpsertGroupAsync(GroupMetadataRecord group, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentException.ThrowIfNullOrEmpty(group.Id);

        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string normalizedId = GroupRegistry.NormalizeGroupId(group.Id);
            string? normalizedParent = !string.IsNullOrWhiteSpace(group.ParentGroupJid)
                ? GroupRegistry.NormalizeGroupId(group.ParentGroupJid)
                : null;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO groups (group_jid, device_id, subject, owner_jid, creation, description, parent_group_jid, is_parent_group, updated_at)
                VALUES ($jid, $deviceId, $subject, $owner, $creation, $desc, $parentGroupJid, $isParentGroup, $now)
                ON CONFLICT(group_jid, device_id) DO UPDATE SET
                    subject = CASE WHEN COALESCE(excluded.subject, '') <> '' THEN excluded.subject ELSE groups.subject END,
                    owner_jid = COALESCE(excluded.owner_jid, groups.owner_jid),
                    creation = CASE WHEN excluded.creation > 0 THEN excluded.creation ELSE groups.creation END,
                    description = COALESCE(excluded.description, groups.description),
                    parent_group_jid = COALESCE(NULLIF(excluded.parent_group_jid, ''), groups.parent_group_jid),
                    is_parent_group = MAX(groups.is_parent_group, excluded.is_parent_group),
                    updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$jid", normalizedId);
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            cmd.Parameters.AddWithValue("$subject", group.Subject ?? string.Empty);
            cmd.Parameters.AddWithValue("$owner", (object?)group.Owner ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$creation", unchecked((long)group.Creation));
            cmd.Parameters.AddWithValue("$desc", (object?)group.Description ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$parentGroupJid", (object?)normalizedParent ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$isParentGroup", group.IsParentGroup ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct));
    }

    public ValueTask<GroupMetadataRecord?> GetGroupAsync(string groupJid, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(groupJid);
        string normalizedId = GroupRegistry.NormalizeGroupId(groupJid);

        return new(_runner.RunReadAsync<GroupMetadataRecord?>(async (conn, token) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT group_jid, subject, owner_jid, creation, description, parent_group_jid, is_parent_group
                FROM groups
                WHERE device_id = $deviceId AND group_jid = $jid;
                """;
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            cmd.Parameters.AddWithValue("$jid", normalizedId);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false))
            {
                return null;
            }
            return new GroupMetadataRecord(
                Id: reader.GetString(0),
                Subject: reader.GetString(1),
                Owner: reader.IsDBNull(2) ? null : reader.GetString(2),
                Creation: unchecked((ulong)Math.Max(0, reader.GetInt64(3))),
                Description: reader.IsDBNull(4) ? null : reader.GetString(4),
                ParentGroupJid: reader.IsDBNull(5) ? null : reader.GetString(5),
                IsParentGroup: !reader.IsDBNull(6) && reader.GetInt64(6) != 0);
        }, ct));
    }

    public ValueTask<IReadOnlyList<GroupMetadataRecord>> GetGroupsAsync(CancellationToken ct = default)
    {
        return new(_runner.RunReadAsync<IReadOnlyList<GroupMetadataRecord>>(async (conn, token) =>
        {
            var results = new List<GroupMetadataRecord>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT group_jid, subject, owner_jid, creation, description, parent_group_jid, is_parent_group
                FROM groups
                WHERE device_id = $deviceId
                ORDER BY subject ASC, group_jid ASC;
                """;
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                results.Add(new GroupMetadataRecord(
                    Id: reader.GetString(0),
                    Subject: reader.GetString(1),
                    Owner: reader.IsDBNull(2) ? null : reader.GetString(2),
                    Creation: unchecked((ulong)Math.Max(0, reader.GetInt64(3))),
                    Description: reader.IsDBNull(4) ? null : reader.GetString(4),
                    ParentGroupJid: reader.IsDBNull(5) ? null : reader.GetString(5),
                    IsParentGroup: !reader.IsDBNull(6) && reader.GetInt64(6) != 0));
            }
            return results;
        }, ct));
    }


    public ValueTask SaveDraftAsync(string chatJid, string? draftText, long timestampMs, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string targetChatJid = await ResolveTargetChatJidAsync(conn, chatJid, token).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO chats (id, device_id, name, unread_count, last_msg_timestamp, archived, updated_at, draft_text, draft_timestamp_ms)
                VALUES ($chatJid, $deviceId, NULL, 0, 0, 0, $now, $draftText, $draftTs)
                ON CONFLICT(id, device_id) DO UPDATE SET
                    draft_text = excluded.draft_text,
                    draft_timestamp_ms = excluded.draft_timestamp_ms,
                    updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$chatJid", targetChatJid);
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$draftText", (object?)draftText ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$draftTs", string.IsNullOrEmpty(draftText) ? DBNull.Value : timestampMs);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct));
    }

    public ValueTask ApplyMessageEditAsync(string chatJid, string messageId, string? newText, long editedTimestampSeconds, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        ArgumentException.ThrowIfNullOrEmpty(messageId);
        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            string targetChatJid = await ResolveTargetChatJidAsync(conn, chatJid, token).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE messages
                SET text = $newText,
                    edited_timestamp = $editedTs,
                    type = CASE WHEN type = 6 AND $newText IS NOT NULL THEN 0 ELSE type END
                WHERE device_id = $deviceId AND (chat_jid = $chatJid OR chat_jid = $origJid) AND id = $id;
                """;
            cmd.Parameters.AddWithValue("$newText", (object?)newText ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$editedTs", editedTimestampSeconds);
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            cmd.Parameters.AddWithValue("$chatJid", targetChatJid);
            cmd.Parameters.AddWithValue("$origJid", chatJid);
            cmd.Parameters.AddWithValue("$id", messageId);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct));
    }

    public ValueTask MarkMessageRevokedAsync(string chatJid, string messageId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        ArgumentException.ThrowIfNullOrEmpty(messageId);
        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            string targetChatJid = await ResolveTargetChatJidAsync(conn, chatJid, token).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE messages
                SET is_revoked = 1,
                    text = NULL
                WHERE device_id = $deviceId AND (chat_jid = $chatJid OR chat_jid = $origJid) AND id = $id;
                """;
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            cmd.Parameters.AddWithValue("$chatJid", targetChatJid);
            cmd.Parameters.AddWithValue("$origJid", chatJid);
            cmd.Parameters.AddWithValue("$id", messageId);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct));
    }

    public ValueTask UpsertMessageReactionAsync(string chatJid, string messageId, string senderJid, string emoji, CancellationToken ct = default)
        => UpsertMessageReactionCoreAsync(chatJid, messageId, senderJid, emoji, fromMe: false, timestampSeconds: 0, trackChatReaction: false, ct);

    public ValueTask UpsertMessageReactionAsync(string chatJid, string messageId, string senderJid, string emoji, bool fromMe, long timestampSeconds, CancellationToken ct = default)
        => UpsertMessageReactionCoreAsync(chatJid, messageId, senderJid, emoji, fromMe, timestampSeconds, trackChatReaction: true, ct);

    private ValueTask UpsertMessageReactionCoreAsync(
        string chatJid,
        string messageId,
        string senderJid,
        string emoji,
        bool fromMe,
        long timestampSeconds,
        bool trackChatReaction,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        ArgumentException.ThrowIfNullOrEmpty(messageId);
        ArgumentException.ThrowIfNullOrEmpty(senderJid);
        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            string targetChatJid = await ResolveTargetChatJidAsync(conn, chatJid, token).ConfigureAwait(false);
            string? existingJson = null;
            string matchedChatJid = targetChatJid;
            bool targetExists = false;
            bool targetFromMe = false;
            using (var readCmd = conn.CreateCommand())
            {
                readCmd.CommandText = "SELECT chat_jid, reactions_json, from_me FROM messages WHERE device_id = $deviceId AND (chat_jid = $chatJid OR chat_jid = $origJid) AND id = $id LIMIT 1;";
                readCmd.Parameters.AddWithValue("$deviceId", _deviceId);
                readCmd.Parameters.AddWithValue("$chatJid", targetChatJid);
                readCmd.Parameters.AddWithValue("$origJid", chatJid);
                readCmd.Parameters.AddWithValue("$id", messageId);
                using var reader = await readCmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                if (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    targetExists = true;
                    matchedChatJid = reader.GetString(0);
                    existingJson = reader.IsDBNull(1) ? null : reader.GetString(1);
                    targetFromMe = reader.GetInt64(2) != 0;
                }
            }

            Dictionary<string, string> reactions = string.IsNullOrEmpty(existingJson)
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : (System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(existingJson)
                    ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

            if (string.IsNullOrEmpty(emoji))
            {
                reactions.Remove(senderJid);
            }
            else
            {
                reactions[senderJid] = emoji;
            }

            string? updatedJson = reactions.Count == 0
                ? null
                : System.Text.Json.JsonSerializer.Serialize(reactions, new System.Text.Json.JsonSerializerOptions
                {
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });
            using (var updCmd = conn.CreateCommand())
            {
                updCmd.CommandText = "UPDATE messages SET reactions_json = $json WHERE device_id = $deviceId AND chat_jid = $chatJid AND id = $id;";
                updCmd.Parameters.AddWithValue("$json", (object?)updatedJson ?? DBNull.Value);
                updCmd.Parameters.AddWithValue("$deviceId", _deviceId);
                updCmd.Parameters.AddWithValue("$chatJid", matchedChatJid);
                updCmd.Parameters.AddWithValue("$id", messageId);
                await updCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            if (!trackChatReaction)
            {
                return;
            }

            if (string.IsNullOrEmpty(emoji))
            {
                using var clearChatCmd = conn.CreateCommand();
                clearChatCmd.CommandText = """
                    UPDATE chats
                    SET last_reaction_msg_id = NULL,
                        last_reaction_sender = NULL,
                        last_reaction_from_me = 0,
                        last_reaction_emoji = NULL,
                        last_reaction_timestamp = 0
                    WHERE device_id = $deviceId
                      AND id = $chatJid
                      AND last_reaction_msg_id = $msgId
                      AND (last_reaction_sender = $sender OR ($fromMe = 1 AND last_reaction_from_me = 1));
                    """;
                clearChatCmd.Parameters.AddWithValue("$deviceId", _deviceId);
                clearChatCmd.Parameters.AddWithValue("$chatJid", matchedChatJid);
                clearChatCmd.Parameters.AddWithValue("$msgId", messageId);
                clearChatCmd.Parameters.AddWithValue("$sender", senderJid);
                clearChatCmd.Parameters.AddWithValue("$fromMe", fromMe ? 1 : 0);
                await clearChatCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            else if (targetExists
                && (fromMe || targetFromMe))
            {
                using var setChatCmd = conn.CreateCommand();
                setChatCmd.CommandText = """
                    UPDATE chats
                    SET last_reaction_msg_id = $msgId,
                        last_reaction_sender = $sender,
                        last_reaction_from_me = $fromMe,
                        last_reaction_emoji = $emoji,
                        last_reaction_timestamp = $ts
                    WHERE device_id = $deviceId
                      AND id = $chatJid
                      AND COALESCE(last_reaction_timestamp, 0) <= $ts;
                    """;
                setChatCmd.Parameters.AddWithValue("$msgId", messageId);
                setChatCmd.Parameters.AddWithValue("$sender", senderJid);
                setChatCmd.Parameters.AddWithValue("$fromMe", fromMe ? 1 : 0);
                setChatCmd.Parameters.AddWithValue("$emoji", emoji);
                setChatCmd.Parameters.AddWithValue("$ts", timestampSeconds);
                setChatCmd.Parameters.AddWithValue("$deviceId", _deviceId);
                setChatCmd.Parameters.AddWithValue("$chatJid", matchedChatJid);
                await setChatCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct));
    }

    public ValueTask DeleteChatAsync(string chatJid, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            IReadOnlyList<string> candidates = await ResolveChatJidCandidatesAsync(conn, chatJid, token).ConfigureAwait(false);
            foreach (string candidate in candidates)
            {
                await DeleteRowsForChatAsync(conn, "messages", "chat_jid", candidate, token).ConfigureAwait(false);
                await DeleteRowsForChatAsync(conn, "active_message_ranges", "chat_jid", candidate, token).ConfigureAwait(false);
                await DeleteRowsForChatAsync(conn, "label_chats", "chat_jid", candidate, token).ConfigureAwait(false);
                await DeleteRowsForChatAsync(conn, "chats", "id", candidate, token).ConfigureAwait(false);
            }
        }, ct));
    }

    public ValueTask ClearChatMessagesAsync(string chatJid, bool preserveStarred = true, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            IReadOnlyList<string> candidates = await ResolveChatJidCandidatesAsync(conn, chatJid, token).ConfigureAwait(false);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (string candidate in candidates)
            {
                using (var msgCmd = conn.CreateCommand())
                {
                    msgCmd.CommandText = preserveStarred
                        ? "DELETE FROM messages WHERE device_id = $deviceId AND chat_jid = $chatJid AND is_starred = 0;"
                        : "DELETE FROM messages WHERE device_id = $deviceId AND chat_jid = $chatJid;";
                    msgCmd.Parameters.AddWithValue("$deviceId", _deviceId);
                    msgCmd.Parameters.AddWithValue("$chatJid", candidate);
                    await msgCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
                await DeleteRowsForChatAsync(conn, "active_message_ranges", "chat_jid", candidate, token).ConfigureAwait(false);

                using var chatCmd = conn.CreateCommand();
                chatCmd.CommandText = "UPDATE chats SET unread_count = 0, updated_at = $now WHERE device_id = $deviceId AND id = $chatJid;";
                chatCmd.Parameters.AddWithValue("$deviceId", _deviceId);
                chatCmd.Parameters.AddWithValue("$chatJid", candidate);
                chatCmd.Parameters.AddWithValue("$now", now);
                await chatCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct));
    }

    public ValueTask UpdateChatReadStateAsync(string chatJid, bool read, CancellationToken ct = default) =>
        UpdateChatReadStateAsync(chatJid, read, readTimestampSeconds: null, ct);

    public ValueTask UpdateChatReadStateAsync(string chatJid, bool read, long? readTimestampSeconds, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string targetChatJid = await ResolveTargetChatJidAsync(conn, chatJid, token).ConfigureAwait(false);
            long normalizedReadTs = readTimestampSeconds is long ts && ts > 0
                ? (ts > 10_000_000_000L ? ts / 1000L : ts)
                : 0L;

            if (read && normalizedReadTs > 0)
            {
                using var rangeCmd = conn.CreateCommand();
                rangeCmd.CommandText = """
                    INSERT INTO active_message_ranges (chat_jid, action, device_id, min_timestamp, max_timestamp)
                    VALUES ($chatJid, 'read', $deviceId, 0, $readTs)
                    ON CONFLICT(chat_jid, action, device_id) DO UPDATE SET
                        max_timestamp = MAX(active_message_ranges.max_timestamp, excluded.max_timestamp);
                    """;
                rangeCmd.Parameters.AddWithValue("$chatJid", targetChatJid);
                rangeCmd.Parameters.AddWithValue("$deviceId", _deviceId);
                rangeCmd.Parameters.AddWithValue("$readTs", normalizedReadTs);
                await rangeCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            else if (!read)
            {
                using var clearRangeCmd = conn.CreateCommand();
                clearRangeCmd.CommandText = """
                    DELETE FROM active_message_ranges
                    WHERE device_id = $deviceId AND action = 'read' AND (chat_jid = $chatJid OR chat_jid = $origJid);
                    """;
                clearRangeCmd.Parameters.AddWithValue("$deviceId", _deviceId);
                clearRangeCmd.Parameters.AddWithValue("$chatJid", targetChatJid);
                clearRangeCmd.Parameters.AddWithValue("$origJid", chatJid);
                await clearRangeCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            using var cmd = conn.CreateCommand();
            if (read)
            {
                cmd.CommandText = normalizedReadTs > 0
                    ? """
                      UPDATE chats SET
                          unread_count = CASE
                              WHEN last_msg_timestamp <= $readTs THEN 0
                              ELSE MIN(unread_count, (
                                  SELECT COUNT(*) FROM messages m
                                  WHERE m.device_id = $deviceId AND m.chat_jid = chats.id AND m.from_me = 0 AND m.timestamp > $readTs
                              ))
                          END,
                          unread_mention_count = CASE
                              WHEN last_msg_timestamp <= $readTs THEN 0
                              ELSE unread_mention_count
                          END,
                          updated_at = $now
                      WHERE device_id = $deviceId AND (id = $chatJid OR id = $origJid);
                      """
                    : """
                      UPDATE chats SET unread_count = 0, unread_mention_count = 0, updated_at = $now
                      WHERE device_id = $deviceId AND (id = $chatJid OR id = $origJid);
                      """;
                if (normalizedReadTs > 0)
                {
                    cmd.Parameters.AddWithValue("$readTs", normalizedReadTs);
                }
            }
            else
            {
                cmd.CommandText = """
                  INSERT INTO chats (id, device_id, name, unread_count, last_msg_timestamp, archived, updated_at)
                  VALUES ($chatJid, $deviceId, NULL, 1, 0, 0, $now)
                  ON CONFLICT(id, device_id) DO UPDATE SET
                      unread_count = MAX(chats.unread_count, 1),
                      updated_at = excluded.updated_at;
                  """;
            }
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            cmd.Parameters.AddWithValue("$chatJid", targetChatJid);
            cmd.Parameters.AddWithValue("$origJid", chatJid);
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct));
    }

    public ValueTask UpdateMessageStatusAsync(
        string chatJid,
        IReadOnlyList<string> messageIds,
        MessageStatus status,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        ArgumentNullException.ThrowIfNull(messageIds);
        if (messageIds.Count == 0)
        {
            return ValueTask.CompletedTask;
        }

        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            string targetChatJid = await ResolveTargetChatJidAsync(conn, chatJid, token).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE messages
                SET status = CASE WHEN $status = 0 THEN 0 ELSE MAX(status, $status) END
                WHERE device_id = $deviceId AND (chat_jid = $chatJid OR chat_jid = $origJid) AND id = $id AND from_me = 1;
                """;
            cmd.Parameters.AddWithValue("$status", (int)status);
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            cmd.Parameters.AddWithValue("$chatJid", targetChatJid);
            cmd.Parameters.AddWithValue("$origJid", chatJid);
            SqliteParameter idParam = cmd.Parameters.Add("$id", SqliteType.Text);

            foreach (string id in messageIds)
            {
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }
                idParam.Value = id;
                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct));
    }

    public ValueTask DeleteMessageAsync(string chatJid, string messageId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        ArgumentException.ThrowIfNullOrEmpty(messageId);
        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            IReadOnlyList<string> candidates = await ResolveChatJidCandidatesAsync(conn, chatJid, token).ConfigureAwait(false);
            foreach (string candidate in candidates)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM messages WHERE device_id = $deviceId AND chat_jid = $chatJid AND id = $id;";
                cmd.Parameters.AddWithValue("$deviceId", _deviceId);
                cmd.Parameters.AddWithValue("$chatJid", candidate);
                cmd.Parameters.AddWithValue("$id", messageId);
                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct));
    }

    public ValueTask SetMessageStarredAsync(string chatJid, string messageId, bool starred, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        ArgumentException.ThrowIfNullOrEmpty(messageId);
        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            string targetChatJid = await ResolveTargetChatJidAsync(conn, chatJid, token).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE messages SET is_starred = $starred WHERE device_id = $deviceId AND (chat_jid = $chatJid OR chat_jid = $origJid) AND id = $id;";
            cmd.Parameters.AddWithValue("$starred", starred ? 1 : 0);
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            cmd.Parameters.AddWithValue("$chatJid", targetChatJid);
            cmd.Parameters.AddWithValue("$origJid", chatJid);
            cmd.Parameters.AddWithValue("$id", messageId);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct));
    }

    public ValueTask<IReadOnlyList<MessageRecord>> GetStarredMessagesAsync(int limit = 100, CancellationToken ct = default)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be positive.");

        return new(_runner.RunReadAsync<IReadOnlyList<MessageRecord>>(async (conn, token) =>
        {
            var results = new List<MessageRecord>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, chat_jid, sender_jid, from_me, timestamp, type, text, mime_type, direct_path, media_key, file_hash, file_enc_hash,
                       quoted_message_id, quoted_sender_jid, quoted_text, edited_timestamp, is_revoked, file_length, reactions_json, interactive_json, status, is_starred
                FROM messages
                WHERE device_id = $deviceId AND is_starred = 1
                ORDER BY timestamp DESC, id DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            cmd.Parameters.AddWithValue("$limit", limit);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                results.Add(ReadMessageRecord(reader));
            }
            return results;
        }, ct));
    }


    public ValueTask SetFavoriteChatsAsync(IReadOnlyList<string> chatJids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(chatJids);
        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using (var resetCmd = conn.CreateCommand())
            {
                resetCmd.CommandText = "UPDATE chats SET is_favorite = 0 WHERE device_id = $deviceId AND is_favorite <> 0;";
                resetCmd.Parameters.AddWithValue("$deviceId", _deviceId);
                await resetCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            using var favCmd = conn.CreateCommand();
            favCmd.CommandText = """
                INSERT INTO chats (id, device_id, name, unread_count, last_msg_timestamp, archived, updated_at, is_favorite)
                VALUES ($chatJid, $deviceId, NULL, 0, 0, 0, $now, 1)
                ON CONFLICT(id, device_id) DO UPDATE SET
                    is_favorite = 1,
                    updated_at = excluded.updated_at;
                """;
            SqliteParameter jidParam = favCmd.Parameters.Add("$chatJid", SqliteType.Text);
            favCmd.Parameters.AddWithValue("$deviceId", _deviceId);
            favCmd.Parameters.AddWithValue("$now", now);

            foreach (string chatJid in chatJids.Where(static s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal))
            {
                string targetChatJid = await ResolveTargetChatJidAsync(conn, chatJid, token).ConfigureAwait(false);
                jidParam.Value = targetChatJid;
                await favCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct));
    }

    public ValueTask UpsertLabelAsync(LabelRecord label, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentException.ThrowIfNullOrEmpty(label.LabelId);
        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    INSERT INTO labels (label_id, device_id, name, color, predefined_id, order_index, deleted, is_active, type, updated_at)
                    VALUES ($id, $deviceId, $name, $color, $predef, $ord, $deleted, $isActive, $type, $now)
                    ON CONFLICT(label_id, device_id) DO UPDATE SET
                        name = CASE WHEN excluded.name <> '' THEN excluded.name ELSE labels.name END,
                        color = excluded.color,
                        predefined_id = COALESCE(excluded.predefined_id, labels.predefined_id),
                        order_index = COALESCE(excluded.order_index, labels.order_index),
                        deleted = excluded.deleted,
                        is_active = excluded.is_active,
                        type = COALESCE(excluded.type, labels.type),
                        updated_at = excluded.updated_at;
                    """;
                cmd.Parameters.AddWithValue("$id", label.LabelId);
                cmd.Parameters.AddWithValue("$deviceId", _deviceId);
                cmd.Parameters.AddWithValue("$name", label.Name ?? string.Empty);
                cmd.Parameters.AddWithValue("$color", label.Color);
                cmd.Parameters.AddWithValue("$predef", (object?)label.PredefinedId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$ord", (object?)label.OrderIndex ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$deleted", label.Deleted ? 1 : 0);
                cmd.Parameters.AddWithValue("$isActive", label.IsActive ? 1 : 0);
                cmd.Parameters.AddWithValue("$type", (object?)label.Type ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$now", now);
                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            if (label.Deleted)
            {
                using var cleanupCmd = conn.CreateCommand();
                cleanupCmd.CommandText = "DELETE FROM label_chats WHERE device_id = $deviceId AND label_id = $id;";
                cleanupCmd.Parameters.AddWithValue("$deviceId", _deviceId);
                cleanupCmd.Parameters.AddWithValue("$id", label.LabelId);
                await cleanupCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct));
    }

    public ValueTask SetChatLabelAsync(string labelId, string chatJid, bool labeled, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(labelId);
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            if (labeled)
            {
                string targetChatJid = await ResolveTargetChatJidAsync(conn, chatJid, token).ConfigureAwait(false);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO label_chats (label_id, chat_jid, device_id, updated_at)
                    VALUES ($labelId, $chatJid, $deviceId, $now)
                    ON CONFLICT(label_id, chat_jid, device_id) DO UPDATE SET updated_at = excluded.updated_at;
                    """;
                cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                cmd.Parameters.AddWithValue("$deviceId", _deviceId);
                cmd.Parameters.AddWithValue("$labelId", labelId);
                cmd.Parameters.AddWithValue("$chatJid", targetChatJid);
                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            else
            {
                IReadOnlyList<string> candidates = await ResolveChatJidCandidatesAsync(conn, chatJid, token).ConfigureAwait(false);
                using var cmd = conn.CreateCommand();
                string chatFilter = AddChatJidFilter(cmd, "chat_jid", candidates);
                cmd.CommandText = $"DELETE FROM label_chats WHERE device_id = $deviceId AND label_id = $labelId{chatFilter};";
                cmd.Parameters.AddWithValue("$deviceId", _deviceId);
                cmd.Parameters.AddWithValue("$labelId", labelId);
                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct));
    }

    public ValueTask ReorderLabelsAsync(IReadOnlyList<int> sortedLabelIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sortedLabelIds);
        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE labels SET order_index = $ord, updated_at = $now WHERE device_id = $deviceId AND label_id = $id;";
            SqliteParameter ordParam = cmd.Parameters.Add("$ord", SqliteType.Integer);
            SqliteParameter idParam = cmd.Parameters.Add("$id", SqliteType.Text);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);

            for (int i = 0; i < sortedLabelIds.Count; i++)
            {
                ordParam.Value = i;
                idParam.Value = sortedLabelIds[i].ToString(System.Globalization.CultureInfo.InvariantCulture);
                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct));
    }

    public ValueTask<IReadOnlyList<LabelRecord>> GetLabelsAsync(bool includeDeleted = false, CancellationToken ct = default)
    {
        return new(_runner.RunReadAsync<IReadOnlyList<LabelRecord>>(async (conn, token) =>
        {
            var results = new List<LabelRecord>();
            using var cmd = conn.CreateCommand();
            string filter = includeDeleted ? string.Empty : " AND deleted = 0";
            cmd.CommandText = $"""
                SELECT label_id, name, color, predefined_id, order_index, deleted, is_active, type
                FROM labels
                WHERE device_id = $deviceId{filter}
                ORDER BY COALESCE(order_index, 2147483647) ASC, CAST(label_id AS INTEGER) ASC, label_id ASC;
                """;
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                results.Add(new LabelRecord(
                    LabelId: reader.GetString(0),
                    Name: reader.GetString(1),
                    Color: reader.GetInt32(2),
                    PredefinedId: reader.IsDBNull(3) ? null : reader.GetInt32(3),
                    OrderIndex: reader.IsDBNull(4) ? null : reader.GetInt32(4),
                    Deleted: reader.GetInt64(5) != 0,
                    IsActive: reader.IsDBNull(6) || reader.GetInt64(6) != 0,
                    Type: reader.IsDBNull(7) ? null : reader.GetInt32(7)));
            }
            return results;
        }, ct));
    }


    public ValueTask<IReadOnlyList<string>> GetLabelChatJidsAsync(string labelId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(labelId);
        return new(_runner.RunReadAsync<IReadOnlyList<string>>(async (conn, token) =>
        {
            var results = new List<string>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT chat_jid
                FROM label_chats
                WHERE device_id = $deviceId AND label_id = $labelId
                ORDER BY chat_jid ASC;
                """;
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            cmd.Parameters.AddWithValue("$labelId", labelId);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                results.Add(reader.GetString(0));
            }
            return results;
        }, ct));
    }


    private async Task DeleteRowsForChatAsync(SqliteConnection conn, string table, string column, string chatJid, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"DELETE FROM {table} WHERE device_id = $deviceId AND {column} = $chatJid;";
        cmd.Parameters.AddWithValue("$deviceId", _deviceId);
        cmd.Parameters.AddWithValue("$chatJid", chatJid);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string BuildFtsMatchExpression(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return string.Empty;
        }
        string[] tokens = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(" AND ", tokens.Select(t => $"\"{t.Replace("\"", "\"\"", StringComparison.Ordinal)}\"*"));
    }

    private static MessageRecord ReadMessageRecord(SqliteDataReader reader) =>
        new(
            Id: reader.GetString(0),
            RemoteJid: reader.GetString(1),
            SenderJid: reader.IsDBNull(2) ? null : reader.GetString(2),
            FromMe: reader.GetInt64(3) != 0,
            Timestamp: unchecked((ulong)reader.GetInt64(4)),
            Type: (MessageType)reader.GetInt32(5),
            Text: reader.IsDBNull(6) ? null : reader.GetString(6),
            MimeType: reader.IsDBNull(7) ? null : reader.GetString(7),
            DirectPath: reader.IsDBNull(8) ? null : reader.GetString(8),
            MediaKey: reader.IsDBNull(9) ? null : (byte[])reader.GetValue(9),
            FileHash: reader.IsDBNull(10) ? null : (byte[])reader.GetValue(10),
            FileEncHash: reader.IsDBNull(11) ? null : (byte[])reader.GetValue(11),
            QuotedMessageId: reader.IsDBNull(12) ? null : reader.GetString(12),
            QuotedSenderJid: reader.IsDBNull(13) ? null : reader.GetString(13),
            QuotedText: reader.IsDBNull(14) ? null : reader.GetString(14),
            EditedTimestamp: reader.IsDBNull(15) ? null : reader.GetInt64(15),
            IsRevoked: !reader.IsDBNull(16) && reader.GetInt64(16) != 0,
            FileLength: reader.IsDBNull(17) ? null : unchecked((ulong)reader.GetInt64(17)),
            ReactionsJson: reader.IsDBNull(18) ? null : reader.GetString(18),
            InteractiveJson: reader.IsDBNull(19) ? null : reader.GetString(19),
            IsStarred: !reader.IsDBNull(21) && reader.GetInt64(21) != 0,
            Status: reader.IsDBNull(20) ? MessageStatus.Unknown : (MessageStatus)reader.GetInt32(20));

    public ValueTask<ActiveMessageRange?> GetMessageRangeAsync(string chatJid, CancellationToken ct = default) =>
        GetMessageRangeAsync(chatJid, HistoryAction, ct);

    public ValueTask<ActiveMessageRange?> GetMessageRangeAsync(string chatJid, string action, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        ArgumentException.ThrowIfNullOrEmpty(action);

        return new(_runner.RunReadAsync<ActiveMessageRange?>(async (conn, token) =>
        {
            string targetChatJid = await ResolveTargetChatJidAsync(conn, chatJid, token).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT min_timestamp, max_timestamp
                FROM active_message_ranges
                WHERE chat_jid = $chatJid AND action = $action AND device_id = $deviceId;
                """;
            cmd.Parameters.AddWithValue("$chatJid", targetChatJid);
            cmd.Parameters.AddWithValue("$action", action);
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false))
            {
                return null;
            }

            return new ActiveMessageRange(
                targetChatJid,
                unchecked((ulong)reader.GetInt64(0)),
                unchecked((ulong)reader.GetInt64(1)));
        }, ct));
    }

    public ValueTask UpdateMessageRangeAsync(ActiveMessageRange range, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(range);
        return UpdateMessageRangeAsync(range.ChatJid, HistoryAction, range, ct);
    }

    public ValueTask UpdateMessageRangeAsync(string chatJid, string action, ActiveMessageRange range, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(chatJid);
        ArgumentException.ThrowIfNullOrEmpty(action);
        ArgumentNullException.ThrowIfNull(range);

        return new(_runner.RunWriteTransactionAsync(
            async (conn, token) =>
            {
                string targetChatJid = await ResolveTargetChatJidAsync(conn, chatJid, token).ConfigureAwait(false);
                await UpsertMessageRangeInternalAsync(conn, targetChatJid, action, range.MinTimestamp, range.MaxTimestamp, token).ConfigureAwait(false);
            },
            ct));
    }

    private async Task UpsertLidMappingsInternalAsync(
        SqliteConnection conn,
        IReadOnlyList<LidPnMappingRecord> mappings,
        long now,
        CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO lid_pn_mapping (lid, device_id, phone_number, learning_source, updated_at)
            VALUES ($lid, $deviceId, $phoneNumber, 'history_sync', $updatedAt)
            ON CONFLICT(lid, device_id) DO UPDATE SET
                phone_number = excluded.phone_number,
                updated_at = excluded.updated_at;
            """;
        var lidParam = cmd.Parameters.Add("$lid", SqliteType.Text);
        cmd.Parameters.AddWithValue("$deviceId", _deviceId);
        var pnParam = cmd.Parameters.Add("$phoneNumber", SqliteType.Text);
        cmd.Parameters.AddWithValue("$updatedAt", now);

        foreach (var mapping in mappings)
        {
            if (string.IsNullOrWhiteSpace(mapping.LidJid) || string.IsNullOrWhiteSpace(mapping.PnJid))
            {
                continue;
            }

            lidParam.Value = mapping.LidJid;
            pnParam.Value = SqliteProtocolStore.NormalizePhoneJid(mapping.PnJid);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task UpsertPushnamesInternalAsync(
        SqliteConnection conn,
        IReadOnlyList<PushnameRecord> pushnames,
        long now,
        CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO contacts (jid, device_id, name, pushname, phone_number, is_address_book, updated_at)
            VALUES ($jid, $deviceId, NULL, $pushname, NULL, 0, $updatedAt)
            ON CONFLICT(jid, device_id) DO UPDATE SET
                pushname = COALESCE(NULLIF(excluded.pushname, ''), contacts.pushname),
                updated_at = excluded.updated_at;
            """;
        var jidParam = cmd.Parameters.Add("$jid", SqliteType.Text);
        cmd.Parameters.AddWithValue("$deviceId", _deviceId);
        var pushParam = cmd.Parameters.Add("$pushname", SqliteType.Text);
        cmd.Parameters.AddWithValue("$updatedAt", now);

        foreach (var p in pushnames)
        {
            if (string.IsNullOrWhiteSpace(p.Id))
            {
                continue;
            }

            jidParam.Value = SqliteProtocolStore.NormalizePhoneJid(p.Id);
            pushParam.Value = p.Pushname ?? string.Empty;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task UpsertInlineContactsInternalAsync(
        SqliteConnection conn,
        IReadOnlyList<InlineContactRecord> contacts,
        long now,
        CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO contacts (jid, device_id, name, first_name, pushname, phone_number, is_address_book, updated_at)
            VALUES ($jid, $deviceId, $name, $firstName, $pushname, $phoneNumber, $isAddressBook, $updatedAt)
            ON CONFLICT(jid, device_id) DO UPDATE SET
                name = COALESCE(NULLIF(excluded.name, ''), contacts.name),
                first_name = COALESCE(NULLIF(excluded.first_name, ''), contacts.first_name),
                pushname = COALESCE(NULLIF(excluded.pushname, ''), contacts.pushname),
                phone_number = COALESCE(NULLIF(excluded.phone_number, ''), contacts.phone_number),
                is_address_book = MAX(contacts.is_address_book, excluded.is_address_book),
                updated_at = excluded.updated_at;
            """;
        var jidParam = cmd.Parameters.Add("$jid", SqliteType.Text);
        cmd.Parameters.AddWithValue("$deviceId", _deviceId);
        var nameParam = cmd.Parameters.Add("$name", SqliteType.Text);
        var firstNameParam = cmd.Parameters.Add("$firstName", SqliteType.Text);
        var pushParam = cmd.Parameters.Add("$pushname", SqliteType.Text);
        var phoneParam = cmd.Parameters.Add("$phoneNumber", SqliteType.Text);
        var addrParam = cmd.Parameters.Add("$isAddressBook", SqliteType.Integer);
        cmd.Parameters.AddWithValue("$updatedAt", now);

        foreach (var c in contacts)
        {
            string? normalizedPn = string.IsNullOrWhiteSpace(c.PnJid)
                ? null
                : SqliteProtocolStore.NormalizePhoneJid(c.PnJid);
            string? keyJid = !string.IsNullOrWhiteSpace(c.LidJid) ? c.LidJid : normalizedPn;
            if (string.IsNullOrWhiteSpace(keyJid))
            {
                continue;
            }

            string? displayName = !string.IsNullOrWhiteSpace(c.FullName)
                ? c.FullName
                : (!string.IsNullOrWhiteSpace(c.FirstName) ? c.FirstName : null);

            jidParam.Value = keyJid;
            nameParam.Value = (object?)displayName ?? DBNull.Value;
            firstNameParam.Value = (object?)(!string.IsNullOrWhiteSpace(c.FirstName) ? c.FirstName.Trim() : null) ?? DBNull.Value;
            pushParam.Value = (object?)c.Username ?? DBNull.Value;
            phoneParam.Value = (object?)normalizedPn ?? DBNull.Value;
            addrParam.Value = displayName != null ? 1 : 0;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task UpsertConversationsInternalAsync(
        SqliteConnection conn,
        IReadOnlyList<ConversationRecord> conversations,
        bool applyPinAndMute,
        long now,
        CancellationToken ct)
    {
        using var chatCmd = conn.CreateCommand();
        chatCmd.CommandText = """
            INSERT INTO chats (id, device_id, name, unread_count, unread_mention_count, last_msg_timestamp, archived, updated_at, pinned, mute_end_timestamp)
            VALUES ($id, $deviceId, $name, $unread, $unreadMentions, $lastTs, $archived, $updatedAt, $pinned, $muteEnd)
            ON CONFLICT(id, device_id) DO UPDATE SET
                name = COALESCE(NULLIF(excluded.name, ''), chats.name),
                unread_count = CASE
                    WHEN COALESCE((SELECT max_timestamp FROM active_message_ranges WHERE chat_jid = excluded.id AND action = 'read' AND device_id = excluded.device_id), 0) >= excluded.last_msg_timestamp THEN 0
                    WHEN excluded.last_msg_timestamp >= chats.last_msg_timestamp THEN excluded.unread_count
                    ELSE chats.unread_count
                END,
                unread_mention_count = CASE
                    WHEN COALESCE((SELECT max_timestamp FROM active_message_ranges WHERE chat_jid = excluded.id AND action = 'read' AND device_id = excluded.device_id), 0) >= excluded.last_msg_timestamp THEN 0
                    WHEN excluded.last_msg_timestamp >= chats.last_msg_timestamp THEN excluded.unread_mention_count
                    ELSE chats.unread_mention_count
                END,
                last_msg_timestamp = MAX(chats.last_msg_timestamp, excluded.last_msg_timestamp),
                archived = CASE
                    WHEN excluded.last_msg_timestamp >= chats.last_msg_timestamp THEN excluded.archived
                    ELSE chats.archived
                END,
                pinned = CASE WHEN $applyPinAndMute = 1 THEN MAX(chats.pinned, excluded.pinned) ELSE chats.pinned END,
                mute_end_timestamp = CASE WHEN $applyPinAndMute = 1 THEN COALESCE(excluded.mute_end_timestamp, chats.mute_end_timestamp) ELSE chats.mute_end_timestamp END,
                updated_at = excluded.updated_at;
            """;
        var idParam = chatCmd.Parameters.Add("$id", SqliteType.Text);
        chatCmd.Parameters.AddWithValue("$deviceId", _deviceId);
        var nameParam = chatCmd.Parameters.Add("$name", SqliteType.Text);
        var unreadParam = chatCmd.Parameters.Add("$unread", SqliteType.Integer);
        var unreadMentionsParam = chatCmd.Parameters.Add("$unreadMentions", SqliteType.Integer);
        var lastTsParam = chatCmd.Parameters.Add("$lastTs", SqliteType.Integer);
        var archivedParam = chatCmd.Parameters.Add("$archived", SqliteType.Integer);
        chatCmd.Parameters.AddWithValue("$updatedAt", now);
        chatCmd.Parameters.AddWithValue("$applyPinAndMute", applyPinAndMute ? 1 : 0);
        var pinnedParam = chatCmd.Parameters.Add("$pinned", SqliteType.Integer);
        var muteEndParam = chatCmd.Parameters.Add("$muteEnd", SqliteType.Integer);

        using var msgCmd = CreateUpsertMessageCommand(conn);
        using var grpCmd = conn.CreateCommand();
        grpCmd.CommandText = """
            INSERT INTO groups (group_jid, device_id, subject, owner_jid, creation, description, parent_group_jid, is_parent_group, updated_at)
            VALUES ($jid, $deviceId, $subject, $owner, $creation, $desc, $parentGroupJid, $isParentGroup, $now)
            ON CONFLICT(group_jid, device_id) DO UPDATE SET
                subject = CASE WHEN COALESCE(excluded.subject, '') <> '' THEN excluded.subject ELSE groups.subject END,
                owner_jid = COALESCE(excluded.owner_jid, groups.owner_jid),
                creation = CASE WHEN excluded.creation > 0 THEN excluded.creation ELSE groups.creation END,
                description = COALESCE(excluded.description, groups.description),
                parent_group_jid = COALESCE(NULLIF(excluded.parent_group_jid, ''), groups.parent_group_jid),
                is_parent_group = MAX(groups.is_parent_group, excluded.is_parent_group),
                updated_at = excluded.updated_at;
            """;
        var grpJidParam = grpCmd.Parameters.Add("$jid", SqliteType.Text);
        grpCmd.Parameters.AddWithValue("$deviceId", _deviceId);
        var grpSubjectParam = grpCmd.Parameters.Add("$subject", SqliteType.Text);
        var grpOwnerParam = grpCmd.Parameters.Add("$owner", SqliteType.Text);
        var grpCreationParam = grpCmd.Parameters.Add("$creation", SqliteType.Integer);
        var grpDescParam = grpCmd.Parameters.Add("$desc", SqliteType.Text);
        var grpParentParam = grpCmd.Parameters.Add("$parentGroupJid", SqliteType.Text);
        var grpIsParentParam = grpCmd.Parameters.Add("$isParentGroup", SqliteType.Integer);
        grpCmd.Parameters.AddWithValue("$now", now);

        foreach (var conv in conversations)
        {
            if (string.IsNullOrWhiteSpace(conv.Id))
            {
                continue;
            }

            string targetChatJid = !conv.Id.EndsWith("@lid", StringComparison.OrdinalIgnoreCase)
                ? await ResolveTargetChatJidAsync(conn, conv.Id, ct).ConfigureAwait(false)
                : conv.Id;

            ulong effectiveLastTs = conv.LastMsgTimestamp;
            foreach (var msg in conv.Messages)
            {
                if (!string.IsNullOrWhiteSpace(msg.Id) && msg.Timestamp > effectiveLastTs)
                {
                    effectiveLastTs = msg.Timestamp;
                }
            }

            idParam.Value = targetChatJid;
            nameParam.Value = (object?)conv.Name ?? DBNull.Value;
            unreadParam.Value = unchecked((long)conv.UnreadCount);
            unreadMentionsParam.Value = unchecked((long)conv.UnreadMentionCount);
            lastTsParam.Value = unchecked((long)effectiveLastTs);
            archivedParam.Value = conv.Archived ? 1 : 0;
            pinnedParam.Value = conv.PinnedTimestamp > 0
                ? (long)conv.PinnedTimestamp
                : (conv.Pinned ? 1L : 0L);
            muteEndParam.Value = conv.MuteEndTimestamp.HasValue ? conv.MuteEndTimestamp.Value : DBNull.Value;
            await chatCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            if (targetChatJid.EndsWith("@g.us", StringComparison.OrdinalIgnoreCase)
                && (!string.IsNullOrWhiteSpace(conv.Name)
                    || !string.IsNullOrWhiteSpace(conv.GroupDescription)
                    || !string.IsNullOrWhiteSpace(conv.GroupOwner)
                    || conv.GroupCreation > 0
                    || !string.IsNullOrWhiteSpace(conv.ParentGroupJid)
                    || conv.IsParentGroup))
            {
                grpJidParam.Value = GroupRegistry.NormalizeGroupId(targetChatJid);
                grpSubjectParam.Value = conv.Name ?? string.Empty;
                grpOwnerParam.Value = (object?)conv.GroupOwner ?? DBNull.Value;
                grpCreationParam.Value = unchecked((long)conv.GroupCreation);
                grpDescParam.Value = (object?)conv.GroupDescription ?? DBNull.Value;
                grpParentParam.Value = !string.IsNullOrWhiteSpace(conv.ParentGroupJid)
                    ? GroupRegistry.NormalizeGroupId(conv.ParentGroupJid)
                    : DBNull.Value;
                grpIsParentParam.Value = conv.IsParentGroup ? 1 : 0;
                await grpCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            ulong? minTs = null;
            ulong? maxTs = null;

            foreach (var msg in conv.Messages)
            {
                if (string.IsNullOrWhiteSpace(msg.Id))
                {
                    continue;
                }

                var normalizedMsg = string.IsNullOrEmpty(msg.RemoteJid) || string.Equals(msg.RemoteJid, conv.Id, StringComparison.Ordinal)
                    ? (string.Equals(msg.RemoteJid, targetChatJid, StringComparison.Ordinal) ? msg : msg with { RemoteJid = targetChatJid })
                    : msg;
                BindMessageParameters(msgCmd, normalizedMsg);
                await msgCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                minTs = minTs.HasValue ? Math.Min(minTs.Value, normalizedMsg.Timestamp) : normalizedMsg.Timestamp;
                maxTs = maxTs.HasValue ? Math.Max(maxTs.Value, normalizedMsg.Timestamp) : normalizedMsg.Timestamp;
            }

            if (minTs.HasValue && maxTs.HasValue)
            {
                await UpsertMessageRangeInternalAsync(conn, targetChatJid, minTs.Value, maxTs.Value, ct).ConfigureAwait(false);
            }

            if (conv.LastReaction is { } lr && !string.IsNullOrEmpty(lr.Emoji))
            {
                using var rxCmd = conn.CreateCommand();
                rxCmd.CommandText = """
                    UPDATE chats
                    SET last_reaction_msg_id = $msgId,
                        last_reaction_sender = $sender,
                        last_reaction_from_me = $fromMe,
                        last_reaction_emoji = $emoji,
                        last_reaction_timestamp = $ts
                    WHERE device_id = $deviceId
                      AND id = $chatJid
                      AND COALESCE(last_reaction_timestamp, 0) <= $ts;
                    """;
                rxCmd.Parameters.AddWithValue("$msgId", lr.MessageId);
                rxCmd.Parameters.AddWithValue("$sender", lr.SenderJid);
                rxCmd.Parameters.AddWithValue("$fromMe", lr.FromMe ? 1 : 0);
                rxCmd.Parameters.AddWithValue("$emoji", lr.Emoji);
                rxCmd.Parameters.AddWithValue("$ts", lr.TimestampSeconds);
                rxCmd.Parameters.AddWithValue("$deviceId", _deviceId);
                rxCmd.Parameters.AddWithValue("$chatJid", targetChatJid);
                await rxCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    private async Task UpsertCallLogsInternalAsync(
        SqliteConnection conn,
        IReadOnlyList<global::Whatsapp.CallLogRecord> callLogs,
        long now,
        CancellationToken ct)
    {
        using var chatCmd = conn.CreateCommand();
        chatCmd.CommandText = """
            INSERT INTO chats (id, device_id, name, unread_count, last_msg_timestamp, archived, updated_at)
            VALUES ($id, $deviceId, NULL, 0, $lastTs, 0, $updatedAt)
            ON CONFLICT(id, device_id) DO UPDATE SET
                last_msg_timestamp = MAX(chats.last_msg_timestamp, excluded.last_msg_timestamp),
                updated_at = excluded.updated_at;
            """;
        var chatIdParam = chatCmd.Parameters.Add("$id", SqliteType.Text);
        chatCmd.Parameters.AddWithValue("$deviceId", _deviceId);
        var lastTsParam = chatCmd.Parameters.Add("$lastTs", SqliteType.Integer);
        chatCmd.Parameters.AddWithValue("$updatedAt", now);

        using var msgCmd = CreateUpsertMessageCommand(conn);

        foreach (global::Whatsapp.CallLogRecord clr in callLogs)
        {
            if (clr.IsCallLink || !string.IsNullOrEmpty(clr.GroupJid) || string.IsNullOrEmpty(clr.CallId) || clr.StartTime <= 0)
            {
                continue;
            }

            string? peerRaw = clr.IsIncoming
                ? (!string.IsNullOrEmpty(clr.CallCreatorJid) ? clr.CallCreatorJid : clr.Participants.FirstOrDefault(static p => !string.IsNullOrEmpty(p.UserJid))?.UserJid)
                : (clr.Participants.FirstOrDefault(p => !string.IsNullOrEmpty(p.UserJid) && !string.Equals(p.UserJid, clr.CallCreatorJid, StringComparison.OrdinalIgnoreCase))?.UserJid
                    ?? clr.Participants.FirstOrDefault(static p => !string.IsNullOrEmpty(p.UserJid))?.UserJid);

            if (string.IsNullOrWhiteSpace(peerRaw))
            {
                continue;
            }

            string targetChatJid = await ResolveTargetChatJidAsync(conn, peerRaw, ct).ConfigureAwait(false);
            long callTs = clr.StartTime > 10_000_000_000L ? clr.StartTime / 1000L : clr.StartTime;

            chatIdParam.Value = targetChatJid;
            lastTsParam.Value = callTs;
            await chatCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            var msg = new MessageRecord(
                Id: $"call-{clr.CallId}",
                RemoteJid: targetChatJid,
                SenderJid: string.IsNullOrEmpty(clr.CallCreatorJid) ? targetChatJid : clr.CallCreatorJid,
                FromMe: !clr.IsIncoming,
                Timestamp: unchecked((ulong)Math.Max(0L, callTs)),
                Type: MessageType.Protocol,
                Text: clr.IsVideo ? "[Video call]" : "[Voice call]");
            BindMessageParameters(msgCmd, msg);
            await msgCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private Task UpsertMessageRangeInternalAsync(
        SqliteConnection conn,
        string chatJid,
        ulong minTimestamp,
        ulong maxTimestamp,
        CancellationToken ct) =>
        UpsertMessageRangeInternalAsync(conn, chatJid, HistoryAction, minTimestamp, maxTimestamp, ct);

    private async Task UpsertMessageRangeInternalAsync(
        SqliteConnection conn,
        string chatJid,
        string action,
        ulong minTimestamp,
        ulong maxTimestamp,
        CancellationToken ct)
    {
        if (minTimestamp > maxTimestamp)
        {
            (minTimestamp, maxTimestamp) = (maxTimestamp, minTimestamp);
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO active_message_ranges (chat_jid, action, device_id, min_timestamp, max_timestamp)
            VALUES ($chatJid, $action, $deviceId, $minTs, $maxTs)
            ON CONFLICT(chat_jid, action, device_id) DO UPDATE SET
                min_timestamp = MIN(active_message_ranges.min_timestamp, excluded.min_timestamp),
                max_timestamp = MAX(active_message_ranges.max_timestamp, excluded.max_timestamp);
            """;
        cmd.Parameters.AddWithValue("$chatJid", chatJid);
        cmd.Parameters.AddWithValue("$action", action);
        cmd.Parameters.AddWithValue("$deviceId", _deviceId);
        cmd.Parameters.AddWithValue("$minTs", unchecked((long)minTimestamp));
        cmd.Parameters.AddWithValue("$maxTs", unchecked((long)maxTimestamp));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public ValueTask EnqueuePendingHistorySyncAsync(
        string id,
        ReadOnlyMemory<byte> notificationProtoBytes,
        CancellationToken ct = default) =>
        EnqueuePendingHistorySyncAsync(id, notificationProtoBytes, replaceExisting: false, ct);

    public ValueTask EnqueuePendingHistorySyncAsync(
        string id,
        ReadOnlyMemory<byte> notificationProtoBytes,
        bool replaceExisting,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        byte[] payload = notificationProtoBytes.ToArray();

        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = replaceExisting
                ? """
                  INSERT INTO pending_history_syncs (id, device_id, notification_proto, created_at, reupload_pending)
                  VALUES ($id, $deviceId, $proto, $createdAt, 0)
                  ON CONFLICT(id, device_id) DO UPDATE SET
                      notification_proto = excluded.notification_proto,
                      reupload_pending = 0;
                  """
                : """
                  INSERT INTO pending_history_syncs (id, device_id, notification_proto, created_at, reupload_pending)
                  VALUES ($id, $deviceId, $proto, $createdAt, 0)
                  ON CONFLICT(id, device_id) DO NOTHING;
                  """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            cmd.Parameters.AddWithValue("$proto", payload);
            cmd.Parameters.AddWithValue("$createdAt", now);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct));
    }

    public ValueTask<IReadOnlyList<(string Id, byte[] NotificationProtoBytes)>> GetPendingHistorySyncsAsync(
        CancellationToken ct = default)
    {
        return new(_runner.RunReadAsync<IReadOnlyList<(string Id, byte[] NotificationProtoBytes)>>(async (conn, token) =>
        {
            var results = new List<(string Id, byte[] NotificationProtoBytes)>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, notification_proto
                FROM pending_history_syncs
                WHERE device_id = $deviceId AND reupload_pending = 0
                ORDER BY created_at ASC, id ASC;
                """;
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                results.Add((reader.GetString(0), (byte[])reader[1]));
            }
            return results;
        }, ct));
    }


    public ValueTask<IReadOnlyList<PendingHistorySyncRecord>> GetPendingHistorySyncRecordsAsync(
        CancellationToken ct = default)
    {
        return new(_runner.RunReadAsync<IReadOnlyList<PendingHistorySyncRecord>>(async (conn, token) =>
        {
            var results = new List<PendingHistorySyncRecord>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, notification_proto, reupload_pending, created_at
                FROM pending_history_syncs
                WHERE device_id = $deviceId
                ORDER BY created_at ASC, id ASC;
                """;
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                results.Add(new PendingHistorySyncRecord(
                    reader.GetString(0),
                    (byte[])reader[1],
                    reader.GetInt64(2) != 0,
                    reader.GetInt64(3)));
            }
            return results;
        }, ct));
    }


    public ValueTask MarkPendingHistorySyncReuploadAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);

        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE pending_history_syncs
                SET reupload_pending = 1
                WHERE id = $id AND device_id = $deviceId;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct));
    }

    public ValueTask CompletePendingHistorySyncAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);

        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM pending_history_syncs
                WHERE id = $id AND device_id = $deviceId;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct));
    }

    public ValueTask<HistorySyncProgressState?> GetHistorySyncProgressStateAsync(CancellationToken ct = default)
    {
        return new(_runner.RunReadAsync<HistorySyncProgressState?>(async (conn, token) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT initial_completed, recent_completed, last_chunk_order, total_chunks, latest_progress, paused_until_utc_ms
                FROM history_sync_state
                WHERE device_id = $deviceId;
                """;
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false))
            {
                return null;
            }

            return new HistorySyncProgressState(
                InitialCompleted: reader.GetInt64(0) != 0,
                RecentCompleted: reader.GetInt64(1) != 0,
                LastChunkOrder: reader.GetInt32(2),
                TotalChunks: reader.GetInt32(3),
                LatestProgress: reader.GetInt32(4),
                PausedUntilUtcMs: reader.IsDBNull(5) ? null : reader.GetInt64(5));
        }, ct));
    }

    public ValueTask UpsertHistorySyncProgressStateAsync(HistorySyncProgressState state, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);

        return new(_runner.RunWriteTransactionAsync(async (conn, token) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO history_sync_state (
                    device_id,
                    initial_completed,
                    recent_completed,
                    last_chunk_order,
                    total_chunks,
                    latest_progress,
                    paused_until_utc_ms,
                    updated_at)
                VALUES (
                    $deviceId,
                    $initialCompleted,
                    $recentCompleted,
                    $lastChunkOrder,
                    $totalChunks,
                    $latestProgress,
                    $pausedUntilUtcMs,
                    $updatedAt)
                ON CONFLICT(device_id) DO UPDATE SET
                    initial_completed = MAX(history_sync_state.initial_completed, excluded.initial_completed),
                    recent_completed = MAX(history_sync_state.recent_completed, excluded.recent_completed),
                    last_chunk_order = MAX(history_sync_state.last_chunk_order, excluded.last_chunk_order),
                    total_chunks = CASE WHEN excluded.total_chunks > 0 THEN excluded.total_chunks ELSE history_sync_state.total_chunks END,
                    latest_progress = MAX(history_sync_state.latest_progress, excluded.latest_progress),
                    paused_until_utc_ms = excluded.paused_until_utc_ms,
                    updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$deviceId", _deviceId);
            cmd.Parameters.AddWithValue("$initialCompleted", state.InitialCompleted ? 1 : 0);
            cmd.Parameters.AddWithValue("$recentCompleted", state.RecentCompleted ? 1 : 0);
            cmd.Parameters.AddWithValue("$lastChunkOrder", state.LastChunkOrder);
            cmd.Parameters.AddWithValue("$totalChunks", state.TotalChunks);
            cmd.Parameters.AddWithValue("$latestProgress", Math.Clamp(state.LatestProgress, 0, 100));
            cmd.Parameters.AddWithValue("$pausedUntilUtcMs", (object?)state.PausedUntilUtcMs ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$updatedAt", now);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct));
    }

    private static string AddChatJidFilter(SqliteCommand cmd, string columnExpr, IReadOnlyList<string> candidates)
    {
        if (candidates.Count == 1)
        {
            cmd.Parameters.AddWithValue("$chatJid", candidates[0]);
            return $" AND {columnExpr} = $chatJid";
        }

        var paramNames = new string[candidates.Count];
        for (int i = 0; i < candidates.Count; i++)
        {
            string pName = $"$chatJid{i}";
            paramNames[i] = pName;
            cmd.Parameters.AddWithValue(pName, candidates[i]);
        }
        return $" AND {columnExpr} IN ({string.Join(", ", paramNames)})";
    }

    private async Task<IReadOnlyList<string>> ResolveChatJidCandidatesAsync(
        SqliteConnection conn,
        string chatJid,
        CancellationToken ct)
    {
        var candidates = new List<string>(2) { chatJid };
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT CASE WHEN lid = $chatJid THEN phone_number ELSE lid END
            FROM lid_pn_mapping
            WHERE device_id = $deviceId AND (lid = $chatJid OR phone_number = $chatJid);
            """;
        cmd.Parameters.AddWithValue("$deviceId", _deviceId);
        cmd.Parameters.AddWithValue("$chatJid", chatJid);
        using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (!reader.IsDBNull(0))
            {
                string mapped = reader.GetString(0);
                if (!string.IsNullOrEmpty(mapped) && !candidates.Contains(mapped, StringComparer.Ordinal))
                {
                    candidates.Add(mapped);
                }
            }
        }
        return candidates;
    }

    private async Task<string> ResolveTargetChatJidAsync(
        SqliteConnection conn,
        string chatJid,
        CancellationToken ct)
    {
        // Prefer an existing @lid chat if one is already mapped so PN-addressed events never re-split a thread.
        if (!chatJid.EndsWith("@lid", StringComparison.OrdinalIgnoreCase))
        {
            using var findLid = conn.CreateCommand();
            findLid.CommandText = """
                SELECT c.id
                FROM lid_pn_mapping lm
                JOIN chats c ON c.device_id = lm.device_id AND c.id = lm.lid
                WHERE lm.device_id = $deviceId AND lm.phone_number = $chatJid
                LIMIT 1;
                """;
            findLid.Parameters.AddWithValue("$deviceId", _deviceId);
            findLid.Parameters.AddWithValue("$chatJid", chatJid);
            if (await findLid.ExecuteScalarAsync(ct).ConfigureAwait(false) is string mappedLid)
            {
                return mappedLid;
            }
        }

        using (var findExact = conn.CreateCommand())
        {
            findExact.CommandText = "SELECT 1 FROM chats WHERE device_id = $deviceId AND id = $chatJid LIMIT 1;";
            findExact.Parameters.AddWithValue("$deviceId", _deviceId);
            findExact.Parameters.AddWithValue("$chatJid", chatJid);
            if (await findExact.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null)
            {
                return chatJid;
            }
        }

        using var findPeer = conn.CreateCommand();
        findPeer.CommandText = """
            SELECT c.id
            FROM lid_pn_mapping lm
            JOIN chats c ON c.device_id = lm.device_id
                AND c.id = CASE WHEN lm.lid = $chatJid THEN lm.phone_number ELSE lm.lid END
            WHERE lm.device_id = $deviceId
                AND (lm.lid = $chatJid OR lm.phone_number = $chatJid)
            LIMIT 1;
            """;
        findPeer.Parameters.AddWithValue("$deviceId", _deviceId);
        findPeer.Parameters.AddWithValue("$chatJid", chatJid);
        return await findPeer.ExecuteScalarAsync(ct).ConfigureAwait(false) is string mappedPeer
            ? mappedPeer
            : chatJid;
    }

    private static async Task ConsolidateDuplicateLidPnChatsInternalAsync(SqliteConnection conn, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = SqliteMigrations.ConsolidateAllDevicesLidPnChatsSql;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private SqliteCommand CreateUpsertMessageCommand(SqliteConnection conn)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO messages (
                chat_jid, id, device_id, sender_jid, from_me, timestamp, type,
                text, mime_type, direct_path, media_key, file_hash, file_enc_hash,
                quoted_message_id, quoted_sender_jid, quoted_text, edited_timestamp,
                is_revoked, file_length, reactions_json, interactive_json, is_starred, status
            )
            VALUES (
                $chatJid, $id, $deviceId, $senderJid, $fromMe, $timestamp, $type,
                $text, $mimeType, $directPath, $mediaKey, $fileHash, $fileEncHash,
                $quotedMessageId, $quotedSenderJid, $quotedText, $editedTimestamp,
                $isRevoked, $fileLength, $reactionsJson, $interactiveJson, $isStarred, $status
            )
            ON CONFLICT(chat_jid, id, device_id) DO UPDATE SET
                sender_jid = COALESCE(excluded.sender_jid, messages.sender_jid),
                text = COALESCE(excluded.text, messages.text),
                mime_type = COALESCE(excluded.mime_type, messages.mime_type),
                direct_path = COALESCE(excluded.direct_path, messages.direct_path),
                media_key = COALESCE(excluded.media_key, messages.media_key),
                file_hash = COALESCE(excluded.file_hash, messages.file_hash),
                file_enc_hash = COALESCE(excluded.file_enc_hash, messages.file_enc_hash),
                quoted_message_id = COALESCE(excluded.quoted_message_id, messages.quoted_message_id),
                quoted_sender_jid = COALESCE(excluded.quoted_sender_jid, messages.quoted_sender_jid),
                quoted_text = COALESCE(excluded.quoted_text, messages.quoted_text),
                edited_timestamp = COALESCE(excluded.edited_timestamp, messages.edited_timestamp),
                is_revoked = MAX(messages.is_revoked, excluded.is_revoked),
                file_length = COALESCE(excluded.file_length, messages.file_length),
                reactions_json = COALESCE(excluded.reactions_json, messages.reactions_json),
                interactive_json = COALESCE(excluded.interactive_json, messages.interactive_json),
                is_starred = MAX(messages.is_starred, excluded.is_starred),
                status = MAX(messages.status, excluded.status);
            """;
        cmd.Parameters.Add("$chatJid", SqliteType.Text);
        cmd.Parameters.Add("$id", SqliteType.Text);
        cmd.Parameters.AddWithValue("$deviceId", _deviceId);
        cmd.Parameters.Add("$senderJid", SqliteType.Text);
        cmd.Parameters.Add("$fromMe", SqliteType.Integer);
        cmd.Parameters.Add("$timestamp", SqliteType.Integer);
        cmd.Parameters.Add("$type", SqliteType.Integer);
        cmd.Parameters.Add("$text", SqliteType.Text);
        cmd.Parameters.Add("$mimeType", SqliteType.Text);
        cmd.Parameters.Add("$directPath", SqliteType.Text);
        cmd.Parameters.Add("$mediaKey", SqliteType.Blob);
        cmd.Parameters.Add("$fileHash", SqliteType.Blob);
        cmd.Parameters.Add("$fileEncHash", SqliteType.Blob);
        cmd.Parameters.Add("$quotedMessageId", SqliteType.Text);
        cmd.Parameters.Add("$quotedSenderJid", SqliteType.Text);
        cmd.Parameters.Add("$quotedText", SqliteType.Text);
        cmd.Parameters.Add("$editedTimestamp", SqliteType.Integer);
        cmd.Parameters.Add("$isRevoked", SqliteType.Integer);
        cmd.Parameters.Add("$fileLength", SqliteType.Integer);
        cmd.Parameters.Add("$reactionsJson", SqliteType.Text);
        cmd.Parameters.Add("$interactiveJson", SqliteType.Text);
        cmd.Parameters.Add("$isStarred", SqliteType.Integer);
        cmd.Parameters.Add("$status", SqliteType.Integer);
        return cmd;
    }

    private static void BindMessageParameters(SqliteCommand cmd, MessageRecord msg)
    {
        cmd.Parameters["$chatJid"].Value = msg.RemoteJid;
        cmd.Parameters["$id"].Value = msg.Id;
        cmd.Parameters["$senderJid"].Value = (object?)msg.SenderJid ?? DBNull.Value;
        cmd.Parameters["$fromMe"].Value = msg.FromMe ? 1 : 0;
        cmd.Parameters["$timestamp"].Value = unchecked((long)msg.Timestamp);
        cmd.Parameters["$type"].Value = (int)msg.Type;
        cmd.Parameters["$text"].Value = (object?)msg.Text ?? DBNull.Value;
        cmd.Parameters["$mimeType"].Value = (object?)msg.MimeType ?? DBNull.Value;
        cmd.Parameters["$directPath"].Value = (object?)msg.DirectPath ?? DBNull.Value;
        cmd.Parameters["$mediaKey"].Value = (object?)msg.MediaKey ?? DBNull.Value;
        cmd.Parameters["$fileHash"].Value = (object?)msg.FileHash ?? DBNull.Value;
        cmd.Parameters["$fileEncHash"].Value = (object?)msg.FileEncHash ?? DBNull.Value;
        cmd.Parameters["$quotedMessageId"].Value = (object?)msg.QuotedMessageId ?? DBNull.Value;
        cmd.Parameters["$quotedSenderJid"].Value = (object?)msg.QuotedSenderJid ?? DBNull.Value;
        cmd.Parameters["$quotedText"].Value = (object?)msg.QuotedText ?? DBNull.Value;
        cmd.Parameters["$editedTimestamp"].Value = (object?)msg.EditedTimestamp ?? DBNull.Value;
        cmd.Parameters["$isRevoked"].Value = msg.IsRevoked ? 1 : 0;
        cmd.Parameters["$fileLength"].Value = msg.FileLength.HasValue ? unchecked((long)msg.FileLength.Value) : DBNull.Value;
        cmd.Parameters["$reactionsJson"].Value = (object?)msg.ReactionsJson ?? DBNull.Value;
        cmd.Parameters["$interactiveJson"].Value = (object?)msg.InteractiveJson ?? DBNull.Value;
        cmd.Parameters["$isStarred"].Value = msg.IsStarred ? 1 : 0;
        cmd.Parameters["$status"].Value = (int)msg.Status;
    }
}
