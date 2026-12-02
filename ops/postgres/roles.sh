#!/bin/sh
# Least-privilege database roles (M16.2). Run by the db-roles job before the services start, on every
# `docker compose up`; safe to run again. For each service database walletpk_<svc>:
#
#   walletpk_<svc>       owns the database and everything in it; the service migrates as this role.
#   walletpk_<svc>_app   the service runs as this role: it may read and write rows, nothing else.
#                        No DDL, no other service's database, not a superuser.
#
# The Ledger's runtime role may also not UPDATE, DELETE or TRUNCATE posted journals, nor DELETE or TRUNCATE
# the audit log (LedgerDatabaseGuards.LimitAppRole), and cannot switch the Ledger's triggers off.
# Databases created before M16.2 belonged to the superuser: their objects are handed to the owner role here.
#
# Needs PGHOST, PGUSER and PGPASSWORD for the superuser, and DB_SERVICE_PASSWORD for the service roles.
set -eu

password="${DB_SERVICE_PASSWORD:-walletpk_service_dev}"
services="identity ledger payments bills topup_merchant agents fraud notifications reconciliation simulation mockproviders"

for svc in $services; do
  db="walletpk_${svc}"
  owner="walletpk_${svc}"
  app="walletpk_${svc}_app"

  # ---- Roles, and who may connect ----
  psql -v ON_ERROR_STOP=1 -q -d walletpk -v owner="$owner" -v app="$app" -v db="$db" -v pw="$password" <<'SQL'
SELECT format('CREATE ROLE %I', :'owner') WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = :'owner') \gexec
SELECT format('CREATE ROLE %I', :'app') WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = :'app') \gexec
SELECT format('ALTER ROLE %I LOGIN PASSWORD %L NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS', :'owner', :'pw') \gexec
SELECT format('ALTER ROLE %I LOGIN PASSWORD %L NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS', :'app', :'pw') \gexec
SELECT format('ALTER DATABASE %I OWNER TO %I', :'db', :'owner') \gexec
SELECT format('REVOKE ALL ON DATABASE %I FROM PUBLIC', :'db') \gexec
SELECT format('GRANT CONNECT, TEMPORARY ON DATABASE %I TO %I', :'db', :'app') \gexec
SQL

  # ---- Inside the database: the owner owns everything, the app reads and writes rows ----
  psql -v ON_ERROR_STOP=1 -q -d "$db" -v owner="$owner" -v app="$app" <<'SQL'
SELECT set_config('walletpk.owner', :'owner', false), set_config('walletpk.app', :'app', false) \g /dev/null

DO $$
DECLARE
    owner_role text := current_setting('walletpk.owner');
    app_role   text := current_setting('walletpk.app');
    item record;
BEGIN
    -- Everything the superuser created (before M16.2) goes to the owner, except extensions' own objects.
    FOR item IN
        SELECT n.nspname FROM pg_namespace n
        WHERE n.nspname NOT LIKE 'pg\_%' AND n.nspname <> 'information_schema'
          AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.objid = n.oid AND d.deptype = 'e')
    LOOP
        EXECUTE format('ALTER SCHEMA %I OWNER TO %I', item.nspname, owner_role);
        EXECUTE format('GRANT USAGE ON SCHEMA %I TO %I', item.nspname, app_role);
        EXECUTE format('REVOKE CREATE ON SCHEMA %I FROM PUBLIC', item.nspname);
    END LOOP;

    FOR item IN
        SELECT c.oid, n.nspname, c.relname, c.relkind FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname NOT LIKE 'pg\_%' AND n.nspname <> 'information_schema'
          AND c.relkind IN ('r', 'p', 'v', 'm', 'f', 'S')
          AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.objid = c.oid AND d.deptype IN ('e', 'a', 'i'))
          AND pg_get_userbyid(c.relowner) <> owner_role
    LOOP
        EXECUTE format('ALTER %s %I.%I OWNER TO %I',
            CASE item.relkind WHEN 'S' THEN 'SEQUENCE' WHEN 'v' THEN 'VIEW' WHEN 'm' THEN 'MATERIALIZED VIEW' WHEN 'f' THEN 'FOREIGN TABLE' ELSE 'TABLE' END,
            item.nspname, item.relname, owner_role);
    END LOOP;

    FOR item IN
        SELECT p.oid FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
        WHERE n.nspname NOT LIKE 'pg\_%' AND n.nspname <> 'information_schema'
          AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.objid = p.oid AND d.deptype = 'e')
          AND pg_get_userbyid(p.proowner) <> owner_role
    LOOP
        EXECUTE format('ALTER ROUTINE %s OWNER TO %I', item.oid::regprocedure, owner_role);
    END LOOP;

    FOR item IN
        SELECT t.oid FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace
        WHERE n.nspname NOT LIKE 'pg\_%' AND n.nspname <> 'information_schema'
          AND t.typtype IN ('e', 'd')
          AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.objid = t.oid AND d.deptype = 'e')
          AND pg_get_userbyid(t.typowner) <> owner_role
    LOOP
        EXECUTE format('ALTER TYPE %s OWNER TO %I', item.oid::regtype, owner_role);
    END LOOP;

    -- The app reads and writes rows in what exists now, and in what the owner's migrations create later.
    FOR item IN
        SELECT n.nspname FROM pg_namespace n
        WHERE n.nspname NOT LIKE 'pg\_%' AND n.nspname <> 'information_schema'
          AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.objid = n.oid AND d.deptype = 'e')
    LOOP
        EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA %I TO %I', item.nspname, app_role);
        EXECUTE format('GRANT USAGE, SELECT, UPDATE ON ALL SEQUENCES IN SCHEMA %I TO %I', item.nspname, app_role);
        EXECUTE format('GRANT EXECUTE ON ALL ROUTINES IN SCHEMA %I TO %I', item.nspname, app_role);
    END LOOP;

    EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE %I GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO %I', owner_role, app_role);
    EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE %I GRANT USAGE, SELECT, UPDATE ON SEQUENCES TO %I', owner_role, app_role);
    EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE %I GRANT EXECUTE ON ROUTINES TO %I', owner_role, app_role);
    EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE %I GRANT USAGE ON SCHEMAS TO %I', owner_role, app_role);
END $$;
SQL
done

# ---- The Ledger: history can be added to, never changed (also applied by its LimitAppRole migration) ----
psql -v ON_ERROR_STOP=1 -q -d walletpk_ledger <<'SQL'
DO $$
BEGIN
    IF to_regclass('public.journal_entries') IS NOT NULL THEN
        REVOKE UPDATE, DELETE, TRUNCATE ON journal_entries, journal_transactions FROM walletpk_ledger_app;
        REVOKE DELETE, TRUNCATE ON audit_log FROM walletpk_ledger_app;
    END IF;
    -- The read models are rebuilt by emptying them (POST /api/ledger/read-models/rebuild).
    IF EXISTS (SELECT 1 FROM pg_namespace WHERE nspname = 'read') THEN
        GRANT TRUNCATE ON ALL TABLES IN SCHEMA read TO walletpk_ledger_app;
        ALTER DEFAULT PRIVILEGES FOR ROLE walletpk_ledger IN SCHEMA read GRANT TRUNCATE ON TABLES TO walletpk_ledger_app;
    END IF;
END $$;
SQL

echo "Database roles are in place: each service owns its database and runs as a role that only reads and writes rows."
