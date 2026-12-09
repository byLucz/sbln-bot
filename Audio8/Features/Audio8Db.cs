using Lavalink4NET.Tracks;
using MySqlConnector;
using sblngavnav6.Data;
using sblngavnav6.Services;
using static sblngavnav6.Common.Utils.Text;
using static sblngavnav6.Audio8.Audio8Constants;

namespace sblngavnav6.Audio8
{
    [Flags]
    internal enum Audio8StatsParts
    {
        None = 0,
        Totals = 1,
        Tracks = 2,
        Authors = 4,
        Listeners = 8,
        GuildOverview = Totals | Tracks | Listeners,
        UserOverview = Totals | Tracks | Authors,
        AllGuild = Totals | Tracks | Authors | Listeners,
        AllUser = Totals | Tracks | Authors
    }

    internal sealed record Audio8RadioCandidate(string Query, string TrackKey);

    internal sealed record Audio8RankedTrack(string Title, string Author, int Plays);

    internal sealed record Audio8RankedAuthor(string Author, int Plays);

    internal sealed record Audio8RankedListener(ulong UserId, int Plays, long DurationMs);

    internal sealed record Audio8GuildStats(
        int TotalPlays,
        long TotalDurationMs,
        int UniqueTracks,
        List<Audio8RankedTrack> TopTracks,
        List<Audio8RankedAuthor> TopAuthors,
        List<Audio8RankedListener> TopListeners);

    internal sealed record Audio8UserStats(
        int TotalPlays,
        long TotalDurationMs,
        int UniqueTracks,
        List<Audio8RankedTrack> TopTracks,
        List<Audio8RankedAuthor> TopAuthors);

    internal sealed class Audio8Db : IDisposable
    {
        private const int CommandTimeoutSeconds = 15;
        private const int FlushBatchThreshold = 25;
        private const int FlushChunkSize = 50;
        private const int MaxBufferedPlays = 500;

        private sealed record PlayRecord(
            ulong GuildId,
            string TrackKey,
            string Title,
            string Author,
            string Source,
            long DurationMs,
            ulong[] Listeners,
            DateTime PlayedAtUtc);

        private readonly SemaphoreSlim _schemaGate = new(1, 1);
        private readonly SemaphoreSlim _flushGate = new(1, 1);
        private readonly Lock _bufferLock = new();
        private readonly LinkedList<PlayRecord> _playBuffer = new();

        private volatile bool _schemaReady;
        private int _warned;
        private int _flushScheduled;
        private int _consecutiveFlushFailures;
        private DateTimeOffset _flushBackoffUntilUtc;
        private string _connectionString;
        private volatile bool _disposed;

        public static bool Configured =>
            !string.IsNullOrWhiteSpace(Global.Vars.Cfg.connectionString)
            && !string.IsNullOrWhiteSpace(Global.Vars.Cfg.audioBase);

        public int BufferedPlaysCount
        {
            get
            {
                lock (_bufferLock)
                    return _playBuffer.Count;
            }
        }

        public int FlushBackoffSeconds
        {
            get
            {
                var remaining = _flushBackoffUntilUtc - DateTimeOffset.UtcNow;
                return remaining > TimeSpan.Zero ? (int)Math.Ceiling(remaining.TotalSeconds) : 0;
            }
        }

        private async Task<MySqlConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            _connectionString ??= new MySqlConnectionStringBuilder(Global.Vars.Cfg.connectionString)
            {
                Database = Global.Vars.Cfg.audioBase
            }.ConnectionString;

            var conn = new MySqlConnection(_connectionString);
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            return conn;
        }

        private async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
        {
            if (_schemaReady)
                return;

            await _schemaGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_schemaReady)
                    return;

                await using var conn = await ConnectAsync(cancellationToken).ConfigureAwait(false);
                const string sql = @"
                    CREATE TABLE IF NOT EXISTS spotify_playlists (
                        user_id BIGINT UNSIGNED PRIMARY KEY,
                        playlist_id VARCHAR(64) NOT NULL,
                        playlist_url VARCHAR(255) NOT NULL,
                        created_at DATETIME NOT NULL
                    ) DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
                    CREATE TABLE IF NOT EXISTS spotify_likes (
                        user_id BIGINT UNSIGNED NOT NULL,
                        track_id VARCHAR(64) NOT NULL,
                        source_key VARCHAR(255) NULL,
                        title VARCHAR(255) NOT NULL,
                        author VARCHAR(255) NOT NULL,
                        liked_at DATETIME NOT NULL,
                        PRIMARY KEY (user_id, track_id),
                        INDEX idx_likes_track (track_id),
                        INDEX idx_likes_source (source_key)
                    ) DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
                    CREATE TABLE IF NOT EXISTS spotify_state (
                        k VARCHAR(64) PRIMARY KEY,
                        v TEXT NOT NULL,
                        updated_at DATETIME NOT NULL
                    ) DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
                    CREATE TABLE IF NOT EXISTS play_history (
                        id BIGINT AUTO_INCREMENT PRIMARY KEY,
                        guild_id BIGINT UNSIGNED NOT NULL,
                        track_key VARCHAR(255) NOT NULL,
                        title VARCHAR(255) NOT NULL,
                        author VARCHAR(255) NOT NULL,
                        source VARCHAR(32) NOT NULL,
                        duration_ms BIGINT NOT NULL,
                        listener_count INT NOT NULL,
                        played_at DATETIME NOT NULL,
                        INDEX idx_play_guild_at (guild_id, played_at),
                        INDEX idx_play_guild_author (guild_id, author),
                        INDEX idx_play_guild_at_track (guild_id, played_at, track_key)
                    ) DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
                    CREATE TABLE IF NOT EXISTS play_listeners (
                        play_id BIGINT NOT NULL,
                        guild_id BIGINT UNSIGNED NOT NULL,
                        user_id BIGINT UNSIGNED NOT NULL,
                        PRIMARY KEY (play_id, user_id),
                        INDEX idx_listeners_guild_user (guild_id, user_id),
                        CONSTRAINT fk_play_listeners_history FOREIGN KEY (play_id) REFERENCES play_history(id) ON DELETE CASCADE
                    ) DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;";

                await using var cmd = new MySqlCommand(sql, conn) { CommandTimeout = CommandTimeoutSeconds };
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                await EnsureUtf8Mb4AndIndexesAsync(conn, cancellationToken).ConfigureAwait(false);
                _schemaReady = true;
            }
            finally
            {
                _schemaGate.Release();
            }
        }

        private static async Task EnsureUtf8Mb4AndIndexesAsync(MySqlConnection conn, CancellationToken cancellationToken)
        {
            try
            {
                var tablesToConvert = new List<string>();
                const string checkCharsetSql = @"
                    SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES
                    WHERE TABLE_SCHEMA = DATABASE()
                      AND TABLE_NAME IN ('spotify_playlists', 'spotify_likes', 'spotify_state', 'play_history', 'play_listeners')
                      AND TABLE_COLLATION NOT LIKE 'utf8mb4%';";

                await using (var checkCmd = new MySqlCommand(checkCharsetSql, conn) { CommandTimeout = CommandTimeoutSeconds })
                await using (var reader = await checkCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        tablesToConvert.Add(reader.GetString(0));
                }

                if (tablesToConvert.Count > 0)
                {
                    await using var fkOff = new MySqlCommand("SET FOREIGN_KEY_CHECKS = 0;", conn) { CommandTimeout = CommandTimeoutSeconds };
                    await fkOff.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        foreach (var table in tablesToConvert)
                        {
                            var alter = $"ALTER TABLE `{table}` CONVERT TO CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;";
                            await using var alterCmd = new MySqlCommand(alter, conn) { CommandTimeout = CommandTimeoutSeconds };
                            await alterCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        await using var fkOn = new MySqlCommand("SET FOREIGN_KEY_CHECKS = 1;", conn) { CommandTimeout = CommandTimeoutSeconds };
                        await fkOn.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                }

                const string checkIdxSql = @"
                    SELECT COUNT(*) FROM INFORMATION_SCHEMA.STATISTICS
                    WHERE TABLE_SCHEMA = DATABASE()
                      AND TABLE_NAME = 'play_history'
                      AND INDEX_NAME = 'idx_play_guild_at_track';";

                await using var idxCheckCmd = new MySqlCommand(checkIdxSql, conn) { CommandTimeout = CommandTimeoutSeconds };
                if (Convert.ToInt32(await idxCheckCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 0)
                {
                    await using var addIdxCmd = new MySqlCommand(
                        "CREATE INDEX idx_play_guild_at_track ON play_history (guild_id, played_at, track_key);",
                        conn) { CommandTimeout = CommandTimeoutSeconds };
                    await addIdxCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Миграция схемы Audio8 пропущена: {ex.Message}").ConfigureAwait(false);
            }
        }

        private static MySqlCommand Cmd(MySqlConnection conn, string sql, MySqlTransaction tx = null) =>
            new(sql, conn, tx) { CommandTimeout = CommandTimeoutSeconds };

        private async Task ExecAsync(string sql, Action<MySqlCommand> bind, CancellationToken ct = default)
        {
            await EnsureSchemaAsync(ct).ConfigureAwait(false);
            await using var conn = await ConnectAsync(ct).ConfigureAwait(false);
            await using var cmd = Cmd(conn, sql);
            bind(cmd);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        private async Task<object> ScalarAsync(string sql, Action<MySqlCommand> bind, CancellationToken ct = default)
        {
            await EnsureSchemaAsync(ct).ConfigureAwait(false);
            await using var conn = await ConnectAsync(ct).ConfigureAwait(false);
            await using var cmd = Cmd(conn, sql);
            bind(cmd);
            return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }

        public async Task<(string PlaylistId, string PlaylistUrl)?> GetSpotifyPlaylistAsync(ulong userId)
        {
            await EnsureSchemaAsync().ConfigureAwait(false);
            await using var conn = await ConnectAsync().ConfigureAwait(false);
            await using var cmd = Cmd(conn, "SELECT playlist_id, playlist_url FROM spotify_playlists WHERE user_id = @u LIMIT 1");
            cmd.Parameters.AddWithValue("@u", userId);
            await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
            return await reader.ReadAsync().ConfigureAwait(false)
                ? (reader.GetString("playlist_id"), reader.GetString("playlist_url"))
                : null;
        }

        public Task UpsertSpotifyPlaylistAsync(ulong userId, string playlistId, string playlistUrl) => ExecAsync(@"
            INSERT INTO spotify_playlists (user_id, playlist_id, playlist_url, created_at)
            VALUES (@u, @p, @url, @now)
            ON DUPLICATE KEY UPDATE playlist_id = @p, playlist_url = @url",
            cmd =>
            {
                cmd.Parameters.AddWithValue("@u", userId);
                cmd.Parameters.AddWithValue("@p", Truncate(playlistId ?? "", 64));
                cmd.Parameters.AddWithValue("@url", Truncate(playlistUrl ?? "", 255));
                cmd.Parameters.AddWithValue("@now", DateTime.UtcNow);
            });

        public async Task<bool> HasSpotifyLikeAsync(ulong userId, string trackId) =>
            Convert.ToInt32(await ScalarAsync(
                "SELECT COUNT(*) FROM spotify_likes WHERE user_id = @u AND track_id = @t",
                cmd => { cmd.Parameters.AddWithValue("@u", userId); cmd.Parameters.AddWithValue("@t", Truncate(trackId ?? "", 64)); })
                .ConfigureAwait(false)) > 0;

        public Task AddSpotifyLikeAsync(ulong userId, string trackId, string sourceKey, string title, string author) => ExecAsync(@"
            INSERT IGNORE INTO spotify_likes (user_id, track_id, source_key, title, author, liked_at)
            VALUES (@u, @t, @s, @title, @author, @now)",
            cmd =>
            {
                cmd.Parameters.AddWithValue("@u", userId);
                cmd.Parameters.AddWithValue("@t", Truncate(trackId ?? "", 64));
                cmd.Parameters.AddWithValue("@s", string.IsNullOrWhiteSpace(sourceKey) ? DBNull.Value : Truncate(sourceKey, 255));
                cmd.Parameters.AddWithValue("@title", Truncate(title ?? "", 255));
                cmd.Parameters.AddWithValue("@author", Truncate(author ?? "", 255));
                cmd.Parameters.AddWithValue("@now", DateTime.UtcNow);
            });

        public Task RemoveSpotifyLikeAsync(ulong userId, string trackId) => ExecAsync(
            "DELETE FROM spotify_likes WHERE user_id = @u AND track_id = @t",
            cmd => { cmd.Parameters.AddWithValue("@u", userId); cmd.Parameters.AddWithValue("@t", Truncate(trackId ?? "", 64)); });

        public Task DeleteAllSpotifyLikesForUserAsync(ulong userId) => ExecAsync(
            "DELETE FROM spotify_likes WHERE user_id = @u",
            cmd => cmd.Parameters.AddWithValue("@u", userId));

        public async Task<string> GetSpotifyStateAsync(string key, CancellationToken ct = default) =>
            await ScalarAsync("SELECT v FROM spotify_state WHERE k = @k LIMIT 1",
                cmd => cmd.Parameters.AddWithValue("@k", Truncate(key ?? "", 64)), ct).ConfigureAwait(false) is string v ? v : null;

        public Task SetSpotifyStateAsync(string key, string value, CancellationToken ct = default) => ExecAsync(@"
            INSERT INTO spotify_state (k, v, updated_at) VALUES (@k, @v, @now)
            ON DUPLICATE KEY UPDATE v = @v, updated_at = @now",
            cmd =>
            {
                cmd.Parameters.AddWithValue("@k", Truncate(key ?? "", 64));
                cmd.Parameters.AddWithValue("@v", value ?? "");
                cmd.Parameters.AddWithValue("@now", DateTime.UtcNow);
            }, ct);

        public async Task<int> CountSpotifyLikesForTrackAsync(string trackId, string sourceKey)
        {
            var hasTrack = !string.IsNullOrWhiteSpace(trackId);
            var hasSource = !string.IsNullOrWhiteSpace(sourceKey);
            if (!hasTrack && !hasSource)
                return 0;

            var sql = hasTrack && hasSource
                ? "SELECT COUNT(DISTINCT user_id) FROM (SELECT user_id FROM spotify_likes WHERE track_id = @t UNION ALL SELECT user_id FROM spotify_likes WHERE source_key = @s) u"
                : hasTrack
                    ? "SELECT COUNT(DISTINCT user_id) FROM spotify_likes WHERE track_id = @t"
                    : "SELECT COUNT(DISTINCT user_id) FROM spotify_likes WHERE source_key = @s";

            return Convert.ToInt32(await ScalarAsync(sql, cmd =>
            {
                if (hasTrack) cmd.Parameters.AddWithValue("@t", Truncate(trackId, 64));
                if (hasSource) cmd.Parameters.AddWithValue("@s", Truncate(sourceKey, 255));
            }).ConfigureAwait(false));
        }

        public async Task<int> CountSpotifyLikesForUserAsync(ulong userId) =>
            Convert.ToInt32(await ScalarAsync("SELECT COUNT(*) FROM spotify_likes WHERE user_id = @u",
                cmd => cmd.Parameters.AddWithValue("@u", userId)).ConfigureAwait(false));

        private (long Plays, long Likes, DateTimeOffset At)? _totalsCache;

        public async Task<(long Plays, long Likes, bool Available)> GetTotalsAsync(CancellationToken cancellationToken = default)
        {
            if (_disposed || !Configured)
                return (0, 0, false);

            var now = DateTimeOffset.UtcNow;
            lock (_bufferLock)
            {
                if (_totalsCache is { } cached && now - cached.At < TimeSpan.FromSeconds(60))
                    return (cached.Plays, cached.Likes, true);
            }

            try
            {
                await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
                await using var conn = await ConnectAsync(cancellationToken).ConfigureAwait(false);
                await using var cmd = new MySqlCommand(
                    "SELECT (SELECT COUNT(*) FROM play_history), (SELECT COUNT(*) FROM spotify_likes)",
                    conn) { CommandTimeout = CommandTimeoutSeconds };
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    return (0, 0, false);

                var plays = reader.IsDBNull(0) ? 0L : reader.GetInt64(0);
                var likes = reader.IsDBNull(1) ? 0L : reader.GetInt64(1);

                lock (_bufferLock)
                    _totalsCache = (plays, likes, DateTimeOffset.UtcNow);

                return (plays, likes, true);
            }
            catch (Exception ex) when (ex is MySqlException or TimeoutException)
            {
                return (0, 0, false);
            }
        }

        public void EnqueuePlay(ulong guildId, LavalinkTrack track, IReadOnlyList<ulong> listenerIds)
        {
            if (_disposed || !Configured || track is null)
                return;

            if (track.SourceName is "flowery" or "flowery-tts" or "local"
                || track.Identifier?.StartsWith(Prefixes.TtsScheme, StringComparison.OrdinalIgnoreCase) == true)
                return;

            var durationMs = track.Duration <= TimeSpan.Zero || track.Duration >= Timeouts.SuspiciousDuration
                ? 0L
                : (long)track.Duration.TotalMilliseconds;

            var listeners = listenerIds is { Count: > 0 }
                ? listenerIds.Distinct().ToArray()
                : [];

            var cleanTitle = CleanTrackTitle(track.Title);
            var cleanAuthor = CleanTrackAuthor(track.Author);

            var record = new PlayRecord(
                guildId,
                Truncate(Audio8Service.TrackKey(track), 255),
                Truncate(string.IsNullOrEmpty(cleanTitle) ? "Track" : cleanTitle, 255),
                Truncate(cleanAuthor, 255),
                Truncate(track.SourceName?.Trim() ?? "", 32),
                durationMs,
                listeners,
                DateTime.UtcNow);

            int bufferedCount;
            lock (_bufferLock)
            {
                _playBuffer.AddLast(record);
                while (_playBuffer.Count > MaxBufferedPlays)
                    _playBuffer.RemoveFirst();
                bufferedCount = _playBuffer.Count;
            }

            if (bufferedCount >= FlushBatchThreshold
                && DateTimeOffset.UtcNow >= _flushBackoffUntilUtc
                && Interlocked.CompareExchange(ref _flushScheduled, 1, 0) == 0)
            {
                _ = FlushBackgroundAsync();
            }
        }

        private async Task FlushBackgroundAsync()
        {
            try { await FlushPlaysAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
            finally { Interlocked.Exchange(ref _flushScheduled, 0); }
        }

        private int BufferedCount
        {
            get { lock (_bufferLock) return _playBuffer.Count; }
        }

        private List<PlayRecord> DequeueChunk(int maxCount)
        {
            lock (_bufferLock)
            {
                var chunk = new List<PlayRecord>(Math.Min(maxCount, _playBuffer.Count));
                while (chunk.Count < maxCount && _playBuffer.First is { } first)
                {
                    chunk.Add(first.Value);
                    _playBuffer.RemoveFirst();
                }
                return chunk;
            }
        }

        private void RequeueFront(List<PlayRecord> records, int startIndex = 0)
        {
            lock (_bufferLock)
            {
                for (var i = records.Count - 1; i >= startIndex; i--)
                    _playBuffer.AddFirst(records[i]);

                while (_playBuffer.Count > MaxBufferedPlays)
                    _playBuffer.RemoveFirst();
            }
        }

        public async Task FlushPlaysAsync(CancellationToken cancellationToken = default)
        {
            if (_disposed || !Configured || BufferedCount == 0)
                return;

            await _flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                while (!_disposed)
                {
                    var batch = DequeueChunk(FlushChunkSize);
                    if (batch.Count == 0)
                        break;

                    try
                    {
                        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
                        await using var conn = await ConnectAsync(cancellationToken).ConfigureAwait(false);
                        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

                        foreach (var play in batch)
                            await InsertPlayAsync(conn, tx, play, cancellationToken).ConfigureAwait(false);

                        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                        _consecutiveFlushFailures = 0;
                        _flushBackoffUntilUtc = DateTimeOffset.MinValue;
                        Interlocked.Exchange(ref _warned, 0);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        RequeueFront(batch);
                        throw;
                    }
                    catch (MySqlException ex) when (!ex.IsTransient)
                    {
                        var remaining = await FlushIndividuallyAsync(batch, cancellationToken).ConfigureAwait(false);
                        if (remaining >= 0)
                        {
                            RequeueFront(batch, remaining);
                            RecordFlushFailure(ex, batch.Count - remaining);
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        RequeueFront(batch);
                        RecordFlushFailure(ex, batch.Count);
                        break;
                    }
                }
            }
            finally
            {
                _flushGate.Release();
            }
        }

        private async Task<int> FlushIndividuallyAsync(List<PlayRecord> batch, CancellationToken cancellationToken)
        {
            try
            {
                await using var conn = await ConnectAsync(cancellationToken).ConfigureAwait(false);
                for (var i = 0; i < batch.Count; i++)
                {
                    try
                    {
                        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                        await InsertPlayAsync(conn, tx, batch[i], cancellationToken).ConfigureAwait(false);
                        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (MySqlException ex) when (!ex.IsTransient)
                    {
                        await LoggingService.LogWarningAsync(
                            LogSource,
                            $"Пропускаю битую запись статистики track=\"{batch[i].Title}\": {ex.Message}").ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return i;
                    }
                    catch (Exception)
                    {
                        return i;
                    }
                }

                _consecutiveFlushFailures = 0;
                _flushBackoffUntilUtc = DateTimeOffset.MinValue;
                Interlocked.Exchange(ref _warned, 0);
                return -1;
            }
            catch
            {
                return 0;
            }
        }

        private void RecordFlushFailure(Exception ex, int count)
        {
            var failures = Math.Min(4, ++_consecutiveFlushFailures);
            var delaySeconds = failures switch
            {
                1 => 10,
                2 => 30,
                3 => 60,
                _ => 120
            };
            _flushBackoffUntilUtc = DateTimeOffset.UtcNow.AddSeconds(delaySeconds);

            if (Interlocked.Exchange(ref _warned, 1) == 0)
                _ = LoggingService.LogWarningAsync(LogSource, $"Не удалось записать статистику прослушиваний ({count}): {ex.Message}");
        }

        private static async Task InsertPlayAsync(MySqlConnection conn, MySqlTransaction tx, PlayRecord play, CancellationToken cancellationToken)
        {
            const string insertPlaySql = @"
                INSERT INTO play_history (guild_id, track_key, title, author, source, duration_ms, listener_count, played_at)
                VALUES (@g, @k, @t, @a, @s, @d, @lc, @at);";

            long playId;
            await using (var cmd = new MySqlCommand(insertPlaySql, conn, tx) { CommandTimeout = CommandTimeoutSeconds })
            {
                cmd.Parameters.AddWithValue("@g", play.GuildId);
                cmd.Parameters.AddWithValue("@k", play.TrackKey);
                cmd.Parameters.AddWithValue("@t", play.Title);
                cmd.Parameters.AddWithValue("@a", play.Author);
                cmd.Parameters.AddWithValue("@s", play.Source);
                cmd.Parameters.AddWithValue("@d", play.DurationMs);
                cmd.Parameters.AddWithValue("@lc", play.Listeners.Length);
                cmd.Parameters.AddWithValue("@at", play.PlayedAtUtc);
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                playId = cmd.LastInsertedId;
            }

            if (play.Listeners.Length == 0)
                return;

            await using var lcmd = new MySqlCommand { Connection = conn, Transaction = tx, CommandTimeout = CommandTimeoutSeconds };
            var values = new List<string>(play.Listeners.Length);
            for (var i = 0; i < play.Listeners.Length; i++)
            {
                values.Add($"(@p, @g, @u{i})");
                lcmd.Parameters.AddWithValue($"@u{i}", play.Listeners[i]);
            }

            lcmd.CommandText = $"INSERT IGNORE INTO play_listeners (play_id, guild_id, user_id) VALUES {string.Join(", ", values)}";
            lcmd.Parameters.AddWithValue("@p", playId);
            lcmd.Parameters.AddWithValue("@g", play.GuildId);
            await lcmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        private async Task TryFlushBeforeStatsAsync()
        {
            if (DateTimeOffset.UtcNow < _flushBackoffUntilUtc || BufferedCount == 0)
                return;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await FlushPlaysAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        public async Task<Audio8GuildStats> GetGuildStatsAsync(
            ulong guildId,
            DateTime? sinceUtc = null,
            int limit = 5,
            Audio8StatsParts parts = Audio8StatsParts.AllGuild)
        {
            limit = Math.Clamp(limit, 1, 10);
            await TryFlushBeforeStatsAsync().ConfigureAwait(false);
            await EnsureSchemaAsync().ConfigureAwait(false);

            await using var conn = await ConnectAsync().ConfigureAwait(false);
            var sinceClause = sinceUtc.HasValue ? " AND played_at >= @since" : string.Empty;
            var joinSinceClause = sinceUtc.HasValue ? " AND h.played_at >= @since" : string.Empty;

            int totalPlays = 0, uniqueTracks = 0;
            long totalDurationMs = 0;

            if (parts.HasFlag(Audio8StatsParts.Totals))
            {
                await using (var cmd = new MySqlCommand(
                    $"SELECT COUNT(*), COALESCE(SUM(duration_ms), 0), COUNT(DISTINCT track_key) FROM play_history WHERE guild_id = @g{sinceClause}", conn)
                {
                    CommandTimeout = CommandTimeoutSeconds
                })
                {
                    cmd.Parameters.AddWithValue("@g", guildId);
                    if (sinceUtc.HasValue) cmd.Parameters.AddWithValue("@since", sinceUtc.Value);

                    await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                    if (await r.ReadAsync().ConfigureAwait(false))
                    {
                        totalPlays = Convert.ToInt32(r.GetValue(0));
                        totalDurationMs = Convert.ToInt64(r.GetValue(1));
                        uniqueTracks = Convert.ToInt32(r.GetValue(2));
                    }
                }

                if (totalPlays == 0)
                    return new Audio8GuildStats(0, 0, 0, [], [], []);
            }

            var topTracks = parts.HasFlag(Audio8StatsParts.Tracks)
                ? await ReadTopTracksAsync(
                    conn,
                    $"SELECT MAX(title), MAX(author), COUNT(*) AS c FROM play_history WHERE guild_id = @g{sinceClause} GROUP BY track_key ORDER BY c DESC LIMIT {limit}",
                    cmd =>
                    {
                        cmd.Parameters.AddWithValue("@g", guildId);
                        if (sinceUtc.HasValue) cmd.Parameters.AddWithValue("@since", sinceUtc.Value);
                    }).ConfigureAwait(false)
                : [];

            var topAuthors = parts.HasFlag(Audio8StatsParts.Authors)
                ? await ReadTopAuthorsAsync(
                    conn,
                    $"SELECT author, COUNT(*) AS c FROM play_history WHERE guild_id = @g{sinceClause} AND author <> '' AND author NOT IN ('unknown', 'unknown artist', 'discord') GROUP BY author ORDER BY c DESC LIMIT {limit}",
                    cmd =>
                    {
                        cmd.Parameters.AddWithValue("@g", guildId);
                        if (sinceUtc.HasValue) cmd.Parameters.AddWithValue("@since", sinceUtc.Value);
                    }).ConfigureAwait(false)
                : [];

            var topListeners = new List<Audio8RankedListener>(Math.Min(limit, 5));
            if (parts.HasFlag(Audio8StatsParts.Listeners))
            {
                await using var cmd = new MySqlCommand(
                    $"SELECT l.user_id, COUNT(*) AS c, COALESCE(SUM(h.duration_ms), 0) FROM play_listeners l INNER JOIN play_history h ON h.id = l.play_id WHERE l.guild_id = @g{joinSinceClause} GROUP BY l.user_id ORDER BY c DESC LIMIT {Math.Min(limit, 5)}", conn)
                {
                    CommandTimeout = CommandTimeoutSeconds
                };
                cmd.Parameters.AddWithValue("@g", guildId);
                if (sinceUtc.HasValue) cmd.Parameters.AddWithValue("@since", sinceUtc.Value);

                await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                while (await r.ReadAsync().ConfigureAwait(false))
                {
                    topListeners.Add(new Audio8RankedListener(
                        Convert.ToUInt64(r.GetValue(0)),
                        Convert.ToInt32(r.GetValue(1)),
                        Convert.ToInt64(r.GetValue(2))));
                }
            }

            return new Audio8GuildStats(totalPlays, totalDurationMs, uniqueTracks, topTracks, topAuthors, topListeners);
        }

        public async Task<Audio8UserStats> GetUserStatsAsync(
            ulong guildId,
            ulong userId,
            DateTime? sinceUtc = null,
            int limit = 5,
            Audio8StatsParts parts = Audio8StatsParts.AllUser)
        {
            limit = Math.Clamp(limit, 1, 10);
            await TryFlushBeforeStatsAsync().ConfigureAwait(false);
            await EnsureSchemaAsync().ConfigureAwait(false);

            await using var conn = await ConnectAsync().ConfigureAwait(false);
            var joinSinceClause = sinceUtc.HasValue ? " AND h.played_at >= @since" : string.Empty;

            int totalPlays = 0, uniqueTracks = 0;
            long totalDurationMs = 0;

            if (parts.HasFlag(Audio8StatsParts.Totals))
            {
                await using (var cmd = new MySqlCommand(
                    $"SELECT COUNT(*), COALESCE(SUM(h.duration_ms), 0), COUNT(DISTINCT h.track_key) FROM play_listeners l INNER JOIN play_history h ON h.id = l.play_id WHERE l.guild_id = @g AND l.user_id = @u{joinSinceClause}", conn)
                {
                    CommandTimeout = CommandTimeoutSeconds
                })
                {
                    cmd.Parameters.AddWithValue("@g", guildId);
                    cmd.Parameters.AddWithValue("@u", userId);
                    if (sinceUtc.HasValue) cmd.Parameters.AddWithValue("@since", sinceUtc.Value);

                    await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                    if (await r.ReadAsync().ConfigureAwait(false))
                    {
                        totalPlays = Convert.ToInt32(r.GetValue(0));
                        totalDurationMs = Convert.ToInt64(r.GetValue(1));
                        uniqueTracks = Convert.ToInt32(r.GetValue(2));
                    }
                }

                if (totalPlays == 0)
                    return new Audio8UserStats(0, 0, 0, [], []);
            }

            var topTracks = parts.HasFlag(Audio8StatsParts.Tracks)
                ? await ReadTopTracksAsync(
                    conn,
                    $"SELECT MAX(h.title), MAX(h.author), COUNT(*) AS c FROM play_listeners l INNER JOIN play_history h ON h.id = l.play_id WHERE l.guild_id = @g AND l.user_id = @u{joinSinceClause} GROUP BY h.track_key ORDER BY c DESC LIMIT {limit}",
                    cmd =>
                    {
                        cmd.Parameters.AddWithValue("@g", guildId);
                        cmd.Parameters.AddWithValue("@u", userId);
                        if (sinceUtc.HasValue) cmd.Parameters.AddWithValue("@since", sinceUtc.Value);
                    }).ConfigureAwait(false)
                : [];

            var topAuthors = parts.HasFlag(Audio8StatsParts.Authors)
                ? await ReadTopAuthorsAsync(
                    conn,
                    $"SELECT h.author, COUNT(*) AS c FROM play_listeners l INNER JOIN play_history h ON h.id = l.play_id WHERE l.guild_id = @g AND l.user_id = @u{joinSinceClause} AND h.author <> '' AND h.author NOT IN ('unknown', 'unknown artist', 'discord') GROUP BY h.author ORDER BY c DESC LIMIT {limit}",
                    cmd =>
                    {
                        cmd.Parameters.AddWithValue("@g", guildId);
                        cmd.Parameters.AddWithValue("@u", userId);
                        if (sinceUtc.HasValue) cmd.Parameters.AddWithValue("@since", sinceUtc.Value);
                    }).ConfigureAwait(false)
                : [];

            return new Audio8UserStats(totalPlays, totalDurationMs, uniqueTracks, topTracks, topAuthors);
        }

        private static async Task<List<Audio8RankedTrack>> ReadTopTracksAsync(MySqlConnection conn, string sql, Action<MySqlCommand> bind)
        {
            var list = new List<Audio8RankedTrack>(5);
            await using var cmd = new MySqlCommand(sql, conn) { CommandTimeout = CommandTimeoutSeconds };
            bind(cmd);

            await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
            while (await r.ReadAsync().ConfigureAwait(false))
            {
                list.Add(new Audio8RankedTrack(
                    r.IsDBNull(0) ? "Track" : r.GetString(0),
                    r.IsDBNull(1) ? "" : r.GetString(1),
                    Convert.ToInt32(r.GetValue(2))));
            }

            return list;
        }

        private static async Task<List<Audio8RankedAuthor>> ReadTopAuthorsAsync(MySqlConnection conn, string sql, Action<MySqlCommand> bind)
        {
            var list = new List<Audio8RankedAuthor>(5);
            await using var cmd = new MySqlCommand(sql, conn) { CommandTimeout = CommandTimeoutSeconds };
            bind(cmd);

            await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
            while (await r.ReadAsync().ConfigureAwait(false))
            {
                list.Add(new Audio8RankedAuthor(
                    r.GetString(0),
                    Convert.ToInt32(r.GetValue(1))));
            }

            return list;
        }

        public async Task<List<Audio8RadioCandidate>> GetRadioCandidatesAsync(
            ulong guildId,
            IReadOnlyList<ulong> listenerIds,
            int limit = 25,
            CancellationToken cancellationToken = default)
        {
            if (!Configured)
                return [];

            try
            {
                await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
                await using var conn = await ConnectAsync(cancellationToken).ConfigureAwait(false);

                var seen = new HashSet<string>(StringComparer.Ordinal);
                var likes = new List<Audio8RadioCandidate>();

                if (listenerIds is { Count: > 0 })
                {
                    var takeUsers = listenerIds.Take(20).ToArray();
                    var placeholders = string.Join(",", takeUsers.Select((_, i) => $"@u{i}"));
                    var likesSql = $"SELECT track_id, source_key FROM spotify_likes WHERE user_id IN ({placeholders}) ORDER BY liked_at DESC LIMIT 60";

                    await using var likesCmd = Cmd(conn, likesSql);
                    for (var i = 0; i < takeUsers.Length; i++)
                        likesCmd.Parameters.AddWithValue($"@u{i}", takeUsers[i]);

                    await using var r = await likesCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        var trackId = r.IsDBNull(0) ? null : r.GetString(0);
                        if (string.IsNullOrWhiteSpace(trackId))
                            continue;

                        var url = $"https://open.spotify.com/track/{trackId}";
                        var canonicalKey = "u:" + url;
                        var sourceKey = r.IsDBNull(1) ? null : r.GetString(1);
                        var key = string.IsNullOrWhiteSpace(sourceKey) ? canonicalKey : sourceKey;

                        var addedCanonical = seen.Add(canonicalKey);
                        var addedKey = key == canonicalKey || seen.Add(key);
                        if (addedCanonical && addedKey)
                            likes.Add(new Audio8RadioCandidate(url, key));
                    }
                }

                var history = new List<Audio8RadioCandidate>();
                const string historySql = @"
                    SELECT track_key, title, author
                    FROM play_history
                    WHERE guild_id = @g
                      AND source NOT IN ('flowery', 'flowery-tts', 'TTS', 'Discord')
                      AND duration_ms > 15000
                      AND duration_ms < 1200000
                    ORDER BY played_at DESC
                    LIMIT 150";

                await using (var histCmd = Cmd(conn, historySql))
                {
                    histCmd.Parameters.AddWithValue("@g", guildId);
                    await using var r = await histCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        var key = r.IsDBNull(0) ? null : r.GetString(0);
                        var title = r.IsDBNull(1) ? "" : r.GetString(1);
                        var author = r.IsDBNull(2) ? "" : r.GetString(2);

                        if (string.IsNullOrWhiteSpace(key) || !seen.Add(key))
                            continue;

                        string query = null;
                        if (key.StartsWith("u:", StringComparison.Ordinal))
                        {
                            var url = key[2..];
                            if (Audio8Query.IsAllowedUrl(url)
                                && !url.Contains("cdn.discordapp.com", StringComparison.OrdinalIgnoreCase)
                                && !url.Contains("media.discordapp.net", StringComparison.OrdinalIgnoreCase))
                                query = url;
                        }

                        if (string.IsNullOrWhiteSpace(query) && !string.IsNullOrWhiteSpace(title))
                        {
                            var cleanAuthor = string.IsNullOrWhiteSpace(author)
                                || author.Equals("unknown", StringComparison.OrdinalIgnoreCase)
                                || author.Equals("unknown artist", StringComparison.OrdinalIgnoreCase)
                                ? ""
                                : author + " - ";
                            query = Prefixes.YouTube + cleanAuthor + title;
                        }

                        if (!string.IsNullOrWhiteSpace(query))
                            history.Add(new Audio8RadioCandidate(query, key));
                    }
                }

                ShuffleList(likes);
                ShuffleList(history);

                var combined = new List<Audio8RadioCandidate>(Math.Min(limit, likes.Count + history.Count));
                var li = 0;
                var hi = 0;
                while (combined.Count < limit && (li < likes.Count || hi < history.Count))
                {
                    if (li < likes.Count)
                        combined.Add(likes[li++]);
                    if (combined.Count < limit && hi < history.Count)
                        combined.Add(history[hi++]);
                }

                return combined;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Радио из БД не загрузилось g={guildId}: {ex.Message}").ConfigureAwait(false);
                return [];
            }

            static void ShuffleList<T>(List<T> items)
            {
                for (var i = items.Count - 1; i > 0; i--)
                {
                    var j = Random.Shared.Next(i + 1);
                    (items[i], items[j]) = (items[j], items[i]);
                }
            }
        }

        public void Dispose()
        {
            _disposed = true;
        }
    }
}
