
// dependency injection, logging, routing, and other ASP.NET defaults.
var builder = WebApplication.CreateBuilder(args);

// Replace provider defaults with JSON console logging. Structured fields remain
// machine-readable, and IncludeScopes carries request context (TraceId, TenantId,
// and ServiceName) into logs emitted inside a logging scope.
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(o =>
{
    o.IncludeScopes = true;
    o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
    o.UseUtcTimestamp = true;
});

// Build one PostgreSQL data source and register that exact instance. Singleton
// lifetime allows all requests to share the connection pool and Azure token provider.
builder.Services.AddSingleton(DatabaseSetup.BuildDataSource(builder.Configuration));

// Complete host setup and expose the application's HTTP pipeline.
var app = builder.Build();

// Lightweight health probe for the API process; it does not test database connectivity.
app.MapGet("/", () => Results.Ok(new { status = "running" }));

// Add the API routes defined by the ServiceEndpoints extension method.
app.MapServiceEndpoints();

// Bind the server and begin processing requests until the process shuts down.
app.Run();
