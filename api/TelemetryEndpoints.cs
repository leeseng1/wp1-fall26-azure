public record ZoneUpdateDto(string? Zone);


// Contains the endpoints for ingesting and querying telemetry data.
public static class TelemetryEndpoints
{
    // Registers the telemetry endpoints on the provided WebApplication.
    public static void MapTelemetryEndpoints(this WebApplication app)
    {
        // Ingest one packet.
        app.MapPost("/api/telemetry", async (SensorReadingDto? dto, TelemetryService service, CancellationToken ct) =>
            ToResult(await service.IngestAsync(dto, ct)));

        // Generate mock packets so the dashboard has a live stream.
        app.MapPost("/api/telemetry/simulate", async (int? count, TelemetryService service, TimeProvider clock, CancellationToken ct) =>
        {
            // Generate a number of packets between 1 and 50, ingest them, and return how many were accepted.
            var n = Math.Clamp(count ?? 6, 1, 50);
            var packets = TelemetrySimulator.Generate(Random.Shared, clock.GetUtcNow(), n);
            var accepted = 0;
            foreach (var packet in packets)
                if ((await service.IngestAsync(packet, ct)).Status == IngestStatus.Accepted) accepted++;
            return Results.Ok(new { requested = n, accepted });
        });

        // Returns the latest reading for each device, ordered by deviceId.
        app.MapGet("/api/telemetry/latest", (ITelemetryStore store, ILogger<Program> logger, CancellationToken ct) =>
            Safe(logger, "read latest readings", async () => Results.Ok(await store.GetLatestPerDeviceAsync(ct))));

        app.MapGet("/api/telemetry/history/{deviceId}", (string deviceId, int? limit, ITelemetryStore store, ILogger<Program> logger, CancellationToken ct) =>
            Safe(logger, "read device history", async () =>
            {
                var error = TelemetryParser.DeviceIdError(deviceId);
                if (error is not null) return Results.BadRequest(new { errors = new[] { error } });
                return Results.Ok(await store.GetHistoryAsync(deviceId, Math.Clamp(limit ?? 50, 1, 500), ct));
            }));

        app.MapGet("/api/telemetry/alerts", (int? limit, ITelemetryStore store, ILogger<Program> logger, CancellationToken ct) =>
            Safe(logger, "read alerts", async () => Results.Ok(await store.GetAlertsAsync(Math.Clamp(limit ?? 20, 1, 200), ct))));

        // Update: rename the zone on all of a device's readings.
        app.MapPut("/api/telemetry/devices/{deviceId}/zone", async (string deviceId, ZoneUpdateDto? body, TelemetryService service, CancellationToken ct) =>
            ToResult(await service.UpdateZoneAsync(deviceId, body?.Zone, ct), rows => Results.Ok(new { deviceId, updated = rows })));

        // Delete: remove a device and all of its readings.
        app.MapDelete("/api/telemetry/devices/{deviceId}", async (string deviceId, TelemetryService service, CancellationToken ct) =>
            ToResult(await service.DeleteDeviceAsync(deviceId, ct), _ => Results.NoContent()));

        app.MapGet("/api/telemetry/stats", (TelemetryService service) =>
            Results.Ok(new { accepted = service.Accepted, rejected = service.Rejected }));
    }

    // Converts an IngestResult into an IResult for the HTTP response.
    private static IResult ToResult(IngestResult result) => result.Status switch
    {
        IngestStatus.Accepted => Results.Created($"/api/telemetry/history/{result.Reading!.DeviceId}", result.Reading),
        IngestStatus.Rejected => Results.BadRequest(new { errors = result.Errors }),
        _ => Results.Problem(
            title: "Telemetry storage unavailable",
            detail: "The reading could not be saved. Try again shortly.",
            statusCode: StatusCodes.Status503ServiceUnavailable)
    };

    // Converts a ChangeResult into an IResult for the HTTP response, using the provided success function to produce the result when the change was successful.
    private static IResult ToResult(ChangeResult result, Func<int, IResult> success) => result.Status switch
    {
        ChangeStatus.Done => success(result.Rows),
        ChangeStatus.Invalid => Results.BadRequest(new { errors = result.Errors }),
        ChangeStatus.NotFound => Results.NotFound(new { error = "No readings found for that device." }),
        _ => Results.Problem(
            title: "Telemetry storage unavailable",
            detail: "The change could not be saved. Try again shortly.",
            statusCode: StatusCodes.Status503ServiceUnavailable)
    };

    // Wraps an async action in a try/catch that logs exceptions and returns a 503 Service Unavailable result.
    private static async Task<IResult> Safe(ILogger logger, string operation, Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to {Operation}", operation);
            return Results.Problem(
                title: "Telemetry storage unavailable",
                detail: "The request could not be completed. Try again shortly.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
