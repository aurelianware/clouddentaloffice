resource "google_sql_database_instance" "main" {
  name                = "clouddental"
  region              = var.region
  database_version    = "POSTGRES_16"
  deletion_protection = true

  settings {
    edition                     = "ENTERPRISE"
    tier                        = var.database_tier
    availability_type           = var.database_high_availability ? "REGIONAL" : "ZONAL"
    disk_type                   = "PD_SSD"
    disk_size                   = 20
    disk_autoresize             = true
    connector_enforcement       = "REQUIRED"
    deletion_protection_enabled = true
    retain_backups_on_delete    = true

    ip_configuration {
      ipv4_enabled    = false
      private_network = google_compute_network.main.id
      ssl_mode        = "ENCRYPTED_ONLY"
    }

    # Daily backups for 30 days, stored outside the region, plus recovery to any
    # second of the last 7 days.
    backup_configuration {
      enabled                        = true
      location                       = "us"
      start_time                     = "09:00" # 2 AM in Phoenix
      point_in_time_recovery_enabled = true
      transaction_log_retention_days = 7
      backup_retention_settings {
        retained_backups = 30
      }
    }

    maintenance_window {
      day          = 7 # Sunday
      hour         = 10
      update_track = "stable"
    }
  }

  lifecycle {
    # Autoresize grows the disk; never plan to shrink it back.
    ignore_changes = [settings[0].disk_size]
  }

  depends_on = [google_service_networking_connection.database]
}
# Databases and their owners are created by bootstrap-database.sh, not here: users made
# through the API can read every database, and their passwords would be kept in the state.
