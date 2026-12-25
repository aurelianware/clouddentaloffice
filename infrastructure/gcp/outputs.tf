output "load_balancer_ip" {
  description = "Point both host names here (A records) at cutover."
  value       = google_compute_global_address.public.address
}

output "certificate_dns_records" {
  description = "Add these CNAME records before cutover so the certificates are ready."
  value = {
    for name, authorization in google_certificate_manager_dns_authorization.public :
    local.public_hosts[name] => {
      name  = authorization.dns_resource_record[0].name
      value = authorization.dns_resource_record[0].data
    }
  }
}

output "github_variables" {
  description = "Repository variables that turn on the deploy workflow."
  value = {
    GCP_PROJECT_ID        = var.project_id
    GCP_REGION            = var.region
    GCP_WORKLOAD_PROVIDER = google_iam_workload_identity_pool_provider.github.name
    GCP_DEPLOYER          = google_service_account.deployer.email
  }
}

# Read by bootstrap.sh.
output "bootstrap" {
  value = {
    project           = var.project_id
    region            = var.region
    instance          = google_sql_database_instance.main.name
    connection_name   = google_sql_database_instance.main.connection_name
    network           = google_compute_network.main.name
    subnetwork        = google_compute_subnetwork.services.name
    service_account   = google_service_account.database_bootstrap.email
    generated_secrets = sort(local.generated_secrets)
    provided_secrets  = sort(local.provided_secrets)
  }
}
