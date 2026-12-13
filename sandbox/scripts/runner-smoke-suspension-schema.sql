-- The two tables the gateway's device-registry query reads to tell a suspended organization or
-- creator from an active one. Loaded after runner-smoke-schema.sql; only the columns that query
-- touches. TestSmokeSuspensionSchemaMatchesTheGateways keeps it equal to the gateway's own
-- device-registry test schema. For a throwaway database only.
CREATE TABLE IF NOT EXISTS organizations (id uuid PRIMARY KEY, name text NOT NULL DEFAULT '', suspended_at timestamp with time zone NULL);
CREATE TABLE IF NOT EXISTS application_users (id uuid PRIMARY KEY, is_admin boolean NOT NULL DEFAULT false, suspended_at timestamp with time zone NULL);
