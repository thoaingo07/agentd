-- 202612050001 config_in_db: agentd's configuration lives in the database (docs/architect/deployment.md §2a), so a
-- daemon pod needs only its connection string and master key. Three stores:
--   config_document: the settings, one JSON document shaped like agentd.json's Agentd section (one row, versioned:
--                    a save names the version it read, so two writers never lose each other's changes);
--   config_secrets:  the secrets, one row each, encrypted by the daemon (Data Protection) before they get here;
--   data_protection_keys: the Data Protection key ring, each key's XML encrypted with the master key, which never
--                    reaches the database.
CREATE TABLE agentd.config_document (
    id          smallint    PRIMARY KEY DEFAULT 1 CHECK (id = 1),
    document    jsonb       NOT NULL CHECK (jsonb_typeof(document) = 'object'),
    version     bigint      NOT NULL CHECK (version > 0),
    updated_at  timestamptz NOT NULL DEFAULT now(),
    updated_by  text        NOT NULL
);

CREATE TABLE agentd.config_secrets (
    key             text        NOT NULL CHECK (key ~ '^[A-Za-z0-9:_.-]{1,200}$'),
    protected_value text        NOT NULL,
    updated_at      timestamptz NOT NULL DEFAULT now(),
    updated_by      text        NOT NULL
);
-- Configuration keys are case-insensitive.
CREATE UNIQUE INDEX ux_config_secrets_key ON agentd.config_secrets (lower(key));

CREATE TABLE agentd.data_protection_keys (
    friendly_name text        PRIMARY KEY,
    xml           text        NOT NULL,
    created_at    timestamptz NOT NULL DEFAULT now()
);
