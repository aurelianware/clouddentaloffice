# Only the secrets themselves are declared. bootstrap.sh fills in their values, so none
# ever reaches the Terraform state.
locals {
  generated_secrets = toset([
    "database-admin-password",
    "database-password-portal",
    "database-password-scheduling",
    "database-password-intake",
    "jwt-key",
    "patient-api-key",
    "public-scheduling-key",
    "availability-slot-key",
    "coverage-intake-key",
    "inbox-admin-key",
  ])
  provided_secrets = toset(concat(
    ["google-oauth-client-secret", "booking-api-key"],
    flatten([for service, settings in var.extra_secret_env : values(settings)]),
  ))
}

resource "google_secret_manager_secret" "app" {
  for_each  = setunion(local.generated_secrets, local.provided_secrets)
  secret_id = each.key
  replication {
    auto {}
  }
  depends_on = [google_project_service.apis]
}
