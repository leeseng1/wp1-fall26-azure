# Telemetry Hub: Web Programming 1 final project

A live telemetry ingest engine for server-room sensors, built on ASP.NET Core and Azure.
Sensors (or the built-in simulator) post temperature and humidity packets. The API validates each
packet, stores it in PostgreSQL, classifies it as Normal, Warning or Critical, and a dashboard shows
each device's latest reading with a status gauge and a list of recent alerts. Devices can be
renamed (zone) and deleted from the dashboard.

- **Pathway:** Option 1, IoT and Hardware Telemetry Hub (no authentication required)
- **Live App:** https://wp1-s07-frontend.happysea-e3dc5f65.eastus2.azurecontainerapps.io/
- **Dashboard:** the `frontend` container app in resource group `rg-wp1-f26-s07`

## Technology changes from the pathway (documented as permitted)

| Pathway says | I used | Why |
|---|---|---|
| ASP.NET Core Minimal API on Azure App Service | ASP.NET Core Minimal API on **Azure Container Apps** | The class pipeline builds and deploys containers to Container Apps |
| Azure Table Storage / Cosmos DB Table API | **Azure Database for PostgreSQL flexible server** | Shared-key access is disabled on my storage account and my account cannot create role assignments, so a managed identity could not be granted table access. The PostgreSQL identity already works with no password |

This is a deliberate trade-off. Table Storage suits time-series data without joins; in PostgreSQL I get the same
access patterns through a composite index on `(device_id, reading_time DESC)` and a partial index for alerts.

## Architecture

```
 Simulator / sensors            Dashboard (nginx, polls every 3 s)
        |                                  |
        |  POST /api/telemetry             |  GET latest | alerts | stats, PUT zone, DELETE device
        v                                  v
 +---------------------- ASP.NET Core Minimal API (Container App) ----------------------+
 |  TelemetryEndpoints -> TelemetryService -> TelemetryParser -> AlertEvaluator          |
 |                              |                                                        |
 |                        ITelemetryStore                                                |
 +-------------------------------|-------------------------------------------------------+
                                 |  Npgsql, TLS, Entra ID token (managed identity, no password)
                                 v
                Azure Database for PostgreSQL  (local Docker PostgreSQL when developing)
```

## Data flow for one packet

1. `POST /api/telemetry` with JSON such as `{"deviceId":"rack-a1","zone":"Server Room A","temperatureCelsius":72.4,"humidityPercent":41}`.
2. `TelemetryParser.Parse` validates it (device id format, temperature range, humidity range, timestamp not in the future) and returns every error found, or a clean `SensorReading`.
3. `AlertEvaluator` sets the level: Normal below 70 C, Warning from 70 C, Critical from 85 C.
4. `TelemetryService` saves it through `ITelemetryStore`, logs the outcome, and updates the accepted and rejected counters.
5. The dashboard reads the newest reading per device, the recent alerts and the counters.

## Endpoints (full CRUD)

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/telemetry` | **Create:** ingest one packet. 201 with the reading, 400 with a list of errors, 503 if storage fails |
| POST | `/api/telemetry/simulate?count=6` | Create mock packets (1 to 50) |
| GET | `/api/telemetry/latest` | **Read:** newest reading per device |
| GET | `/api/telemetry/history/{deviceId}?limit=50` | Read one device's history, newest first |
| GET | `/api/telemetry/alerts?limit=20` | Read recent Warning and Critical readings |
| GET | `/api/telemetry/stats` | Accepted and rejected packet counts |
| PUT | `/api/telemetry/devices/{deviceId}/zone` | **Update:** body `{"zone":"New name"}`. 200, 400 or 404 |
| DELETE | `/api/telemetry/devices/{deviceId}` | **Delete:** removes the device and its readings. 204 or 404 |
| GET | `/` | Health check |

## Data model

```sql
telemetry_readings (
  id            BIGINT identity PRIMARY KEY,
  device_id     TEXT NOT NULL,
  zone          TEXT NOT NULL,
  temperature_c DOUBLE PRECISION NOT NULL,
  humidity_pct  DOUBLE PRECISION NULL,
  reading_time  TIMESTAMPTZ NOT NULL,
  level         TEXT NOT NULL            -- Normal | Warning | Critical
)
idx_readings_device_time  (device_id, reading_time DESC)               -- history and latest-per-device
idx_readings_alerts       (reading_time DESC) WHERE level <> 'Normal'  -- alert list scans only alert rows
```

All values reach the database as parameters. SQL text is never built from user input.
Data lives in the database, so it survives app restarts and scale-to-zero.

## Key components

| File | Responsibility |
|---|---|
| `api/Telemetry.cs` | Packet models, `TelemetryParser`, `AlertEvaluator`, `TelemetrySimulator` |
| `api/TelemetryStore.cs` | `ITelemetryStore`, `PostgresTelemetryStore`, in-memory store for tests, factory |
| `api/TelemetryService.cs` | Ingest, update and delete workflows, counters, logging |
| `api/TelemetryEndpoints.cs` | HTTP routes |
| `api/DatabaseSetup.cs` | Npgsql data source: password locally, managed identity token in Azure |
| `api/Program.cs` | Dependency injection wiring, JSON logging, CORS |
| `init-schema.sql` | Table and indexes |
| `frontend/index.html` | Polling dashboard with gauges |
| `.github/workflows/deploy.yaml` | Runs tests, then builds and deploys both containers |

Dependency injection: `NpgsqlDataSource` is a single pooled instance, shared by the store; the store, service and
simulator clock are injected, which is also what lets the tests swap in an in-memory store.

## Logging

Structured `ILogger<T>` templates, written as one JSON object per line, with `DeviceId` and `Zone` attached by scope.
Visible in the Azure Log Stream or with `az containerapp logs show`.

| Level | Event |
|---|---|
| Information | Each accepted packet with running accepted total; zone updates; deletes |
| Warning | Rejected packet with its validation errors; thermal threshold exceeded |
| Error | Storage failure, with the full exception and stack trace |
| Debug | Connection checkout (Weeks 10 and 11 endpoints) |

Nothing sensitive is logged: no passwords, tokens or connection strings.

## Testing

`tests/Api.Tests` uses xUnit:

```
dotnet test tests/Api.Tests
```

- **Unit tests:** payload parser (valid, missing, malformed and boundary inputs), alert thresholds at exactly 69.9, 70, 84.9 and 85 C, store ordering and filtering, update and delete behaviour, the ingest service (accepted, rejected, storage failure), and the simulator.
- **Integration tests:** start the real app in memory with `WebApplicationFactory` and call it over HTTP: create, read, update, delete, validation errors, 404s, alerts and stats.
- GitHub Actions runs these on every push and pull request, and **deployment only happens if they pass**.

## Run locally

Requires Docker Desktop.

```
docker compose up -d --build
```

- API: http://localhost:8080 (try `/api/telemetry/latest`)
- Dashboard: http://localhost:8081 (tick "Run simulator")
- If you already had a `pgdata` volume from earlier work, create the new table once:
  `Get-Content init-schema.sql | docker compose exec -T db psql -U postgres -d student_db`

## Deploy to Azure

Pushing to the default branch runs `.github/workflows/deploy.yaml`: tests, then build, push to the registry, and deploy to Azure Container Apps.
Configuration lives in the Container App's environment settings, set by `scripts/deploy-app.py`, and there are no passwords or keys in the repository.
The API signs in to PostgreSQL with the user-assigned managed identity `id-wp1-f26-s07-runtime`.
Classroom policy limits each container app to zero minimum and one maximum replica, so the first request after idle takes a few extra seconds.

## AI Use Note

I used Claude (Anthropic) as a coding assistant to help plan, write and debug this project, including the Azure deployment fixes.
I reviewed the code, and I can explain each component and the decisions above.
