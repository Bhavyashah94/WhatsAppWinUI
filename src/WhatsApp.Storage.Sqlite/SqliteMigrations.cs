using Microsoft.Data.Sqlite;

namespace WhatsApp.Storage.Sqlite;

/// <summary>
/// Versioned SQL schema migrations unifying WhatsApp Web IndexedDB object stores
/// (model-storage, signal-storage) and whatsapp-rust multi-account relational tables.
/// </summary>
internal static class SqliteMigrations
{
    internal sealed record Migration(int Version, string Name, string Sql);

    internal static IReadOnlyList<Migration> All { get; } =
    [
        new(1, "001_initial_schema", """
            CREATE TABLE IF NOT EXISTS schema_migrations (
                version INTEGER PRIMARY KEY NOT NULL,
                name TEXT NOT NULL,
                applied_at INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS device (
                id INTEGER PRIMARY KEY NOT NULL,
                lid TEXT,
                pn TEXT,
                lid_migrated INTEGER NOT NULL DEFAULT 0,
                registration_id INTEGER NOT NULL,
                noise_key BLOB NOT NULL,
                identity_key BLOB NOT NULL,
                signed_pre_key BLOB NOT NULL,
                signed_pre_key_id INTEGER NOT NULL,
                signed_pre_key_signature BLOB NOT NULL,
                adv_secret_key BLOB NOT NULL,
                push_name TEXT NOT NULL DEFAULT '',
                server_static_public BLOB,
                edge_routing_info BLOB,
                next_pre_key_id INTEGER NOT NULL DEFAULT 1,
                updated_at INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS signal_identities (
                address TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                identity_key BLOB NOT NULL,
                PRIMARY KEY (address, device_id)
            );

            CREATE TABLE IF NOT EXISTS signal_sessions (
                address TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                record BLOB NOT NULL,
                PRIMARY KEY (address, device_id)
            );

            CREATE TABLE IF NOT EXISTS prekeys (
                id INTEGER NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                key_pair BLOB NOT NULL,
                uploaded INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (id, device_id)
            );

            CREATE TABLE IF NOT EXISTS sender_keys (
                group_jid TEXT NOT NULL,
                sender_address TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                record BLOB NOT NULL,
                PRIMARY KEY (group_jid, sender_address, device_id)
            );

            CREATE TABLE IF NOT EXISTS app_state_keys (
                key_id BLOB NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                key_data BLOB NOT NULL,
                PRIMARY KEY (key_id, device_id)
            );

            CREATE TABLE IF NOT EXISTS app_state_versions (
                collection TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                version INTEGER NOT NULL DEFAULT 0,
                lt_hash BLOB NOT NULL,
                PRIMARY KEY (collection, device_id)
            );

            CREATE TABLE IF NOT EXISTS app_state_mutation_macs (
                collection TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                index_mac BLOB NOT NULL,
                value_mac BLOB NOT NULL,
                PRIMARY KEY (collection, device_id, index_mac)
            );

            CREATE TABLE IF NOT EXISTS lid_pn_mapping (
                lid TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                phone_number TEXT NOT NULL,
                learning_source TEXT NOT NULL DEFAULT '',
                updated_at INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (lid, device_id)
            );
            CREATE INDEX IF NOT EXISTS idx_lid_pn_phone
                ON lid_pn_mapping (device_id, phone_number);

            CREATE TABLE IF NOT EXISTS device_list_cache (
                user_jid TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                devices_json TEXT NOT NULL,
                updated_at INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (user_jid, device_id)
            );

            CREATE TABLE IF NOT EXISTS tc_tokens (
                jid TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                token BLOB NOT NULL,
                token_timestamp INTEGER NOT NULL,
                updated_at INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (jid, device_id)
            );

            CREATE TABLE IF NOT EXISTS msg_secrets (
                message_id TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                secret BLOB NOT NULL,
                msg_timestamp INTEGER,
                expires_at INTEGER,
                PRIMARY KEY (message_id, device_id)
            );
            CREATE INDEX IF NOT EXISTS idx_msg_secrets_expires
                ON msg_secrets (device_id, expires_at)
                WHERE expires_at IS NOT NULL;

            CREATE TABLE IF NOT EXISTS chats (
                id TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                name TEXT,
                unread_count INTEGER NOT NULL DEFAULT 0,
                last_msg_timestamp INTEGER NOT NULL DEFAULT 0,
                archived INTEGER NOT NULL DEFAULT 0,
                updated_at INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (id, device_id)
            );
            CREATE INDEX IF NOT EXISTS idx_chats_recent
                ON chats (device_id, last_msg_timestamp DESC);

            CREATE TABLE IF NOT EXISTS contacts (
                jid TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                name TEXT,
                pushname TEXT,
                phone_number TEXT,
                is_address_book INTEGER NOT NULL DEFAULT 0,
                updated_at INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (jid, device_id)
            );
            CREATE INDEX IF NOT EXISTS idx_contacts_phone
                ON contacts (device_id, phone_number);

            CREATE TABLE IF NOT EXISTS groups (
                group_jid TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                subject TEXT NOT NULL,
                owner_jid TEXT,
                creation INTEGER NOT NULL DEFAULT 0,
                description TEXT,
                updated_at INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (group_jid, device_id)
            );

            CREATE TABLE IF NOT EXISTS messages (
                chat_jid TEXT NOT NULL,
                id TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                sender_jid TEXT,
                from_me INTEGER NOT NULL DEFAULT 0,
                timestamp INTEGER NOT NULL,
                type INTEGER NOT NULL,
                text TEXT,
                mime_type TEXT,
                direct_path TEXT,
                media_key BLOB,
                file_hash BLOB,
                file_enc_hash BLOB,
                PRIMARY KEY (chat_jid, id, device_id)
            );
            CREATE INDEX IF NOT EXISTS idx_messages_chat_ts
                ON messages (device_id, chat_jid, timestamp DESC);

            CREATE TABLE IF NOT EXISTS active_message_ranges (
                chat_jid TEXT NOT NULL,
                action TEXT NOT NULL DEFAULT 'history',
                device_id INTEGER NOT NULL DEFAULT 1,
                min_timestamp INTEGER NOT NULL,
                max_timestamp INTEGER NOT NULL,
                PRIMARY KEY (chat_jid, action, device_id)
            );
            """),
        new(2, "002_signed_prekeys", """
            CREATE TABLE IF NOT EXISTS signed_prekeys (
                id INTEGER NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                key_pair BLOB NOT NULL,
                signature BLOB NOT NULL,
                created_at INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (id, device_id)
            );
            """),
        new(
            Version: 3,
            Name: "003_sender_key_devices_and_account_identity",
            Sql: """
            ALTER TABLE device ADD COLUMN account_identity_bytes BLOB;

            CREATE TABLE IF NOT EXISTS sender_key_devices (
                group_jid TEXT NOT NULL,
                device_jid TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                has_key INTEGER NOT NULL DEFAULT 1,
                updated_at INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (group_jid, device_jid, device_id)
            );

            CREATE INDEX IF NOT EXISTS idx_sender_key_devices_group
                ON sender_key_devices(group_jid, device_id);
            """),
        new(
            Version: 4,
            Name: "004_rich_history_and_fts",
            Sql: """
            ALTER TABLE chats ADD COLUMN pinned INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE chats ADD COLUMN mute_end_timestamp INTEGER;
            ALTER TABLE chats ADD COLUMN draft_text TEXT;
            ALTER TABLE chats ADD COLUMN draft_timestamp_ms INTEGER;

            ALTER TABLE messages ADD COLUMN quoted_message_id TEXT;
            ALTER TABLE messages ADD COLUMN quoted_sender_jid TEXT;
            ALTER TABLE messages ADD COLUMN quoted_text TEXT;
            ALTER TABLE messages ADD COLUMN edited_timestamp INTEGER;
            ALTER TABLE messages ADD COLUMN is_revoked INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE messages ADD COLUMN file_length INTEGER;
            ALTER TABLE messages ADD COLUMN reactions_json TEXT;

            CREATE VIRTUAL TABLE IF NOT EXISTS messages_fts USING fts5(
                text,
                quoted_text,
                content='messages',
                content_rowid='rowid',
                tokenize='unicode61'
            );

            INSERT INTO messages_fts(messages_fts) VALUES('rebuild');

            CREATE TRIGGER IF NOT EXISTS trg_messages_fts_ai AFTER INSERT ON messages BEGIN
                INSERT INTO messages_fts(rowid, text, quoted_text)
                VALUES (new.rowid, new.text, new.quoted_text);
            END;

            CREATE TRIGGER IF NOT EXISTS trg_messages_fts_ad AFTER DELETE ON messages BEGIN
                INSERT INTO messages_fts(messages_fts, rowid, text, quoted_text)
                VALUES ('delete', old.rowid, old.text, old.quoted_text);
            END;

            CREATE TRIGGER IF NOT EXISTS trg_messages_fts_au AFTER UPDATE OF text, quoted_text ON messages BEGIN
                INSERT INTO messages_fts(messages_fts, rowid, text, quoted_text)
                VALUES ('delete', old.rowid, old.text, old.quoted_text);
                INSERT INTO messages_fts(rowid, text, quoted_text)
                VALUES (new.rowid, new.text, new.quoted_text);
            END;
            """),
        new(
            Version: 5,
            Name: "005_inbound_retry_counts",
            Sql: """
            CREATE TABLE IF NOT EXISTS inbound_retry_counts (
                chat_jid TEXT NOT NULL,
                message_id TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                retry_count INTEGER NOT NULL DEFAULT 0,
                updated_at INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (chat_jid, message_id, device_id)
            );
            """),
        new(
            Version: 6,
            Name: "006_chat_filters_stars_and_labels",
            Sql: """
            ALTER TABLE chats ADD COLUMN is_favorite INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE messages ADD COLUMN is_starred INTEGER NOT NULL DEFAULT 0;

            CREATE TABLE IF NOT EXISTS labels (
                label_id TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                name TEXT NOT NULL,
                color INTEGER NOT NULL DEFAULT 0,
                predefined_id INTEGER,
                order_index INTEGER,
                deleted INTEGER NOT NULL DEFAULT 0,
                updated_at INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (label_id, device_id)
            );

            CREATE TABLE IF NOT EXISTS label_chats (
                label_id TEXT NOT NULL,
                chat_jid TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                updated_at INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (label_id, chat_jid, device_id)
            );
            """),
        new(
            Version: 7,
            Name: "007_outbound_retry_cache",
            Sql: """
            CREATE TABLE IF NOT EXISTS outbound_retry_cache (
                message_id TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                to_chat_jid TEXT NOT NULL,
                stanza_type TEXT NOT NULL,
                media_type TEXT,
                hide_decrypt_fail INTEGER NOT NULL DEFAULT 0,
                unpadded_protobuf BLOB NOT NULL,
                addressing_mode TEXT,
                allowed_participants_json TEXT NOT NULL,
                created_at INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (message_id, device_id)
            );
            CREATE INDEX IF NOT EXISTS idx_outbound_retry_created
                ON outbound_retry_cache(device_id, created_at DESC);
            """),
        new(
            Version: 8,
            Name: "008_interactive_messages",
            Sql: """
            ALTER TABLE messages ADD COLUMN interactive_json TEXT;
            """),
        new(
            Version: 9,
            Name: "009_reserved_compat",
            Sql: """
            SELECT 1;
            """),
        new(
            Version: 10,
            Name: "010_pending_history_syncs",
            Sql: """
            CREATE TABLE IF NOT EXISTS pending_history_syncs (
                id TEXT NOT NULL,
                device_id INTEGER NOT NULL DEFAULT 1,
                notification_proto BLOB NOT NULL,
                created_at INTEGER NOT NULL DEFAULT 0,
                reupload_pending INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (id, device_id)
            );
            CREATE INDEX IF NOT EXISTS idx_pending_history_syncs_created
                ON pending_history_syncs(device_id, created_at ASC, id ASC);
            CREATE INDEX IF NOT EXISTS idx_pending_history_syncs_ready
                ON pending_history_syncs(device_id, reupload_pending, created_at ASC, id ASC);
            """),
        new(
            Version: 11,
            Name: "011_history_sync_state",
            Sql: """
            CREATE TABLE IF NOT EXISTS history_sync_state (
                device_id INTEGER PRIMARY KEY NOT NULL DEFAULT 1,
                initial_completed INTEGER NOT NULL DEFAULT 0,
                recent_completed INTEGER NOT NULL DEFAULT 0,
                last_chunk_order INTEGER NOT NULL DEFAULT 0,
                total_chunks INTEGER NOT NULL DEFAULT 0,
                latest_progress INTEGER NOT NULL DEFAULT 0,
                paused_until_utc_ms INTEGER,
                updated_at INTEGER NOT NULL DEFAULT 0
            );
            """),
        new(
            Version: 12,
            Name: "012_consolidate_self_and_lid_pn_chats",
            Sql: """
            INSERT INTO lid_pn_mapping (lid, device_id, phone_number, learning_source, updated_at)
            SELECT
                CASE WHEN instr(d.lid, ':') > 0 THEN substr(d.lid, 1, instr(d.lid, ':') - 1) || substr(d.lid, instr(d.lid, '@')) ELSE d.lid END,
                d.id,
                CASE WHEN instr(d.pn, ':') > 0 THEN substr(d.pn, 1, instr(d.pn, ':') - 1) || substr(d.pn, instr(d.pn, '@')) ELSE d.pn END,
                'device',
                strftime('%s', 'now')
            FROM device d
            WHERE d.lid IS NOT NULL AND d.lid <> '' AND instr(d.lid, '@') > 1
              AND d.pn IS NOT NULL AND d.pn <> '' AND instr(d.pn, '@') > 1
            ON CONFLICT(lid, device_id) DO NOTHING;

            UPDATE chats SET name = NULL WHERE name LIKE '%∙%';

            """ + ConsolidateAllDevicesLidPnChatsSql),
        new(
            Version: 13,
            Name: "013_contact_first_name",
            Sql: """
            ALTER TABLE contacts ADD COLUMN first_name TEXT;
            DELETE FROM app_state_versions WHERE collection IN ('critical_unblock_low', 'regular');
            DELETE FROM app_state_mutation_macs WHERE collection IN ('critical_unblock_low', 'regular');
            """),
        new(
            Version: 14,
            Name: "014_message_status",
            Sql: """
            ALTER TABLE messages ADD COLUMN status INTEGER NOT NULL DEFAULT -1;
            """),
        new(
            Version: 15,
            Name: "015_cleanup_blank_reactions",
            Sql: """
            DELETE FROM messages
            WHERE type = 0
              AND (text IS NULL OR text = '')
              AND mime_type IS NULL
              AND direct_path IS NULL
              AND media_key IS NULL
              AND interactive_json IS NULL
              AND quoted_message_id IS NULL;
            """),
        new(
            Version: 16,
            Name: "016_resync_regular_high",
            Sql: """
            DELETE FROM app_state_versions WHERE collection = 'regular_high';
            DELETE FROM app_state_mutation_macs WHERE collection = 'regular_high';
            """),
        new(
            Version: 17,
            Name: "017_chat_last_reaction",
            Sql: """
            ALTER TABLE chats ADD COLUMN last_reaction_msg_id TEXT;
            ALTER TABLE chats ADD COLUMN last_reaction_sender TEXT;
            ALTER TABLE chats ADD COLUMN last_reaction_from_me INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE chats ADD COLUMN last_reaction_emoji TEXT;
            ALTER TABLE chats ADD COLUMN last_reaction_timestamp INTEGER NOT NULL DEFAULT 0;
            """),
        new(
            Version: 18,
            Name: "018_resync_regular_low",
            Sql: """
            DELETE FROM app_state_versions WHERE collection = 'regular_low';
            DELETE FROM app_state_mutation_macs WHERE collection = 'regular_low';
            """),
        new(
            Version: 19,
            Name: "019_backfill_last_reaction",
            Sql: """
            UPDATE chats
            SET last_reaction_msg_id = (
                    SELECT m.id FROM messages m
                    WHERE m.chat_jid = chats.id AND m.device_id = chats.device_id
                      AND (m.type != 6 OR m.is_revoked = 1 OR m.text LIKE '[Voice call%' OR m.text LIKE '[Video call%')
                    ORDER BY m.timestamp DESC, m.id DESC LIMIT 1
                ),
                last_reaction_sender = (
                    SELECT je.key
                    FROM messages m, json_each(m.reactions_json) je
                    WHERE m.chat_jid = chats.id AND m.device_id = chats.device_id
                      AND (m.type != 6 OR m.is_revoked = 1 OR m.text LIKE '[Voice call%' OR m.text LIKE '[Video call%')
                      AND COALESCE(m.is_revoked, 0) = 0
                      AND m.id = (
                          SELECT m2.id FROM messages m2
                          WHERE m2.chat_jid = chats.id AND m2.device_id = chats.device_id
                            AND (m2.type != 6 OR m2.is_revoked = 1 OR m2.text LIKE '[Voice call%' OR m2.text LIKE '[Video call%')
                          ORDER BY m2.timestamp DESC, m2.id DESC LIMIT 1
                      )
                      AND (
                          je.key = 'me'
                          OR EXISTS (
                              SELECT 1 FROM device d WHERE d.id = chats.device_id AND (
                                  (CASE WHEN instr(d.lid, ':') > 0 THEN substr(d.lid, 1, instr(d.lid, ':') - 1) || substr(d.lid, instr(d.lid, '@')) ELSE d.lid END) = je.key
                                  OR (CASE WHEN instr(d.pn, ':') > 0 THEN substr(d.pn, 1, instr(d.pn, ':') - 1) || substr(d.pn, instr(d.pn, '@')) ELSE d.pn END) = je.key
                              )
                          )
                      )
                    LIMIT 1
                ),
                last_reaction_from_me = 1,
                last_reaction_emoji = (
                    SELECT je.value
                    FROM messages m, json_each(m.reactions_json) je
                    WHERE m.chat_jid = chats.id AND m.device_id = chats.device_id
                      AND (m.type != 6 OR m.is_revoked = 1 OR m.text LIKE '[Voice call%' OR m.text LIKE '[Video call%')
                      AND COALESCE(m.is_revoked, 0) = 0
                      AND m.id = (
                          SELECT m2.id FROM messages m2
                          WHERE m2.chat_jid = chats.id AND m2.device_id = chats.device_id
                            AND (m2.type != 6 OR m2.is_revoked = 1 OR m2.text LIKE '[Voice call%' OR m2.text LIKE '[Video call%')
                          ORDER BY m2.timestamp DESC, m2.id DESC LIMIT 1
                      )
                      AND (
                          je.key = 'me'
                          OR EXISTS (
                              SELECT 1 FROM device d WHERE d.id = chats.device_id AND (
                                  (CASE WHEN instr(d.lid, ':') > 0 THEN substr(d.lid, 1, instr(d.lid, ':') - 1) || substr(d.lid, instr(d.lid, '@')) ELSE d.lid END) = je.key
                                  OR (CASE WHEN instr(d.pn, ':') > 0 THEN substr(d.pn, 1, instr(d.pn, ':') - 1) || substr(d.pn, instr(d.pn, '@')) ELSE d.pn END) = je.key
                              )
                          )
                      )
                    LIMIT 1
                ),
                last_reaction_timestamp = (
                    SELECT m.timestamp FROM messages m
                    WHERE m.chat_jid = chats.id AND m.device_id = chats.device_id
                      AND (m.type != 6 OR m.is_revoked = 1 OR m.text LIKE '[Voice call%' OR m.text LIKE '[Video call%')
                    ORDER BY m.timestamp DESC, m.id DESC LIMIT 1
                )
            WHERE NULLIF(last_reaction_emoji, '') IS NULL
              AND EXISTS (
                  SELECT 1
                  FROM messages m, json_each(m.reactions_json) je
                  WHERE m.chat_jid = chats.id AND m.device_id = chats.device_id
                    AND COALESCE(m.is_revoked, 0) = 0
                    AND m.id = (
                        SELECT m2.id FROM messages m2
                        WHERE m2.chat_jid = chats.id AND m2.device_id = chats.device_id
                          AND (m2.type != 6 OR m2.is_revoked = 1 OR m2.text LIKE '[Voice call%' OR m2.text LIKE '[Video call%')
                        ORDER BY m2.timestamp DESC, m2.id DESC LIMIT 1
                    )
                    AND NULLIF(je.value, '') IS NOT NULL
                    AND (
                        je.key = 'me'
                        OR EXISTS (
                            SELECT 1 FROM device d WHERE d.id = chats.device_id AND (
                                (CASE WHEN instr(d.lid, ':') > 0 THEN substr(d.lid, 1, instr(d.lid, ':') - 1) || substr(d.lid, instr(d.lid, '@')) ELSE d.lid END) = je.key
                                OR (CASE WHEN instr(d.pn, ':') > 0 THEN substr(d.pn, 1, instr(d.pn, ':') - 1) || substr(d.pn, instr(d.pn, '@')) ELSE d.pn END) = je.key
                            )
                        )
                    )
              );
            """),
        new(
            Version: 20,
            Name: "020_fix_revoked_stubs_and_rich_json",
            Sql: """
            UPDATE messages
            SET is_revoked = 1,
                text = '[Message deleted]'
            WHERE COALESCE(is_revoked, 0) = 0
              AND text LIKE '[Revoke]%';

            UPDATE messages
            SET type = 0,
                text = json_extract(text, '$.sections[0].view_model.primitive.text')
            WHERE type = 6
              AND text LIKE '{"response_id"%'
              AND json_valid(text) = 1
              AND NULLIF(json_extract(text, '$.sections[0].view_model.primitive.text'), '') IS NOT NULL;
            """)
        ,
        new(
            Version: 21,
            Name: "021_canonical_appsync_and_device_list_metadata",
            Sql: """
            ALTER TABLE app_state_versions ADD COLUMN state TEXT NOT NULL DEFAULT 'active';
            ALTER TABLE app_state_versions ADD COLUMN finite_failure_start_time_ms INTEGER;
            ALTER TABLE app_state_versions ADD COLUMN is_mac_mismatch_fatal INTEGER NOT NULL DEFAULT 0;

            ALTER TABLE device_list_cache ADD COLUMN raw_id INTEGER;
            ALTER TABLE device_list_cache ADD COLUMN list_timestamp INTEGER;
            ALTER TABLE device_list_cache ADD COLUMN valid_indexes_json TEXT;
            ALTER TABLE device_list_cache ADD COLUMN current_index INTEGER;
            ALTER TABLE device_list_cache ADD COLUMN expected_ts INTEGER;
            ALTER TABLE device_list_cache ADD COLUMN adv_account_type TEXT;
            """),
        new(
            Version: 22,
            Name: "022_group_community_metadata",
            Sql: """
            ALTER TABLE groups ADD COLUMN parent_group_jid TEXT;
            ALTER TABLE groups ADD COLUMN is_parent_group INTEGER NOT NULL DEFAULT 0;
            """),
        new(
            Version: 23,
            Name: "023_chat_unread_mentions",
            Sql: """
            ALTER TABLE chats ADD COLUMN unread_mention_count INTEGER NOT NULL DEFAULT 0;
            """),
        new(
            Version: 24,
            Name: "024_labels_active_and_type",
            Sql: """
            ALTER TABLE labels ADD COLUMN is_active INTEGER NOT NULL DEFAULT 1;
            ALTER TABLE labels ADD COLUMN type INTEGER;
            """)
    ];

    internal const string ConsolidateAllDevicesLidPnChatsSql = """
        UPDATE chats
        SET
            name = COALESCE(
                NULLIF(chats.name, ''),
                (SELECT NULLIF(c_pn.name, '') FROM lid_pn_mapping m JOIN chats c_pn ON c_pn.id = m.phone_number AND c_pn.device_id = m.device_id WHERE m.lid = chats.id AND m.device_id = chats.device_id LIMIT 1)
            ),
            last_msg_timestamp = MAX(
                chats.last_msg_timestamp,
                COALESCE((SELECT MAX(c_pn.last_msg_timestamp) FROM lid_pn_mapping m JOIN chats c_pn ON c_pn.id = m.phone_number AND c_pn.device_id = m.device_id WHERE m.lid = chats.id AND m.device_id = chats.device_id), 0)
            ),
            unread_count = CASE
                WHEN COALESCE((SELECT MAX(c_pn.last_msg_timestamp) FROM lid_pn_mapping m JOIN chats c_pn ON c_pn.id = m.phone_number AND c_pn.device_id = m.device_id WHERE m.lid = chats.id AND m.device_id = chats.device_id), -1) > chats.last_msg_timestamp
                    THEN COALESCE((SELECT c_pn.unread_count FROM lid_pn_mapping m JOIN chats c_pn ON c_pn.id = m.phone_number AND c_pn.device_id = m.device_id WHERE m.lid = chats.id AND m.device_id = chats.device_id ORDER BY c_pn.last_msg_timestamp DESC LIMIT 1), chats.unread_count)
                ELSE MAX(chats.unread_count, COALESCE((SELECT MAX(c_pn.unread_count) FROM lid_pn_mapping m JOIN chats c_pn ON c_pn.id = m.phone_number AND c_pn.device_id = m.device_id WHERE m.lid = chats.id AND m.device_id = chats.device_id), 0))
            END,
            pinned = MAX(
                chats.pinned,
                COALESCE((SELECT MAX(c_pn.pinned) FROM lid_pn_mapping m JOIN chats c_pn ON c_pn.id = m.phone_number AND c_pn.device_id = m.device_id WHERE m.lid = chats.id AND m.device_id = chats.device_id), 0)
            ),
            is_favorite = MAX(
                chats.is_favorite,
                COALESCE((SELECT MAX(c_pn.is_favorite) FROM lid_pn_mapping m JOIN chats c_pn ON c_pn.id = m.phone_number AND c_pn.device_id = m.device_id WHERE m.lid = chats.id AND m.device_id = chats.device_id), 0)
            ),
            mute_end_timestamp = COALESCE(
                chats.mute_end_timestamp,
                (SELECT c_pn.mute_end_timestamp FROM lid_pn_mapping m JOIN chats c_pn ON c_pn.id = m.phone_number AND c_pn.device_id = m.device_id WHERE m.lid = chats.id AND m.device_id = chats.device_id AND c_pn.mute_end_timestamp IS NOT NULL LIMIT 1)
            )
        WHERE EXISTS (
            SELECT 1 FROM lid_pn_mapping m
            JOIN chats c_pn ON c_pn.id = m.phone_number AND c_pn.device_id = m.device_id
            WHERE m.lid = chats.id AND m.device_id = chats.device_id
        );

        UPDATE OR IGNORE messages
        SET chat_jid = (
            SELECT m.lid FROM lid_pn_mapping m
            JOIN chats c_lid ON c_lid.id = m.lid AND c_lid.device_id = m.device_id
            WHERE m.phone_number = messages.chat_jid AND m.device_id = messages.device_id
            LIMIT 1
        )
        WHERE EXISTS (
            SELECT 1 FROM lid_pn_mapping m
            JOIN chats c_lid ON c_lid.id = m.lid AND c_lid.device_id = m.device_id
            WHERE m.phone_number = messages.chat_jid AND m.device_id = messages.device_id
        );

        DELETE FROM messages
        WHERE EXISTS (
            SELECT 1 FROM lid_pn_mapping m
            JOIN chats c_lid ON c_lid.id = m.lid AND c_lid.device_id = m.device_id
            WHERE m.phone_number = messages.chat_jid AND m.device_id = messages.device_id
        );

        UPDATE OR IGNORE label_chats
        SET chat_jid = (
            SELECT m.lid FROM lid_pn_mapping m
            JOIN chats c_lid ON c_lid.id = m.lid AND c_lid.device_id = m.device_id
            WHERE m.phone_number = label_chats.chat_jid AND m.device_id = label_chats.device_id
            LIMIT 1
        )
        WHERE EXISTS (
            SELECT 1 FROM lid_pn_mapping m
            JOIN chats c_lid ON c_lid.id = m.lid AND c_lid.device_id = m.device_id
            WHERE m.phone_number = label_chats.chat_jid AND m.device_id = label_chats.device_id
        );

        DELETE FROM label_chats
        WHERE EXISTS (
            SELECT 1 FROM lid_pn_mapping m
            JOIN chats c_lid ON c_lid.id = m.lid AND c_lid.device_id = m.device_id
            WHERE m.phone_number = label_chats.chat_jid AND m.device_id = label_chats.device_id
        );

        DELETE FROM active_message_ranges
        WHERE EXISTS (
            SELECT 1 FROM lid_pn_mapping m
            JOIN chats c_lid ON c_lid.id = m.lid AND c_lid.device_id = m.device_id
            WHERE m.phone_number = active_message_ranges.chat_jid AND m.device_id = active_message_ranges.device_id
        );

        DELETE FROM chats
        WHERE EXISTS (
            SELECT 1 FROM lid_pn_mapping m
            JOIN chats c_lid ON c_lid.id = m.lid AND c_lid.device_id = m.device_id
            WHERE m.phone_number = chats.id AND m.device_id = chats.device_id
        );
        """;

    internal static async Task ApplyPendingAsync(SqliteConnection connection, CancellationToken ct)
    {
        using (var bootstrapCmd = connection.CreateCommand())
        {
            bootstrapCmd.CommandText = """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    version INTEGER PRIMARY KEY NOT NULL,
                    name TEXT NOT NULL,
                    applied_at INTEGER NOT NULL
                );
                """;
            await bootstrapCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var applied = new HashSet<int>();
        using (var selectCmd = connection.CreateCommand())
        {
            selectCmd.CommandText = "SELECT version FROM schema_migrations;";
            using var reader = await selectCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                applied.Add(reader.GetInt32(0));
            }
        }

        foreach (var migration in All)
        {
            if (applied.Contains(migration.Version))
            {
                continue;
            }

            using var txCmd = connection.CreateCommand();
            txCmd.CommandText = "BEGIN IMMEDIATE;";
            await txCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            try
            {
                using (var sqlCmd = connection.CreateCommand())
                {
                    sqlCmd.CommandText = migration.Sql;
                    await sqlCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                using (var recordCmd = connection.CreateCommand())
                {
                    recordCmd.CommandText = """
                        INSERT INTO schema_migrations (version, name, applied_at)
                        VALUES ($version, $name, $appliedAt);
                        """;
                    recordCmd.Parameters.AddWithValue("$version", migration.Version);
                    recordCmd.Parameters.AddWithValue("$name", migration.Name);
                    recordCmd.Parameters.AddWithValue("$appliedAt", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    await recordCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                using var commitCmd = connection.CreateCommand();
                commitCmd.CommandText = "COMMIT;";
                await commitCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    using var rollbackCmd = connection.CreateCommand();
                    rollbackCmd.CommandText = "ROLLBACK;";
                    await rollbackCmd.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore secondary rollback failure while preserving root exception.
                }
                throw;
            }
        }
    }
}
