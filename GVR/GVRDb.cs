using MySqlConnector;
using sblngavnav6.Data;
using sblngavnav6.Services;
using System.Collections.Concurrent;

namespace sblngavnav6.GVR
{
    public sealed record GVRImage(long Id, ulong GuildId, ulong ChannelId, ulong MessageId, ulong ItemId, bool IsEmbed);

    public sealed class GVRDb
    {
        private const string LogSource = "GOVOR";
        private const int CommandTimeoutSeconds = 30;
        private const int BatchSize = 500;

        private readonly ConcurrentDictionary<ulong, long> _revisions = new();
        private int _warned;

        public long GetRevision(ulong guildId) => _revisions.GetValueOrDefault(guildId);

        private void BumpRevision(ulong guildId) =>
            _revisions.AddOrUpdate(guildId, 1, static (_, current) => current + 1);

        public async Task<List<GVRConfig>> LoadAllSettingsAsync(CancellationToken cancellationToken = default)
        {
            var result = new List<GVRConfig>();
            if (!await ReadyAsync().ConfigureAwait(false))
                return result;

            try
            {
                await using var conn = await ConnectAsync(cancellationToken).ConfigureAwait(false);
                await using var cmd = Command(conn, """
                    SELECT guild_id, enabled, source_channel_id, step, word_count, collection,
                           chance, demotivator_chance, random_words, verbal_abuse, interval_ms
                      FROM guild_settings
                    """);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    result.Add(new GVRConfig
                    {
                        GuildId = reader.GetUInt64(0),
                        Enabled = reader.GetBoolean(1),
                        SourceChannelId = reader.GetUInt64(2),
                        Step = (uint)Math.Clamp(reader.GetInt32(3), 1, 15),
                        Count = Math.Clamp(reader.GetInt32(4), 3, 50),
                        Collection = (uint)Math.Clamp(reader.GetInt32(5), 0, 300),
                        Chance = (uint)Math.Clamp(reader.GetInt32(6), 0, 100),
                        DemotivatorChance = (uint)Math.Clamp(reader.GetInt32(7), 0, 100),
                        Rand = reader.GetBoolean(8),
                        VerbalAbuseBySheff = reader.GetBoolean(9),
                        IntervalMs = GVRConfig.ClampIntervalMs(reader.GetInt32(10))
                    });
                }
            }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Настройки не загружены: {ex.Message}");
            }

            return result;
        }

        public async Task SaveSettingsAsync(GVRConfig config, CancellationToken cancellationToken = default)
        {
            if (config is null || config.GuildId == 0 || !await ReadyAsync().ConfigureAwait(false))
                return;

            try
            {
                await using var conn = await ConnectAsync(cancellationToken).ConfigureAwait(false);
                await using var cmd = Command(conn, """
                    INSERT INTO guild_settings (
                        guild_id, enabled, source_channel_id, step, word_count, collection,
                        chance, demotivator_chance, random_words, verbal_abuse, interval_ms
                    )
                    VALUES (
                        @guild, @enabled, @channel, @step, @count, @collection,
                        @chance, @demot, @rand, @abuse, @interval
                    )
                    ON DUPLICATE KEY UPDATE
                        enabled = VALUES(enabled),
                        source_channel_id = VALUES(source_channel_id),
                        step = VALUES(step),
                        word_count = VALUES(word_count),
                        collection = VALUES(collection),
                        chance = VALUES(chance),
                        demotivator_chance = VALUES(demotivator_chance),
                        random_words = VALUES(random_words),
                        verbal_abuse = VALUES(verbal_abuse),
                        interval_ms = VALUES(interval_ms)
                    """);

                cmd.Parameters.AddWithValue("@guild", config.GuildId);
                cmd.Parameters.AddWithValue("@enabled", config.Enabled ? 1 : 0);
                cmd.Parameters.AddWithValue("@channel", config.SourceChannelId);
                cmd.Parameters.AddWithValue("@step", (int)config.Step);
                cmd.Parameters.AddWithValue("@count", config.Count);
                cmd.Parameters.AddWithValue("@collection", (int)config.Collection);
                cmd.Parameters.AddWithValue("@chance", (int)config.Chance);
                cmd.Parameters.AddWithValue("@demot", (int)config.DemotivatorChance);
                cmd.Parameters.AddWithValue("@rand", config.Rand ? 1 : 0);
                cmd.Parameters.AddWithValue("@abuse", config.VerbalAbuseBySheff ? 1 : 0);
                cmd.Parameters.AddWithValue("@interval", GVRConfig.ClampIntervalMs(config.IntervalMs));

                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Настройки не сохранены (g={config.GuildId}): {ex.Message}");
            }
        }

        public async Task<List<string>> LoadAsync(ulong guildId, CancellationToken cancellationToken = default)
        {
            var lines = new List<string>();

            if (guildId == 0 || !await ReadyAsync().ConfigureAwait(false))
                return lines;

            await using var conn = await ConnectAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = Command(conn, "SELECT content FROM messages WHERE guild_id = @g");
            cmd.Parameters.AddWithValue("@g", guildId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                lines.Add(reader.GetString(0));

            return lines;
        }

        public async Task<List<string>> LoadAllAsync(CancellationToken cancellationToken = default)
        {
            var lines = new List<string>();

            if (!await ReadyAsync().ConfigureAwait(false))
                return lines;

            await using var conn = await ConnectAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = Command(conn, "SELECT content FROM messages");
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                lines.Add(reader.GetString(0));

            return lines;
        }

        public async Task<(int Count, long MaxId)> StampAsync(ulong? guildId = null, CancellationToken cancellationToken = default)
        {
            if (!await ReadyAsync().ConfigureAwait(false))
                return (0, 0);

            await using var conn = await ConnectAsync(cancellationToken).ConfigureAwait(false);
            var sql = guildId.HasValue
                ? "SELECT COUNT(*), COALESCE(MAX(id), 0) FROM messages WHERE guild_id = @g"
                : "SELECT COUNT(*), COALESCE(MAX(id), 0) FROM messages";
            await using var cmd = Command(conn, sql);
            if (guildId is { } gid)
                cmd.Parameters.AddWithValue("@g", gid);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                return (0, 0);

            return (Convert.ToInt32(reader.GetValue(0)), Convert.ToInt64(reader.GetValue(1)));
        }

        public async Task<int> ImageCountAsync(ulong? guildId = null, CancellationToken cancellationToken = default)
        {
            if (!await ReadyAsync().ConfigureAwait(false))
                return 0;

            await using var conn = await ConnectAsync(cancellationToken).ConfigureAwait(false);
            var sql = guildId.HasValue
                ? "SELECT COUNT(*) FROM images WHERE guild_id = @g"
                : "SELECT COUNT(*) FROM images";
            await using var cmd = Command(conn, sql);
            if (guildId is { } gid)
                cmd.Parameters.AddWithValue("@g", gid);

            return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        }

        public async Task<int> AddAsync(ulong guildId, IReadOnlyCollection<string> contents, CancellationToken cancellationToken = default)
        {
            if (guildId == 0 || contents.Count == 0 || !await ReadyAsync().ConfigureAwait(false))
                return 0;

            await using var conn = await ConnectAsync(cancellationToken).ConfigureAwait(false);
            var added = 0;

            foreach (var batch in contents.Chunk(BatchSize))
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandTimeout = CommandTimeoutSeconds;

                var values = new List<string>(batch.Length);

                for (var index = 0; index < batch.Length; index++)
                {
                    values.Add($"(@g, @c{index})");
                    cmd.Parameters.AddWithValue($"@c{index}", Trim(batch[index]));
                }

                cmd.Parameters.AddWithValue("@g", guildId);
                cmd.CommandText = $"INSERT IGNORE INTO messages (guild_id, content) VALUES {string.Join(", ", values)}";

                added += await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (added > 0)
                BumpRevision(guildId);

            return added;
        }

        public async Task<int> AddImagesAsync(IReadOnlyCollection<GVRImage> images, CancellationToken cancellationToken = default)
        {
            if (images.Count == 0 || !await ReadyAsync().ConfigureAwait(false))
                return 0;

            var added = 0;

            try
            {
                await using var conn = await ConnectAsync(cancellationToken).ConfigureAwait(false);

                foreach (var batch in images.Chunk(BatchSize))
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandTimeout = CommandTimeoutSeconds;

                    var values = new List<string>(batch.Length);

                    for (var index = 0; index < batch.Length; index++)
                    {
                        values.Add($"(@g{index}, @c{index}, @m{index}, @i{index}, @e{index})");
                        cmd.Parameters.AddWithValue($"@g{index}", batch[index].GuildId);
                        cmd.Parameters.AddWithValue($"@c{index}", batch[index].ChannelId);
                        cmd.Parameters.AddWithValue($"@m{index}", batch[index].MessageId);
                        cmd.Parameters.AddWithValue($"@i{index}", batch[index].ItemId);
                        cmd.Parameters.AddWithValue($"@e{index}", batch[index].IsEmbed ? 1 : 0);
                    }

                    cmd.CommandText = $"INSERT IGNORE INTO images (guild_id, channel_id, message_id, item_id, is_embed) VALUES {string.Join(", ", values)}";

                    added += await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (MySqlException ex)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Картинки не сохранены: {ex.Message}");
            }

            return added;
        }

        public async Task<GVRImage> RandomImageAsync(ulong guildId, CancellationToken cancellationToken = default)
        {
            if (guildId == 0 || !await ReadyAsync().ConfigureAwait(false))
                return null;

            try
            {
                await using var conn = await ConnectAsync(cancellationToken).ConfigureAwait(false);

                int count;
                await using (var countCmd = Command(conn, "SELECT COUNT(*) FROM images WHERE guild_id = @g"))
                {
                    countCmd.Parameters.AddWithValue("@g", guildId);
                    count = Convert.ToInt32(await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
                }

                if (count <= 0)
                    return null;

                var offset = Random.Shared.Next(count);
                await using var cmd = Command(conn, "SELECT id, guild_id, channel_id, message_id, item_id, is_embed FROM images WHERE guild_id = @g LIMIT 1 OFFSET @offset");
                cmd.Parameters.AddWithValue("@g", guildId);
                cmd.Parameters.AddWithValue("@offset", offset);

                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    return null;

                return new GVRImage(reader.GetInt64(0), reader.GetUInt64(1), reader.GetUInt64(2), reader.GetUInt64(3), reader.GetUInt64(4), reader.GetBoolean(5));
            }
            catch (MySqlException ex)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Картинка не загружена (g={guildId}): {ex.Message}");
                return null;
            }
        }

        public async Task RemoveImageAsync(long id, CancellationToken cancellationToken = default)
        {
            if (!await ReadyAsync().ConfigureAwait(false))
                return;

            await using var conn = await ConnectAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = Command(conn, "DELETE FROM images WHERE id = @id");
            cmd.Parameters.AddWithValue("@id", id);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<int> PruneAsync(ulong guildId, CancellationToken cancellationToken = default)
        {
            if (guildId == 0 || !await ReadyAsync().ConfigureAwait(false))
                return 0;

            await using var conn = await ConnectAsync(cancellationToken).ConfigureAwait(false);
            int removed;

            await using (var cmd = Command(conn, """
                DELETE FROM messages
                WHERE guild_id = @g
                  AND (
                       TRIM(content) = ''
                    OR content LIKE '%https://%'
                    OR content LIKE CONCAT(@p1, '%')
                    OR content LIKE CONCAT(@p2, '%')
                  )
                """))
            {
                cmd.Parameters.AddWithValue("@g", guildId);
                cmd.Parameters.AddWithValue("@p1", Global.Vars.Cfg.pref1);
                cmd.Parameters.AddWithValue("@p2", Global.Vars.Cfg.pref2);
                removed = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var drop = new List<ulong>();
            var fix = new List<(ulong Id, string Content)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            await using (var cmd = Command(conn, "SELECT id, content FROM messages WHERE guild_id = @g ORDER BY id"))
            {
                cmd.Parameters.AddWithValue("@g", guildId);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var id = reader.GetUInt64(0);
                    var content = reader.GetString(1);
                    var clean = GVRText.Sanitize(content);

                    if (clean is null || !seen.Add(clean))
                        drop.Add(id);
                    else if (clean != content)
                        fix.Add((id, clean));
                }
            }

            foreach (var batch in drop.Chunk(BatchSize))
            {
                await using var cmd = Command(conn, $"DELETE FROM messages WHERE id IN ({string.Join(", ", batch)})");
                removed += await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var (id, content) in fix)
            {
                await using var cmd = Command(conn, "UPDATE IGNORE messages SET content = @c WHERE id = @id");
                cmd.Parameters.AddWithValue("@c", Trim(content));
                cmd.Parameters.AddWithValue("@id", id);
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (removed > 0 || fix.Count > 0)
                BumpRevision(guildId);

            return removed;
        }

        private async Task<bool> ReadyAsync()
        {
            if (!Global.Vars.Cfg.gvrEnabled)
                return false;

            if (!string.IsNullOrWhiteSpace(Global.Vars.Cfg.connectionString) && !string.IsNullOrWhiteSpace(Global.Vars.Cfg.gvrBase))
                return true;

            if (Interlocked.Exchange(ref _warned, 1) == 0)
                await LoggingService.LogWarningAsync(LogSource, "не заданы System:DbConnectionString или GVR:Database, говорилка не работает");

            return false;
        }

        private static string Trim(string content)
        {
            content = content?.Trim() ?? string.Empty;

            return content.Length > 1024 ? content[..1024] : content;
        }

        private static async Task<MySqlConnection> ConnectAsync(CancellationToken cancellationToken)
        {
            var builder = new MySqlConnectionStringBuilder(Global.Vars.Cfg.connectionString)
            {
                Database = Global.Vars.Cfg.gvrBase
            };

            var conn = new MySqlConnection(builder.ConnectionString);
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            return conn;
        }

        private static MySqlCommand Command(MySqlConnection conn, string sql) =>
            new(sql, conn) { CommandTimeout = CommandTimeoutSeconds };
    }
}
