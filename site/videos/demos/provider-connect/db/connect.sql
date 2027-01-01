-- The people who sign in (the stage adds them, with passwords made per take)
-- and the one table BifrostQL's provider connections need.
CREATE TABLE app_users (
    id            int PRIMARY KEY,
    email         varchar(256) NOT NULL UNIQUE,
    display_name  varchar(256),
    password_hash varchar(512) NOT NULL,
    tenant_id     varchar(128),
    roles         varchar(1024)
);

CREATE TABLE integration_connections (
    id                    uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    provider              text NOT NULL,
    person_id             int,
    status                text NOT NULL DEFAULT 'connecting'
        CHECK (status IN ('connecting', 'connected', 'error', 'disconnected')),
    external_account_id   text,
    external_account_name text,
    error                 text,
    connected_at          timestamptz,
    token_expires_at      timestamptz,
    access_token          text,
    refresh_token         text,
    CONSTRAINT one_connection_per_provider UNIQUE NULLS NOT DISTINCT (provider, person_id)
);
