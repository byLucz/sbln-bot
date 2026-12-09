using Microsoft.Extensions.Configuration;

namespace sblngavnav6.Data
{
    public static class Global
    {
        public static class Vars
        {
            public static class Cfg
            {
                private const string DefaultConfigPath = "/opt/sbln/config.json";

                private static readonly IConfiguration _config = BuildConfig();

                private static IConfiguration BuildConfig()
                {
                    var path = Environment.GetEnvironmentVariable("SBLN_CONFIG");
                    if (string.IsNullOrWhiteSpace(path))
                        path = DefaultConfigPath;

                    var full = Path.GetFullPath(path);
                    return new ConfigurationBuilder()
                        .SetBasePath(Path.GetDirectoryName(full))
                        .AddJsonFile(Path.GetFileName(full), optional: false, reloadOnChange: false)
                        .Build();
                }

                private static string Str(string key, string fallback = "")
                {
                    var v = _config[key];
                    return string.IsNullOrWhiteSpace(v) ? fallback : v;
                }

                private static ulong UL(string key, ulong fallback)
                    => ulong.TryParse(_config[key], out var v) ? v : fallback;

                private static int Int(string key, int fallback)
                    => int.TryParse(_config[key], out var v) ? v : fallback;

                private static bool Bool(string key, bool fallback)
                    => bool.TryParse(_config[key], out var v) ? v : fallback;

                public static IEnumerable<(long left, ulong right)> IdMap(string key)
                {
                    foreach (var child in _config.GetSection(key).GetChildren())
                        if (long.TryParse(child.Key, out var l) && ulong.TryParse(child.Value, out var r))
                            yield return (l, r);
                }

                public static readonly string token = Str("System:BotToken");
                public static readonly string connectionString = Str("System:DbConnectionString");
                public static readonly string pref1 = Str("System:Prefix1", "x ");
                public static readonly string pref2 = Str("System:Prefix2", "х ");
                public static readonly ulong slashScopeGuild = UL("System:SlashScopeGuild", 0);
                public static readonly ulong devGuild = UL("System:DevGuild", 0);
                public static readonly bool gvrEnabled = Bool("System:GvrEnabled", true);
                public static readonly bool twitchEnabled = Bool("System:TwitchEnabled", Bool("System:StreamsEnabled", true));
                public static readonly bool ppmEnabled = Bool("System:PpmEnabled", true);
                public static readonly bool remnaEnabled = Bool("System:RemnaEnabled", false);
                public static readonly string logLevel = Str("System:LogLevel", "Info");

                public static readonly string gvrBase = Str("GVR:Database", Str("System:GvrBase", "sbln_govor"));
                public static readonly string gvrPrefixes = Str("GVR:Prefixes", Str("System:GvrPrefixes"));

                public static readonly string weatherApiKey = Str("Api:WeatherApiKey");
                public static readonly string streamCid = Str("Api:StreamCid");
                public static readonly string streamAuth = Str("Api:StreamAuth");
                public static readonly string gBooksApi = Str("Api:GBooksApi");
                public static readonly string pgApiBaseUrl = Str("Api:PgApiBaseUrl");
                public static readonly string pgApiToken = Str("Api:PgApiToken");
                public static readonly string apexKey = Str("Api:ApexKey");

                public static readonly IReadOnlyList<(string Name, string Url, string Token)> remnaServers = _config
                    .GetSection("Remna:Servers").GetChildren()
                    .Select(server => (server["Name"], server["Url"], server["Token"]))
                    .Where(server => !string.IsNullOrWhiteSpace(server.Item2))
                    .ToList();
                public static readonly string remnaAlertTelegramChat = Str("Remna:AlertTelegramChat");
                public static readonly int remnaAlertTelegramTopic = Int("Remna:AlertTelegramTopic", 0);
                public static readonly int remnaWatchSeconds = Int("Remna:WatchSeconds", 60);

                public static readonly string ragentToken = Str("Ragent:Token", Str("Remna:AgentToken"));
                public static readonly int ragentPort = Int("Ragent:Port", Int("Remna:AgentPort", 8687));
                public static readonly string ragentYtHost = Str("Ragent:YtHost", Str("Lava:YtAgent"));
                public static readonly int ragentYtPort = Int("Ragent:YtPort", Int("Lava:YtAgentPort", 8688));

                public static readonly int remnaAgentPort = ragentPort;
                public static readonly string remnaAgentToken = ragentToken;

                public static readonly string lavaHost = Str("Lava:LavaHost", "127.0.0.1");
                public static readonly string lavaPass = Str("Lava:LavaPass", "youshallnotpass");
                public static readonly int lavaPort = Int("Lava:LavaPort", 2333);
                public static readonly string lavaYtAgent = ragentYtHost;
                public static readonly int lavaYtAgentPort = ragentYtPort;
                public static readonly string lavaAudioPath =
                    Environment.GetEnvironmentVariable("SBLN_AUDIO_DIR_LAVA") ?? Str("Lava:AudioPath");

                public static readonly string audioBase = Str("Lava:Database", Str("Spotify:Database", "sbln_audio"));
                public static readonly string spotifyClientId = Str("Spotify:ClientId");
                public static readonly string spotifyClientSecret = Str("Spotify:ClientSecret");
                public static readonly string spotifyRefreshToken = Str("Spotify:RefreshToken");

                public static readonly string ppmImapHost = Str("Mail:MailImapHost", "127.0.0.1");
                public static readonly int ppmImapPort = Int("Mail:MailImapPort", 993);
                public static readonly bool ppmImapAllowInvalidCert = Bool("Mail:MailImapAllowInvalidCert", true);
                public static readonly string ppmDomain = Str("Mail:MailDomain", "example.com");
                public static readonly string ppmContainer = Str("Mail:MailContainer", "mailserver");
                public static readonly int ppmTtlMinutes = Int("Mail:MailTtlMinutes", 15);
                public static readonly int ppmTempPerDay = Int("Mail:MailTempPerDay", 5);
                public static readonly int ppmPermanentMax = Int("Mail:MailPermanentMax", 3);

                public static readonly int booksSeason = Int("Books:BooksSeason", 2);
                public static readonly string booksCountry = Str("Books:BooksCountry", "PL");
                public static readonly string telegramToken = Str("Telegram:Token");
                public static readonly ulong telegramDefaultGuild = UL("Telegram:DefaultGuild", 0);
            }
        }
    }
}
