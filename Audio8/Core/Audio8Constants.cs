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

        public const string NoFilterPreset = "выкл";
        public const string LogSource = "AUDI8";

        public const string EmojiLoop = "🔁";
        public const string EmojiHoist = "🔼";
        public const string EmojiSkip = "⏭️";
        public const string EmojiQueue = "📜";
        public const string EmojiMenu = "ℹ️";
        public const string EmojiPrevious = "⏮️";
        public const string EmojiPause = "⏸️";
        public const string EmojiResume = "▶️";
        public const string EmojiLike = "❤️";
        public static readonly string[] EmojiNumbers = ["1️⃣", "2️⃣", "3️⃣", "4️⃣", "5️⃣"];

        public const string LabelSkip = "Скип";
        public const string LabelLoop = "Луп";
        public const string LabelPrevious = "Назад";
        public const string LabelResume = "Играй";
        public const string LabelPause = "Пауза";
        public const string LabelQueue = "Лист";
        public const string LabelLike = "Лайк";
        public const string LabelPlayNow = "Включить сейчас";
        public const string LabelOpenSpotify = "Открыть в Spotify";
        public const string LabelHoist = "В начало листа";
        public const string LabelVoteSkip = "Пропустить озвучку";
        public const string LabelQueuePick = "Выбрать трек";
    }
}
