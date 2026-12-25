# Services are created in the order they call each other: patient-api, scheduling,
# gateway, portal. The claims, eligibility, ERA, auth, prescription and vision services
# are left out on purpose; see docs/operations/google-cloud-deployment.md.
locals {
  services = var.deploy_services ? 1 : 0
  images   = "${var.region}-docker.pkg.dev/${var.project_id}/${google_artifact_registry_repository.images.repository_id}"

  # Each password is supplied separately, as PGPASSWORD. At most 6 instances run at once,
  # so the pools stay within the 50 connections the smallest database allows.
  database = {
    for name in ["portal", "scheduling", "intake"] : name =>
    "Host=/cloudsql/${google_sql_database_instance.main.connection_name};Database=cdo_${name};Username=cdo_${name};Maximum Pool Size=6"
  }

  # Zocdoc's webhooks reach scheduling through Pub/Sub, which can't wake a sleeping service.
  zocdoc_webhooks = anytrue([
    for key in keys(merge(lookup(var.extra_env, "intake", {}), lookup(var.extra_secret_env, "intake", {}))) :
    startswith(key, "ZocdocWebhooks__")
  ])

  pubsub = {
    ServiceBus__Provider        = "PubSub"
    ServiceBus__PubSubProjectId = var.project_id
  }
  jwt = {
    Jwt__Issuer   = "CloudDentalOffice"
    Jwt__Audience = "CloudDentalOfficeUsers"
  }

  # Shared by the two copies of the Portal image.
  portal_env = merge(local.jwt, {
    ASPNETCORE_ENVIRONMENT               = "Production"
    Database__Provider                   = "PostgreSQL"
    Database__UseMigrations              = "false"
    ConnectionStrings__DefaultConnection = local.database["portal"]
    DataProtection__PersistToDatabase    = "true"
    InitialTenant__Enabled               = "true"
    InitialTenant__TenantId              = var.tenant.id
    InitialTenant__Name                  = var.tenant.name
    InitialTenant__Domain                = var.tenant.domain
    AzureAd__Enabled                     = "false"
    StaffAuth__Enabled                   = "true"
    StaffAuth__Provider                  = "Google"
    StaffAuth__TenantId                  = var.tenant.id
    StaffAuth__Google__ClientId          = var.google_oauth_client_id
    InternalApi__Clients__0__TenantId    = var.tenant.id
  })
  portal_secret_env = {
    PGPASSWORD                      = "database-password-portal"
    Jwt__Key                        = "jwt-key"
    InternalApi__Clients__0__ApiKey = "patient-api-key"
    StaffAuth__Google__ClientSecret = "google-oauth-client-secret"
  }
  staff_env = merge([
    for index, email in sort(keys(var.staff)) : {
      "StaffAuth__Users__${index}__Email" = email
      "StaffAuth__Users__${index}__Role"  = var.staff[email]
    }
  ]...)
}

# The Portal image again, publishing only its internal patient lookup port. Cloud Run
# publishes one port per service, and this one must never be reachable from outside.
module "patient_api" {
  count               = local.services
  source              = "./modules/service"
  name                = "patient-api"
  region              = var.region
  image               = "${local.images}/portal:${var.image_tag}"
  port                = 5091
  service_account     = google_service_account.app["patient-api"].email
  subnetwork          = google_compute_subnetwork.services.id
  database_connection = google_sql_database_instance.main.connection_name
  invokers            = { scheduling = google_service_account.app["scheduling"].email }
  memory              = "1Gi"
  max_instances       = 1
  env                 = merge(local.portal_env, { BackgroundWorkers__Enabled = "false" })
  secret_env          = local.portal_secret_env
}

module "scheduling" {
  count               = local.services
  source              = "./modules/service"
  name                = "scheduling-service"
  region              = var.region
  image               = "${local.images}/scheduling-service:${var.image_tag}"
  port                = 5102
  service_account     = google_service_account.app["scheduling"].email
  subnetwork          = google_compute_subnetwork.services.id
  database_connection = google_sql_database_instance.main.connection_name
  invokers = {
    gateway = google_service_account.app["gateway"].email
    intake  = google_service_account.app["intake"].email
    waker   = google_service_account.waker.email
  }
  # Consumes Pub/Sub for as long as it is awake. It sleeps about 15 minutes after the last
  # request. A website booking checks its time slot here first, so it wakes its own consumer;
  # wake.tf covers retries and the daily search report.
  always_on     = true
  min_instances = local.zocdoc_webhooks ? 1 : 0
  max_instances = 2
  startup_path  = "/health"
  liveness_path = "/health"
  env = merge(local.jwt, local.pubsub, {
    ASPNETCORE_ENVIRONMENT                        = "Production"
    DatabaseProvider                              = "PostgreSQL"
    ConnectionStrings__SchedulingDb               = local.database["scheduling"]
    CloudRun__PrivateServices__0                  = module.patient_api[0].uri
    Services__PatientService                      = module.patient_api[0].uri
    Services__PatientServiceClients__0__TenantId  = var.tenant.id
    InternalApi__PublicIntakeClients__0__TenantId = var.tenant.id
  }, lookup(var.extra_env, "scheduling", {}))
  secret_env = merge({
    PGPASSWORD                                  = "database-password-scheduling"
    Jwt__Key                                    = "jwt-key"
    PublicAvailability__SlotTokenKey            = "availability-slot-key"
    Services__PatientServiceClients__0__ApiKey  = "patient-api-key"
    InternalApi__PublicIntakeClients__0__ApiKey = "public-scheduling-key"
  }, lookup(var.extra_secret_env, "scheduling", {}))
}

module "gateway" {
  count           = local.services
  source          = "./modules/service"
  name            = "api-gateway"
  region          = var.region
  image           = "${local.images}/api-gateway:${var.image_tag}"
  port            = 5200
  service_account = google_service_account.app["gateway"].email
  subnetwork      = google_compute_subnetwork.services.id
  invokers        = { portal = google_service_account.app["portal"].email }
  startup_path    = "/health"
  env = {
    ASPNETCORE_ENVIRONMENT                                                     = "Production"
    CloudRun__PrivateServices__0                                               = module.scheduling[0].uri
    ReverseProxy__Clusters__scheduling-cluster__Destinations__primary__Address = module.scheduling[0].uri
  }
}

module "portal" {
  count               = local.services
  source              = "./modules/service"
  name                = "portal"
  region              = var.region
  image               = "${local.images}/portal:${var.image_tag}"
  port                = 5000
  public              = true
  service_account     = google_service_account.app["portal"].email
  subnetwork          = google_compute_subnetwork.services.id
  database_connection = google_sql_database_instance.main.connection_name
  memory              = "1Gi"
  always_on           = true
  min_instances       = var.dns_live ? 1 : 0 # sleeps until the practice uses it
  # Open pages live in one instance's memory, and Cloud Run's session affinity is only
  # best effort. One instance guarantees a dropped browser finds its page again.
  max_instances    = 1
  session_affinity = true
  request_timeout  = "3600s" # the longest a live browser connection can last
  startup_path     = "/health/ready"
  liveness_path    = "/health/live"
  env = merge(local.portal_env, local.staff_env, local.pubsub, {
    # TLS ends at Google's front end; without this, sign-in would build http:// addresses.
    ASPNETCORE_FORWARDEDHEADERS_ENABLED = "true"
    ApiGateway__BaseUrl                 = module.gateway[0].uri
    CloudRun__PrivateServices__0        = module.gateway[0].uri
    Stedi__SecretManagerProjectId       = var.project_id
    CoverageIntake__LinkBaseUrl         = "https://${var.booking_domain}"
  }, lookup(var.extra_env, "portal", {}))
  secret_env = merge(local.portal_secret_env, {
    CoverageIntake__SigningKey = "coverage-intake-key"
  }, lookup(var.extra_secret_env, "portal", {}))
}

module "intake" {
  count               = local.services
  source              = "./modules/service"
  name                = "intake-service"
  region              = var.region
  image               = "${local.images}/intake-service:${var.image_tag}"
  port                = 5109
  public              = true
  service_account     = google_service_account.app["intake"].email
  subnetwork          = google_compute_subnetwork.services.id
  database_connection = google_sql_database_instance.main.connection_name
  always_on           = true # delivers stored webhooks between requests, for as long as it is awake
  max_instances       = 2
  startup_path        = "/health/ready"
  liveness_path       = "/health/live"
  env = merge(local.pubsub, {
    ASPNETCORE_ENVIRONMENT                          = "Production"
    DatabaseProvider                                = "PostgreSQL"
    ConnectionStrings__IntakeDb                     = local.database["intake"]
    PlatformProxyHops                               = "2"
    CloudRun__PrivateServices__0                    = module.scheduling[0].uri
    Services__SchedulingService                     = module.scheduling[0].uri
    Services__SchedulingServiceClients__0__TenantId = var.tenant.id
    PublicBooking__Enabled                          = "true"
    PublicBooking__RequireAvailabilitySelection     = "true"
    PublicBooking__Source                           = var.tenant.domain
    PublicBooking__Clients__0__TenantId             = var.tenant.id
    IntegrationInbox__AdminClients__0__TenantId     = var.tenant.id
  }, lookup(var.extra_env, "intake", {}))
  secret_env = merge({
    PGPASSWORD                                    = "database-password-intake"
    PublicBooking__Clients__0__ApiKey             = "booking-api-key"
    Services__SchedulingServiceClients__0__ApiKey = "public-scheduling-key"
    IntegrationInbox__AdminClients__0__ApiKey     = "inbox-admin-key"
    CoverageIntake__SigningKey                    = "coverage-intake-key"
  }, lookup(var.extra_secret_env, "intake", {}))
}
