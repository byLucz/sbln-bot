using System.Collections.Concurrent;

namespace sblngavnav6.GVR
{
    public class GVRConfig
    {
        public const int DefaultIntervalMs = 86400000;
        public const int MinIntervalHours = 1;
        public const int MaxIntervalHours = 48;
        public const int MinIntervalMs = MinIntervalHours * 3_600_000;
        public const int MaxIntervalMs = MaxIntervalHours * 3_600_000;
        public const uint DefaultDemotivatorChance = 50;
        public const string NGNVersion = "2.1";

        public static int ClampIntervalMs(int intervalMs) =>
            Math.Clamp(intervalMs, MinIntervalMs, MaxIntervalMs);

        public ulong GuildId { get; set; }
        public bool Enabled { get; set; }
        public ulong SourceChannelId { get; set; }
        public uint Step { get; set; } = 1;
        public int Count { get; set; } = 10;
        public uint Collection { get; set; } = 100;
        public uint Chance { get; set; } = 5;
        public uint DemotivatorChance { get; set; } = DefaultDemotivatorChance;
        public bool Rand { get; set; } = true;
        public bool VerbalAbuseBySheff { get; set; }
        public int IntervalMs { get; set; } = DefaultIntervalMs;

        public GVRConfig Clone() => new()
        {
            GuildId = GuildId,
            Enabled = Enabled,
            SourceChannelId = SourceChannelId,
            Step = Step,
            Count = Count,
            Collection = Collection,
            Chance = Chance,
            DemotivatorChance = DemotivatorChance,
            Rand = Rand,
            VerbalAbuseBySheff = VerbalAbuseBySheff,
            IntervalMs = IntervalMs
        };

        public void Reset()
        {
            var defaults = new GVRConfig();
            Step = defaults.Step;
            Count = defaults.Count;
            Collection = defaults.Collection;
            Chance = defaults.Chance;
            DemotivatorChance = defaults.DemotivatorChance;
            Rand = defaults.Rand;
            VerbalAbuseBySheff = defaults.VerbalAbuseBySheff;
            IntervalMs = defaults.IntervalMs;
        }
    }

    public sealed class GVRSettingsStore
    {
        private readonly ConcurrentDictionary<ulong, GVRConfig> _guilds = new();
        private readonly Lock _lock = new();

        public GVRConfig Get(ulong guildId)
        {
            if (guildId == 0)
                return new GVRConfig();

            lock (_lock)
                return _guilds.TryGetValue(guildId, out var cfg) ? cfg.Clone() : new GVRConfig { GuildId = guildId };
        }

        public bool IsEnabled(ulong guildId) =>
            guildId != 0 && _guilds.TryGetValue(guildId, out var cfg) && cfg.Enabled;

        public IReadOnlyList<GVRConfig> GetAll()
        {
            lock (_lock)
                return _guilds.Values.Select(cfg => cfg.Clone()).ToArray();
        }

        public void LoadAll(IEnumerable<GVRConfig> configs)
        {
            ArgumentNullException.ThrowIfNull(configs);

            lock (_lock)
            {
                _guilds.Clear();
                foreach (var cfg in configs)
                {
                    if (cfg is not null && cfg.GuildId != 0)
                        _guilds[cfg.GuildId] = cfg.Clone();
                }
            }
        }

        public GVRConfig Update(ulong guildId, Action<GVRConfig> mutate)
        {
            ArgumentOutOfRangeException.ThrowIfZero(guildId);
            ArgumentNullException.ThrowIfNull(mutate);

            lock (_lock)
            {
                if (!_guilds.TryGetValue(guildId, out var cfg))
                {
                    cfg = new GVRConfig { GuildId = guildId };
                    _guilds[guildId] = cfg;
                }

                mutate(cfg);
                cfg.GuildId = guildId;
                return cfg.Clone();
            }
        }
    }
}
