using sblngavnav6.Common;
using sblngavnav6.Services;
using System.Text.Json;

namespace sblngavnav6.Remna;

public sealed class RemnaStore : IDisposable
{
    public static readonly TimeSpan HistoryWindow = TimeSpan.FromHours(24);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path;
    private RemnaState _state;

    public RemnaStore() : this(Path.Combine(Utils.DataDir, "remna.json"))
    {
    }

    internal RemnaStore(string path)
    {
        _path = path;
    }

    public void Dispose() => _gate.Dispose();

    public async Task<RemnaMaintenance> MaintenanceAsync(RemnaServer server, string uuid)
        => await ReadAsync(state => state.Maintenance.FirstOrDefault(m => m.Server == server.Url && m.Uuid == uuid));

    public Task<List<RemnaMaintenance>> AllMaintenanceAsync()
        => ReadAsync(state => state.Maintenance.ToList());

    public Task<List<RemnaIncident>> IncidentsAsync()
        => ReadAsync(state => state.Incidents
            .Where(i => i.End is null || i.End > DateTimeOffset.UtcNow - HistoryWindow)
            .OrderByDescending(i => i.Start)
            .ToList());

    public Task StartMaintenanceAsync(RemnaMaintenance entry) => WriteAsync(state =>
    {
        state.Maintenance.RemoveAll(m => m.Server == entry.Server && m.Uuid == entry.Uuid);
        state.Maintenance.Add(entry);
        return true;
    });

    public async Task<RemnaMaintenance> EndMaintenanceAsync(RemnaServer server, string uuid)
    {
        RemnaMaintenance removed = null;
        await WriteAsync(state =>
        {
            removed = state.Maintenance.FirstOrDefault(m => m.Server == server.Url && m.Uuid == uuid);
            return removed is not null && state.Maintenance.Remove(removed);
        });
        return removed;
    }

    public Task OpenIncidentAsync(RemnaIncident incident) => WriteAsync(state =>
    {
        if (state.Incidents.Any(i => i.Server == incident.Server && i.Uuid == incident.Uuid && i.End is null))
            return false;
        state.Incidents.Add(incident);
        return true;
    });

    public async Task<RemnaIncident> CloseIncidentAsync(RemnaServer server, string uuid, DateTimeOffset end)
    {
        RemnaIncident closed = null;
        await WriteAsync(state =>
        {
            closed = state.Incidents.FirstOrDefault(i => i.Server == server.Url && i.Uuid == uuid && i.End is null);
            if (closed is null)
                return false;
            closed.End = end;
            return true;
        });
        return closed;
    }

    public async Task<List<RemnaIncident>> CloseIncidentsAsync(RemnaServer server, Func<RemnaIncident, bool> match, DateTimeOffset end)
    {
        List<RemnaIncident> closed = [];
        await WriteAsync(state =>
        {
            closed = state.Incidents.Where(i => i.Server == server.Url && i.End is null && match(i)).ToList();
            foreach (var incident in closed)
                incident.End = end;
            return closed.Count > 0;
        });
        return closed;
    }

    public async Task<bool> MarkCertWarningAsync(string key, DateTimeOffset notAfter, int days)
    {
        var due = false;
        await WriteAsync(state =>
        {
            state.CertAlerts ??= [];
            due = !state.CertAlerts.TryGetValue(key, out var known) || known.NotAfter != notAfter || days < known.Days;
            if (due)
                state.CertAlerts[key] = new RemnaCertWarning { NotAfter = notAfter, Days = days };
            return due;
        });
        return due;
    }

    public Task<bool> HasOpenIncidentAsync(RemnaServer server, string uuid)
        => ReadAsync(state => state.Incidents.Any(i => i.Server == server.Url && i.Uuid == uuid && i.End is null));

    public async Task<string> TrackXrayVersionAsync(string key, string version)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(version))
            return null;

        string changedFrom = null;
        await WriteAsync(state =>
        {
            state.XrayVersions ??= [];
            if (!state.XrayVersions.TryGetValue(key, out var previous))
            {
                state.XrayVersions[key] = version;
                return true;
            }

            if (string.Equals(previous, version, StringComparison.OrdinalIgnoreCase))
                return false;

            changedFrom = previous;
            state.XrayVersions[key] = version;
            return true;
        });

        return changedFrom;
    }

    public async Task<bool> MarkDiskAlertAsync(string key, DateTimeOffset now, TimeSpan cooldown)
    {
        var due = false;
        await WriteAsync(state =>
        {
            state.DiskAlerts ??= [];
            due = !state.DiskAlerts.TryGetValue(key, out var last) || now - last >= cooldown;
            if (due)
                state.DiskAlerts[key] = now;
            return due;
        });
        return due;
    }

    public async Task<bool> ClearDiskAlertAsync(string key)
    {
        var removed = false;
        await WriteAsync(state =>
        {
            if (state.DiskAlerts is null || !state.DiskAlerts.Remove(key))
                return false;

            removed = true;
            return true;
        });
        return removed;
    }

    private async Task<T> ReadAsync<T>(Func<RemnaState, T> read)
    {
        await _gate.WaitAsync();
        try
        {
            return read(Load());
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WriteAsync(Func<RemnaState, bool> change)
    {
        await _gate.WaitAsync();
        try
        {
            var state = Load();
            if (!change(state))
                return;
            state.Incidents.RemoveAll(i => i.End is { } end && end < DateTimeOffset.UtcNow - HistoryWindow);
            foreach (var expired in (state.CertAlerts ?? []).Where(w => w.Value.NotAfter < DateTimeOffset.UtcNow - HistoryWindow).Select(w => w.Key).ToList())
                state.CertAlerts.Remove(expired);

            var temp = _path + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(_path));
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(state, RemnaJsonContext.Default.RemnaState));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (Utils.IsIoFailure(ex))
        {
            await LoggingService.LogErrorAsync("REMNA", $"Не удалось сохранить {_path}", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    private RemnaState Load()
    {
        if (_state is not null)
            return _state;

        try
        {
            _state = File.Exists(_path)
                ? JsonSerializer.Deserialize(File.ReadAllText(_path), RemnaJsonContext.Default.RemnaState) ?? new RemnaState()
                : new RemnaState();
        }
        catch (Exception ex) when (ex is JsonException || Utils.IsIoFailure(ex))
        {
            _ = LoggingService.LogErrorAsync("REMNA", $"Не удалось прочитать {_path}, начинаю с пустого состояния", ex);
            _state = new RemnaState();
        }

        return _state;
    }
}
