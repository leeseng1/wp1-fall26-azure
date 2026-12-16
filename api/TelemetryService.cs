public enum IngestStatus { Accepted, Rejected, StorageFailed }

public record IngestResult(IngestStatus Status, SensorReading? Reading, IReadOnlyList<string> Errors);

public enum ChangeStatus { Done, Invalid, NotFound, StorageFailed }

public record ChangeResult(ChangeStatus Status, int Rows, IReadOnlyList<string> Errors);

// Validates a packet, stores it, and logs what happened at the right severity.
public class TelemetryService
{
    private readonly ITelemetryStore _store;
    private readonly ILogger<TelemetryService> _logger;
    private readonly TimeProvider _clock;
    private long _accepted;
    private long _rejected;

    public TelemetryService(ITelemetryStore store, ILogger<TelemetryService> logger, TimeProvider clock)
    {
        _store = store;
        _logger = logger;
        _clock = clock;
    }

    public long Accepted => Interlocked.Read(ref _accepted);
    public long Rejected => Interlocked.Read(ref _rejected);

    // Validates a packet, stores it, and logs what happened at the right severity.
    public async Task<IngestResult> IngestAsync(SensorReadingDto? dto, CancellationToken ct = default)
    {
        var parsed = TelemetryParser.Parse(dto, _clock.GetUtcNow());
        if (!parsed.IsValid)
        {
            var rejected = Interlocked.Increment(ref _rejected);
            _logger.LogWarning("Rejected telemetry packet from {DeviceId}: {Errors} (rejected so far: {RejectedTotal})",
                dto?.DeviceId ?? "unknown", string.Join(" ", parsed.Errors), rejected);
            return new IngestResult(IngestStatus.Rejected, null, parsed.Errors);
        }

        var reading = parsed.Reading!;
        using var scope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["DeviceId"] = reading.DeviceId,
            ["Zone"] = reading.Zone
        });

        try
        {
            await _store.SaveAsync(reading, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to persist telemetry payload for Device {DeviceId}", reading.DeviceId);
            return new IngestResult(IngestStatus.StorageFailed, reading, Array.Empty<string>());
        }

        var accepted = Interlocked.Increment(ref _accepted);
        _logger.LogInformation(
            "Processing packet from Sensor {DeviceId} at {Timestamp}: {TemperatureCelsius} C, level {Level} (accepted so far: {AcceptedTotal})",
            reading.DeviceId, reading.Timestamp, reading.TemperatureCelsius, reading.Level, accepted);

        if (reading.Level != AlertLevel.Normal)
            _logger.LogWarning("Thermal threshold exceeded for {DeviceId}: {TemperatureCelsius} C ({Level})",
                reading.DeviceId, reading.TemperatureCelsius, reading.Level);

        return new IngestResult(IngestStatus.Accepted, reading, Array.Empty<string>());
    }

    // Updates the zone for all readings from a device, returning how many rows were updated.
    public async Task<ChangeResult> UpdateZoneAsync(string deviceId, string? zone, CancellationToken ct = default)
    {
        var errors = new[] { TelemetryParser.DeviceIdError(deviceId), TelemetryParser.ZoneError(zone) }
            .Where(e => e is not null).Select(e => e!).ToList();
        if (errors.Count > 0)
        {
            _logger.LogWarning("Rejected zone update for {DeviceId}: {Errors}", deviceId, string.Join(" ", errors));
            return new ChangeResult(ChangeStatus.Invalid, 0, errors);
        }

        try
        {
            var rows = await _store.UpdateZoneAsync(deviceId, zone!.Trim(), ct);
            if (rows == 0) return new ChangeResult(ChangeStatus.NotFound, 0, Array.Empty<string>());
            _logger.LogInformation("Updated zone for {DeviceId} to {Zone} on {Rows} readings", deviceId, zone.Trim(), rows);
            return new ChangeResult(ChangeStatus.Done, rows, Array.Empty<string>());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to update zone for Device {DeviceId}", deviceId);
            return new ChangeResult(ChangeStatus.StorageFailed, 0, Array.Empty<string>());
        }
    }

    // Deletes all readings from a device, returning how many rows were deleted.
    public async Task<ChangeResult> DeleteDeviceAsync(string deviceId, CancellationToken ct = default)
    {
        var error = TelemetryParser.DeviceIdError(deviceId);
        if (error is not null)
        {
            _logger.LogWarning("Rejected delete for {DeviceId}: {Error}", deviceId, error);
            return new ChangeResult(ChangeStatus.Invalid, 0, new[] { error });
        }

        try
        {
            var rows = await _store.DeleteDeviceAsync(deviceId, ct);
            if (rows == 0) return new ChangeResult(ChangeStatus.NotFound, 0, Array.Empty<string>());
            _logger.LogInformation("Deleted {Rows} readings for {DeviceId}", rows, deviceId);
            return new ChangeResult(ChangeStatus.Done, rows, Array.Empty<string>());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to delete Device {DeviceId}", deviceId);
            return new ChangeResult(ChangeStatus.StorageFailed, 0, Array.Empty<string>());
        }
    }
}
