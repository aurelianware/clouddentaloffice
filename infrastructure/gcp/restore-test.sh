#!/usr/bin/env bash
# Proves the backups work: restores the database to a temporary copy as it was at a
# moment you choose, and says whether it came up. Doesn't touch the live database.
#
#   ./restore-test.sh                        # one hour ago
#   ./restore-test.sh 2027-01-15T17:00:00Z   # a moment in the last 7 days
set -euo pipefail
cd "$(dirname "$0")"

config=$(terraform output -json bootstrap)
project=$(jq -r .project <<<"$config")
instance=$(jq -r .instance <<<"$config")
moment=${1:-$(date -u -d '1 hour ago' +%Y-%m-%dT%H:%M:%SZ)}
copy="$instance-restore-$(date -u +%m%d%H%M)"

echo "Restoring $instance as of $moment into $copy. This usually takes 10 to 30 minutes."
gcloud sql instances clone "$instance" "$copy" --project "$project" --point-in-time "$moment"
gcloud sql instances describe "$copy" --project "$project" --format='value(state)'
gcloud sql databases list --instance "$copy" --project "$project" --format='value(name)'
cat <<EOF

Restored. Now check that recent records are there:
  1. Open https://console.cloud.google.com/sql/instances/$copy/studio?project=$project
  2. Sign in to cdo_portal as cdo_portal (password: secret database-password-portal).
  3. Run: SELECT count(*), max("CreatedDate") FROM "Patients";

The copy costs money and holds patient records, so delete it when you're done:
  gcloud sql instances patch $copy --project $project --no-deletion-protection
  gcloud sql instances delete $copy --project $project
EOF
