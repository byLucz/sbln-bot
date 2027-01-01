namespace sblngavnav6.Audio8
{
    internal static class Audio8Scopes
    {
        public static string Queue(ulong guildId) => $"a8:queue:{guildId}";

        public static string Picks(ulong guildId) => $"a8:picks:{guildId}";

        public static string Recent(ulong guildId) => $"a8:recent:{guildId}";
    }

    internal static class Audio8Constants
    {
        public const string LogSource = "AUDI8";

        public static class Limits
        {
            public const int MaxVolume = 500;
            public const int MinVolume = 1;
            public const int MinBassBoost = 1;
            public const int MaxBassBoost = 4;
            public const int MaxPlaylistTracks = 250;
            public const int MaxQueueTracks = 500;
            public const int MinQueueForPick = 2;
            public const int QueueRefreshWindow = 3;
            public const int RecentPlaylistBuffer = 5;
            public const int HistoryCapacity = 25;
            public const int QueuePageSize = 10;
            public const int MaxVoteItems = 15;
            public const int MaxVoteItemLength = 80;
            public const int MaxVoteTotalLength = 500;
            public const int MaxTtsLength = 300;
            public const int MaxSearchPicks = 3;
            public const int MaxSearchVariants = 4;
            public const int ProgressBarSize = 15;
            public const int MaxRadioHistory = 200;
        }

        public static class Timeouts
        {
            public static readonly TimeSpan MessageStateLifetime = TimeSpan.FromMinutes(10);
            public static readonly TimeSpan NowPlayingDedupeWindow = TimeSpan.FromMilliseconds(1200);
            public static readonly TimeSpan LavalinkReadyTimeout = TimeSpan.FromSeconds(30);
            public static readonly TimeSpan GuildWaitTimeout = TimeSpan.FromSeconds(20);
            public static readonly TimeSpan GuildWaitStep = TimeSpan.FromSeconds(1);
            public static readonly TimeSpan ReconnectLogInterval = TimeSpan.FromSeconds(30);
            public static readonly TimeSpan PositionRefreshInterval = TimeSpan.FromMinutes(1);
            public static readonly TimeSpan SnapshotInterval = TimeSpan.FromSeconds(20);
            public static readonly TimeSpan StatsFlushInterval = TimeSpan.FromMinutes(5);
            public static readonly TimeSpan OverrunTolerance = TimeSpan.FromSeconds(15);
            public static readonly TimeSpan SuspiciousDuration = TimeSpan.FromHours(12);
            public static readonly TimeSpan StateCleanupInterval = TimeSpan.FromMinutes(5);
            public static readonly TimeSpan TrackStartTimeout = TimeSpan.FromSeconds(10);
            public static readonly TimeSpan InactivityTimeout = TimeSpan.FromSeconds(2);
        }

        public static class Prefixes
        {
            public const string YouTube = "ytsearch:";
            public const string SoundCloud = "scsearch:";
            public const string Spotify = "spsearch:";
            public const string AppleMusic = "amsearch:";
            public const string Tts = "ftts:";
            public const string TtsScheme = "ftts://";
        }

        public static class Filters
        {
            public const string None = "выкл";
            public const string Nightcore = "найткор";
            public const string Slowed = "слоу";
            public const string Rotation = "8д";
            public const string Karaoke = "караоке";
            public const string Vibrato = "вибрато";
        }

        public static class Controls
        {
            public const string NowPlaying = "a8np";
            public const string Hoist = "a8hoist";
            public const string Pick = "a8pick";
            public const string VoteSkip = "a8vskip";
            public const string SkipToTrack = "a8skipnow";
            public const string QueuePick = "a8qpick";
            public const string QueuePickModal = "a8qpickmodal";
            public const string RecentPlaylist = "a8recent";
            public const string LikesPlay = "a8likesplay";
            public const string LikesExport = "a8likesexport";
            public const string Config = "a8cfg";
            public const string LavaStatsV2 = "a8lstat";
            public const string MusicStatsV2 = "a8mstat";
        }

        public static class Emojis
        {
            public const string Loop = "🔁";
            public const string Hoist = "🔼";
            public const string Skip = "⏭️";
            public const string Queue = "📜";
            public const string Menu = "ℹ️";
            public const string Previous = "⏮️";
            public const string Pause = "⏸️";
            public const string Resume = "▶️";
            public const string Like = "❤️";
            public const string Radio = "📻";
            public const string Export = "📤";
            public static readonly string[] Numbers = ["1️⃣", "2️⃣", "3️⃣", "4️⃣", "5️⃣"];
        }

        public static class Labels
        {
            public const string Skip = "Скип";
            public const string Loop = "Луп";
            public const string Previous = "Назад";
            public const string Resume = "Играй";
            public const string Pause = "Пауза";
            public const string Queue = "Лист";
            public const string Like = "Лайк";
            public const string Radio = "Радио";
            public const string PlayNow = "Включить сейчас";
            public const string Export = "Перенести";
            public const string Hoist = "В начало листа";
            public const string VoteSkip = "Пропустить озвучку";
            public const string QueuePick = "Выбрать трек";
        }
    }
}
