terraform {
  required_providers {
    google = {
      source = "hashicorp/google"
    }
  }
}

variable "name" { type = string }
variable "region" { type = string }
variable "image" { type = string }
variable "port" { type = number }
variable "service_account" { type = string }
variable "subnetwork" { type = string }

variable "env" {
  type    = map(string)
  default = {}
}

variable "secret_env" {
  description = "Setting name => Secret Manager secret ID."
  type        = map(string)
  default     = {}
}

variable "database_connection" {
  description = "Cloud SQL connection name to mount under /cloudsql, or null."
  type        = string
  default     = null
}

variable "public" {
  description = "Reachable through the load balancer. Otherwise only the invokers can call it, from the VPC."
  type        = bool
  default     = false
}

variable "invokers" {
  description = "Service account emails that may call a private service, by name."
  type        = map(string)
  default     = {}
}

variable "always_on" {
  description = "Keep CPU allocated between requests, for background consumers and open browser connections."
  type        = bool
  default     = false
}

variable "min_instances" {
  type    = number
  default = 0
}

variable "max_instances" {
  type    = number
  default = 3
}

variable "memory" {
  type    = string
  default = "512Mi"
}

variable "request_timeout" {
  type    = string
  default = "300s"
}

variable "session_affinity" {
  type    = bool
  default = false
}

variable "startup_path" {
  description = "Must answer 200 before a new version gets traffic. Null checks only that the port is open."
  type        = string
  default     = null
}

variable "liveness_path" {
  type    = string
  default = null
}

resource "google_secret_manager_secret_iam_member" "read" {
  for_each  = toset(values(var.secret_env))
  secret_id = each.key
  role      = "roles/secretmanager.secretAccessor"
  member    = "serviceAccount:${var.service_account}"
}

resource "google_cloud_run_v2_service" "this" {
  name                 = var.name
  location             = var.region
  deletion_protection  = true
  ingress              = var.public ? "INGRESS_TRAFFIC_INTERNAL_LOAD_BALANCER" : "INGRESS_TRAFFIC_INTERNAL_ONLY"
  invoker_iam_disabled = var.public

  template {
    service_account                  = var.service_account
    execution_environment            = "EXECUTION_ENVIRONMENT_GEN2"
    timeout                          = var.request_timeout
    session_affinity                 = var.session_affinity
    max_instance_request_concurrency = 250

    scaling {
      min_instance_count = var.min_instances
      max_instance_count = var.max_instances
    }

    vpc_access {
      egress = "PRIVATE_RANGES_ONLY"
      network_interfaces {
        subnetwork = var.subnetwork
      }
    }

    containers {
      image = var.image

      ports {
        container_port = var.port
      }

      resources {
        limits = {
          cpu    = "1"
          memory = var.memory
        }
        cpu_idle          = !var.always_on
        startup_cpu_boost = true
      }

      dynamic "env" {
        for_each = var.env
        content {
          name  = env.key
          value = env.value
        }
      }

      dynamic "env" {
        for_each = var.secret_env
        content {
          name = env.key
          value_source {
            secret_key_ref {
              secret  = env.value
              version = "latest"
            }
          }
        }
      }

      # Allows four minutes: a first start creates the database schema.
      startup_probe {
        period_seconds    = 10
        timeout_seconds   = 5
        failure_threshold = 24
        dynamic "http_get" {
          for_each = var.startup_path == null ? [] : [var.startup_path]
          content {
            path = http_get.value
          }
        }
        dynamic "tcp_socket" {
          for_each = var.startup_path == null ? [var.port] : []
          content {
            port = tcp_socket.value
          }
        }
      }

      dynamic "liveness_probe" {
        for_each = var.liveness_path == null ? [] : [var.liveness_path]
        content {
          period_seconds    = 30
          timeout_seconds   = 5
          failure_threshold = 3
          http_get {
            path = liveness_probe.value
          }
        }
      }

      dynamic "volume_mounts" {
        for_each = var.database_connection == null ? [] : [1]
        content {
          name       = "cloudsql"
          mount_path = "/cloudsql"
        }
      }
    }

    dynamic "volumes" {
      for_each = var.database_connection == null ? [] : [var.database_connection]
      content {
        name = "cloudsql"
        cloud_sql_instance {
          instances = [volumes.value]
        }
      }
    }
  }

  lifecycle {
    # The deploy workflow sets the image.
    ignore_changes = [template[0].containers[0].image, client, client_version]
  }

  depends_on = [google_secret_manager_secret_iam_member.read]
}

resource "google_cloud_run_v2_service_iam_member" "invoker" {
  for_each = var.public ? {} : var.invokers
  name     = google_cloud_run_v2_service.this.name
  location = var.region
  role     = "roles/run.invoker"
  member   = "serviceAccount:${each.value}"
}

output "name" {
  value = google_cloud_run_v2_service.this.name
}

output "uri" {
  value = google_cloud_run_v2_service.this.uri
}
