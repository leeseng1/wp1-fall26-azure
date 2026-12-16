using Npgsql;

public interface ITelemetryStore
{
    Task SaveAsync(SensorReading reading, CancellationToken ct = default);
    Task<IReadOnlyList<SensorReading>> GetLatestPerDeviceAsync(CancellationToken ct = default);
    Task<IReadOnlyList<SensorReading>> GetHistoryAsync(string deviceId, int limit, CancellationToken ct = default);
    Task<IReadOnlyList<SensorReading>> GetAlertsAsync(int limit, CancellationToken ct = default);

    // Update and delete, returning how many readings were changed.
    Task<int> UpdateZoneAsync(string deviceId, string zone, CancellationToken ct = default);
    Task<int> DeleteDeviceAsync(string deviceId, CancellationToken ct = default);
}

// Used by the tests and when no database is configured. Data is lost on restart.
public class InMemoryTelemetryStore : ITelemetryStore
{
    private readonly List<SensorReading> _readings = new();
    private readonly object _lock = new();

    public Task SaveAsync(SensorReading reading, CancellationToken ct = default)
    {
        lock (_lock) _readings.Add(reading);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SensorReading>> GetLatestPerDeviceAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            IReadOnlyList<SensorReading> latest = _readings
                .GroupBy(r => r.DeviceId)
                .Select(g => g.OrderByDescending(r => r.Timestamp).First())
                .OrderBy(r => r.DeviceId)
                .ToList();
            return Task.FromResult(latest);
        }
    }

    public Task<IReadOnlyList<SensorReading>> GetHistoryAsync(string deviceId, int limit, CancellationToken ct = default)
    {
        lock (_lock)
        {
            IReadOnlyList<SensorReading> history = _readings
                .Where(r => r.DeviceId == deviceId)
                .OrderByDescending(r => r.Timestamp)
                .Take(limit)
                .ToList();
            return Task.FromResult(history);
        }
    }

    public Task<IReadOnlyList<SensorReading>> GetAlertsAsync(int limit, CancellationToken ct = default)
    {
        lock (_lock)
        {
            IReadOnlyList<SensorReading> alerts = _readings
                .Where(r => r.Level != AlertLevel.Normal)
                .OrderByDescending(r => r.Timestamp)
                .Take(limit)
                .ToList();
            return Task.FromResult(alerts);
        }
    }

    public Task<int> UpdateZoneAsync(string deviceId, string zone, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var changed = 0;
            for (var i = 0; i < _readings.Count; i++)
            {
                if (_readings[i].DeviceId != deviceId) continue;
                _readings[i] = _readings[i] with { Zone = zone };
                changed++;
            }
            return Task.FromResult(changed);
        }
    }

    public Task<int> DeleteDeviceAsync(string deviceId, CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult(_readings.RemoveAll(r => r.DeviceId == deviceId));
    }
}

// PostgreSQL storage. Schema and indexes are in init-schema.sql:
//   telemetry_readings(id PK, device_id, zone, temperature_c, humidity_pct, reading_time, level)
//   idx_readings_device_time  (device_id, reading_time DESC)        history and latest-per-device
//   idx_readings_alerts       (reading_time DESC) WHERE level <> 'Normal'   alert list
// Every value reaches the database as a parameter, never concatenated into the SQL text.
public class PostgresTelemetryStore : ITelemetryStore
{
    private const string Columns = "device_id, zone, temperature_c, humidity_pct, reading_time, level";
    private readonly NpgsqlDataSource _db;

    public PostgresTelemetryStore(NpgsqlDataSource db) => _db = db;

    public async Task SaveAsync(SensorReading r, CancellationToken ct = default)
    {
        await using var cmd = _db.CreateCommand(
            "INSERT INTO telemetry_readings (" + Columns + ") " +
            "VALUES (@device, @zone, @temp, @humidity, @time, @level)");
        cmd.Parameters.AddWithValue("device", r.DeviceId);
        cmd.Parameters.AddWithValue("zone", r.Zone);
        cmd.Parameters.AddWithValue("temp", r.TemperatureCelsius);
        cmd.Parameters.AddWithValue("humidity", (object?)r.HumidityPercent ?? DBNull.Value);
        cmd.Parameters.AddWithValue("time", r.Timestamp);
        cmd.Parameters.AddWithValue("level", r.Level.ToString());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public Task<IReadOnlyList<SensorReading>> GetLatestPerDeviceAsync(CancellationToken ct = default) =>
        ReadAsync("SELECT DISTINCT ON (device_id) " + Columns +
                  " FROM telemetry_readings ORDER BY device_id, reading_time DESC", ct);

    public Task<IReadOnlyList<SensorReading>> GetHistoryAsync(string deviceId, int limit, CancellationToken ct = default) =>
        ReadAsync("SELECT " + Columns + " FROM telemetry_readings WHERE device_id = @device " +
                  "ORDER BY reading_time DESC LIMIT @limit", ct,
                  ("device", deviceId), ("limit", limit));

    public Task<IReadOnlyList<SensorReading>> GetAlertsAsync(int limit, CancellationToken ct = default) =>
        ReadAsync("SELECT " + Columns + " FROM telemetry_readings WHERE level <> 'Normal' " +
                  "ORDER BY reading_time DESC LIMIT @limit", ct, ("limit", limit));

    public async Task<int> UpdateZoneAsync(string deviceId, string zone, CancellationToken ct = default)
    {
        await using var cmd = _db.CreateCommand("UPDATE telemetry_readings SET zone = @zone WHERE device_id = @device");
        cmd.Parameters.AddWithValue("zone", zone);
        cmd.Parameters.AddWithValue("device", deviceId);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> DeleteDeviceAsync(string deviceId, CancellationToken ct = default)
    {
        await using var cmd = _db.CreateCommand("DELETE FROM telemetry_readings WHERE device_id = @device");
        cmd.Parameters.AddWithValue("device", deviceId);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<IReadOnlyList<SensorReading>> ReadAsync(
        string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var cmd = _db.CreateCommand(sql);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);

        var results = new List<SensorReading>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(new SensorReading(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetDouble(2),
                reader.IsDBNull(3) ? null : reader.GetDouble(3),
                reader.GetFieldValue<DateTimeOffset>(4),
                Enum.TryParse<AlertLevel>(reader.GetString(5), out var level) ? level : AlertLevel.Normal));
        }
        return results;
    }
}

public static class TelemetryStoreFactory
{
    public static ITelemetryStore Create(NpgsqlDataSource? dataSource, ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("TelemetryStore");
        if (dataSource is not null)
        {
            logger.LogInformation("Telemetry storage: PostgreSQL table {Table}", "telemetry_readings");
            return new PostgresTelemetryStore(dataSource);
        }

        logger.LogWarning("No database configured. Using in-memory telemetry storage; data is lost on restart.");
        return new InMemoryTelemetryStore();
    }
}
