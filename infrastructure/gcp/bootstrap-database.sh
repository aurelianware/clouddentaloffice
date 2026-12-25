#!/bin/sh
# Creates one database and one login per service, and can be run again safely.
# bootstrap.sh runs it inside the private network, as a one-off Cloud Run job.
#
# Each login owns only its own database and can't connect to the others, so the public
# IntakeService can't reach patient records even if it is compromised.
#
# Needs PGHOST, PGUSER, PGPASSWORD (the postgres admin) and PORTAL_PASSWORD,
# SCHEDULING_PASSWORD, INTAKE_PASSWORD.
set -eu
export PGDATABASE=postgres

for service in portal scheduling intake; do
  case "$service" in
    portal) password=$PORTAL_PASSWORD ;;
    scheduling) password=$SCHEDULING_PASSWORD ;;
    intake) password=$INTAKE_PASSWORD ;;
  esac
  psql -X -q -v ON_ERROR_STOP=1 -v name="cdo_$service" -v password="$password" <<'SQL'
SELECT format('CREATE ROLE %I LOGIN', :'name')
  WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = :'name') \gexec
ALTER ROLE :"name" PASSWORD :'password';
-- PostgreSQL 16 lets a non-superuser create a database only for a role it belongs to.
GRANT :"name" TO CURRENT_USER;
SELECT format('CREATE DATABASE %I OWNER %I', :'name', :'name')
  WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = :'name') \gexec
REVOKE ALL ON DATABASE :"name" FROM PUBLIC;
SQL
  echo "cdo_$service is ready."
done
