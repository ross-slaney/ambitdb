#!/usr/bin/env bash
set -euo pipefail

psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname postgres <<'EOSQL'
CREATE DATABASE ambit_template;
REVOKE TEMP, CREATE ON DATABASE ambit_template FROM PUBLIC;
\connect ambit_template
CREATE EXTENSION pg_ambit;
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
GRANT USAGE ON SCHEMA public TO PUBLIC;
\connect postgres
REVOKE ALL ON DATABASE postgres FROM PUBLIC;
UPDATE pg_database SET datistemplate = true WHERE datname = 'ambit_template';
EOSQL
