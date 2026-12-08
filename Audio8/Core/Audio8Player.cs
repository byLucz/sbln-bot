using Discord;
using Lavalink4NET.Filters;
using Lavalink4NET.Players;
using Lavalink4NET.Players.Queued;
using Lavalink4NET.Tracks;
using static sblngavnav6.Audio8.Audio8Constants;

namespace sblngavnav6.Audio8
{
    public sealed record Audio8PlayerOptions : QueuedLavalinkPlayerOptions
    {
        public ulong TextChannelId { get; set; }
    }

    public enum Audio8Announcement
    {
        None,
        Fresh,
        Repeat
    }

    public sealed class Audio8Player : QueuedLavalinkPlayer
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly SemaphoreSlim _nowPlayingGate = new(1, 1);
        private readonly Lock _announceLock = new();
        private readonly Lock _panelLock = new();
        private Func<Audio8Player, Task> _onDisposing;
        private volatile TaskCompletionSource<bool> _trackStartAwaiter;
        private string _announcedKey;
        private DateTimeOffset _announcedAt;
        private long _nowPlayingGeneration;

        public Audio8Player(
            IPlayerProperties<Audio8Player, Audio8PlayerOptions> properties,
            Func<Audio8Player, Task> onDisposing = null)
            : base(properties)
        {
            TextChannelId = properties.Options.Value.TextChannelId;
            _onDisposing = onDisposing;
        }

        public ulong TextChannelId { get; set; }

        public bool SilentMode { get; set; }

        public int BassBoostLevel { get; set; } = Limits.MinBassBoost;

        public string FilterPreset { get; set; } = Audio8Constants.Filters.None;

        public IUserMessage NowPlayingMessage { get; set; }

        public bool NowPlayingExpanded { get; set; }

        public IUserMessage QueueMessage { get; set; }

        public int PlayCount { get; private set; }

        public string RestoredTrackId { get; set; }

        public DateTimeOffset? RestoredAt { get; set; }

        public long NowPlayingGeneration => Interlocked.Read(ref _nowPlayingGeneration);

        public long NextNowPlayingGeneration() => Interlocked.Increment(ref _nowPlayingGeneration);

        internal IUserMessage[] DetachPanels()
        {
            NextNowPlayingGeneration();
            NowPlayingExpanded = false;
            lock (_panelLock)
            {
                var np = NowPlayingMessage;
                var q = QueueMessage;
                NowPlayingMessage = null;
                QueueMessage = null;
                return (np, q) switch
                {
                    (null, null) => [],
                    (not null, null) => [np],
                    (null, not null) => [q],
                    _ => [np, q]
                };
            }
        }

        public async Task RunNowPlayingAsync(Func<Task> action, CancellationToken cancellationToken = default)
        {
            await _nowPlayingGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { await action().ConfigureAwait(false); }
            finally { _nowPlayingGate.Release(); }
        }

        public void CancelTrackStartWait() =>
            Interlocked.Exchange(ref _trackStartAwaiter, null)?.TrySetCanceled();

        public bool IsRestored(LavalinkTrack track) =>
            RestoredTrackId is not null && track is not null &&
            string.Equals(track.Identifier, RestoredTrackId, StringComparison.OrdinalIgnoreCase);

        public bool RepeatEnabled => RepeatMode is TrackRepeatMode.Track;

        public bool ToggleRepeat()
        {
            var enabled = !RepeatEnabled;
            RepeatMode = enabled ? TrackRepeatMode.Track : TrackRepeatMode.None;
            return enabled;
        }

        public async Task<T> LockedAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { return await action().ConfigureAwait(false); }
            finally { _gate.Release(); }
        }

        public async Task LockedAsync(Func<Task> action, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { await action().ConfigureAwait(false); }
            finally { _gate.Release(); }
        }

        public Task WaitForTrackStartAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            var awaiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _trackStartAwaiter = awaiter;

            return WaitAsync();

            async Task WaitAsync()
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(timeout);

                try { await awaiter.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                finally { Interlocked.CompareExchange(ref _trackStartAwaiter, null, awaiter); }
            }
        }

        public Audio8Announcement ClassifyAnnouncement(LavalinkTrack track)
        {
            lock (_announceLock)
            {
                if (SilentMode || TextChannelId == 0)
                    return Audio8Announcement.None;

                var key = Audio8Service.TrackKey(track);
                var now = DateTimeOffset.UtcNow;
                var sameTrack = _announcedKey == key;

                if (sameTrack && now - _announcedAt < Timeouts.NowPlayingDedupeWindow)
                    return Audio8Announcement.None;

                _announcedAt = now;

                if (sameTrack)
                {
                    PlayCount++;
                    return Audio8Announcement.Repeat;
                }

                _announcedKey = key;
                PlayCount = 1;
                if (!IsRestored(track))
                {
                    RestoredTrackId = null;
                    RestoredAt = null;
                }
                return Audio8Announcement.Fresh;
            }
        }

        public void MarkAnnounced(LavalinkTrack track)
        {
            if (track is null)
                return;

            lock (_announceLock)
            {
                _announcedKey = Audio8Service.TrackKey(track);
                _announcedAt = DateTimeOffset.UtcNow;
                PlayCount = 1;
            }
        }

        protected override ValueTask NotifyTrackStartedAsync(ITrackQueueItem track, CancellationToken cancellationToken = default)
        {
            Interlocked.Exchange(ref _trackStartAwaiter, null)?.TrySetResult(true);
            return base.NotifyTrackStartedAsync(track, cancellationToken);
        }

        protected override async ValueTask DisposeAsyncCore()
        {
            CancelTrackStartWait();
            var cleanup = Interlocked.Exchange(ref _onDisposing, null)?.Invoke(this) ?? Task.CompletedTask;
            await base.DisposeAsyncCore().ConfigureAwait(false);
            await cleanup.ConfigureAwait(false);
        }
    }

    internal static class Audio8Filters
    {
        public static readonly string[] Presets =
        [
            Filters.None,
            Filters.Nightcore,
            Filters.Slowed,
            Filters.Rotation,
            Filters.Karaoke,
            Filters.Vibrato
        ];

        public static string Resolve(string preset) => preset?.Trim().ToLowerInvariant() switch
        {
            "выкл" or "сброс" or "off" or "none" or "-" => Filters.None,
            "найткор" or "nightcore" or "нк" => Filters.Nightcore,
            "слоу" or "slowed" or "слоуд" or "медляк" => Filters.Slowed,
            "8д" or "8d" or "вращение" => Filters.Rotation,
            "караоке" or "karaoke" => Filters.Karaoke,
            "вибрато" or "vibrato" => Filters.Vibrato,
            _ => null
        };

        public static string Describe(string preset) => preset switch
        {
            Filters.Nightcore => "быстрее и выше",
            Filters.Slowed => "медленнее и ниже",
            Filters.Rotation => "звук вращается вокруг головы",
            Filters.Karaoke => "вокал приглушён",
            Filters.Vibrato => "плавающая высота",
            _ => "без эффектов"
        };

        public static void Apply(IPlayerFilters filters, string preset)
        {
            filters.Timescale = null;
            filters.Rotation = null;
            filters.Karaoke = null;
            filters.Vibrato = null;

            switch (preset)
            {
                case Filters.Nightcore:
                    filters.Timescale = new TimescaleFilterOptions(Speed: 1.15f, Pitch: 1.15f, Rate: 1.0f);
                    break;

                case Filters.Slowed:
                    filters.Timescale = new TimescaleFilterOptions(Speed: 0.85f, Pitch: 0.9f, Rate: 1.0f);
                    break;

                case Filters.Rotation:
                    filters.Rotation = new RotationFilterOptions(Frequency: 0.2f);
                    break;

                case Filters.Karaoke:
                    filters.Karaoke = new KaraokeFilterOptions(Level: 1.0f, MonoLevel: 1.0f, FilterBand: 220f, FilterWidth: 100f);
                    break;

                case Filters.Vibrato:
                    filters.Vibrato = new VibratoFilterOptions(Frequency: 4f, Depth: 0.6f);
                    break;
            }
        }
    }
}
