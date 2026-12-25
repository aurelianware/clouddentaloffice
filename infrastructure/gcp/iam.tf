resource "google_service_account" "app" {
  for_each     = toset(["portal", "patient-api", "scheduling", "intake", "gateway"])
  account_id   = "cdo-${each.key}"
  display_name = "Cloud Dental Office ${each.key}"
  depends_on   = [google_project_service.apis]
}

resource "google_project_iam_member" "database_client" {
  for_each = toset(["portal", "patient-api", "scheduling", "intake"])
  project  = var.project_id
  role     = "roles/cloudsql.client"
  member   = "serviceAccount:${google_service_account.app[each.key].email}"
}

# Per-practice Stedi keys (stedi-apikey-{tenant}) are added by an operator as practices join.
resource "google_project_iam_member" "stedi_keys" {
  project = var.project_id
  role    = "roles/secretmanager.secretAccessor"
  member  = "serviceAccount:${google_service_account.app["portal"].email}"
  condition {
    title      = "stedi-secrets-only"
    expression = "resource.name.startsWith(\"projects/${data.google_project.this.number}/secrets/stedi-\")"
  }
}

# Used only by bootstrap-database.sh.
resource "google_service_account" "database_bootstrap" {
  account_id   = "cdo-database-bootstrap"
  display_name = "Cloud Dental Office database setup"
  depends_on   = [google_project_service.apis]
}

resource "google_project_iam_member" "bootstrap_database_client" {
  project = var.project_id
  role    = "roles/cloudsql.client"
  member  = "serviceAccount:${google_service_account.database_bootstrap.email}"
}

resource "google_secret_manager_secret_iam_member" "bootstrap" {
  for_each  = toset([for id in local.generated_secrets : id if startswith(id, "database-")])
  secret_id = google_secret_manager_secret.app[each.key].id
  role      = "roles/secretmanager.secretAccessor"
  member    = "serviceAccount:${google_service_account.database_bootstrap.email}"
}

# GitHub Actions deploys without a stored key, and only from the main branch.
resource "google_iam_workload_identity_pool" "github" {
  workload_identity_pool_id = "github"
  depends_on                = [google_project_service.apis]
}

resource "google_iam_workload_identity_pool_provider" "github" {
  workload_identity_pool_id          = google_iam_workload_identity_pool.github.workload_identity_pool_id
  workload_identity_pool_provider_id = "github"
  attribute_mapping = {
    "google.subject"       = "assertion.sub"
    "attribute.repository" = "assertion.repository"
  }
  attribute_condition = "assertion.repository == '${var.github_repository}' && assertion.ref == 'refs/heads/main'"
  oidc {
    issuer_uri = "https://token.actions.githubusercontent.com"
  }
}

resource "google_service_account" "deployer" {
  account_id   = "cdo-deployer"
  display_name = "Cloud Dental Office GitHub deploys"
  depends_on   = [google_project_service.apis]
}

resource "google_service_account_iam_member" "github" {
  service_account_id = google_service_account.deployer.name
  role               = "roles/iam.workloadIdentityUser"
  member             = "principalSet://iam.googleapis.com/${google_iam_workload_identity_pool.github.name}/attribute.repository/${var.github_repository}"
}

resource "google_artifact_registry_repository_iam_member" "deployer" {
  repository = google_artifact_registry_repository.images.name
  location   = var.region
  role       = "roles/artifactregistry.writer"
  member     = "serviceAccount:${google_service_account.deployer.email}"
}

resource "google_project_iam_member" "deployer" {
  project = var.project_id
  role    = "roles/run.developer"
  member  = "serviceAccount:${google_service_account.deployer.email}"
}

resource "google_service_account_iam_member" "deployer_act_as" {
  for_each           = google_service_account.app
  service_account_id = each.value.name
  role               = "roles/iam.serviceAccountUser"
  member             = "serviceAccount:${google_service_account.deployer.email}"
}
