CREATE TABLE IF NOT EXISTS service_records (
    id           INTEGER GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    service_name TEXT        NOT NULL,
    environment  TEXT        NOT NULL,
    status       TEXT        NOT NULL,
    created_at   TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_services_env ON service_records(environment);
