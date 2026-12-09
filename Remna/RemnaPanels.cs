using Discord;
using sblngavnav6.Common;
using sblngavnav6.Core;
using sblngavnav6.Data;

namespace sblngavnav6.Remna;

public static class RemnaPanelBuilder
{
    public const string Source = "Remnawave";

    private const int PageSize = 5;

    public static string Scope(ulong channelId, ulong userId) => $"remna:{channelId}:{userId}";

    public static string Status(RemnaNode node, RemnaMaintenance maintenance = null) =>
        maintenance is not null ? "🛠"
        : node.IsDisabled ? "⏸️"
        : node.IsConnected ? "🟢"
        : node.IsConnecting ? "🟡"
        : "🔴";

    public static string Describe(RemnaNode node, RemnaMaintenance maintenance = null)
    {
        var stats = node.System?.Stats;
        var total = node.System?.Info?.MemoryTotal is > 0 and var known ? known : (stats?.MemoryUsed ?? 0) + (stats?.MemoryFree ?? 0);
        var resources = stats is null || total <= 0
            ? "🧠 RAM: нет данных"
            : $"🧠 RAM {Utils.Text.Bytes(stats.MemoryUsed)}/{Utils.Text.Bytes(total)} ({stats.MemoryUsed / total * 100:0}%)"
              + (stats.LoadAvg is { Count: > 0 } load ? (node.System.Info?.Cpus is > 0 and var cpus ? $", ⚙️ load {load[0] / cpus * 100:0}%" : $", ⚙️ load {load[0].ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}") : "");

        var online = $"👥 онлайн: {node.UsersOnline ?? 0}"
            + (node.IsConnected && node.XrayUptime is > 0 ? $", ⏱️ аптайм: {Utils.Time.FormatAge(TimeSpan.FromSeconds(node.XrayUptime.Value))}" : "");
        var sni = node.Snis is { Count: > 0 } snis
            ? $"🎭 SNI: {string.Join(", ", snis.Take(3))}{(snis.Count > 3 ? $" +{snis.Count - 3}" : "")}"
            : "🎭 SNI: нет";

        var lines = new List<string>
        {
            $"`{node.Address}{(node.Port is null ? "" : $":{node.Port}")}`",
            online,
            resources,
            sni + (node.Versions?.Xray is { Length: > 0 } xray ? $", xray {xray}" : "")
        };

        if (maintenance is not null)
            lines.Add($"🛠 тех. работы {Utils.Time.FormatAge(DateTimeOffset.UtcNow - maintenance.Since)}: {maintenance.Message}");
        else if (!node.IsConnected && !node.IsDisabled)
            lines.Add($"⚠️ {Utils.Text.FirstMeaningfulLine(node.LastStatusMessage, "без сообщения", 150)}");

        return string.Join("\n", lines);
    }

    private static string Title(RemnaService remna, RemnaNodeRef item, RemnaMaintenance maintenance)
        => $"{Status(item.Node, maintenance)} {item.Node.DisplayName}{(remna.Multi ? $" / {item.Server.Name}" : "")}";

    private static RemnaMaintenance Find(List<RemnaMaintenance> maintenance, RemnaNodeRef item)
        => maintenance.FirstOrDefault(m => m.Server == item.Server.Url && m.Uuid == item.Node.Uuid);

    public static async Task<(List<Embed> Pages, List<RemnaNodeRef> Nodes)> BuildAsync(RemnaService remna, RemnaStore store)
    {
        if (remna.Servers.Count == 0)
            return ([await EmbedHandler.CreateErrorEmbed(Source, "не задан ни один сервер в Remna:Servers")], []);

        var nodesTask = remna.AllNodesAsync();
        var statsTask = Task.WhenAll(remna.Servers.Select(server => remna.StatsAsync(server)));
        var servers = await nodesTask;
        var stats = await statsTask;
        var maintenance = await store.AllMaintenanceAsync();

        var list = servers.Refs();
        var ok = stats.Where(s => s.Ok && s.Data is not null).Select(s => s.Data).ToList();

        var header = new List<string>
        {
            $"🖥️ ноды онлайн: {list.Count(n => n.Node.IsConnected)}/{list.Count}"
                + (remna.Multi ? $", серверов: {servers.Count(s => s.Result.Ok)}/{servers.Count}" : ""),
            $"👥 юзеров онлайн: {ok.Sum(s => s.OnlineStats?.OnlineNow ?? 0)}, за сутки: {ok.Sum(s => s.OnlineStats?.LastDay ?? 0)}, всего: {ok.Sum(s => s.Users?.TotalUsers ?? 0)}",
            $"📶 трафик за всё время: {Utils.Text.Bytes(ok.Sum(s => s.Nodes?.TotalBytesLifetime ?? 0))}"
        };
        header.AddRange(servers.Where(s => !s.Result.Ok).Select(s => $"❌ {s.Server.Name}: {s.Result.Error}"));

        var total = Pagination.TotalPages(list.Count, PageSize);
        var pages = new List<Embed>(total);

        for (var page = 0; page < total; page++)
            pages.Add(EmbedHandler.Build(new EmbedSpec
            {
                AuthorName = "Панель Remnawave",
                Description = string.Join("\n", header) + "\n\u200b",
                Color = Color.Teal,
                Fields = list.Count == 0
                    ? [new EmbedFieldSpec("Пусто", "нод нет", false)]
                    : Fields(list.Skip(page * PageSize).Take(PageSize).ToList()),
                Footer = EmbedHandler.LoisFooter
            }));

        return (pages, list);

        List<EmbedFieldSpec> Fields(List<RemnaNodeRef> slice) => slice
            .Select((item, index) =>
            {
                var entry = Find(maintenance, item);
                return new EmbedFieldSpec(Title(remna, item, entry),
                    Describe(item.Node, entry) + (index < slice.Count - 1 ? "\n\u200b" : ""), false);
            })
            .ToList();
    }

    public static Action<ComponentBuilder, int> BuildControls(RemnaService remna, List<RemnaNodeRef> nodes) => (builder, page) =>
    {
        var slice = nodes.Skip(page * PageSize).Take(PageSize).ToList();

        if (slice.Count > 0)
            builder.AddRow(new ActionRowBuilder()
                .WithSelectMenu(new SelectMenuBuilder()
                    .WithCustomId("remna_node")
                    .WithPlaceholder("🖥️ Выбрать ноду")
                    .WithOptions(slice.Select(item => new SelectMenuOptionBuilder()
                        .WithLabel(Utils.Text.Truncate($"{Status(item.Node)} {item.Node.Name}", 100))
                        .WithValue(item.Key)
                        .WithDescription(Utils.Text.Truncate(remna.Multi ? $"{item.Server.Name} / {item.Node.Address}" : item.Node.Address, 100)))
                        .ToList())));

        builder.AddRow(new ActionRowBuilder()
            .WithButton("Диагностика", "remna_diag", ButtonStyle.Secondary)
            .WithButton("Топ", "remna_top", ButtonStyle.Secondary));

        builder.AddRow(new ActionRowBuilder()
            .WithButton("Обновить", "remna_refresh", ButtonStyle.Primary)
            .WithButton("Рестарт всех", "remna_restart_all", ButtonStyle.Danger));
    };

    public static async Task<Embed> BuildDiagnosticsAsync(RemnaService remna, RemnaStore store)
    {
        var problems = 0;
        var failed = false;
        var fields = new List<EmbedFieldSpec>();

        var serversTask = remna.AllNodesAsync();
        var checks = await Task.WhenAll(remna.Servers.Select(async server =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var health = await remna.HealthAsync(server);
            sw.Stop();
            return (Server: server, Health: health, Elapsed: sw.ElapsedMilliseconds);
        }));

        fields.Add(new("🔌 API", checks.Length == 0
            ? "❌ не задан ни один сервер в Remna:Servers"
            : string.Join("\n", checks.Select(c => $"{(c.Health.Ok ? "✅" : "❌")} {c.Server.Name}: "
                + (c.Health.Ok ? $"{c.Elapsed} мс" : c.Health.Error))), false));
        problems += checks.Count(c => !c.Health.Ok) + (checks.Length == 0 ? 1 : 0);
        failed |= checks.Length == 0 || checks.Any(c => !c.Health.Ok);

        var runtimes = checks.Where(c => c.Health.Ok && c.Health.Data?.RuntimeMetrics is { Count: > 0 })
            .SelectMany(c => c.Health.Data.RuntimeMetrics.Take(6).Select(r =>
                $"{(r.EventLoopP99Ms > 100 ? "⚠️" : "✅")} {(remna.Multi ? $"{c.Server.Name} " : "")}{r.InstanceType}: RAM {Utils.Text.Bytes(r.Rss)}, "
                + $"event loop p99 {r.EventLoopP99Ms:0} мс, аптайм {Utils.Time.FormatAge(TimeSpan.FromSeconds(r.Uptime))}"))
            .ToList();
        if (runtimes.Count > 0)
            fields.Add(new("🩺 Бэкенд", string.Join("\n", runtimes), false));

        var servers = await serversTask;
        var maintenance = await store.AllMaintenanceAsync();
        foreach (var broken in servers.Where(s => !s.Result.Ok))
        {
            problems++;
            failed = true;
            fields.Add(new($"🖥️ Ноды {broken.Server.Name}", $"❌ {broken.Result.Error}", false));
        }

        var list = servers.Refs();
        var down = list.Where(n => !n.Node.IsDisabled && !n.Node.IsConnected).ToList();
        var traffic = list.Where(n => n.Node.TrafficLimitBytes is > 0
            && (n.Node.TrafficUsedBytes ?? 0) / n.Node.TrafficLimitBytes.Value * 100 >= (n.Node.NotifyPercent ?? 90)).ToList();
        var disabled = list.Where(n => n.Node.IsDisabled && Find(maintenance, n) is null).ToList();
        problems += down.Count + traffic.Count;

        fields.Add(new($"🔴 Лежат ({down.Count}/{list.Count})", down.Count == 0
            ? "✅ все ноды на связи"
            : string.Join("\n", down.Select(n =>
                $"{Status(n.Node)} **{n.Node.Name}**{(remna.Multi ? $" / {n.Server.Name}" : "")}"
                + $"{(n.Node.LastStatusChange is { } at ? $", лежит {Utils.Time.FormatAge(DateTimeOffset.UtcNow - at)}" : "")}: "
                + Utils.Text.FirstMeaningfulLine(n.Node.LastStatusMessage, "без сообщения", 200))), false));

        if (maintenance.Count > 0)
            fields.Add(new("🛠 Тех. работы", string.Join("\n", maintenance.Select(m =>
                $"**{m.Node}**, {Utils.Time.FormatAge(DateTimeOffset.UtcNow - m.Since)}: {m.Message}")), false));

        if (traffic.Count > 0)
            fields.Add(new("📶 Трафик на пределе", string.Join("\n", traffic.Select(n =>
                $"**{n.Node.Name}**: {Utils.Text.Bytes(n.Node.TrafficUsedBytes ?? 0)} / {Utils.Text.Bytes(n.Node.TrafficLimitBytes.Value)}")), false));

        if (disabled.Count > 0)
            fields.Add(new("⏸️ Выключены", string.Join(", ", disabled.Select(n => n.Node.Name)), false));

        var probes = await RemnaProbe.CheckAsync(remna, servers);
        var unreachable = probes.Where(p => !p.Ok).ToList();
        problems += unreachable.Count;
        if (probes.Count > 0)
            fields.Add(new($"🔐 Клиентские подключения ({probes.Count - unreachable.Count}/{probes.Count})", unreachable.Count == 0
                ? $"✅ порты отвечают, ближайший сертификат: {probes.Where(p => p.CertDays is not null).Select(p => p.CertDays).DefaultIfEmpty().Min()?.ToString() ?? "-"} дн."
                : string.Join("\n", unreachable.Select(p =>
                    $"{(p.Expiring ? "⚠️" : "❌")} **{p.Target.Label}** `{p.Target.Endpoint}`{(p.Target.Tls ? $" SNI {p.Target.Sni}" : "")}: {p.Error}")), false));

        var incidents = await store.IncidentsAsync();
        var now = DateTimeOffset.UtcNow;
        fields.Add(new($"📜 Падения за {RemnaStore.HistoryWindow.TotalHours:0}ч", Utils.Text.CodeTable(
            incidents.Count == 0 ? [] : new[] { (IReadOnlyList<string>)["нода", "раз", "простой", "время", "ошибка"] }.Concat(incidents
                .GroupBy(i => (i.Server, i.Uuid, i.Node))
                .Select(g => (g.Key.Node, Count: g.Count(),
                    Downtime: TimeSpan.FromTicks(g.Sum(i => ((i.End ?? now) - (i.Start < now - RemnaStore.HistoryWindow ? now - RemnaStore.HistoryWindow : i.Start)).Ticks)),
                    Last: g.First()))
                .OrderByDescending(g => g.Downtime)
                .Select(g => (IReadOnlyList<string>)
                [
                    Utils.Text.Truncate(Utils.Text.StripEmoji(g.Node), 18), g.Count.ToString(), Utils.Time.FormatAge(g.Downtime),
                    g.Last.Start.ToLocalTime().ToString("HH:mm"), Utils.Web.BriefError(g.Last.Message)
                ])),
            "✅ падений не было"), false));

        fields.Add(new($"🐕 {RemnaWatchService.Name}", RemnaWatchService.Enabled
            ? $"каждые {RemnaWatchService.Interval.TotalSeconds:0}с"
              + $"\nTelegram: `{Global.Vars.Cfg.remnaAlertTelegramChat}`{(Global.Vars.Cfg.remnaAlertTelegramTopic == 0 ? "" : $", тема {Global.Vars.Cfg.remnaAlertTelegramTopic}")}"
            : !Global.Vars.Cfg.remnaEnabled ? "выключен, модуль отключён (System:RemnaEnabled)" : "выключен, задай Remna:Servers, Remna:AlertTelegramChat и Telegram:Token", false));

        return EmbedHandler.Build(new EmbedSpec
        {
            AuthorName = "Диагностика Remnawave",
            Description = problems == 0 ? "✅ проблем нет" : $"⚠️ проблем: {problems}",
            Color = failed ? Color.Red : problems > 0 ? Color.Orange : Color.Green,
            Fields = fields,
            Footer = EmbedHandler.LoisFooter
        });
    }

    public static async Task<Embed> BuildTopAsync(RemnaService remna)
    {
        if (remna.Servers.Count == 0)
            return await EmbedHandler.CreateErrorEmbed(Source, "не задан ни один сервер в Remna:Servers");

        var usersTask = remna.AllUsersAsync();
        var nodesTask = remna.AllNodesAsync();
        var serverUsers = await usersTask;
        var serverNodes = await nodesTask;

        var allUsers = serverUsers
            .Where(s => s.Result.Ok && s.Result.Data is not null)
            .SelectMany(s => s.Result.Data)
            .ToList();

        var totalLifetime = allUsers.Sum(u => u.EffectiveLifetimeBytes);

        var topUsers = allUsers
            .Where(u => u.EffectiveLifetimeBytes > 0)
            .OrderByDescending(u => u.EffectiveLifetimeBytes)
            .Take(15)
            .Select((u, idx) => (IReadOnlyList<string>)
            [
                (idx + 1).ToString(),
                Utils.Text.Truncate(Utils.Text.StripEmoji(u.Username ?? "-"), 20),
                Utils.Text.Bytes(u.EffectiveLifetimeBytes)
            ])
            .ToList();

        var allNodes = serverNodes.Refs();
        var topNodes = allNodes
            .OrderByDescending(n => n.Node.EffectiveTrafficBytes)
            .Take(10)
            .Select((n, idx) => (IReadOnlyList<string>)
            [
                (idx + 1).ToString(),
                Utils.Text.Truncate(Utils.Text.StripEmoji(n.Node.Name ?? "-"), 20),
                Utils.Text.Bytes(n.Node.EffectiveTrafficBytes)
            ])
            .ToList();

        var header = new List<string>
        {
            $"👥 юзеров: {allUsers.Count}, 📶 всего трафика: {Utils.Text.Bytes(totalLifetime)}"
        };
        header.AddRange(serverUsers.Where(s => !s.Result.Ok).Select(s => $"❌ {s.Server.Name}: {s.Result.Error}"));

        var fields = new List<EmbedFieldSpec>
        {
            new("🏆 Топ юзеров", Utils.Text.CodeTable(
                topUsers.Count == 0 ? [] : new[] { (IReadOnlyList<string>)["#", "юзер", "трафик"] }.Concat(topUsers),
                "данных по трафику пока нет"), false),
            new("🖥️ Топ нод", Utils.Text.CodeTable(
                topNodes.Count == 0 ? [] : new[] { (IReadOnlyList<string>)["#", "нода", "трафик"] }.Concat(topNodes),
                "нод нет"), false)
        };

        return EmbedHandler.Build(new EmbedSpec
        {
            AuthorName = "Топ использования Remnawave",
            Description = string.Join("\n", header),
            Color = Color.Teal,
            Fields = fields,
            Footer = EmbedHandler.LoisFooter
        });
    }

    public static string Disk(RemnaAgentDisk disk)
        => disk is { Total: > 0 }
            ? $"💾 {Utils.Text.Bytes(disk.Used)}/{Utils.Text.Bytes(disk.Total)} ({disk.Used / disk.Total * 100:0}%)"
            : "💾 нет данных";

    private static string AgentSubTag(RemnaAgentHealth data) =>
        data.Subs is { Count: > 0 } ? $" [{string.Join(", ", data.Subs)}]"
        : data.Music ? "m"
        : "";

    private static bool RemnaSubEnabled(RemnaAgentHealth data) =>
        data.Subs is not { Count: > 0 } || data.Subs.Contains("remna", StringComparer.OrdinalIgnoreCase);

    private static string AgentLine(RemnaNodeRef item, RemnaResult<RemnaAgentHealth> health, long ms)
        => health.Ok
            ? $"✅ {item.Node.DisplayName}: v{health.Data.Version}{AgentSubTag(health.Data)}, {ms} мс, {Disk(health.Data.Disk)}"
            : $"{(health.Error.StartsWith("неверный") || health.Error.Contains("подпись", StringComparison.OrdinalIgnoreCase) ? "⚠️" : "❌")} {item.Node.DisplayName}: {health.Error}";

    public static async Task<(Embed Embed, List<RemnaNodeRef> Nodes)> BuildAgentsAsync(RemnaService remna)
    {
        if (!RemnaService.AgentConfigured)
            return (await EmbedHandler.CreateErrorEmbed(RemnaWatchService.AgentName, "не задан Ragent:Token"), []);

        var nodes = (await remna.AllNodesAsync()).Refs().Where(n => n.Node.IsConnected && !n.Node.IsDisabled).ToList();
        var agents = await Task.WhenAll(nodes.Select(async n =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var health = await remna.AgentHealthAsync(n.Node);
            return (Node: n, Health: health, Ms: sw.ElapsedMilliseconds);
        }));

        return (EmbedHandler.Build(new EmbedSpec
        {
            AuthorName = $"🛰 {RemnaWatchService.AgentName} ({agents.Count(a => a.Health.Ok)}/{agents.Length})",
            Description = agents.Length == 0 ? "нет нод на связи" : string.Join("\n", agents.Select(a => AgentLine(a.Node, a.Health, a.Ms))),
            Color = agents.All(a => a.Health.Ok) ? Color.Teal : Color.Orange,
            Footer = EmbedHandler.LoisFooter
        }), nodes);
    }

    public static Action<ComponentBuilder, int> BuildAgentControls(RemnaService remna, List<RemnaNodeRef> nodes) => (builder, _) =>
    {
        if (nodes.Count > 0)
            builder.WithSelectMenu(new SelectMenuBuilder()
                .WithCustomId("remna_agent")
                .WithPlaceholder("🛰 Выбрать ноду")
                .WithOptions(nodes.Take(25).Select(item => new SelectMenuOptionBuilder()
                    .WithLabel(Utils.Text.Truncate(item.Node.DisplayName, 100))
                    .WithValue(item.Key)
                    .WithDescription(Utils.Text.Truncate(remna.Multi ? $"{item.Server.Name} / {item.Node.Address}" : item.Node.Address, 100)))
                    .ToList()), row: 0);

        builder.WithButton("Обновить", "remna_agents_refresh", ButtonStyle.Primary, row: 1);
        builder.WithButton("🛡️ ТСПУ", "remna_tspu", ButtonStyle.Secondary, row: 1);
    };

    public static (Embed Embed, MessageComponent Components) BuildAgentCard(RemnaServer server, RemnaNode node, RemnaResult<RemnaAgentHealth> health, bool owner)
    {
        var id = $"{server.Index}:{node.Uuid}";
        var lines = new List<string> { $"`{node.Address}:{Global.Vars.Cfg.ragentPort}`" };
        if (health.Ok)
        {
            lines.Add($"✅ v{health.Data.Version}{AgentSubTag(health.Data)}, доменов для скана: {health.Data.Domains}");
            lines.Add(Disk(health.Data.Disk));
            if (health.Data.Clean is { Ok: true, At: > 0 } clean)
                lines.Add($"🧹 очистка {Utils.Time.FormatAge(DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(clean.At))} назад, освобождено {Utils.Text.Bytes(clean.Freed)}");
        }
        else
            lines.Add($"❌ {health.Error}");
        lines.Add(node.Snis is { Count: > 0 } snis ? $"🎭 SNI: {string.Join(", ", snis.Take(3))}" : "🎭 SNI: нет");

        var sniDisabled = !health.Ok || !RemnaSubEnabled(health.Data);
        var buttons = new ComponentBuilder()
            .WithButton("🔎 Проверить SNI", $"remna_ag:sni:{id}", ButtonStyle.Primary, disabled: sniDisabled)
            .WithButton("🛡️ ТСПУ", $"remna_ag:tspu:{id}", ButtonStyle.Secondary, disabled: sniDisabled);
        if (owner)
            buttons.WithButton("🧹 Очистить диск", $"remna_ag:clean:{id}", ButtonStyle.Danger, disabled: !health.Ok);
        buttons.WithButton("Обновить", $"remna_ag:show:{id}", ButtonStyle.Secondary);

        return (EmbedHandler.Build(new EmbedSpec
        {
            AuthorName = $"🛰 {node.DisplayName}",
            Description = string.Join("\n", lines),
            Color = health.Ok ? Color.Teal : Color.Red,
            Footer = EmbedHandler.LoisFooter
        }), buttons.Build());
    }

    public static Embed BuildScanEmbed(RemnaService remna, RemnaNodeRef target, string current, RemnaScan scan)
    {
        var best = scan.Results?.FirstOrDefault();
        var mine = scan.Current;
        var lines = new List<string>
        {
            current is null ? "🎭 текущий SNI не найден в профиле ноды"
                : mine is null ? $"🎭 текущий SNI `{current}`: агент его не проверил"
                : mine.Ok ? $"🎭 текущий SNI `{current}`: ✅ {mine.Score} очк., tcp {mine.TcpMs:0.#} мс, tls {mine.TlsMs:0.#} мс"
                : $"🎭 текущий SNI `{current}`: ❌ {mine.Error}"
        };

        if (best is not null && !string.Equals(best.Domain, current, StringComparison.OrdinalIgnoreCase))
        {
            if (mine is not { Ok: true })
                lines.Add($"💡 стоит сменить на `{best.Domain}` ({best.Score} очк.)");
            else if (best.Score > mine.Score + 5)
                lines.Add($"💡 лучше текущего: `{best.Domain}` (+{best.Score - mine.Score} очк.)");
            else
                lines.Add("👌 текущий SNI в числе лучших");
        }

        lines.Add($"🔎 прошли {scan.Passed}/{scan.Total} доменов за {scan.ElapsedMs / 1000.0:0.#}с, {RemnaWatchService.AgentName} v{scan.Version}");

        return EmbedHandler.Build(new EmbedSpec
        {
            AuthorName = $"Скан SNI: {target.Node.DisplayName}{(remna.Multi ? $" / {target.Server.Name}" : "")}",
            Description = string.Join("\n", lines),
            Color = mine is { Ok: true } ? Color.Green : Color.Orange,
            Fields =
            [
                new EmbedFieldSpec("🏆 Лучшие кандидаты", Utils.Text.CodeTable(
                    new[] { (IReadOnlyList<string>)["домен", "очки", "tcp", "tls", "серт"] }
                        .Concat((scan.Results ?? []).Select(r => (IReadOnlyList<string>)
                            [r.Domain, r.Score.ToString(), $"{r.TcpMs:0.#}", $"{r.TlsMs:0.#}", $"{r.CertDays}д"])),
                    "ни один домен не прошёл проверку"), false)
            ],
            Footer = EmbedHandler.LoisFooter
        });
    }

    public static (Embed Embed, MessageComponent Components) BuildNodeCard(RemnaService remna, RemnaServer server, RemnaNode node, RemnaMaintenance maintenance, bool owner)
    {
        var id = $"{server.Index}:{node.Uuid}";
        var buttons = new ComponentBuilder()
            .WithButton("Рестарт", $"remna_act:restart:{id}", ButtonStyle.Secondary);

        if (maintenance is not null)
        {
            if (owner)
                buttons.WithButton("✅ Работы завершены", $"remna_act:mtend:{id}", ButtonStyle.Success);
        }
        else
        {
            buttons.WithButton(node.IsDisabled ? "Включить" : "Выключить",
                $"remna_act:{(node.IsDisabled ? "enable" : "disable")}:{id}",
                node.IsDisabled ? ButtonStyle.Success : ButtonStyle.Danger);
            if (owner)
                buttons.WithButton("🛠 Тех. работы", $"remna_mt:{id}", ButtonStyle.Secondary);
        }

        buttons.WithButton("Обновить", $"remna_act:show:{id}", ButtonStyle.Primary);

        return (
            EmbedHandler.Build(new EmbedSpec
            {
                AuthorName = Title(remna, new RemnaNodeRef(server, node), maintenance),
                Description = Describe(node, maintenance),
                Color = maintenance is not null ? Color.Orange : node.IsDisabled ? Color.LightGrey : node.IsConnected ? Color.Green : Color.Red,
                Footer = EmbedHandler.LoisFooter
            }),
            buttons.Build());
    }

    public static Embed BuildTspuAllEmbed(RemnaService remna, List<RemnaNodeTspuScan> results)
    {
        var verdicts = results.Select(WorstVerdict).ToList();
        var blockedCount = verdicts.Count(v => v == "blocked");
        var warnCount = verdicts.Count(v => v == "warning");
        var errorCount = verdicts.Count(v => v == "error");
        var cleanCount = verdicts.Count(v => v == "clean");

        var lines = new List<string>
        {
            $"Проверено нод: {results.Count} (🔴 {blockedCount}, ⚠️ {warnCount}, 🟢 {cleanCount}{(errorCount > 0 ? $", ❌ {errorCount}" : "")})",
            ""
        };

        foreach (var scan in results)
        {
            var title = $"{scan.Node.Node.DisplayName}{(remna.Multi ? $" / {scan.Node.Server.Name}" : "")}";
            if (!scan.Result.Ok || scan.Result.Data?.Main is null)
            {
                lines.Add($"❌ **{title}** (`{scan.Node.Node.Address}`) - {scan.Result.Error ?? "ошибка"}");
                continue;
            }

            var data = scan.Result.Data;
            var icon = VerdictIcon(WorstVerdict(scan));
            var summary = data.Main.Ok ? (data.Main.Summary ?? "чисто") : (data.Main.Error ?? "ошибка");

            var badSnis = (data.Snis ?? [])
                .Where(s => s.Verdict is "blocked" or "warning")
                .Select(s => $"SNI `{s.Target}`: {s.Summary}")
                .ToList();

            var extra = badSnis.Count > 0 ? $"; {string.Join("; ", badSnis)}" : "";
            lines.Add($"{icon} **{title}** (`{scan.Node.Node.Address}`) - {summary}{extra}");
        }

        if (results.Count == 0)
            lines.Add("активных нод для проверки нет");

        return EmbedHandler.Build(new EmbedSpec
        {
            AuthorName = "🛡️ Проверка ТСПУ (Cheburcheck via R-AGENT)",
            Description = Utils.Text.FitUnicode(string.Join("\n", lines), 3900),
            Color = blockedCount > 0 ? Color.Red : (warnCount > 0 || errorCount > 0) ? Color.Orange : Color.Green,
            Footer = EmbedHandler.LoisFooter
        });
    }

    public static Embed BuildTspuTargetEmbed(string title, RemnaTspuResponse response)
    {
        var main = response?.Main;
        if (main is null || !main.Ok || main.Data is null)
        {
            return EmbedHandler.Build(new EmbedSpec
            {
                AuthorName = $"🛡️ ТСПУ: {title}",
                Description = $"❌ не удалось проверить `{main?.Target ?? title}`: {main?.Error ?? "пустой ответ"}",
                Color = Color.Red,
                Footer = EmbedHandler.LoisFooter
            });
        }

        var data = main.Data;
        var pageUrl = string.IsNullOrWhiteSpace(main.Url)
            ? $"https://cheburcheck.ru/?target={Uri.EscapeDataString(main.Target ?? title)}"
            : main.Url;

        var lines = new List<string>
        {
            $"Статус: {VerdictLabel(main.Verdict)} ([cheburcheck.ru]({pageUrl}))",
            $"Цель: `{data.Target ?? main.Target}` ({data.TargetType ?? "?"})"
        };

        if (!string.IsNullOrWhiteSpace(data.RknDomain))
            lines.Add($"РКН домен: `{data.RknDomain}`");

        if (data.BlockedSubnets is { Count: > 0 })
            lines.Add($"Заблокированные подсети: {string.Join(", ", data.BlockedSubnets.Select(s => $"`{s}`"))}");

        if (data.CdnProviders is { Count: > 0 })
        {
            var cdns = data.CdnProviders.Select(kv =>
                $"{kv.Key} ({string.Join(", ", (kv.Value ?? []).Select(e => e.Cidr).Where(c => !string.IsNullOrWhiteSpace(c)).Take(2))})");
            lines.Add($"CDN/сети риска: {string.Join(", ", cdns)}");
        }

        var netParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(data.Geo?.Asn))
            netParts.Add(data.Geo.Asn);
        if (!string.IsNullOrWhiteSpace(data.Geo?.Organisation))
            netParts.Add(data.Geo.Organisation);
        if (!string.IsNullOrWhiteSpace(data.Geo?.Location) && data.Geo.Location != "-")
            netParts.Add(data.Geo.Location);
        if (netParts.Count > 0)
            lines.Add($"Сеть: {string.Join(", ", netParts)}");

        if (data.Ips is { Count: > 0 } && (data.Ips.Count > 1 || !string.Equals(data.Ips[0], data.Target, StringComparison.OrdinalIgnoreCase)))
            lines.Add($"IP: {string.Join(", ", data.Ips.Take(5).Select(ip => $"`{ip}`"))}{(data.Ips.Count > 5 ? $" +{data.Ips.Count - 5}" : "")}");

        if (data.ReverseLookup is { Count: > 0 })
            lines.Add($"rDNS: `{string.Join("`, `", data.ReverseLookup.Take(3))}`");

        var complaints = data.Complaints ?? [];
        var total14 = complaints.Sum(c => Math.Max(0, c.Count));
        var recent3 = complaints.OrderByDescending(c => c.Date, StringComparer.Ordinal).Take(3).Sum(c => Math.Max(0, c.Count));
        lines.Add($"Жалобы: `{total14}` за 14 дн. (`{recent3}` за 3 дн.)");

        if (main.Probe is { } probe)
        {
            if (!string.IsNullOrWhiteSpace(probe.Error))
            {
                lines.Add($"Живые зонды: ⚠️ {probe.Error}");
            }
            else if (probe.Total > 0)
            {
                lines.Add($"Живые зонды: OK `{probe.Ok}/{probe.Total}`, ТСПУ `{probe.TspuBlocked}`, блок `{probe.Blocked}`, неясно `{probe.Uncertain}`");
                if (probe.Highlights is { Count: > 0 })
                    lines.Add(string.Join(", ", probe.Highlights));
            }
        }

        if (!string.IsNullOrWhiteSpace(response.Host) || !string.IsNullOrWhiteSpace(response.Version))
            lines.Add($"Узел: `{response.Host ?? "?"}`, {RemnaWatchService.AgentName} v{response.Version ?? "?"}");

        var fields = new List<EmbedFieldSpec>();
        if (response.Snis is { Count: > 0 })
        {
            var sniLines = response.Snis.Select(s => $"{VerdictIcon(s.Verdict)} `{s.Target}` - {s.Summary ?? s.Error ?? "?"}");
            fields.Add(new EmbedFieldSpec("🎭 SNI ноды", string.Join("\n", sniLines), false));
        }

        var hasSniIssue = response.Snis?.Any(s => s.Verdict == "blocked") == true;
        var hasSniWarn = response.Snis?.Any(s => s.Verdict is "warning" or "error") == true;

        var color = main.Verdict == "blocked" || hasSniIssue ? Color.Red
            : main.Verdict == "warning" || hasSniWarn ? Color.Orange
            : Color.Green;

        return EmbedHandler.Build(new EmbedSpec
        {
            AuthorName = $"🛡️ ТСПУ: {title}",
            Description = Utils.Text.FitUnicode(string.Join("\n", lines), 3900),
            Color = color,
            Fields = fields,
            Footer = EmbedHandler.LoisFooter
        });
    }

    private static string WorstVerdict(RemnaNodeTspuScan scan)
    {
        if (!scan.Result.Ok || scan.Result.Data?.Main is null)
            return "error";

        var main = scan.Result.Data.Main;
        if (!main.Ok)
            return "error";

        var worst = main.Verdict ?? "clean";
        if (worst == "blocked")
            return "blocked";

        foreach (var sni in scan.Result.Data.Snis ?? [])
        {
            if (sni.Verdict == "blocked")
                return "blocked";
            if (sni.Verdict == "warning" && worst is "clean" or "error")
                worst = "warning";
        }

        return worst;
    }

    private static string VerdictIcon(string verdict) => verdict switch
    {
        "blocked" => "🔴",
        "warning" => "⚠️",
        "clean" => "🟢",
        _ => "❌"
    };

    private static string VerdictLabel(string verdict) => verdict switch
    {
        "blocked" => "🔴 Заблокирован (ТСПУ/РКН)",
        "warning" => "⚠️ Есть риски (CDN или жалобы)",
        "clean" => "🟢 Чисто",
        _ => "❌ Ошибка"
    };
}
