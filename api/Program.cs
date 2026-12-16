using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);

// One JSON object per log line. IncludeScopes adds TraceId, TenantId, DeviceId and so on.
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(o =>
{
    o.IncludeScopes = true;
    o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
    o.UseUtcTimestamp = true;
});

// PostgreSQL connection (password locally, managed identity in Azure). Only used when a database is configured.
var hasDatabase = !string.IsNullOrWhiteSpace(builder.Configuration["Database:Name"]);
if (hasDatabase)
    builder.Services.AddSingleton(DatabaseSetup.BuildDataSource(builder.Configuration));

// Final project: telemetry hub.
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ITelemetryStore>(sp =>
    TelemetryStoreFactory.Create(sp.GetService<Npgsql.NpgsqlDataSource>(), sp.GetRequiredService<ILoggerFactory>()));
builder.Services.AddSingleton<TelemetryService>();

var app = builder.Build();
app.UseCors();

app.MapGet("/", () => Results.Ok(new { status = "running" }));
if (hasDatabase) app.MapServiceEndpoints();   // Weeks 10-11 service records
app.MapTelemetryEndpoints();

app.Run();

// Lets the integration tests start the app in memory.
public partial class Program { }
