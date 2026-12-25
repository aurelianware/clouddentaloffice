using CloudDentalOffice.Portal.Services.Auth;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Identity.Web;
using Microsoft.Identity.Web.UI;
using System.Security.Claims;
using CloudDentalOffice.Portal.Services;
using CloudDentalOffice.Portal.Services.Tenancy;
using CloudDentalOffice.Portal.Data;
using CloudDentalOffice.Portal.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using MudBlazor;
using MudBlazor.Services;
using CloudDentalOffice.CloudRun;
using CloudDentalOffice.Messaging;
using Microsoft.AspNetCore.DataProtection;
using CloudDentalOffice.Portal.Services.Stedi;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddServerSideBlazor(options =>
{
    options.DetailedErrors = builder.Environment.IsDevelopment();
    // Hold disconnected circuits long enough that a phone whose tab is backgrounded
    // (screen lock, app switch, brief signal loss) can rejoin the SAME circuit when
    // it comes back, so in-progress edit forms and dialogs are restored instead of
    // being lost to a reload. The client retry window in _Host.cshtml is aligned to
    // this period.
    options.DisconnectedCircuitRetentionPeriod = TimeSpan.FromMinutes(4);
    options.DisconnectedCircuitMaxRetained = 100;
    options.JSInteropDefaultCallTimeout = TimeSpan.FromMinutes(1);
    options.MaxBufferedUnacknowledgedRenderBatches = 10;
})
.AddCircuitOptions(options =>
{
    if (builder.Environment.IsDevelopment())
    {
        options.DetailedErrors = true;
    }
});

// Configure SignalR Hub options
builder.Services.Configure<Microsoft.AspNetCore.SignalR.HubOptions>(options =>
{
    options.ClientTimeoutInterval = TimeSpan.FromMinutes(2);
    options.HandshakeTimeout = TimeSpan.FromSeconds(30);
    options.KeepAliveInterval = TimeSpan.FromSeconds(15);
    options.MaximumReceiveMessageSize = 128 * 1024; // 128KB
});

// Configure MudBlazor with custom theme for better button text readability
builder.Services.AddMudServices(config =>
{
    config.SnackbarConfiguration.PositionClass = Defaults.Classes.Position.BottomRight;
    config.SnackbarConfiguration.ShowCloseIcon = true;
    config.SnackbarConfiguration.VisibleStateDuration = 5000;
});

// Add custom theme provider
builder.Services.AddScoped<MudThemeProvider>();

builder.Services.AddHttpContextAccessor();

// Configure Authentication: Azure AD Multi-tenant (primary) + JWT Bearer (fallback for APIs)
var azureAdEnabled = builder.Configuration.GetValue("AzureAd:Enabled", false);
var authBuilder = builder.Services.AddAuthentication(options =>
{
    if (azureAdEnabled)
    {
        // Azure AD is primary authentication for Blazor Server
        // AddMicrosoftIdentityWebApp (below) registers the Cookies scheme internally
        options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
    }
    else
    {
        // Fallback to JWT for development/testing
        options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
    }
});

// Only register Cookies scheme explicitly when Azure AD is disabled.
// When Azure AD is enabled, AddMicrosoftIdentityWebApp registers "Cookies" internally —
// registering it here too causes "Scheme already exists: Cookies" at startup.
if (!azureAdEnabled)
{
    authBuilder.AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
    {
        options.LoginPath = "/Account/Login";
        options.LogoutPath = "/Account/Logout";
        options.AccessDeniedPath = "/Account/AccessDenied";
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
    });
}

authBuilder.AddJwtBearer();
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<JwtSettings>((options, jwtSettings) =>
        options.TokenValidationParameters = jwtSettings.CreateValidationParameters());

// Google Cloud: the Portal signs staff in with Google itself (StaffAuth:Provider = Google).
StaffGoogleSignIn.Add(builder, authBuilder);

// Configure Azure AD Multi-tenant (if enabled)
if (azureAdEnabled)
{
    authBuilder.AddMicrosoftIdentityWebApp(builder.Configuration.GetSection("AzureAd"))
        .EnableTokenAcquisitionToCallDownstreamApi()
        .AddInMemoryTokenCaches();

    // Handle post-authentication user provisioning
    builder.Services.Configure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, options =>
    {
        options.Events ??= new OpenIdConnectEvents();
        options.Events.OnTokenValidated = async context =>
        {
            var dbContext = context.HttpContext.RequestServices.GetRequiredService<CloudDentalDbContext>();
            var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>();

            // Extract Azure AD claims
            var azureAdObjectId = context.Principal?.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")?.Value
                ?? context.Principal?.FindFirst("oid")?.Value;
            var azureAdUpn = context.Principal?.FindFirst("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/upn")?.Value
                ?? context.Principal?.FindFirst("preferred_username")?.Value;
            var azureAdTenantId = context.Principal?.FindFirst("http://schemas.microsoft.com/identity/claims/tenantid")?.Value
                ?? context.Principal?.FindFirst("tid")?.Value;
            var email = context.Principal?.FindFirst(ClaimTypes.Email)?.Value ?? azureAdUpn;
            var name = context.Principal?.FindFirst(ClaimTypes.Name)?.Value ?? email;

            if (string.IsNullOrEmpty(azureAdObjectId) || string.IsNullOrEmpty(azureAdTenantId))
            {
                logger.LogWarning("Azure AD authentication succeeded but missing required claims (oid or tid)");
                context.Fail("Missing required Azure AD claims");
                return;
            }

            try
            {
                // Find or create organization for this Azure AD tenant
                var organization = await dbContext.Organizations
                    .FirstOrDefaultAsync(o => o.AzureAdTenantId == azureAdTenantId);

                if (organization == null)
                {
                    // First user from this tenant - create organization
                    logger.LogInformation("Creating new organization for Azure AD tenant: {TenantId}", azureAdTenantId);
                    
                    var domain = email?.Contains("@") == true ? email.Split('@')[1] : null;
                    
                    organization = new Organization
                    {
                        TenantId = Guid.NewGuid().ToString(),
                        AzureAdTenantId = azureAdTenantId,
                        Name = domain ?? "New Organization",
                        Domain = domain,
                        Plan = "trial",
                        IsActive = true,
                        CreatedAt = DateTime.UtcNow,
                        TrialExpiresAt = DateTime.UtcNow.AddDays(14)
                    };

                    dbContext.Organizations.Add(organization);
                    await dbContext.SaveChangesAsync();
                }

                // Find or create user
                var user = await dbContext.Users.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(u => u.AzureAdObjectId == azureAdObjectId);

                if (user == null)
                {
                    // New user - create account
                    logger.LogInformation("Creating new user for Azure AD object: {ObjectId}", azureAdObjectId);
                    
                    // First user in organization becomes admin
                    var isFirstUser = !await dbContext.Users.IgnoreQueryFilters()
                        .AnyAsync(u => u.OrganizationId == organization.Id);

                    user = new User
                    {
                        TenantId = organization.TenantId,
                        OrganizationId = organization.Id,
                        Email = email ?? $"{azureAdObjectId}@unknown.com",
                        FirstName = name?.Split(' ').FirstOrDefault() ?? "Unknown",
                        LastName = name?.Split(' ').Skip(1).FirstOrDefault() ?? "User",
                        Role = isFirstUser ? "Admin" : "Staff",
                        AzureAdObjectId = azureAdObjectId,
                        AzureAdUpn = azureAdUpn,
                        PasswordHash = null, // Azure AD users don't need password
                        CanInviteUsers = isFirstUser,
                        IsActive = true,
                        CreatedAt = DateTime.UtcNow,
                        LastLoginAt = DateTime.UtcNow
                    };

                    dbContext.Users.Add(user);
                    await dbContext.SaveChangesAsync();
                }
                else
                {
                    // Update last login timestamp
                    user.LastLoginAt = DateTime.UtcNow;
                    await dbContext.SaveChangesAsync();
                }

                // Add custom claims for application use
                var claims = new List<System.Security.Claims.Claim>
                {
                    new System.Security.Claims.Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                    new System.Security.Claims.Claim(ClaimTypes.Email, user.Email),
                    new System.Security.Claims.Claim(ClaimTypes.Role, user.Role),
                    new System.Security.Claims.Claim("TenantId", user.TenantId),
                    new System.Security.Claims.Claim("OrganizationId", user.OrganizationId?.ToString() ?? "")
                };

                var appIdentity = new ClaimsIdentity(claims);
                context.Principal?.AddIdentity(appIdentity);

                logger.LogInformation("User {Email} authenticated via Azure AD (Org: {OrgName})", 
                    user.Email, organization.Name);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error provisioning user from Azure AD");
                context.Fail("Error provisioning user account");
            }
        };
    });
}

// Add Razor Pages (needed for Microsoft.Identity.Web.UI)
builder.Services.AddRazorPages()
    .AddMicrosoftIdentityUI();

// Add HttpClient for API calls
builder.Services.AddHttpClient();

// Tenant resolution (Blazor Server-compatible)
// Background workers pin a tenant on their own scope; everything else uses the signed-in user's.
PinnedTenantScope.Register<BlazorTenantProvider>(builder.Services);

// Configure database
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection") 
    ?? builder.Configuration["Database:ConnectionString"]
    ?? "Server=localhost,1433;Database=CloudDentalOffice;User Id=sa;Password=YourStrong@Password123;TrustServerCertificate=True";
var databaseProvider = builder.Configuration["Database:Provider"]
    ?? (builder.Environment.IsDevelopment() ? "Sqlite" : "PostgreSQL");

builder.Services.AddDbContext<CloudDentalDbContext>(options =>
    PortalDatabase.Configure(options, databaseProvider, connectionString, builder.Environment.IsDevelopment()));

// Health endpoints back the Container App liveness/readiness probes.
//   /health/live  — process is up. Runs no checks, so a transient database
//                   outage never trips liveness and restarts a healthy replica.
//   /health/ready — database is reachable. The ingress uses this to hold traffic
//                   away from a replica that cannot yet serve requests, instead
//                   of surfacing 5xx errors to end users.
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseReadinessHealthCheck>("database", tags: new[] { "ready" });


// Configure Azure Key Vault for secrets management (cloud-ready)
if (!builder.Environment.IsDevelopment())
{
    var keyVaultUrl = builder.Configuration["KeyVault:VaultUri"];
    if (!string.IsNullOrEmpty(keyVaultUrl))
    {
        builder.Configuration.AddAzureKeyVault(
            new Uri(keyVaultUrl),
            new Azure.Identity.DefaultAzureCredential());
    }
}

// Sign-in cookies are encrypted with the data protection keys. Containers lose theirs on
// every restart, so keep them in the database or each deployment signs everyone out.
var persistDataProtectionKeys = builder.Configuration.GetValue("DataProtection:PersistToDatabase", false);
if (persistDataProtectionKeys)
{
    builder.Services.AddDbContext<DataProtectionKeysDbContext>(options =>
        PortalDatabase.Configure(options, databaseProvider, connectionString, isDevelopment: false));
    builder.Services.AddDataProtection()
        .SetApplicationName("CloudDentalOffice.Portal")
        .PersistKeysToDbContext<DataProtectionKeysDbContext>();
}

builder.Services.AddCloudRunServiceIdentity(builder.Configuration);

// Add application services
// Patients live only in the Portal database. SchedulingService resolves Zocdoc patients
// through the Portal's internal match-or-create endpoint (InternalPatientApi).
builder.Services.AddScoped<IPatientService, PatientServiceImpl>();
builder.Services.AddScoped<IPatientCoverageService, PatientCoverageService>();
builder.AddInternalPatientApi();

// Prescription service: always use microservice mode (no monolith fallback).
// The service takes the tenant only from the forwarded staff bearer token.
var prescriptionGatewayUrl = builder.Configuration.GetValue<string>("ApiGateway:BaseUrl") ?? "http://localhost:5200";
builder.Services.AddHttpClient<CloudDentalOffice.Contracts.Prescriptions.IPrescriptionService, PrescriptionServiceHttpClient>(client =>
{
    client.BaseAddress = new Uri(prescriptionGatewayUrl);
    client.DefaultRequestHeaders.Add("Accept", "application/json");
    client.Timeout = TimeSpan.FromSeconds(30);
}).AddHttpMessageHandler<SchedulingTenantAuthorizationHandler>();

// Vision service: always use microservice mode.
// The service takes the tenant only from the forwarded staff bearer token.
var visionGatewayUrl = builder.Configuration.GetValue<string>("ApiGateway:BaseUrl") ?? "http://localhost:5200";
builder.Services.AddHttpClient<CloudDentalOffice.Contracts.Vision.IVisionService, VisionServiceHttpClient>(client =>
{
    client.BaseAddress = new Uri(visionGatewayUrl);
    client.DefaultRequestHeaders.Add("Accept", "application/json");
    client.Timeout = TimeSpan.FromSeconds(30);
}).AddHttpMessageHandler<SchedulingTenantAuthorizationHandler>();

builder.Services.AddTransient<SchedulingTenantAuthorizationHandler>();
builder.Services.AddHttpClient<IBookingRequestService, BookingRequestServiceHttpClient>(client =>
{
    client.BaseAddress = new Uri(visionGatewayUrl);
    client.DefaultRequestHeaders.Add("Accept", "application/json");
    client.Timeout = TimeSpan.FromSeconds(30);
}).AddHttpMessageHandler<SchedulingTenantAuthorizationHandler>();
builder.Services.AddTransient<SchedulingAdminAuthorizationHandler>();
builder.Services.AddHttpClient<ISchedulingIntegrationAdminClient, SchedulingIntegrationAdminClient>(client =>
{
    client.BaseAddress = new Uri(visionGatewayUrl);
    client.DefaultRequestHeaders.Add("Accept", "application/json");
    client.Timeout = TimeSpan.FromSeconds(30);
}).AddHttpMessageHandler<SchedulingAdminAuthorizationHandler>();
builder.Services.AddHttpClient<IPatientAcquisitionClient, PatientAcquisitionClient>(client =>
{
    client.BaseAddress = new Uri(visionGatewayUrl);
    client.DefaultRequestHeaders.Add("Accept", "application/json");
    client.Timeout = TimeSpan.FromSeconds(30);
}).AddHttpMessageHandler<SchedulingAdminAuthorizationHandler>();

// Remaining services still use monolith mode (migrate one at a time)
builder.Services.AddScoped<IClaimService, ClaimServiceImpl>();
builder.Services.AddScoped<PatientContextService>();
// Appointments are owned by the SchedulingService (same store the booking-request
// approval workflow writes to), reached through the API gateway with a scheduling
// tenant token — so approved and online-booked appointments show on the calendar.
builder.Services.AddHttpClient<IAppointmentService, AppointmentServiceHttpClient>(client =>
{
    client.BaseAddress = new Uri(visionGatewayUrl);
    client.DefaultRequestHeaders.Add("Accept", "application/json");
    client.Timeout = TimeSpan.FromSeconds(30);
}).AddHttpMessageHandler<SchedulingTenantAuthorizationHandler>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<PracticeTime>();
// Coverage verification: a worker keeps each upcoming appointment's dental coverage
// checked. It reads the schedule with a per-tenant service token (there is no user).
builder.Services.AddOptions<CoverageVerificationOptions>()
    .Bind(builder.Configuration.GetSection(CoverageVerificationOptions.SectionName))
    .ValidateDataAnnotations();
builder.Services.AddHttpClient<IScheduledAppointmentFeed, SchedulingAppointmentFeed>(client =>
{
    client.BaseAddress = new Uri(visionGatewayUrl);
    client.DefaultRequestHeaders.Add("Accept", "application/json");
    client.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddScoped<ICoverageVerificationSweep, CoverageVerificationSweep>();
builder.Services.AddScoped<ICoverageVerificationQueue, CoverageVerificationQueue>();
builder.Services.AddSingleton<ICoverageVerificationRunner, CoverageVerificationRunner>();
builder.Services.AddHostedService<CoverageVerificationWorker>();
// Pilot metrics: read-only numbers for the practice from what the Portal already records.
builder.Services.AddOptions<PilotMetricsOptions>()
    .Bind(builder.Configuration.GetSection(PilotMetricsOptions.SectionName))
    .ValidateDataAnnotations();
builder.Services.AddScoped<IPilotMetricsService, PilotMetricsService>();
// Coverage intake: emails patients with no coverage on file a signed link to the
// public IntakeService form; answers come back over Service Bus.
builder.Services.AddOptions<CoverageIntakeOptions>()
    .Bind(builder.Configuration.GetSection(CoverageIntakeOptions.SectionName))
    .ValidateDataAnnotations();
builder.Services.AddScoped<ICoverageIntakeService, CoverageIntakeService>();
builder.Services.AddScoped<ICoverageIntakeProcessor, CoverageIntakeProcessor>();
builder.Services.AddScoped<IWebsiteInsuranceCheckService, WebsiteInsuranceCheckService>();
builder.Services.AddHostedService<CoverageIntakeConsumer>();
builder.Services.AddEventPublishing(builder.Configuration);
builder.Services.Configure<ReviewEmailOptions>(builder.Configuration.GetSection(ReviewEmailOptions.SectionName));
builder.Services.Configure<PracticeEmailOptions>(builder.Configuration.GetSection(PracticeEmailOptions.SectionName));
builder.Services.Configure<ReviewOutreachWorkerOptions>(builder.Configuration.GetSection(ReviewOutreachWorkerOptions.SectionName));
builder.Services.AddScoped<IReviewOutreachEligibilityService, ReviewOutreachEligibilityService>();
builder.Services.AddScoped<IReviewOutreachScheduler, ReviewOutreachScheduler>();
builder.Services.AddScoped<IReviewOutreachDispatcher, ReviewOutreachDispatcher>();
builder.Services.AddScoped<IReviewOutreachSender, EmailReviewOutreachSender>();
builder.Services.AddHostedService<ReviewOutreachWorker>();
builder.Services.AddScoped<ITreatmentPlanService, TreatmentPlanService>();
builder.Services.AddScoped<IEdiService, EdiService>();
builder.Services.AddScoped<IProviderService, ProviderServiceImpl>();
builder.Services.AddScoped<IProcedureCodeService, ProcedureCodeServiceImpl>();
builder.Services.AddScoped<FeeScheduleService>();
builder.Services.AddScoped<DentrixPatientImportService>();
builder.Services.AddScoped<ImportRunService>();
builder.Services.AddScoped<DentrixComparisonService>();
builder.Services.AddScoped<IBillingService, BillingService>();
builder.Services.AddScoped<IPatientAccountService, PatientAccountService>();
builder.Services.AddScoped<IPatientResponsibilityService, PatientResponsibilityService>();
builder.Services.AddScoped<IPatientStatementService, PatientStatementService>();
builder.Services.AddScoped<IPaymentProcessorResolver, PaymentProcessorResolver>();
builder.Services.AddScoped<IPaymentCheckoutService, PaymentCheckoutService>();
builder.Services.AddScoped<IPaymentRefundService, PaymentRefundService>();
builder.Services.AddScoped<IPaymentReconciliationService, PaymentReconciliationService>();
builder.Services.AddScoped<IStripePaymentReconciliationService, StripePaymentReconciliationService>();
builder.Services.Configure<StripeReadinessOptions>(
    builder.Configuration.GetSection(StripeReadinessOptions.SectionName));
builder.Services.AddHttpClient<IStripeInboxStatusClient, StripeInboxStatusClient>(client =>
    client.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddScoped<IStripeProductionReadinessService, StripeProductionReadinessService>();
builder.Services.AddScoped<IPaymentAllocationService, PaymentAllocationService>();
builder.Services.AddScoped<IStripePaymentWebhookProcessor, StripePaymentWebhookProcessor>();
builder.Services.AddScoped<IStripeRefundWebhookProcessor, StripeRefundWebhookProcessor>();
builder.Services.AddScoped<IStripeDisputeWebhookProcessor, StripeDisputeWebhookProcessor>();
builder.Services.Configure<StripePaymentPostingOptions>(
    builder.Configuration.GetSection(StripePaymentPostingOptions.SectionName));
builder.Services.AddSingleton<StripePaymentMetrics>();
builder.Services.AddHostedService<StripePaymentWebhookConsumer>();
builder.Services.Configure<PatientCheckoutOptions>(builder.Configuration.GetSection(PatientCheckoutOptions.SectionName));
builder.Services.AddScoped<IPatientBalanceCheckoutService, PatientBalanceCheckoutService>();
builder.Services.AddScoped<IPatientBillingPortalService, PatientBillingPortalService>();
builder.Services.AddScoped<IStaffPatientBillingService, StaffPatientBillingService>();

// Billing HTTP boundary: staff endpoints are permission-bound, patient endpoints
// are identity-bound. Registers the named policies used by the billing route groups.
builder.Services.AddBillingAuthorization();
builder.Services.Configure<PatientBillingNotificationOptions>(
    builder.Configuration.GetSection(PatientBillingNotificationOptions.SectionName));
builder.Services.AddScoped<IPatientBillingNotificationService, PatientBillingNotificationService>();
builder.Services.AddScoped<IPatientBillingNotificationSender, EmailPatientBillingNotificationSender>();
builder.Services.AddScoped<IPatientBillingNotificationDispatcher, PatientBillingNotificationDispatcher>();
builder.Services.AddHostedService<PatientBillingNotificationWorker>();
builder.Services.AddScoped<IStripeCredentialProvider, ConfigurationStripeCredentialProvider>();
builder.Services.AddHttpClient<IStripeApiClient, StripeApiClient>(client =>
{
    client.BaseAddress = new Uri("https://api.stripe.com");
    client.Timeout = TimeSpan.FromSeconds(30);
    client.DefaultRequestHeaders.Add("Accept", "application/json");
});
builder.Services.AddScoped<IStripeConnectService, StripeConnectService>();
builder.Services.AddScoped<IPaymentProcessor, StripePaymentProcessor>();
builder.Services.AddScoped<IInsurancePlanService, InsurancePlanService>();
builder.Services.AddScoped<IClinicalChartService, ClinicalChartService>();

// Add EDI submission services
builder.Services.AddScoped<IEdiX12Service, EdiX12Service>();
builder.Services.AddScoped<IPracticeBillingProfileService, PracticeBillingProfileService>();
builder.Services.AddScoped<IEdiSftpService, EdiSftpService>();
builder.Services.AddScoped<ICloudHealthOfficeApiService, CloudHealthOfficeApiService>();
builder.Services.Configure<CloudHealthOfficeOptions>(builder.Configuration.GetSection("CloudHealthOffice"));
builder.Services.AddHttpClient<IInsuranceEstimateService, CloudHealthOfficeInsuranceEstimateService>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(20);
    client.DefaultRequestHeaders.Add("Accept", "application/json");
});
builder.Services.AddHttpClient<IClaimIntelligenceClient, ClaimIntelligenceClient>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(20);
    client.DefaultRequestHeaders.Add("Accept", "application/json");
});
// Real-time checks go CDO → CHO → clearinghouse → payer; payers can take
// several seconds, so allow longer than the estimate call.
builder.Services.AddHttpClient<ICloudHealthOfficeEligibilityClient, CloudHealthOfficeEligibilityClient>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(45);
    client.DefaultRequestHeaders.Add("Accept", "application/json");
});
builder.Services.AddScoped<IClaimLifecycleService, ClaimLifecycleService>();
builder.Services.Configure<PayerConnectivityOptions>(builder.Configuration.GetSection("PayerConnectivity"));
// Per-practice clearinghouse credentials. Keys live only in Key Vault, or in
// Secret Manager on Google Cloud (stedi-apikey-{tenantId}); the handler attaches
// the key for the tenant stamped on each request and refuses requests that carry
// no tenant.
builder.Services.Configure<StediOptions>(builder.Configuration.GetSection(StediOptions.SectionName));
builder.Services.AddMemoryCache();
if (builder.Configuration.GetSection(StediOptions.SectionName).Get<StediOptions>()?.UsesSecretManager == true)
    builder.Services.AddSingleton<IStediSecretReader, SecretManagerStediSecretReader>();
else
    builder.Services.AddSingleton<IStediSecretReader, KeyVaultStediSecretReader>();
builder.Services.AddSingleton<IStediCredentialProvider, StediCredentialProvider>();
builder.Services.AddSingleton<IClearinghouseConnectionStore, ClearinghouseConnectionStore>();
builder.Services.AddTransient<StediCredentialHandler>();
builder.Services.AddHttpClient<IStediEligibilityClient, StediEligibilityClient>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(45);
    client.DefaultRequestHeaders.Add("Accept", "application/json");
}).AddHttpMessageHandler<StediCredentialHandler>();
builder.Services.AddHttpClient<IStediPayerSearchClient, StediPayerSearchClient>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(20);
    client.DefaultRequestHeaders.Add("Accept", "application/json");
}).AddHttpMessageHandler<StediCredentialHandler>();
builder.Services.AddScoped<IPayerImportService, PayerImportService>();
builder.Services.AddScoped<ICardPayerResolver, CardPayerResolver>();
builder.Services.AddScoped<IEligibilityGateway, CloudHealthOfficeEligibilityGateway>();
builder.Services.AddScoped<IEligibilityGateway, StediEligibilityGateway>();
builder.Services.AddScoped<ITradingPartnerAdapter, ClearinghouseEligibilityAdapter>();
builder.Services.AddScoped<ITradingPartnerAdapter, CloudHealthOfficeTradingPartnerAdapter>();
if (builder.Environment.IsDevelopment())
    builder.Services.AddScoped<ITradingPartnerAdapter, MockEligibilityTradingPartnerAdapter>();
builder.Services.AddScoped<ITransactionAuditSink, LoggingTransactionAuditSink>();
builder.Services.AddScoped<IEligibilityVerificationService, EligibilityVerificationService>();
builder.Services.AddScoped<IPayerTransactionRouter, PayerTransactionRouter>();
builder.Services.AddScoped<IEdiSubmissionService, EdiSubmissionService>();
builder.Services.AddScoped<ITokenService, TokenService>();
builder.Services.AddScoped<IStripeService, StripeService>();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<IOrganizationService, OrganizationService>();
builder.Services.AddScoped<AuthenticationStateProvider, PortalAuthStateProvider>();

// Resolved after every configuration source (including Key Vault) is registered.
// Fails startup outside Development when Jwt:Key is missing, weak, or a published dev key.
var jwtSettings = JwtSettings.Resolve(builder.Configuration, builder.Environment);
builder.Services.AddSingleton(jwtSettings);

// Cloud Run publishes one port per service, so the internal patient endpoint runs as a second
// copy of the Portal there. Only the staff copy may run the background workers.
if (!builder.Configuration.GetValue("BackgroundWorkers:Enabled", true))
{
    foreach (var worker in builder.Services.Where(service => service.ServiceType == typeof(IHostedService) &&
                 service.ImplementationType?.Assembly == typeof(Program).Assembly).ToList())
        builder.Services.Remove(worker);
}

var app = builder.Build();

// Fail at startup, not on the first booking, when the practice's time zone can't be resolved.
_ = app.Services.GetRequiredService<PracticeTime>();

if (jwtSettings.UsesEphemeralKey)
{
    app.Logger.LogWarning(
        "Jwt:Key is not configured; using a random per-process signing key. Portal bearer tokens will not validate across restarts or in other services.");
}

// Ensure database is created and migrations are applied
using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<CloudDentalDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    
    try
    {
        logger.LogInformation("Applying database migrations...");
        
        // Historical migrations were generated against SQLite and cannot be
        // replayed safely by Npgsql. Fresh production environments create the
        // current model directly until provider-specific migrations are
        // baselined. Existing environments should explicitly enable migrations.
        if (builder.Configuration.GetValue("Database:UseMigrations", app.Environment.IsDevelopment()))
        {
            logger.LogInformation("Running database migrations...");
            dbContext.Database.Migrate();
        }
        else
        {
            logger.LogInformation("Creating the current database model without historical migrations...");
            dbContext.Database.EnsureCreated();
        }
        
        logger.LogInformation("Database setup completed successfully");

        // Reconcile databases created by EnsureCreated (which never applies the
        // migrations that dropped cross-service foreign keys) so inserts no longer
        // fail with "violates foreign key constraint FK_Appointments_Patients_...".
        await StaleForeignKeyCleanup.ApplyAsync(dbContext, databaseProvider, logger);

        // EnsureCreated does not add tables introduced after an existing
        // production database was provisioned. Reconcile the review-outreach
        // schema before the tenant bootstrap queries its settings table.
        await ReviewOutreachSchemaReconciliation.ApplyAsync(dbContext, databaseProvider, logger);
        await ClaimLifecycleSchemaReconciliation.ApplyAsync(dbContext, databaseProvider, logger);
        await ClearinghouseConnectionSchemaReconciliation.ApplyAsync(dbContext, databaseProvider, logger);
        await PatientCoverageSchemaReconciliation.ApplyAsync(dbContext, databaseProvider, logger);
        await EligibilityVerificationSchemaReconciliation.ApplyAsync(dbContext, databaseProvider, logger);
        await CoverageVerificationSchemaReconciliation.ApplyAsync(dbContext, databaseProvider, logger);
        await CoverageIntakeSchemaReconciliation.ApplyAsync(dbContext, databaseProvider, logger);
        await FeeScheduleSchemaReconciliation.ApplyAsync(dbContext, databaseProvider, logger);
        await ImportedRecordLinkSchemaReconciliation.ApplyAsync(dbContext, databaseProvider, logger);
        await ImportRunSchemaReconciliation.ApplyAsync(dbContext, databaseProvider, logger);
        await PracticeBillingProfileSchemaReconciliation.ApplyAsync(dbContext, databaseProvider, logger);

        if (persistDataProtectionKeys)
            await scope.ServiceProvider.GetRequiredService<DataProtectionKeysDbContext>().EnsureTableAsync();

        await InitialTenantBootstrap.ApplyAsync(dbContext, builder.Configuration);

        // Sample people, claims, and credentials must never be created in production.
        if (app.Environment.IsDevelopment())
        {
            DbInitializer.Initialize(dbContext);
            DbInitializer.ConfigureDemoPayer(dbContext, builder.Configuration["CloudHealthOffice:BaseUrl"]);
            DbInitializer.SeedClaims(dbContext, TenantConstants.DefaultTenantId);
        }
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Error during database initialization: {Message}", ex.Message);
        logger.LogError("Stack trace: {StackTrace}", ex.StackTrace);

        // In development, always fail fast so the problem is obvious.
        if (app.Environment.IsDevelopment()) throw;

        // In production, distinguish the two failure modes:
        //  - Database unreachable (a transient connectivity outage): keep the
        //    process alive. /health/ready reports unhealthy while the database is
        //    down, so the ingress holds traffic away from this replica until it
        //    recovers, without a crash-loop.
        //  - Database reachable but initialization still failed (a schema, migration,
        //    or bootstrap bug): fail fast. Staying alive would let the replica report
        //    ready — /health/ready only checks connectivity — and serve a
        //    half-initialized app, which is worse than restarting.
        var databaseReachable = false;
        try { databaseReachable = await dbContext.Database.CanConnectAsync(); }
        catch (Exception connectivityCheck)
        {
            logger.LogError(connectivityCheck, "Database connectivity check after an initialization failure also failed.");
        }
        if (databaseReachable) throw;

        logger.LogWarning("Database is unreachable at startup; continuing so readiness can gate traffic until it recovers.");
    }
}

// Configure the HTTP request pipeline.
app.UseInternalPortIsolation();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();

app.UseAuthentication();
app.UseMiddleware<StaffAccessMiddleware>();
app.UseAuthorization();

// Probe endpoints are anonymous and bypass StaffAccessMiddleware (see below),
// so the Container App platform can reach them without a Google staff identity.
app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = _ => false
});
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready")
});

app.MapInternalPatientApi();
app.MapPatientAccountApi();
app.MapPatientStatementApi();
app.MapPatientBillingApi();

app.MapBlazorHub();
app.MapFallbackToPage("/_Host");

app.Run();

// Exposes the entry point to WebApplicationFactory in CloudDentalOffice.Portal.Tests.
public partial class Program { }
