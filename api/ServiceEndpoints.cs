using System.Diagnostics;
using Npgsql;

/// <summary>
/// Represents the JSON body accepted by POST /api/services.
/// Nullable fields allow ASP.NET to bind an omitted or null property and return
/// a deliberate validation response rather than a deserialization exception.
/// </summary>
public record ServiceRecordDto(string? ServiceName, string? Environment, string? Status, string? TenantId);

/// <summary>
/// Registers and implements the service-record API endpoints.
/// </summary>
public static class ServiceEndpoints
{
    // A request is considered slow if its database operation exceeds this threshold.
    // The old Week 10 threshold is retained here as documentation for the changed requirement.
    private const int SlowMs = 500;

    // Maximum number of connection attempts, including the initial attempt.
    private const int MaxAttempts = 4;

    /// <summary>
    /// Maps GET and POST routes for service records onto the supplied web application.
    /// </summary>
    public static void MapServiceEndpoints(this WebApplication app)
    {
        // GET performs a read-only query and returns a JSON array.
        app.MapGet("/api/services", async (NpgsqlDataSource dataSource, ILogger<Program> logger) =>
        {
            try
            {
                var sw = Stopwatch.StartNew();

                // Rent a connection from the pool. If Azure or PostgreSQL is temporarily
                // unavailable, retry only the connection operation before opening.
                await using var connection = await OpenWithRetryAsync(dataSource, logger);

                // NpgsqlCommand is disposed asynchronously together with the connection.
                // The explicit column order matches the positional reader calls below.
                await using var cmd = new NpgsqlCommand(
                    "SELECT id, service_name, environment, status, created_at FROM service_records ORDER BY id",
                    connection);
                await using var reader = await cmd.ExecuteReaderAsync();

                // Anonymous objects let the endpoint define the JSON property names and
                // values without introducing a separate response model.
                var records = new List<object>();
                while (await reader.ReadAsync())
                {
                    records.Add(new
                    {
                        id = reader.GetInt32(0),
                        serviceName = reader.GetString(1),
                        environment = reader.GetString(2),
                        status = reader.GetString(3),
                        createdAt = reader.GetDateTime(4)
                    });
                }

                if (sw.ElapsedMilliseconds > SlowMs)
                    logger.LogWarning("Slow query detected on {Endpoint}: took {ElapsedMs}ms",
                        "/api/services", sw.ElapsedMilliseconds);

                return Results.Ok(records);
            }
            catch (Exception ex)
            {
                // Log the host in addition to the exception so an infrastructure failure
                // can be correlated with a specific database environment.
                logger.LogError(ex, "Database read failed against {DbHost}: {ErrorMessage}",
                    Host(dataSource), ex.Message);
                return Unavailable();
            }
        });

        // POST validates and inserts one service record, returning its generated ID.
        app.MapPost("/api/services", async (
            ServiceRecordDto dto,
            HttpContext http,
            NpgsqlDataSource dataSource,
            ILogger<Program> logger) =>
        {
            // Whitespace-only values are invalid even though the JSON fields exist.
            if (string.IsNullOrWhiteSpace(dto.ServiceName) ||
                string.IsNullOrWhiteSpace(dto.Environment) ||
                string.IsNullOrWhiteSpace(dto.Status))
            {
                logger.LogWarning("Rejected request with missing fields");
                return Results.BadRequest(new { error = "serviceName, environment and status are required." });
            }

            // Trim the name once so the stored value, log value, and success response
            // all use exactly the same normalized text.
            var name = dto.ServiceName.Trim();

            // Prefer the distributed tracing TraceId when one is present; otherwise use
            // ASP.NET's HTTP request identifier as a stable fallback correlation value.
            var traceId = Activity.Current?.TraceId.ToString() ?? http.TraceIdentifier;

            // BeginScope adds these key/value fields to every log emitted in this scope.
            // JSON console logging serializes the scope because IncludeScopes is enabled.
            using var scope = logger.BeginScope(new Dictionary<string, object>
            {
                ["TraceId"] = traceId,
                ["TenantId"] = dto.TenantId ?? "default",
                ["ServiceName"] = name
            });

            if (name != dto.ServiceName)
                logger.LogWarning("Sanitized input: trimmed whitespace from the service name");

            var sw = Stopwatch.StartNew();
            try
            {
                logger.LogDebug("Renting connection from pool for host {DbHost}", Host(dataSource));
                await using var connection = await OpenWithRetryAsync(dataSource, logger);

                // Positional parameters ($1, $2, $3) separate submitted text from SQL
                // syntax, preventing SQL injection. RETURNING id obtains the generated key
                // without requiring a second database round trip.
                await using var cmd = new NpgsqlCommand(
                    "INSERT INTO service_records (service_name, environment, status) " +
                    "VALUES ($1, $2, $3) RETURNING id", connection);
                cmd.Parameters.AddWithValue(name);
                cmd.Parameters.AddWithValue(dto.Environment);
                cmd.Parameters.AddWithValue(dto.Status);

                // ExecuteScalar is used because the statement returns exactly one value.
                var newId = (int)(await cmd.ExecuteScalarAsync())!;

                if (sw.ElapsedMilliseconds > SlowMs)
                    logger.LogWarning("Slow query detected on {Endpoint}: took {ElapsedMs}ms",
                        "/api/services", sw.ElapsedMilliseconds);

                logger.LogInformation(
                    "Successfully created service record {ServiceName} with ID {ServiceId} in {ElapsedMs}ms",
                    name, newId, sw.ElapsedMilliseconds);

                return Results.Created($"/api/services/{newId}", new { id = newId, serviceName = name });
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Database operation failed against {DbHost} for service {ServiceName}: {ErrorMessage}",
                    Host(dataSource), name, ex.Message);
                return Unavailable();
            }
        });
    }

    /// <summary>
    /// Opens a pooled database connection, retrying only transient connection failures.
    /// Retrying only this step ensures a later insert is never repeated accidentally.
    /// </summary>
    private static async Task<NpgsqlConnection> OpenWithRetryAsync(NpgsqlDataSource dataSource, ILogger logger)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await dataSource.OpenConnectionAsync();
            }
            catch (NpgsqlException ex) when (ex.IsTransient && attempt < MaxAttempts)
            {
                // Exponential backoff reduces retry pressure, while jitter distributes
                // simultaneous client retries so they do not all reach PostgreSQL together.
                var delayMs = (1 << attempt) * 100 + Random.Shared.Next(10, 101);
                logger.LogWarning("Transient database error on attempt {Attempt}. Retrying in {DelayMs}ms: {ErrorMessage}",
                    attempt, delayMs, ex.Message);
                await Task.Delay(delayMs);
            }
        }
    }

    // A parse of the data source connection string provides infrastructure logging
    // without exposing credentials or the rest of the connection configuration.
    private static string Host(NpgsqlDataSource dataSource) =>
        new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Host ?? "unknown";

    // Return a standardized 503 for persistence failures instead of exposing exception details.
    private static IResult Unavailable() => Results.Problem(
        title: "Database Service Unavailable",
        detail: "A persistence error occurred while processing the request.",
        statusCode: StatusCodes.Status503ServiceUnavailable);
}
