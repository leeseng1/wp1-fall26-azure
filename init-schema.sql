CREATE TABLE IF NOT EXISTS service_records (
    id           INTEGER GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    service_name TEXT        NOT NULL,
    environment  TEXT        NOT NULL,
    status       TEXT        NOT NULL,
    created_at   TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_services_env ON service_records(environment);

-- Final project: telemetry readings
CREATE TABLE IF NOT EXISTS telemetry_readings (
    id            BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    device_id     TEXT             NOT NULL,
    zone          TEXT             NOT NULL,
    temperature_c DOUBLE PRECISION NOT NULL,
    humidity_pct  DOUBLE PRECISION NULL,
    reading_time  TIMESTAMPTZ      NOT NULL,
    level         TEXT             NOT NULL
);

-- history and latest-per-device
CREATE INDEX IF NOT EXISTS idx_readings_device_time ON telemetry_readings (device_id, reading_time DESC);
-- alert list only has to scan non-normal rows
CREATE INDEX IF NOT EXISTS idx_readings_alerts ON telemetry_readings (reading_time DESC) WHERE level <> 'Normal';
