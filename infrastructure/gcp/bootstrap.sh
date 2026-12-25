#!/usr/bin/env bash
# Fills in the secrets and creates the databases, between the first and second
# `terraform apply`. Run it from this folder. It can be run again safely: a secret that
# already has a value is left alone.
set -euo pipefail
cd "$(dirname "$0")"

config=$(terraform output -json bootstrap)
get() { jq -r ".$1" <<<"$config"; }
project=$(get project)
region=$(get region)

has_value() {
  [ -n "$(gcloud secrets versions list "$1" --project "$project" --filter='state=ENABLED' --limit=1 --format='value(name)')" ]
}
store() { gcloud secrets versions add "$1" --project "$project" --data-file=- >/dev/null; }

for secret in $(get 'generated_secrets[]'); do
  if has_value "$secret"; then
    echo "$secret: already set"
  else
    openssl rand -hex 32 | tr -d '\n' | store "$secret"
    echo "$secret: generated"
  fi
done

for secret in $(get 'provided_secrets[]'); do
  if has_value "$secret"; then
    echo "$secret: already set"
    continue
  fi
  read -rsp "Paste the value for $secret: " value
  echo
  [ -n "$value" ] || { echo "$secret needs a value." >&2; exit 1; }
  printf '%s' "$value" | store "$secret"
  unset value
done

echo "Setting the database admin password..."
gcloud sql users set-password postgres --project "$project" --instance "$(get instance)" \
  --password "$(gcloud secrets versions access latest --secret database-admin-password --project "$project")"

echo "Creating the databases..."
connection=$(get connection_name)
# ^@@^ changes gcloud's list separator, because the script itself contains commas.
gcloud run jobs deploy database-bootstrap --project "$project" --region "$region" \
  --image docker.io/library/postgres:16-alpine \
  --service-account "$(get service_account)" \
  --network "$(get network)" --subnet "$(get subnetwork)" --vpc-egress private-ranges-only \
  --set-cloudsql-instances "$connection" \
  --set-env-vars "PGHOST=/cloudsql/$connection,PGUSER=postgres" \
  --set-secrets "PGPASSWORD=database-admin-password:latest,PORTAL_PASSWORD=database-password-portal:latest,SCHEDULING_PASSWORD=database-password-scheduling:latest,INTAKE_PASSWORD=database-password-intake:latest" \
  --max-retries 0 --task-timeout 5m \
  --command sh --args "^@@^-c@@$(cat bootstrap-database.sh)" \
  --execute-now --wait
echo "Done. Next: push the images, then set deploy_services = true and apply again."
