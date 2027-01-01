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
        private readonly Lock _sessionLock = new();
        private readonly Lock _radioLock = new();
        private readonly HashSet<string> _sessionTrackKeys = new(StringComparer.Ordinal);
        private readonly Queue<string> _sessionTrackOrder = new();
        private readonly Queue<LavalinkTrack> _radioBuffer = new();
        private Func<Audio8Player, Task> _onDisposing;
        private volatile TaskCompletionSource<bool> _trackStartAwaiter;
        private string _announcedKey;
        private DateTimeOffset _announcedAt;
        private readonly record struct ExplicitSeekState(
            string TrackKey,
            TimeSpan Position,
            DateTimeOffset SetAtUtc,
            bool Paused,
            DateTimeOffset? BaselineSyncedAt,
            TimeSpan? BaselineRelative);

        private long _nowPlayingGeneration;
        private long _radioEpoch;
        private long _stateVersion;
        private int _sessionTracks;
        private TimeSpan _sessionListened;
        private DateTimeOffset? _sessionActiveSince;
        private bool _sessionTrackActive;
        private string _sessionActiveKey;
        private ExplicitSeekState? _explicitSeek;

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

        public LavalinkTrack NowPlayingTrack { get; set; }

        public bool NowPlayingExpanded { get; set; }

        public IUserMessage QueueMessage { get; set; }

        public int PlayCount { get; private set; }

        public string RestoredTrackId { get; set; }

        public DateTimeOffset? RestoredAt { get; set; }

        public long NowPlayingGeneration => Interlocked.Read(ref _nowPlayingGeneration);

        public long NextNowPlayingGeneration() => Interlocked.Increment(ref _nowPlayingGeneration);

        internal long StateVersion => Interlocked.Read(ref _stateVersion);

        internal void TouchState() => Interlocked.Increment(ref _stateVersion);

        internal IUserMessage[] DetachPanels()
        {
            TouchState();
            NextNowPlayingGeneration();
            NowPlayingExpanded = false;
            lock (_panelLock)
            {
                var np = NowPlayingMessage;
                var q = QueueMessage;
                NowPlayingMessage = null;
                NowPlayingTrack = null;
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

        public bool AutoplayEnabled { get; set; }

        internal long RadioEpoch => Interlocked.Read(ref _radioEpoch);

        internal long BumpRadioEpoch() => Interlocked.Increment(ref _radioEpoch);

        public bool ToggleRepeat()
        {
            var enabled = !RepeatEnabled;
            RepeatMode = enabled ? TrackRepeatMode.Track : TrackRepeatMode.None;
            TouchState();
            return enabled;
        }

        public bool ToggleAutoplay()
        {
            AutoplayEnabled = !AutoplayEnabled;
            if (!AutoplayEnabled)
                BumpRadioEpoch();
            TouchState();
            return AutoplayEnabled;
        }

        internal void MarkPlayedInSession(LavalinkTrack track)
        {
            if (track is null)
                return;

            var key = Audio8Service.TrackKey(track);
            lock (_radioLock)
            {
                if (!_sessionTrackKeys.Add(key))
                    return;

                _sessionTrackOrder.Enqueue(key);
                while (_sessionTrackKeys.Count > Limits.MaxRadioHistory && _sessionTrackOrder.TryDequeue(out var oldest))
                    _sessionTrackKeys.Remove(oldest);
            }
        }

        internal bool WasPlayedInSession(LavalinkTrack track)
        {
            if (track is null)
                return false;

            var key = Audio8Service.TrackKey(track);
            lock (_radioLock)
                return _sessionTrackKeys.Contains(key);
        }

        internal bool WasPlayedInSession(string trackKey)
        {
            if (string.IsNullOrWhiteSpace(trackKey))
                return false;

            lock (_radioLock)
                return _sessionTrackKeys.Contains(trackKey);
        }

        internal bool TryDequeueRadio(out LavalinkTrack track)
        {
            lock (_radioLock)
            {
                while (_radioBuffer.Count > 0)
                {
                    var next = _radioBuffer.Dequeue();
                    if (!_sessionTrackKeys.Contains(Audio8Service.TrackKey(next)))
                    {
                        track = next;
                        return true;
                    }
                }
            }

            track = null;
            return false;
        }

        internal void RefillRadioBuffer(IEnumerable<LavalinkTrack> tracks)
        {
            lock (_radioLock)
            {
                _radioBuffer.Clear();
                foreach (var track in tracks)
                {
                    if (track is not null && !_sessionTrackKeys.Contains(Audio8Service.TrackKey(track)))
                        _radioBuffer.Enqueue(track);
                }
            }
        }

        internal void ClearRadioBuffer()
        {
            lock (_radioLock)
                _radioBuffer.Clear();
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

        internal bool RecordSessionTrackStart(LavalinkTrack track)
        {
            if (SilentMode || track is null)
                return false;

            var key = Audio8Service.TrackKey(track);
            lock (_sessionLock)
            {
                if (_sessionTrackActive && _sessionActiveKey == key)
                    return false;

                _sessionTrackActive = true;
                _sessionActiveKey = key;
                _sessionTracks++;
                if (!IsPaused && State is not PlayerState.Paused)
                    _sessionActiveSince ??= DateTimeOffset.UtcNow;
                return true;
            }
        }

        internal void MarkRestoredSessionTrack(LavalinkTrack track, bool listening)
        {
            if (track is null)
                return;

            var key = Audio8Service.TrackKey(track);
            lock (_sessionLock)
            {
                _sessionTrackActive = true;
                _sessionActiveKey = key;
                if (_sessionTracks == 0)
                    _sessionTracks = 1;
                if (listening && !SilentMode)
                    _sessionActiveSince ??= DateTimeOffset.UtcNow;
            }
        }

        internal void PauseSessionListening()
        {
            lock (_sessionLock)
                PauseSessionListeningLocked();
        }

        private void PauseSessionListeningLocked()
        {
            if (_sessionActiveSince is not { } since)
                return;

            var elapsed = DateTimeOffset.UtcNow - since;
            if (elapsed > TimeSpan.Zero)
                _sessionListened += elapsed;
            _sessionActiveSince = null;
        }

        internal void EndSessionTrack()
        {
            lock (_sessionLock)
            {
                PauseSessionListeningLocked();
                _sessionTrackActive = false;
                _sessionActiveKey = null;
                _explicitSeek = null;
            }
        }

        internal void ResumeSessionListening()
        {
            lock (_sessionLock)
            {
                if (!SilentMode && CurrentTrack is not null)
                    _sessionActiveSince ??= DateTimeOffset.UtcNow;
            }
        }

        internal void RestoreSessionStats(int tracks, long listenedMs)
        {
            lock (_sessionLock)
            {
                _sessionTracks = Math.Max(0, tracks);
                _sessionListened = TimeSpan.FromMilliseconds(Math.Max(0, listenedMs));
                _sessionActiveSince = null;
                _sessionTrackActive = false;
                _sessionActiveKey = null;
                _explicitSeek = null;
            }
        }

        internal void ResetSessionStats()
        {
            lock (_sessionLock)
            {
                _sessionTracks = 0;
                _sessionListened = TimeSpan.Zero;
                _sessionActiveSince = null;
                _sessionTrackActive = false;
                _sessionActiveKey = null;
                _explicitSeek = null;
            }
        }

        internal TimeSpan GetEffectivePosition() =>
            ResolveEffectivePosition(CurrentTrack, Position, IsPaused || State is PlayerState.Paused, DateTimeOffset.UtcNow);

        internal TimeSpan ResolveEffectivePosition(
            LavalinkTrack track,
            TrackPosition? livePosition,
            bool isPaused,
            DateTimeOffset utcNow)
        {
            if (track is not null)
            {
                var trackKey = Audio8Service.TrackKey(track);
                lock (_sessionLock)
                {
                    if (_explicitSeek is { } seek && seek.TrackKey == trackKey)
                    {
                        if (isPaused)
                        {
                            if (seek.Paused)
                                return seek.Position;

                            if (livePosition is { } livePaused && IsSeekConfirmed(livePaused, seek.BaselineSyncedAt, seek.BaselineRelative))
                            {
                                _explicitSeek = null;
                                return livePaused.Position;
                            }

                            return ClampPosition(seek.Position + (utcNow - seek.SetAtUtc), track.Duration);
                        }

                        if (seek.Paused)
                        {
                            _explicitSeek = null;
                        }
                        else if (livePosition is { } livePlaying && IsSeekConfirmed(livePlaying, seek.BaselineSyncedAt, seek.BaselineRelative))
                        {
                            _explicitSeek = null;
                            return livePlaying.Position;
                        }
                        else
                        {
                            return ClampPosition(seek.Position + (utcNow - seek.SetAtUtc), track.Duration);
                        }
                    }
                }
            }

            return livePosition?.Position ?? TimeSpan.Zero;
        }

        internal void RecordExplicitSeek(
            LavalinkTrack track,
            TimeSpan position,
            bool paused,
            DateTimeOffset setAtUtc,
            TrackPosition? beforePosition,
            TrackPosition? afterPosition)
        {
            if (track is null)
                return;

            var key = Audio8Service.TrackKey(track);
            lock (_sessionLock)
            {
                if (paused)
                {
                    _explicitSeek = new ExplicitSeekState(key, position, setAtUtc, Paused: true, BaselineSyncedAt: null, BaselineRelative: null);
                    return;
                }

                if (afterPosition is { } live && IsSeekConfirmed(live, beforePosition?.SyncedAt, beforePosition?.RelativePosition))
                {
                    _explicitSeek = null;
                    return;
                }

                _explicitSeek = new ExplicitSeekState(
                    key,
                    position,
                    setAtUtc,
                    Paused: false,
                    BaselineSyncedAt: beforePosition?.SyncedAt,
                    BaselineRelative: beforePosition?.RelativePosition);
            }
        }

        private static bool IsSeekConfirmed(TrackPosition live, DateTimeOffset? baselineSyncedAt, TimeSpan? baselineRelative) =>
            baselineSyncedAt is null
            || live.SyncedAt > baselineSyncedAt.Value
            || (baselineRelative is { } prev && live.RelativePosition != prev);

        private static TimeSpan ClampPosition(TimeSpan value, TimeSpan duration)
        {
            if (value < TimeSpan.Zero)
                return TimeSpan.Zero;
            if (duration > TimeSpan.Zero && value > duration)
                return duration;
            return value;
        }

        internal (int Tracks, TimeSpan Listened) SnapshotSession()
        {
            lock (_sessionLock)
            {
                var total = _sessionListened;
                if (_sessionActiveSince is { } since)
                {
                    var elapsed = DateTimeOffset.UtcNow - since;
                    if (elapsed > TimeSpan.Zero)
                        total += elapsed;
                }

                return (_sessionTracks, total);
            }
        }

        public override async ValueTask SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
        {
            var beforePosition = Position;
            await base.SeekAsync(position, cancellationToken).ConfigureAwait(false);
            TouchState();

            if (CurrentTrack is { } track)
            {
                RecordExplicitSeek(
                    track,
                    position,
                    IsPaused || State is PlayerState.Paused,
                    DateTimeOffset.UtcNow,
                    beforePosition,
                    Position);
            }
        }

        public override async ValueTask PauseAsync(CancellationToken cancellationToken = default)
        {
            await base.PauseAsync(cancellationToken).ConfigureAwait(false);
            TouchState();

            var now = DateTimeOffset.UtcNow;
            var livePosition = Position;
            var track = CurrentTrack;

            lock (_sessionLock)
            {
                PauseSessionListeningLocked();

                if (_explicitSeek is { Paused: false } seek && track is not null && seek.TrackKey == Audio8Service.TrackKey(track))
                {
                    if (livePosition is { } live && IsSeekConfirmed(live, seek.BaselineSyncedAt, seek.BaselineRelative))
                    {
                        _explicitSeek = null;
                    }
                    else
                    {
                        _explicitSeek = seek with
                        {
                            Position = ClampPosition(seek.Position + (now - seek.SetAtUtc), track.Duration),
                            Paused = true,
                            SetAtUtc = now
                        };
                    }
                }
            }
        }

        public override async ValueTask ResumeAsync(CancellationToken cancellationToken = default)
        {
            await base.ResumeAsync(cancellationToken).ConfigureAwait(false);
            TouchState();
            lock (_sessionLock)
            {
                _explicitSeek = null;
                if (!SilentMode && CurrentTrack is not null)
                    _sessionActiveSince ??= DateTimeOffset.UtcNow;
            }
        }

        public override async ValueTask StopAsync(CancellationToken cancellationToken = default)
        {
            EndSessionTrack();
            TouchState();
            await base.StopAsync(cancellationToken).ConfigureAwait(false);
        }

        protected override ValueTask NotifyTrackEnqueuedAsync(ITrackQueueItem queueItem, int position, CancellationToken cancellationToken = default)
        {
            TouchState();
            return base.NotifyTrackEnqueuedAsync(queueItem, position, cancellationToken);
        }

        protected override ValueTask NotifyTrackStartedAsync(ITrackQueueItem track, CancellationToken cancellationToken = default)
        {
            Interlocked.Exchange(ref _trackStartAwaiter, null)?.TrySetResult(true);
            lock (_sessionLock)
                _explicitSeek = null;
            TouchState();

            if (!SilentMode && (track?.Track ?? CurrentTrack) is { } started)
            {
                RecordSessionTrackStart(started);
                MarkPlayedInSession(started);
            }

            return base.NotifyTrackStartedAsync(track, cancellationToken);
        }

        protected override ValueTask NotifyTrackEndedAsync(ITrackQueueItem queueItem, Lavalink4NET.Protocol.Payloads.Events.TrackEndReason endReason, CancellationToken cancellationToken = default)
        {
            EndSessionTrack();
            TouchState();
            return base.NotifyTrackEndedAsync(queueItem, endReason, cancellationToken);
        }

        protected override async ValueTask DisposeAsyncCore()
        {
            EndSessionTrack();
            TouchState();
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
