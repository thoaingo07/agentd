-- agentd's configuration in the database (migration 202612050001). Every change notifies agentd_config on commit, so
-- running daemons reload it without a restart.

-- The settings document and its version; no row before anything was saved.
CREATE OR REPLACE FUNCTION agentd.config_get()
RETURNS TABLE (document jsonb, version bigint, updated_at timestamptz, updated_by text)
LANGUAGE sql STABLE
AS $$
    SELECT c.document, c.version, c.updated_at, c.updated_by FROM agentd.config_document AS c
$$;

-- Saves the document if it's still at p_expected_version (0: nothing saved yet). Returns the new version, or null when
-- someone else saved first (the caller reads it again and re-applies its change).
CREATE OR REPLACE FUNCTION agentd.config_save(p_document jsonb, p_expected_version bigint, p_by text)
RETURNS bigint
LANGUAGE plpgsql
AS $$
DECLARE
    v_version bigint;
BEGIN
    IF p_expected_version = 0 THEN
        INSERT INTO agentd.config_document (id, document, version, updated_by)
        VALUES (1, p_document, 1, p_by)
        ON CONFLICT (id) DO NOTHING
        RETURNING version INTO v_version;
    ELSE
        UPDATE agentd.config_document
           SET document = p_document, version = version + 1, updated_at = now(), updated_by = p_by
         WHERE id = 1 AND version = p_expected_version
        RETURNING version INTO v_version;
    END IF;

    IF v_version IS NOT NULL THEN
        PERFORM pg_notify('agentd_config', 'settings');
    END IF;
    RETURN v_version;
END
$$;

-- Every secret, still encrypted.
CREATE OR REPLACE FUNCTION agentd.config_secret_list()
RETURNS TABLE (key text, protected_value text, updated_at timestamptz, updated_by text)
LANGUAGE sql STABLE
AS $$
    SELECT s.key, s.protected_value, s.updated_at, s.updated_by FROM agentd.config_secrets AS s ORDER BY lower(s.key)
$$;

-- Sets one secret (the key keeps the casing of its latest write).
CREATE OR REPLACE FUNCTION agentd.config_secret_set(p_key text, p_protected_value text, p_by text)
RETURNS void
LANGUAGE plpgsql
AS $$
BEGIN
    INSERT INTO agentd.config_secrets (key, protected_value, updated_by)
    VALUES (p_key, p_protected_value, p_by)
    ON CONFLICT (lower(key)) DO UPDATE
       SET key = EXCLUDED.key, protected_value = EXCLUDED.protected_value, updated_at = now(), updated_by = EXCLUDED.updated_by;
    PERFORM pg_notify('agentd_config', 'secrets');
END
$$;

-- Removes one secret; false when there was none.
CREATE OR REPLACE FUNCTION agentd.config_secret_remove(p_key text)
RETURNS boolean
LANGUAGE plpgsql
AS $$
BEGIN
    DELETE FROM agentd.config_secrets WHERE lower(key) = lower(p_key);
    IF NOT FOUND THEN
        RETURN false;
    END IF;

    PERFORM pg_notify('agentd_config', 'secrets');
    RETURN true;
END
$$;

-- The Data Protection key ring (each key's XML as Data Protection stored it, encrypted with the master key).
CREATE OR REPLACE FUNCTION agentd.data_protection_key_list()
RETURNS TABLE (friendly_name text, xml text)
LANGUAGE sql STABLE
AS $$
    SELECT k.friendly_name, k.xml FROM agentd.data_protection_keys AS k ORDER BY k.created_at, k.friendly_name
$$;

-- Adds a key; a key is never changed once stored (Data Protection names each one uniquely).
CREATE OR REPLACE FUNCTION agentd.data_protection_key_add(p_friendly_name text, p_xml text)
RETURNS void
LANGUAGE sql
AS $$
    INSERT INTO agentd.data_protection_keys (friendly_name, xml) VALUES (p_friendly_name, p_xml)
    ON CONFLICT (friendly_name) DO NOTHING
$$;
