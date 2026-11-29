using Lavalink4NET.Tracks;
using MySqlConnector;
using sblngavnav6.Common;
using sblngavnav6.Data;
using sblngavnav6.Services;
using System.Collections.Concurrent;

namespace sblngavnav6.Audio8
{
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
        private readonly ConcurrentQueue<PlayRecord> _playBuffer = new();

        private volatile bool _schemaReady;
        private int _warned;
        private string _connectionString;
        private bool _disposed;

        public static bool Configured =>
            !string.IsNullOrWhiteSpace(Global.Vars.Cfg.connectionString)
            && !string.IsNullOrWhiteSpace(Global.Vars.Cfg.audioBase);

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
                    );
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
                    );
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
                        INDEX idx_play_guild_author (guild_id, author)
                    );
                    CREATE TABLE IF NOT EXISTS play_listeners (
                        play_id BIGINT NOT NULL,
                        guild_id BIGINT UNSIGNED NOT NULL,
                        user_id BIGINT UNSIGNED NOT NULL,
                        PRIMARY KEY (play_id, user_id),
                        INDEX idx_listeners_guild_user (guild_id, user_id),
                        CONSTRAINT fk_play_listeners_history FOREIGN KEY (play_id) REFERENCES play_history(id) ON DELETE CASCADE
                    );";

                await using var cmd = new MySqlCommand(sql, conn) { CommandTimeout = CommandTimeoutSeconds };
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                _schemaReady = true;
            }
            finally
            {
                _schemaGate.Release();
            }
        }

        public async Task<(string PlaylistId, string PlaylistUrl)?> GetSpotifyPlaylistAsync(ulong userId)
        {
            await EnsureSchemaAsync().ConfigureAwait(false);

            await using var conn = await ConnectAsync().ConfigureAwait(false);
            await using var cmd = new MySqlCommand("SELECT playlist_id, playlist_url FROM spotify_playlists WHERE user_id = @u LIMIT 1", conn)
            {
                CommandTimeout = CommandTimeoutSeconds
            };
            cmd.Parameters.AddWithValue("@u", userId);

            await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
            return await reader.ReadAsync().ConfigureAwait(false)
                ? (reader.GetString("playlist_id"), reader.GetString("playlist_url"))
                : null;
        }

        public async Task UpsertSpotifyPlaylistAsync(ulong userId, string playlistId, string playlistUrl)
        {
            await EnsureSchemaAsync().ConfigureAwait(false);

            await using var conn = await ConnectAsync().ConfigureAwait(false);
            const string sql = @"
                INSERT INTO spotify_playlists (user_id, playlist_id, playlist_url, created_at)
                VALUES (@u, @p, @url, @now)
                ON DUPLICATE KEY UPDATE playlist_id = @p, playlist_url = @url";

            await using var cmd = new MySqlCommand(sql, conn) { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.AddWithValue("@u", userId);
            cmd.Parameters.AddWithValue("@p", playlistId);
            cmd.Parameters.AddWithValue("@url", playlistUrl);
            cmd.Parameters.AddWithValue("@now", DateTime.UtcNow);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        public async Task<bool> HasSpotifyLikeAsync(ulong userId, string trackId)
        {
            await EnsureSchemaAsync().ConfigureAwait(false);

            await using var conn = await ConnectAsync().ConfigureAwait(false);
            await using var cmd = new MySqlCommand("SELECT COUNT(*) FROM spotify_likes WHERE user_id = @u AND track_id = @t", conn)
            {
                CommandTimeout = CommandTimeoutSeconds
            };
            cmd.Parameters.AddWithValue("@u", userId);
            cmd.Parameters.AddWithValue("@t", trackId);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync().ConfigureAwait(false)) > 0;
        }

        public async Task AddSpotifyLikeAsync(ulong userId, string trackId, string sourceKey, string title, string author)
        {
            await EnsureSchemaAsync().ConfigureAwait(false);

            await using var conn = await ConnectAsync().ConfigureAwait(false);
            const string sql = @"
                INSERT IGNORE INTO spotify_likes (user_id, track_id, source_key, title, author, liked_at)
                VALUES (@u, @t, @s, @title, @author, @now)";

            await using var cmd = new MySqlCommand(sql, conn) { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.AddWithValue("@u", userId);
            cmd.Parameters.AddWithValue("@t", trackId);
            cmd.Parameters.AddWithValue("@s", string.IsNullOrWhiteSpace(sourceKey) ? DBNull.Value : CommonUtils.Text.Truncate(sourceKey, 255));
            cmd.Parameters.AddWithValue("@title", CommonUtils.Text.Truncate(title ?? "", 255));
            cmd.Parameters.AddWithValue("@author", CommonUtils.Text.Truncate(author ?? "", 255));
            cmd.Parameters.AddWithValue("@now", DateTime.UtcNow);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        public async Task RemoveSpotifyLikeAsync(ulong userId, string trackId)
        {
            await EnsureSchemaAsync().ConfigureAwait(false);

            await using var conn = await ConnectAsync().ConfigureAwait(false);
            await using var cmd = new MySqlCommand("DELETE FROM spotify_likes WHERE user_id = @u AND track_id = @t", conn)
            {
                CommandTimeout = CommandTimeoutSeconds
            };
            cmd.Parameters.AddWithValue("@u", userId);
            cmd.Parameters.AddWithValue("@t", trackId);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        public async Task<int> CountSpotifyLikesForTrackAsync(string trackId, string sourceKey)
        {
            await EnsureSchemaAsync().ConfigureAwait(false);

            var hasTrack = !string.IsNullOrWhiteSpace(trackId);
            var hasSource = !string.IsNullOrWhiteSpace(sourceKey);

            if (!hasTrack && !hasSource)
                return 0;

            var sql = hasTrack && hasSource
                ? "SELECT COUNT(DISTINCT user_id) FROM spotify_likes WHERE track_id = @t OR source_key = @s"
                : hasTrack
                    ? "SELECT COUNT(DISTINCT user_id) FROM spotify_likes WHERE track_id = @t"
                    : "SELECT COUNT(DISTINCT user_id) FROM spotify_likes WHERE source_key = @s";

            await using var conn = await ConnectAsync().ConfigureAwait(false);
            await using var cmd = new MySqlCommand(sql, conn) { CommandTimeout = CommandTimeoutSeconds };
            if (hasTrack) cmd.Parameters.AddWithValue("@t", trackId);
            if (hasSource) cmd.Parameters.AddWithValue("@s", CommonUtils.Text.Truncate(sourceKey, 255));
            return Convert.ToInt32(await cmd.ExecuteScalarAsync().ConfigureAwait(false));
        }

        public async Task<int> CountSpotifyLikesForUserAsync(ulong userId)
        {
            await EnsureSchemaAsync().ConfigureAwait(false);

            await using var conn = await ConnectAsync().ConfigureAwait(false);
            await using var cmd = new MySqlCommand("SELECT COUNT(*) FROM spotify_likes WHERE user_id = @u", conn)
            {
                CommandTimeout = CommandTimeoutSeconds
            };
            cmd.Parameters.AddWithValue("@u", userId);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync().ConfigureAwait(false));
        }

        public void EnqueuePlay(ulong guildId, LavalinkTrack track, IReadOnlyList<ulong> listenerIds)
        {
            if (_disposed || !Configured || track is null)
                return;

            if (track.SourceName is "flowery" or "flowery-tts" or "local"
                || track.Identifier?.StartsWith("ftts://", StringComparison.OrdinalIgnoreCase) == true)
                return;

            var durationMs = track.IsLiveStream || track.Duration <= TimeSpan.Zero || track.Duration >= Audio8Constants.SuspiciousDuration
                ? 0L
                : (long)track.Duration.TotalMilliseconds;

            var listeners = listenerIds is { Count: > 0 }
                ? listenerIds.Distinct().ToArray()
                : [];

            var record = new PlayRecord(
                guildId,
                CommonUtils.Text.Truncate(Audio8Service.TrackKey(track), 255),
                CommonUtils.Text.Truncate(string.IsNullOrWhiteSpace(track.Title) ? "Track" : track.Title.Trim(), 255),
                CommonUtils.Text.Truncate(track.Author?.Trim() ?? "", 255),
                CommonUtils.Text.Truncate(track.SourceName?.Trim() ?? "", 32),
                durationMs,
                listeners,
                DateTime.UtcNow);

            _playBuffer.Enqueue(record);

            while (_playBuffer.Count > MaxBufferedPlays)
                _playBuffer.TryDequeue(out _);

            if (_playBuffer.Count >= FlushBatchThreshold)
                _ = FlushPlaysAsync();
        }

        public async Task FlushPlaysAsync(CancellationToken cancellationToken = default)
        {
            if (_disposed || !Configured || _playBuffer.IsEmpty)
                return;

            await _flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var batch = new List<PlayRecord>();
                while (_playBuffer.TryDequeue(out var item))
                    batch.Add(item);

                if (batch.Count == 0)
                    return;

                try
                {
                    await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
                    await using var conn = await ConnectAsync(cancellationToken).ConfigureAwait(false);
                    await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

                    const string insertPlaySql = @"
                        INSERT INTO play_history (guild_id, track_key, title, author, source, duration_ms, listener_count, played_at)
                        VALUES (@g, @k, @t, @a, @s, @d, @lc, @at);
                        SELECT LAST_INSERT_ID();";

                    foreach (var play in batch)
                    {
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
                            playId = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
                        }

                        if (play.Listeners.Length == 0)
                            continue;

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

                    await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                    Interlocked.Exchange(ref _warned, 0);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    RequeueBatch(batch);
                    throw;
                }
                catch (Exception ex)
                {
                    RequeueBatch(batch);
                    if (Interlocked.Exchange(ref _warned, 1) == 0)
                        await LoggingService.LogWarningAsync(Audio8Constants.LogSource, $"Не удалось записать статистику прослушиваний ({batch.Count}): {ex.Message}").ConfigureAwait(false);
                }
            }
            finally
            {
                _flushGate.Release();
            }
        }

        private void RequeueBatch(List<PlayRecord> batch)
        {
            foreach (var item in batch)
            {
                if (_playBuffer.Count >= MaxBufferedPlays)
                    break;

                _playBuffer.Enqueue(item);
            }
        }

        public async Task<Audio8GuildStats> GetGuildStatsAsync(ulong guildId, DateTime? sinceUtc = null)
        {
            await FlushPlaysAsync().ConfigureAwait(false);
            await EnsureSchemaAsync().ConfigureAwait(false);

            await using var conn = await ConnectAsync().ConfigureAwait(false);
            var sinceClause = sinceUtc.HasValue ? " AND played_at >= @since" : string.Empty;
            var joinSinceClause = sinceUtc.HasValue ? " AND h.played_at >= @since" : string.Empty;

            int totalPlays = 0, uniqueTracks = 0;
            long totalDurationMs = 0;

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

            var topTracks = await ReadTopTracksAsync(
                conn,
                $"SELECT MAX(title), MAX(author), COUNT(*) AS c FROM play_history WHERE guild_id = @g{sinceClause} GROUP BY track_key ORDER BY c DESC LIMIT 5",
                cmd =>
                {
                    cmd.Parameters.AddWithValue("@g", guildId);
                    if (sinceUtc.HasValue) cmd.Parameters.AddWithValue("@since", sinceUtc.Value);
                }).ConfigureAwait(false);

            var topAuthors = await ReadTopAuthorsAsync(
                conn,
                $"SELECT author, COUNT(*) AS c FROM play_history WHERE guild_id = @g{sinceClause} AND author <> '' AND LOWER(author) NOT IN ('unknown', 'unknown artist', 'discord') GROUP BY author ORDER BY c DESC LIMIT 5",
                cmd =>
                {
                    cmd.Parameters.AddWithValue("@g", guildId);
                    if (sinceUtc.HasValue) cmd.Parameters.AddWithValue("@since", sinceUtc.Value);
                }).ConfigureAwait(false);

            var topListeners = new List<Audio8RankedListener>(5);
            await using (var cmd = new MySqlCommand(
                $"SELECT l.user_id, COUNT(*) AS c, COALESCE(SUM(h.duration_ms), 0) FROM play_listeners l INNER JOIN play_history h ON h.id = l.play_id WHERE l.guild_id = @g{joinSinceClause} GROUP BY l.user_id ORDER BY c DESC LIMIT 5", conn)
            {
                CommandTimeout = CommandTimeoutSeconds
            })
            {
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

        public async Task<Audio8UserStats> GetUserStatsAsync(ulong guildId, ulong userId, DateTime? sinceUtc = null)
        {
            await FlushPlaysAsync().ConfigureAwait(false);
            await EnsureSchemaAsync().ConfigureAwait(false);

            await using var conn = await ConnectAsync().ConfigureAwait(false);
            var joinSinceClause = sinceUtc.HasValue ? " AND h.played_at >= @since" : string.Empty;

            int totalPlays = 0, uniqueTracks = 0;
            long totalDurationMs = 0;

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

            var topTracks = await ReadTopTracksAsync(
                conn,
                $"SELECT MAX(h.title), MAX(h.author), COUNT(*) AS c FROM play_listeners l INNER JOIN play_history h ON h.id = l.play_id WHERE l.guild_id = @g AND l.user_id = @u{joinSinceClause} GROUP BY h.track_key ORDER BY c DESC LIMIT 5",
                cmd =>
                {
                    cmd.Parameters.AddWithValue("@g", guildId);
                    cmd.Parameters.AddWithValue("@u", userId);
                    if (sinceUtc.HasValue) cmd.Parameters.AddWithValue("@since", sinceUtc.Value);
                }).ConfigureAwait(false);

            var topAuthors = await ReadTopAuthorsAsync(
                conn,
                $"SELECT h.author, COUNT(*) AS c FROM play_listeners l INNER JOIN play_history h ON h.id = l.play_id WHERE l.guild_id = @g AND l.user_id = @u{joinSinceClause} AND h.author <> '' AND LOWER(h.author) NOT IN ('unknown', 'unknown artist', 'discord') GROUP BY h.author ORDER BY c DESC LIMIT 5",
                cmd =>
                {
                    cmd.Parameters.AddWithValue("@g", guildId);
                    cmd.Parameters.AddWithValue("@u", userId);
                    if (sinceUtc.HasValue) cmd.Parameters.AddWithValue("@since", sinceUtc.Value);
                }).ConfigureAwait(false);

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

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _schemaGate.Dispose();
            _flushGate.Dispose();
        }
    }
}
