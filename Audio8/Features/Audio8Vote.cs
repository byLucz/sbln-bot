using Discord;
using Discord.Net;
using Lavalink4NET.Players;
using Lavalink4NET.Players.Queued;
using Lavalink4NET.Tracks;
using sblngavnav6.Data;
using sblngavnav6.Services;
using static sblngavnav6.Audio8.Audio8Constants;

namespace sblngavnav6.Audio8
{
    internal sealed record Audio8PlaybackSnapshot(
        LavalinkTrack Track,
        TimeSpan Position,
        TrackRepeatMode RepeatMode,
        IReadOnlyList<ITrackQueueItem> Queue,
        bool WasPaused,
        int BassBoostLevel,
        string FilterPreset);

    internal sealed class Audio8VoteService
    {
        private static readonly TimeSpan SkippableThreshold = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan ResultLinger = TimeSpan.FromSeconds(4);
        private static readonly TimeSpan MinRestorePosition = TimeSpan.FromSeconds(3);

        private readonly Audio8Service _service;
        private readonly Audio8MessageStates _states;
        private readonly Audio8TtsComposer _composer;

        public Audio8VoteService(
            Audio8Service service,
            Audio8MessageStates states,
            Audio8TtsComposer composer)
        {
            _service = service;
            _states = states;
            _composer = composer;
        }

        public async Task RunAsync(
            Audio8Player player,
            IUserMessage statusMessage,
            IReadOnlyList<string> items,
            string winner,
            HttpClient http,
            CancellationToken cancellationToken = default)
        {
            if (!_states.TryStartVoteSession(player.GuildId, statusMessage.Id, out var sessionToken))
            {
                await TryEditStatusAsync(statusMessage,
                    Audio8Embeds.Vote("⚠️ На сервере уже идёт голосование, дождись его окончания", Color.Orange))
                    .ConfigureAwait(false);
                return;
            }

            CancellationTokenSource linkedCts = null;
            Audio8VoteAudio audio;
            try
            {
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sessionToken);
                audio = await _composer.BuildAsync(items, winner, http, linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (sessionToken.IsCancellationRequested || cancellationToken.IsCancellationRequested)
            {
                linkedCts?.Dispose();
                _states.EndVoteSession(player.GuildId, statusMessage.Id);
                return;
            }
            catch (Exception ex)
            {
                linkedCts?.Dispose();
                _states.EndVoteSession(player.GuildId, statusMessage.Id);
                await LoggingService.LogErrorAsync(LogSource, "Сборка аудио голосования сорвалась", ex);
                await TryEditStatusAsync(statusMessage, Audio8Embeds.Vote("❌ Ошибка при подготовке аудио", Color.Red)).ConfigureAwait(false);
                return;
            }

            var token = linkedCts.Token;
            Audio8PlaybackSnapshot snapshot = null;

            try
            {
                var voteTrack = await LoadLocalAsync(audio.Path, token).ConfigureAwait(false);
                if (voteTrack is null)
                {
                    await LoggingService.LogErrorAsync(
                        LogSource,
                        $"Lavalink не видит {audio.Path}. Смонтируй каталог аудио в Lavalink и включи local source, " +
                        "а если путь внутри Lavalink другой - задай Lava:AudioPath (или SBLN_AUDIO_DIR_LAVA).");

                    await TryEditStatusAsync(statusMessage, Audio8Embeds.Vote(
                        "❌ Lavalink не видит аудиофайл голосования - озвучка недоступна, голосование отменено",
                        Color.Red)).ConfigureAwait(false);
                    return;
                }

                await CaptureAndSilenceAsync(player, (playback, persistent) =>
                {
                    snapshot = playback;
                    _states.SetVoteSnapshot(player.GuildId, statusMessage.Id, persistent);
                }, token).ConfigureAwait(false);

                var started = player.WaitForTrackStartAsync(Timeouts.TrackStartTimeout, token);
                await player.PlayAsync(voteTrack, enqueue: false, cancellationToken: token).ConfigureAwait(false);
                await started.ConfigureAwait(false);

                await TryEditStatusAsync(statusMessage, Audio8Embeds.Vote("🎙️ Варианты дрипа...\n\n" + FormatItems(items), Color.DarkBlue)).ConfigureAwait(false);
                await AnnounceAsync(player, statusMessage, audio, token).ConfigureAwait(false);
                await CountdownAsync(statusMessage, items, audio.CountdownDuration, token).ConfigureAwait(false);
                await TryEditStatusAsync(statusMessage, Audio8Embeds.VoteFinished(winner)).ConfigureAwait(false);
                await Task.Delay(ResultLinger, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                _states.RemoveVoteSkip(statusMessage.Id);

                if (snapshot is not null && !sessionToken.IsCancellationRequested && player.State is not Lavalink4NET.Players.PlayerState.Destroyed)
                {
                    try { await RestoreAsync(player, snapshot).ConfigureAwait(false); }
                    catch (Exception ex)
                    {
                        await LoggingService.LogWarningAsync(
                            LogSource,
                            $"Не удалось восстановить воспроизведение: {ex.Message}");
                    }
                }

                player.SilentMode = false;
                linkedCts.Dispose();
                _states.EndVoteSession(player.GuildId, statusMessage.Id);

                try { File.Delete(audio.Path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        private async Task TryEditStatusAsync(
            IUserMessage message,
            Embed embed = null,
            Action<ComponentBuilder, int> controls = null,
            bool clearControls = false)
        {
            try { await _service.ModifyAsync(message, embed, controls, clearControls).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpException or TimeoutException) { }
        }

        private static Task CaptureAndSilenceAsync(
            Audio8Player player,
            Action<Audio8PlaybackSnapshot, Audio8GuildSnapshot> onCaptured,
            CancellationToken cancellationToken)
        {
            return player.LockedAsync(async () =>
            {
                var persistent = player.CurrentTrack is null && player.Queue.IsEmpty
                    ? null
                    : Audio8Persistence.Capture(player);

                var wasPaused = player.IsPaused || player.State is PlayerState.Paused;
                var filterPreset = player.FilterPreset;
                var snapshot = new Audio8PlaybackSnapshot(
                    player.CurrentTrack,
                    player.Position?.Position ?? TimeSpan.Zero,
                    player.RepeatMode,
                    player.Queue.ToList(),
                    wasPaused,
                    player.BassBoostLevel,
                    filterPreset);

                onCaptured(snapshot, persistent);

                player.SilentMode = true;
                player.RepeatMode = TrackRepeatMode.None;
                await player.Queue.ClearAsync(cancellationToken).ConfigureAwait(false);
                player.TouchState();

                if (filterPreset != Filters.None)
                {
                    Audio8Filters.Apply(player.Filters, Filters.None);
                    await player.Filters.CommitAsync(cancellationToken).ConfigureAwait(false);
                }

                if (wasPaused)
                    await player.ResumeAsync(cancellationToken).ConfigureAwait(false);
            }, cancellationToken);
        }

        private async Task AnnounceAsync(
            Audio8Player player,
            IUserMessage statusMessage,
            Audio8VoteAudio audio,
            CancellationToken cancellationToken)
        {
            var skip = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var skippable = audio.AnnounceDuration > SkippableThreshold;

            if (skippable)
            {
                _states.AddVoteSkip(statusMessage.Id, new Audio8VoteSkipState(player.GuildId, audio.AnnounceDuration, skip));
                await TryEditStatusAsync(statusMessage, controls: Audio8Controls.VoteSkip()).ConfigureAwait(false);
            }

            using (var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                await Task.WhenAny(Task.Delay(audio.AnnounceDuration, delayCts.Token), skip.Task).ConfigureAwait(false);
                await delayCts.CancelAsync().ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (!skippable)
                return;

            _states.RemoveVoteSkip(statusMessage.Id);
            await TryEditStatusAsync(statusMessage, clearControls: true).ConfigureAwait(false);
        }

        private async Task CountdownAsync(
            IUserMessage statusMessage,
            IReadOnlyList<string> items,
            TimeSpan duration,
            CancellationToken cancellationToken)
        {
            var seconds = Math.Max(1, (int)duration.TotalSeconds);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(seconds);

            for (var remaining = seconds; remaining >= 1; remaining -= 2)
            {
                await TryEditStatusAsync(statusMessage, Audio8Embeds.Vote(
                    $"⏳ ВАЙБИМ: **{remaining}**с.\n\n" + FormatItems(items), Color.DarkBlue)).ConfigureAwait(false);

                var step = remaining >= 2 ? 2 : 1;
                var nextTick = deadline.AddSeconds(-(remaining - step));
                var wait = nextTick - DateTimeOffset.UtcNow;

                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task RestoreAsync(Audio8Player player, Audio8PlaybackSnapshot snapshot)
        {
            await player.LockedAsync(async () =>
            {
                await player.Queue.ClearAsync().ConfigureAwait(false);

                if (snapshot.Queue.Count > 0)
                    await player.Queue.AddRangeAsync(snapshot.Queue).ConfigureAwait(false);

                player.RepeatMode = snapshot.RepeatMode;
                player.TouchState();

                if (snapshot.FilterPreset != Filters.None)
                {
                    Audio8Filters.Apply(player.Filters, snapshot.FilterPreset);
                    await player.Filters.CommitAsync().ConfigureAwait(false);
                }

                if (snapshot.Track is null)
                {
                    await player.StopAsync().ConfigureAwait(false);
                    return;
                }

                player.MarkAnnounced(snapshot.Track);

                var properties = snapshot.Track.IsSeekable && snapshot.Position > MinRestorePosition
                    ? new TrackPlayProperties(StartPosition: snapshot.Position)
                    : default;

                var started = snapshot.WasPaused
                    ? player.WaitForTrackStartAsync(Timeouts.TrackStartTimeout)
                    : Task.CompletedTask;

                await player.PlayAsync(snapshot.Track, enqueue: false, properties).ConfigureAwait(false);

                if (snapshot.WasPaused)
                {
                    await started.ConfigureAwait(false);
                    if (!player.IsPaused && player.State is not PlayerState.Paused)
                        await player.PauseAsync().ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }

        private static string FormatItems(IReadOnlyList<string> items) =>
            string.Join("\n", items.Select((item, index) => $"`{index + 1}.` {item}"));

        private async Task<LavalinkTrack> LoadLocalAsync(string filePath, CancellationToken cancellationToken = default)
        {
            var localPath = Path.GetFullPath(filePath);

            foreach (var candidate in BuildCandidates(localPath))
            {
                var track = await _service.LoadFirstAsync(candidate, cancellationToken).ConfigureAwait(false);
                if (track is not null)
                    return track;

                await LoggingService.LogWarningAsync(LogSource, $"Lavalink не отдал трек по {candidate}");
            }

            return null;
        }

        private static IEnumerable<string> BuildCandidates(string localPath)
        {
            var remotePath = MapToLavalinkPath(localPath);

            if (remotePath is not null)
            {
                yield return remotePath;
                yield return ToFileUri(remotePath);
            }

            yield return localPath;
            yield return ToFileUri(localPath);
        }

        private static string ToFileUri(string path) =>
            Uri.TryCreate(path, UriKind.Absolute, out var uri) ? uri.AbsoluteUri : "file://" + path.Replace('\\', '/');

        private static string MapToLavalinkPath(string localPath)
        {
            var lavalinkRoot = Global.Vars.Cfg.lavaAudioPath;
            if (string.IsNullOrWhiteSpace(lavalinkRoot))
                return null;

            var localRoot = Environment.GetEnvironmentVariable("SBLN_AUDIO_DIR");
            if (string.IsNullOrWhiteSpace(localRoot))
                return null;

            localRoot = Path.GetFullPath(localRoot);
            if (!localPath.StartsWith(localRoot, StringComparison.OrdinalIgnoreCase))
                return null;

            var relative = localPath[localRoot.Length..].TrimStart('/', '\\').Replace('\\', '/');
            return $"{lavalinkRoot.TrimEnd('/', '\\')}/{relative}";
        }
    }
}
