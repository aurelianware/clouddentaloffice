terraform {
  required_version = ">= 1.9"

  # Bucket and prefix come from -backend-config; see docs/operations/google-cloud-deployment.md.
  backend "gcs" {}

  required_providers {
    google = {
      source  = "hashicorp/google"
      version = "~> 8.0"
    }
  }
}

provider "google" {
  project = var.project_id
  region  = var.region
}

data "google_project" "this" {
  project_id = var.project_id
}
