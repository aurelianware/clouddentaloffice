# The only way in from the internet. Certificates are issued through a DNS record, so
# they are ready before either host name is pointed here.
locals {
  public_hosts = {
    portal = var.portal_domain
    intake = var.booking_domain
  }
}

resource "google_compute_global_address" "public" {
  name       = "clouddental"
  depends_on = [google_project_service.apis]
}

resource "google_certificate_manager_dns_authorization" "public" {
  for_each   = local.public_hosts
  name       = each.key
  domain     = each.value
  depends_on = [google_project_service.apis]
}

resource "google_certificate_manager_certificate" "public" {
  for_each = local.public_hosts
  name     = each.key
  managed {
    domains            = [each.value]
    dns_authorizations = [google_certificate_manager_dns_authorization.public[each.key].id]
  }
}

resource "google_certificate_manager_certificate_map" "public" {
  name       = "clouddental"
  depends_on = [google_project_service.apis]
}

resource "google_certificate_manager_certificate_map_entry" "public" {
  for_each     = local.public_hosts
  name         = each.key
  map          = google_certificate_manager_certificate_map.public.name
  hostname     = each.value
  certificates = [google_certificate_manager_certificate.public[each.key].id]
}

resource "google_compute_region_network_endpoint_group" "public" {
  for_each              = var.deploy_services ? { portal = module.portal[0].name, intake = module.intake[0].name } : {}
  name                  = each.key
  region                = var.region
  network_endpoint_type = "SERVERLESS"
  cloud_run {
    service = each.value
  }
}

resource "google_compute_backend_service" "public" {
  for_each              = google_compute_region_network_endpoint_group.public
  name                  = each.key
  load_balancing_scheme = "EXTERNAL_MANAGED"
  protocol              = "HTTPS"
  backend {
    group = each.value.id
  }
}

resource "google_compute_url_map" "https" {
  count = local.services
  name  = "clouddental"

  # Any other host name, or the bare address, goes to the Portal's sign-in.
  default_url_redirect {
    host_redirect  = var.portal_domain
    https_redirect = true
    strip_query    = true
  }

  dynamic "host_rule" {
    for_each = local.public_hosts
    content {
      hosts        = [host_rule.value]
      path_matcher = host_rule.key
    }
  }
  dynamic "path_matcher" {
    for_each = local.public_hosts
    content {
      name            = path_matcher.key
      default_service = google_compute_backend_service.public[path_matcher.key].id
    }
  }
}

resource "google_compute_ssl_policy" "public" {
  name            = "clouddental"
  profile         = "MODERN"
  min_tls_version = "TLS_1_2"
  depends_on      = [google_project_service.apis]
}

resource "google_compute_target_https_proxy" "public" {
  count           = local.services
  name            = "clouddental"
  url_map         = google_compute_url_map.https[0].id
  certificate_map = "//certificatemanager.googleapis.com/${google_certificate_manager_certificate_map.public.id}"
  ssl_policy      = google_compute_ssl_policy.public.id
}

resource "google_compute_global_forwarding_rule" "https" {
  count                 = local.services
  name                  = "clouddental-https"
  load_balancing_scheme = "EXTERNAL_MANAGED"
  ip_address            = google_compute_global_address.public.id
  port_range            = "443"
  target                = google_compute_target_https_proxy.public[0].id
}

resource "google_compute_url_map" "http" {
  count = local.services
  name  = "clouddental-http"
  default_url_redirect {
    https_redirect = true
    strip_query    = false
  }
}

resource "google_compute_target_http_proxy" "public" {
  count   = local.services
  name    = "clouddental"
  url_map = google_compute_url_map.http[0].id
}

resource "google_compute_global_forwarding_rule" "http" {
  count                 = local.services
  name                  = "clouddental-http"
  load_balancing_scheme = "EXTERNAL_MANAGED"
  ip_address            = google_compute_global_address.public.id
  port_range            = "80"
  target                = google_compute_target_http_proxy.public[0].id
}
