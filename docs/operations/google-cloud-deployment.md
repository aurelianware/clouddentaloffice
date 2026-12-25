# Running on Google Cloud

Cloud Dental Office runs on Cloud Run with a private PostgreSQL database. Everything is described in `infrastructure/gcp` and created with Terraform. The Azure setup in `infrastructure/azure` is unchanged until cutover.

## What gets created

```text
internet ── load balancer (TLS) ─┬─ portal ───────── api-gateway ── scheduling-service ── patient-api
                                 └─ intake-service ───────────────────────┘
             Cloud SQL (private address) · Pub/Sub · Secret Manager · alerts by email
```

| Piece | Choice | Why |
|---|---|---|
| Staff sign-in | The Portal signs staff in with Google and checks its allowlist on every request | Azure Container Apps did this in front of the app and passed the user in a header. Cloud Run doesn't, so anyone could send that header; the Portal ignores it here and refuses to start on Cloud Run in the old mode |
| Private services | Callable only from the private network and only by the services listed in `services.tf`, each with a Google-issued identity | On Azure any app in the environment could call any other |
| `patient-api` | The Portal image a second time, publishing only the internal patient lookup | Cloud Run publishes one port per service |
| Portal instances | Exactly one, always running once `dns_live` is on | Open pages live in that instance's memory |
| Other services | Sleep about 15 minutes after their last request; a scheduled job wakes scheduling and intake every three hours | Nobody pays for idle hours. The first request after a quiet spell waits a few seconds. Messages that fail are retried at the next wake-up. Turning on Zocdoc webhooks keeps scheduling running |
| Live connections | Cut by Cloud Run after 60 minutes at most | The page reconnects by itself and keeps unsaved work |
| Database logins | One per service, each limited to its own database | The public intake service can't reach patient records. On Azure every service used the administrator login |
| Backups | Daily for 30 days, stored outside the region, plus recovery to any second of the last 7 days | Azure kept 7 days in one region |
| Alerts | Site down, failing requests, stuck or failed messages, database disk and CPU | None on Azure |

The claims, eligibility, ERA, auth, prescription and vision services are **not** deployed. The Portal doesn't call the first four, and `eligibility` answers "active coverage" for everyone. Prescription and vision run on mock providers: they would show made-up results on real patients, so their Portal pages show an error until they are backed by real ones.

## Set it up

You need Owner on the project. [Cloud Shell](https://shell.cloud.google.com) has the tools (`terraform`, `gcloud`, `jq`, `openssl`).

1. **Create a project** with billing on, used for nothing else.
2. **Accept Google's HIPAA agreement** on the [privacy page](https://console.cloud.google.com/iam-admin/privacy) before any patient data arrives. It's under "HIPAA Business Associate Addendum".
3. **Create the sign-in client** under [Google Auth Platform](https://console.cloud.google.com/auth/clients): audience *External* and published, type *Web application*, redirect URI `https://<portal host name>/signin-google`. Keep the client secret for step 6.
4. **Create a bucket for Terraform's state** and start Terraform:

   ```bash
   git clone https://github.com/aurelianware/clouddentaloffice && cd clouddentaloffice/infrastructure/gcp
   gcloud config set project PROJECT_ID
   gcloud storage buckets create gs://PROJECT_ID-terraform --location us-west1 \
     --uniform-bucket-level-access --public-access-prevention
   gcloud storage buckets update gs://PROJECT_ID-terraform --versioning
   terraform init -backend-config="bucket=PROJECT_ID-terraform" -backend-config="prefix=clouddental"
   ```

5. **Fill in `terraform.tfvars`** from `terraform.tfvars.example`. Git ignores it, because this repository is public; keep a copy. Then create everything except the services (about 15 minutes, mostly the database):

   ```bash
   gcloud services enable cloudresourcemanager.googleapis.com serviceusage.googleapis.com
   terraform apply
   ```

6. **Set the secrets and create the databases** with `./bootstrap.sh`. It generates the internal keys and asks for the rest. For `booking-api-key`, use the key the practice website already sends, so the website needs no change.
7. **Push the images.** Add the four values from `terraform output github_variables` as [repository variables](https://github.com/aurelianware/clouddentaloffice/settings/variables/actions), then run the *Deploy to Google Cloud* workflow on `main`. From then on it also runs after every merge.
8. **Start the services:** set `deploy_services = true` and run `terraform apply` again.

Steps 5 to 8 can be repeated safely. Later changes to settings go through `terraform.tfvars` and `terraform apply`; the workflow only changes images. To replace a secret, add a new version in Secret Manager and redeploy the services that use it.

## Check it before cutover

Nothing public points here yet, so talk to the load balancer directly:

```bash
ip=$(terraform output -raw load_balancer_ip)
curl --resolve portal.example.com:443:$ip https://portal.example.com/health/ready     # Healthy
curl --resolve book-api.example.com:443:$ip https://book-api.example.com/health/ready # Healthy
curl -s -o /dev/null -w '%{http_code}\n' --resolve portal.example.com:443:$ip \
  -H 'X-MS-CLIENT-PRINCIPAL: e30=' https://portal.example.com/api/patient-statements   # 401
```

The certificates must be ready first: add the CNAME records from `terraform output certificate_dns_records`. To use the Portal itself before cutover, add its host name with the load balancer's address to your computer's hosts file. Then check, with made-up patients:

- [ ] Sign in and out. An account that isn't on the staff list is refused.
- [ ] Add a patient, book an appointment, and see it on the calendar.
- [ ] Send a booking through the public API and approve it in the Portal.
- [ ] Leave an edit form open for over an hour. It reconnects and keeps the text.
- [ ] In the intake service's request logs, the rate limit is per visitor: repeated calls from one computer get `429` while another still gets through.
- [ ] Run `./restore-test.sh`. Repeat it every few months.
- [ ] Set `database_tier = "db-custom-1-3840"` and apply (the database is offline for about a minute). The small one used for setup has [no uptime commitment and isn't meant for production](https://docs.cloud.google.com/sql/docs/postgres/instance-settings).
- [ ] Optional: set `database_high_availability = true` for a standby database.

## Cut over

Start with an empty database and import from Dentrix; no Azure data is copied.

The Azure subscription was found disabled on 2026-12-25, so don't count on the old site being up, either to read from or to return to. **Website bookings and Zocdoc messages that arrived there stay there.** If any are still needed, re-enable the subscription first. Microsoft [deletes a cancelled subscription's data](https://learn.microsoft.com/en-us/azure/cost-management-billing/manage/cancel-azure-subscription) 30 to 90 days after cancellation, so decide this early.

Until cutover, website bookings reach the practice only by email. Confirm that `RESEND_API_KEY`, `CONTACT_TO_EMAIL` and `CONTACT_FROM_EMAIL` are set for the website in Cloudflare Pages.

1. A day before, lower the TTL of both host names to 5 minutes in Cloudflare.
2. Answer the website booking requests that arrived by email. If the Azure subscription has been re-enabled, clear the ones waiting in the old Portal too.
3. Point both host names at `load_balancer_ip` with A records set to **DNS only**. Cloudflare's proxy would otherwise handle patient data without an agreement in place.
4. Check both `/health/ready` addresses, sign in, and make one test booking from the website.
5. Set `dns_live = true` and run `terraform apply`. This starts the outage alerts.
6. Set the *Deploy to Azure Container Apps* workflow to disabled in GitHub Actions, or each merge keeps trying to deploy there. While the subscription is disabled, every run fails.

**If something goes wrong**, there is no old site to switch back to while Azure is disabled. Remove `CLOUDDENTAL_API_BASE` from the website's Cloudflare Pages settings and redeploy it, so bookings go to the practice by email, and keep using Dentrix while you fix it. A bad release can be undone by sending traffic to the previous Cloud Run revision. If Azure has been re-enabled, you can also restore the old DNS records and that workflow; anything entered on Google Cloud in the meantime has to be re-entered.

Before the Azure data is deleted, decide whether it holds records you may be required to keep. If it does, re-enable the subscription, export the database once, and store the file somewhere encrypted. Then close the subscription.

## Not carried over

These ran on Azure and need a decision, not just a setting:

- **Patient email** went through Azure Communication Services. Use any SMTP provider that signs a HIPAA agreement, with the `ReviewOutreach__Email__*` settings in `extra_env`.
- **Payment estimates and CloudHealthOffice eligibility** call an API hosted on Azure Container Apps. They are off here. Eligibility through Stedi doesn't depend on it: add each practice's key as a secret named `stedi-apikey-{tenant}`.
- **Zocdoc and Search Console** use the same settings as before. `terraform.tfvars.example` shows Zocdoc.

## When something breaks

| Symptom | Look at |
|---|---|
| Portal unreachable | `gcloud run services logs read portal --region us-west1`, then the database's state in the console |
| A release went wrong | `gcloud run services update-traffic SERVICE --region us-west1 --to-revisions REVISION=100`. Undo with `--to-latest` after the fix, or later releases get no traffic |
| Alert: a message needs attention | The subscription ending in `-dead-letter-inspect`; each message carries a `deadLetterReason`. It may contain patient details. After fixing the cause, publish it again to the original topic |
| Lost or damaged data | Copy the database as it was just before, as `restore-test.sh` does, and take the records from the copy |

## Cost

Estimates per month at list prices, checked December 2026 against [Cloud Run](https://cloud.google.com/run/pricing), [Cloud SQL](https://cloud.google.com/sql/pricing) and [load balancer](https://cloud.google.com/load-balancing/pricing) prices:

| | Setup and testing | In daily use |
|---|---|---|
| Portal | $5 | $53 |
| Scheduling, intake, gateway, patient lookup | $5 | $23 |
| Cloud Run free allowance | -$5 | -$5 |
| Database, with storage and backups | $31 | $55 |
| Load balancer | $18 | $18 |
| Images, logs, secrets and small items | $5 | $5 |
| **Total** | **about $60** | **about $150** |

The database amounts use Google's Iowa prices. The daily-use column assumes scheduling is awake about 200 hours a month and intake about 100. A standby database adds about $50, and Zocdoc webhooks about $35. The load balancer is only billed once `deploy_services` is on. Set a [budget alert](https://console.cloud.google.com/billing/budgets).

A likely next saving is [Cloud Run instances](https://docs.cloud.google.com/run/docs/instances/create-and-manage-instances), about $6 a month for each service that stays on. They are in preview, and Google says [not to use previews with patient data](https://docs.cloud.google.com/docs/security/compliance/hipaa). Look again when they become generally available.
