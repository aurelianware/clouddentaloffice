# Scheduling and intake sleep when nobody uses them. Waking them every three hours lets
# them finish anything left over: failed messages, stored webhooks, the daily search report.
resource "google_service_account" "waker" {
  account_id   = "cdo-waker"
  display_name = "Cloud Dental Office scheduled wake-up"
  depends_on   = [google_project_service.apis]
}

resource "google_cloud_scheduler_job" "wake" {
  for_each = var.deploy_services ? {
    scheduling = "${module.scheduling[0].uri}/health"
    intake     = "${module.intake[0].uri}/health/ready"
  } : {}
  name             = "wake-${each.key}"
  region           = var.region
  schedule         = "0 */3 * * *"
  time_zone        = "Etc/UTC"
  attempt_deadline = "60s"

  retry_config {
    retry_count = 3
  }

  http_target {
    http_method = "GET"
    uri         = each.value
    oidc_token {
      service_account_email = google_service_account.waker.email
      audience              = trimsuffix(trimsuffix(each.value, "/ready"), "/health")
    }
  }
}
