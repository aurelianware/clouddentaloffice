# This repository is public. Real values go in terraform.tfvars, which git ignores.

variable "project_id" {
  description = "Google Cloud project that holds everything here."
  type        = string
}

variable "region" {
  description = "Region for compute and the database. us-west1 has Cloud Run's lowest price tier."
  type        = string
  default     = "us-west1"
}

variable "deploy_services" {
  description = "Leave false for the first apply. Turn on once bootstrap.sh has run and images are pushed."
  type        = bool
  default     = false
}

variable "image_tag" {
  description = "Image tag used when a service is first created. The deploy workflow owns images after that."
  type        = string
  default     = "latest"
}

variable "portal_domain" {
  description = "Host name staff use, e.g. portal.example.com."
  type        = string
}

variable "booking_domain" {
  description = "Host name of the public booking and webhook API, e.g. book-api.example.com."
  type        = string
}

variable "dns_live" {
  description = "Turn on after both host names point at the load balancer. Keeps the Portal running and starts its uptime check."
  type        = bool
  default     = false
}

variable "alert_email" {
  description = "Address that receives outage and stuck-message alerts."
  type        = string
}

variable "tenant" {
  description = "The first practice."
  type = object({
    id     = string
    name   = string
    domain = string
  })
}

variable "staff" {
  description = "Google accounts allowed into the Portal, by email, with their role."
  type        = map(string)

  validation {
    condition     = length(var.staff) > 0 && contains(values(var.staff), "Admin")
    error_message = "List at least one Admin, or nobody can manage the practice."
  }
}

variable "google_oauth_client_id" {
  description = "OAuth web client used for staff sign-in. Its redirect URI is https://<portal_domain>/signin-google."
  type        = string
}

variable "database_tier" {
  description = "Cloud SQL machine type. db-g1-small is for setup and testing: Google gives it no uptime commitment. Use db-custom-1-3840 before the practice relies on it."
  type        = string
  default     = "db-g1-small"
}

variable "database_high_availability" {
  description = "Keep a standby in a second zone. Doubles the database price; turn on before the practice relies on it."
  type        = bool
  default     = false
}

variable "github_repository" {
  description = "Repository whose main branch may deploy."
  type        = string
  default     = "aurelianware/clouddentaloffice"
}

variable "extra_env" {
  description = "Extra settings per service (portal, scheduling, intake) for optional features."
  type        = map(map(string))
  default     = {}

  validation {
    condition     = alltrue([for service in keys(var.extra_env) : contains(["portal", "scheduling", "intake"], service)])
    error_message = "extra_env keys must be portal, scheduling or intake."
  }
}

variable "extra_secret_env" {
  description = "Extra settings per service whose value is a Secret Manager secret: setting name to secret name. bootstrap.sh asks for the values."
  type        = map(map(string))
  default     = {}

  validation {
    condition     = alltrue([for service in keys(var.extra_secret_env) : contains(["portal", "scheduling", "intake"], service)])
    error_message = "extra_secret_env keys must be portal, scheduling or intake."
  }
}
