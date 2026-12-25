locals {
  # Topic => its consumer. The names come from ServiceBusOptions in the app.
  topics = {
    booking-requests        = "scheduling"
    scheduling-availability = "zocdoc"
    zocdoc-webhooks         = "scheduling"
    appointment-lifecycle   = "zocdoc"
    stripe-webhooks         = "portal"
    coverage-intake         = "portal"
  }

  publishers = {
    intake     = ["booking-requests", "zocdoc-webhooks", "stripe-webhooks", "coverage-intake"]
    scheduling = ["scheduling-availability", "appointment-lifecycle"]
  }
  consumers = {
    scheduling = ["booking-requests", "scheduling-availability", "zocdoc-webhooks", "appointment-lifecycle"]
    portal     = ["stripe-webhooks", "coverage-intake"]
  }

  publish_grants = merge([for service, topics in local.publishers : { for topic in topics : "${service}/${topic}" => { service = service, topic = topic } }]...)
  consume_grants = merge([for service, topics in local.consumers : { for topic in topics : "${service}/${topic}" => { service = service, topic = topic } }]...)

  message_retention = "1209600s" # 14 days, as on Service Bus
  pubsub_agent      = "serviceAccount:service-${data.google_project.this.number}@gcp-sa-pubsub.iam.gserviceaccount.com"
}

resource "google_pubsub_topic" "main" {
  for_each = local.topics
  name     = each.key
  message_storage_policy {
    allowed_persistence_regions = [var.region]
  }
  depends_on = [google_project_service.apis]
}

resource "google_pubsub_topic" "dead_letter" {
  for_each = local.topics
  name     = "${each.key}-dead-letter"
  message_storage_policy {
    allowed_persistence_regions = [var.region]
  }
  depends_on = [google_project_service.apis]
}

resource "google_pubsub_subscription" "main" {
  for_each                   = local.topics
  name                       = "${each.key}-${each.value}" # PubSubMessageSubscriber.SubscriptionId
  topic                      = google_pubsub_topic.main[each.key].id
  ack_deadline_seconds       = 60
  message_retention_duration = local.message_retention
  expiration_policy {
    ttl = ""
  }
  retry_policy {
    minimum_backoff = "10s"
    maximum_backoff = "600s"
  }
  dead_letter_policy {
    dead_letter_topic     = google_pubsub_topic.dead_letter[each.key].id
    max_delivery_attempts = 10
  }
}

# Holds failed messages until someone looks at them. monitoring.tf alerts on it.
resource "google_pubsub_subscription" "dead_letter" {
  for_each                   = local.topics
  name                       = "${each.key}-dead-letter-inspect"
  topic                      = google_pubsub_topic.dead_letter[each.key].id
  ack_deadline_seconds       = 60
  message_retention_duration = local.message_retention
  expiration_policy {
    ttl = ""
  }
}

resource "google_pubsub_topic_iam_member" "publish" {
  for_each = local.publish_grants
  topic    = google_pubsub_topic.main[each.value.topic].id
  role     = "roles/pubsub.publisher"
  member   = "serviceAccount:${google_service_account.app[each.value.service].email}"
}

resource "google_pubsub_subscription_iam_member" "consume" {
  for_each     = local.consume_grants
  subscription = google_pubsub_subscription.main[each.value.topic].id
  role         = "roles/pubsub.subscriber"
  member       = "serviceAccount:${google_service_account.app[each.value.service].email}"
}

resource "google_pubsub_topic_iam_member" "dead_letter" {
  for_each = local.consume_grants
  topic    = google_pubsub_topic.dead_letter[each.value.topic].id
  role     = "roles/pubsub.publisher"
  member   = "serviceAccount:${google_service_account.app[each.value.service].email}"
}

# Pub/Sub itself moves a message after 10 failed deliveries.
resource "google_pubsub_topic_iam_member" "agent_dead_letter" {
  for_each = local.topics
  topic    = google_pubsub_topic.dead_letter[each.key].id
  role     = "roles/pubsub.publisher"
  member   = local.pubsub_agent
}

resource "google_pubsub_subscription_iam_member" "agent_ack" {
  for_each     = local.topics
  subscription = google_pubsub_subscription.main[each.key].id
  role         = "roles/pubsub.subscriber"
  member       = local.pubsub_agent
}
