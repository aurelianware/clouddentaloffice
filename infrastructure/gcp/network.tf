resource "google_compute_network" "main" {
  name                    = "clouddental"
  auto_create_subnetworks = false
  depends_on              = [google_project_service.apis]
}

resource "google_compute_subnetwork" "services" {
  name                     = "services"
  region                   = var.region
  network                  = google_compute_network.main.id
  ip_cidr_range            = "10.10.0.0/24"
  private_ip_google_access = true
}

# Private address range for Cloud SQL, which has no public address.
resource "google_compute_global_address" "database" {
  name          = "cloud-sql"
  purpose       = "VPC_PEERING"
  address_type  = "INTERNAL"
  prefix_length = 20
  network       = google_compute_network.main.id
}

resource "google_service_networking_connection" "database" {
  network                 = google_compute_network.main.id
  service                 = "servicenetworking.googleapis.com"
  reserved_peering_ranges = [google_compute_global_address.database.name]
}

# Private services accept traffic only from this network. Resolving run.app to
# private.googleapis.com here sends calls between services through it, so nothing
# needs a NAT gateway to reach another service.
resource "google_dns_managed_zone" "run_app" {
  name       = "run-app"
  dns_name   = "run.app."
  visibility = "private"
  private_visibility_config {
    networks {
      network_url = google_compute_network.main.id
    }
  }
}

resource "google_dns_record_set" "run_app" {
  for_each     = toset(["run.app.", "*.run.app."])
  managed_zone = google_dns_managed_zone.run_app.name
  name         = each.key
  type         = "A"
  ttl          = 300
  rrdatas      = ["199.36.153.8", "199.36.153.9", "199.36.153.10", "199.36.153.11"]
}
