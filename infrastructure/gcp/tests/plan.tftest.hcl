# Runs without a Google Cloud account: terraform init -backend=false && terraform test
mock_provider "google" {
  mock_resource "google_compute_network" {
    defaults = { id = "projects/test-project/global/networks/clouddental" }
  }
  mock_resource "google_service_account" {
    defaults = { name = "projects/test-project/serviceAccounts/app@test-project.iam.gserviceaccount.com" }
  }
  mock_resource "google_sql_database_instance" {
    defaults = { connection_name = "test-project:us-west1:clouddental" }
  }
  mock_resource "google_cloud_run_v2_service" {
    defaults = { uri = "https://private-abc.a.run.app" }
  }
  mock_resource "google_certificate_manager_dns_authorization" {
    defaults = {
      dns_resource_record = [{ name = "_acme-challenge.example.com.", type = "CNAME", data = "x.authorize.certificatemanager.goog." }]
    }
  }
}

variables {
  project_id             = "test-project"
  portal_domain          = "portal.example.com"
  booking_domain         = "book-api.example.com"
  alert_email            = "alerts@example.com"
  tenant                 = { id = "example", name = "Example", domain = "example.com" }
  staff                  = { "b@example.com" = "Staff", "a@example.com" = "Admin" }
  google_oauth_client_id = "client"
}

run "first_apply_creates_no_services" {
  command = plan
  assert {
    condition     = length(module.portal) == 0 && length(google_compute_global_forwarding_rule.https) == 0
    error_message = "Nothing should serve traffic before bootstrap.sh has run."
  }
}

run "services" {
  command = apply
  variables {
    deploy_services = true
    dns_live        = true
    extra_env       = { portal = { PayerConnectivity__DefaultEligibility = "Clearinghouse" } }
    extra_secret_env = {
      scheduling = { "SchedulingCredentials__x__WebhookSecret" = "zocdoc-webhook-secret" }
      intake     = { ZocdocWebhooks__Integrations__0__WebhookSecret = "zocdoc-webhook-secret" }
    }
  }

  assert {
    condition     = google_sql_database_instance.main.settings[0].ip_configuration[0].ipv4_enabled == false
    error_message = "The database must have no public address."
  }
  assert {
    condition     = local.staff_env["StaffAuth__Users__0__Email"] == "a@example.com" && local.staff_env["StaffAuth__Users__0__Role"] == "Admin"
    error_message = "Each staff email must keep its own role."
  }
  assert {
    condition     = google_pubsub_subscription.main["booking-requests"].name == "booking-requests-scheduling"
    error_message = "Subscription names must match PubSubMessageSubscriber.SubscriptionId."
  }
  assert {
    condition     = length(distinct([for s in google_pubsub_subscription.main : s.name])) == 6
    error_message = "Every consumer needs its own subscription."
  }
  assert {
    condition     = local.zocdoc_webhooks && length(google_cloud_scheduler_job.wake) == 2
    error_message = "Zocdoc webhooks need scheduling awake, and both sleeping services need the wake-up job."
  }
  assert {
    condition     = keys(google_monitoring_uptime_check_config.public) == ["portal"]
    error_message = "An uptime check on a sleeping service would keep it awake and billed all month."
  }
  assert {
    condition     = contains(output.bootstrap.provided_secrets, "zocdoc-webhook-secret")
    error_message = "bootstrap.sh must ask for secrets used by optional features."
  }
}

run "someone_must_be_admin" {
  command = plan
  variables {
    staff = { "a@example.com" = "Staff" }
  }
  expect_failures = [var.staff]
}
