using System.Collections.Concurrent;
using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CloudDentalOffice.Contracts.Patients;
using CloudDentalOffice.Portal.Services;
using CloudDentalOffice.Portal.Services.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Playwright;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Transforms;

namespace CloudDentalOffice.Portal.Tests;

/// <summary>
/// Runs the real Portal process on real Kestrel sockets, behind a stand-in for the Container Apps
/// EasyAuth proxy, and drives it with a real browser (Blazor Server circuit over WebSockets).
/// </summary>
public sealed class RunningPortalTests(RunningPortalFixture portal) : IClassFixture<RunningPortalFixture>
{
    [Fact]
    public async Task Reopening_a_saved_treatment_plan_displays_CDT_codes_and_keeps_stored_fees()
    {
        var patientId = await portal.SeedSavedTreatmentPlanAsync();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var page = await browser.NewPageAsync();
        await page.GotoAsync(new Uri(portal.EasyAuthUrl, $"/treatment-plans/{patientId}").ToString(),
            new() { WaitUntil = WaitUntilState.NetworkIdle });
        await page.GetByRole(AriaRole.Button, new() { Name = "Edit treatment plan", Exact = true }).ClickAsync();
        var codes = page.Locator("input[placeholder='Type to search...']");
        await Assertions.Expect(codes).ToHaveCountAsync(2);
        await Assertions.Expect(codes.Nth(0)).ToHaveValueAsync("D7210");
        await Assertions.Expect(codes.Nth(1)).ToHaveValueAsync("D7220");
        var values = await page.Locator("input").EvaluateAllAsync<string[]>("els => els.map(e => e.value)");
        Assert.Contains(values, v => v.Contains("287.00"));
        Assert.Contains(values, v => v.Contains("299.00"));
        await page.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Edit treatment plan", Exact = true }).ClickAsync();
        await Assertions.Expect(codes.Nth(0)).ToHaveValueAsync("D7210");
        await Assertions.Expect(codes.Nth(1)).ToHaveValueAsync("D7220");
    }

    [Fact]
    public async Task Chart_says_medical_history_is_not_recorded_and_never_that_there_are_no_allergies()
    {
        var patientId = await portal.SeedSavedTreatmentPlanAsync();
        using var http = new HttpClient();

        var html = await http.GetStringAsync(new Uri(portal.EasyAuthUrl, $"/chart/{patientId}"));

        Assert.Contains("Medical history is not kept in Cloud Dental Office yet", html);
        Assert.Equal(2, html.Split(">Not recorded<").Length - 1);
        Assert.DoesNotContain("No known allergies", html);
        Assert.DoesNotContain("Penicillin", html);
    }

    [Fact]
    public async Task Http_client_handlers_inside_a_Blazor_circuit_forward_the_signed_in_staff_user()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var page = await browser.NewPageAsync();
        await page.RunAndWaitForWebSocketAsync(async () =>
        {
            await page.GotoAsync(new Uri(portal.EasyAuthUrl, "/appointment-requests").ToString(),
                new() { WaitUntil = WaitUntilState.NetworkIdle });
        });
        await page.WaitForFunctionAsync("() => window.Blazor !== undefined");

        // Changing the status filter runs inside the live circuit only (not prerendering) and calls
        // BookingRequestServiceHttpClient through SchedulingTenantAuthorizationHandler.
        await page.Locator(".mud-select").First.ClickAsync();
        await page.GetByText("Approved", new() { Exact = true }).Last.ClickAsync();
        var request = await portal.WaitForGatewayRequestAsync(r => r.PathAndQuery == "/api/booking-requests?status=Approved");

        Assert.Equal("Bearer", request.Scheme);
        var principal = new JwtSecurityTokenHandler().ValidateToken(request.Token, new TokenValidationParameters
        {
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(RunningPortalFixture.JwtKey)),
            ValidIssuer = "CloudDentalOffice",
            ValidAudience = "CloudDentalOffice"
        }, out _);
        Assert.Equal(RunningPortalFixture.TenantId, principal.FindFirst("tenant_id")?.Value);
    }

    [Fact]
    public async Task Internal_match_or_create_is_only_reachable_on_the_internal_socket()
    {
        using var http = new HttpClient();
        var path = $"{InternalPatientApi.MatchOrCreatePath}?tenantId={RunningPortalFixture.TenantId}";

        var viaPublicIngress = await http.SendAsync(MatchRequest(new Uri(portal.EasyAuthUrl, path), RunningPortalFixture.ServiceKey));
        // Host header claims the internal port, but the request arrives on the public socket.
        var spoofedHost = MatchRequest(new Uri(portal.PublicUrl, path), RunningPortalFixture.ServiceKey);
        spoofedHost.Headers.Host = $"127.0.0.1:{portal.InternalUrl.Port}";
        spoofedHost.Headers.Add(ContainerAppsStaffIdentity.PrincipalHeader, RunningPortalFixture.EasyAuthPrincipal);
        var viaSpoofedHost = await http.SendAsync(spoofedHost);
        var wrongKey = await http.SendAsync(MatchRequest(new Uri(portal.InternalUrl, path), "wrong-internal-service-key-1234567890"));
        var valid = await http.SendAsync(MatchRequest(new Uri(portal.InternalUrl, path), RunningPortalFixture.ServiceKey));

        // Cloud Run passes its own host name, with no port, to the container's internal port.
        var cloudRunHost = MatchRequest(new Uri(portal.InternalUrl, path), RunningPortalFixture.ServiceKey);
        cloudRunHost.Headers.Host = "patient-api-abc.a.run.app";
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(cloudRunHost)).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, viaPublicIngress.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, viaSpoofedHost.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongKey.StatusCode);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
    }

    [Fact]
    public async Task Internal_socket_serves_nothing_but_the_internal_endpoint_even_with_a_staff_principal()
    {
        using var http = new HttpClient();

        async Task<HttpStatusCode> Get(Uri baseUri, string path, bool withPrincipal)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, path));
            if (withPrincipal) request.Headers.Add(ContainerAppsStaffIdentity.PrincipalHeader, RunningPortalFixture.EasyAuthPrincipal);
            return (await http.SendAsync(request)).StatusCode;
        }

        // Control: the forged-looking principal is a real allowlisted staff identity, accepted on the public socket.
        Assert.Equal(HttpStatusCode.OK, await Get(portal.PublicUrl, "/api/patient-statements", withPrincipal: true));

        // Another workload in the environment reaching the internal port directly with the same header.
        Assert.Equal(HttpStatusCode.NotFound, await Get(portal.InternalUrl, "/api/patient-statements", withPrincipal: true));
        Assert.Equal(HttpStatusCode.NotFound, await Get(portal.InternalUrl, "/", withPrincipal: true));
        Assert.Equal(HttpStatusCode.NotFound, await Get(portal.InternalUrl, "/health/live", withPrincipal: false));

        // The internal endpoint still works when a caller also sends the principal header; it is ignored.
        var valid = MatchRequest(new Uri(portal.InternalUrl,
            $"{InternalPatientApi.MatchOrCreatePath}?tenantId={RunningPortalFixture.TenantId}"), RunningPortalFixture.ServiceKey);
        valid.Headers.Add(ContainerAppsStaffIdentity.PrincipalHeader, RunningPortalFixture.EasyAuthPrincipal);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(valid)).StatusCode);
    }

    private static HttpRequestMessage MatchRequest(Uri uri, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = JsonContent.Create(new MatchOrCreateExternalPatientRequest
            {
                FirstName = "Kim", LastName = "Kestrel", DateOfBirth = new DateOnly(1988, 8, 8)
            })
        };
        request.Headers.Add(InternalServiceKey.Header, key);
        return request;
    }
}

public sealed record GatewayRequest(string Method, string PathAndQuery, string? Scheme, string? Token);

public sealed class RunningPortalFixture : IAsyncLifetime
{
    public const string JwtKey = "running-portal-circuit-test-key-1234567890";
    public const string ServiceKey = "running-portal-internal-service-key-1234567890";
    public const string TenantId = "tenant-a";
    private const string StaffEmail = "staff@example.test";

    public static readonly string EasyAuthPrincipal = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new
    {
        auth_typ = "google", identity_provider = "google", user_id = "staff-1",
        claims = new[] { new { typ = "email", val = StaffEmail }, new { typ = "name", val = "Staff User" } }
    }));

    private readonly ConcurrentQueue<GatewayRequest> _gatewayRequests = new();
    private readonly StringBuilder _portalOutput = new();
    private readonly string _database = Path.Combine(Path.GetTempPath(), $"cdo-running-portal-{Guid.NewGuid():N}.db");
    private WebApplication? _gateway;
    private WebApplication? _easyAuth;
    private Process? _portal;

    public Uri PublicUrl { get; private set; } = null!;
    public Uri InternalUrl { get; private set; } = null!;
    public Uri EasyAuthUrl { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var gatewayUrl = new Uri($"http://127.0.0.1:{FreePort()}");
        PublicUrl = new Uri($"http://127.0.0.1:{FreePort()}");
        InternalUrl = new Uri($"http://127.0.0.1:{FreePort()}");
        EasyAuthUrl = new Uri($"http://127.0.0.1:{FreePort()}");

        _gateway = StartGateway(gatewayUrl);
        await _gateway.StartAsync();
        _portal = StartPortal(gatewayUrl);
        await WaitForHealthyAsync();
        _easyAuth = StartEasyAuthProxy();
        await _easyAuth.StartAsync();
    }

    public async Task<GatewayRequest> WaitForGatewayRequestAsync(Func<GatewayRequest, bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var match = _gatewayRequests.FirstOrDefault(predicate);
            if (match is not null) return match;
            await Task.Delay(100);
        }
        throw new TimeoutException("The gateway never received the expected request. Received: " +
            string.Join(", ", _gatewayRequests.Select(r => $"{r.Method} {r.PathAndQuery} ({r.Scheme ?? "no auth"})")) +
            "\nPortal output tail:\n" + OutputTail());
    }

    private WebApplication StartGateway(Uri url)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(url.ToString());
        var app = builder.Build();
        app.Run(async context =>
        {
            var authorization = context.Request.Headers.Authorization.ToString().Split(' ', 2);
            _gatewayRequests.Enqueue(new(context.Request.Method, context.Request.Path + context.Request.QueryString,
                authorization.Length == 2 ? authorization[0] : null, authorization.Length == 2 ? authorization[1] : null));
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("[]");
        });
        return app;
    }

    public async Task<int> SeedSavedTreatmentPlanAsync()
    {
        var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<CloudDentalOffice.Portal.Data.CloudDentalDbContext>();
        Microsoft.EntityFrameworkCore.SqliteDbContextOptionsBuilderExtensions.UseSqlite(options, $"Data Source={_database}");
        await using var db = new CloudDentalOffice.Portal.Data.CloudDentalDbContext(options.Options);
        var patient = new CloudDentalOffice.Portal.Models.Patient { TenantId=TenantId, FirstName="Synthetic", LastName="Procedure Test" };
        var provider = new CloudDentalOffice.Portal.Models.Provider { TenantId=TenantId, FirstName="Synthetic", LastName="Dentist", NPI=$"1{Random.Shared.Next(100_000_000, 999_999_999)}" };
        db.AddRange(patient, provider);
        await db.SaveChangesAsync();
        db.Add(new CloudDentalOffice.Portal.Models.TreatmentPlan
        {
            TenantId=TenantId, PatientId=patient.PatientId, ProviderId=provider.ProviderId,
            Title="Synthetic saved-code test", Status="Draft", CreatedDate=DateTime.UtcNow,
            PlannedProcedures=[
                new() { TenantId=TenantId, CDTCode="D7210", Description="Stored first procedure", EstimatedFee=287m, ToothNumber="17" },
                new() { TenantId=TenantId, CDTCode="D7220", Description="Stored second procedure", EstimatedFee=299m, ToothNumber="18" }
            ]
        });
        await db.SaveChangesAsync();
        return patient.PatientId;
    }

    private Process StartPortal(Uri gatewayUrl)
    {
        var root = RepositoryRoot();
        var configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}") ? "Release" : "Debug";
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = Path.Combine(root, "src", "CloudDentalOffice.Portal"),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in new[] { "run", "--no-build", "--no-launch-profile", "-c", configuration })
            start.ArgumentList.Add(argument);
        var settings = new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Development",
            ["ASPNETCORE_URLS"] = PublicUrl.ToString(),
            ["InternalApi__Port"] = InternalUrl.Port.ToString(),
            ["InternalApi__Clients__0__TenantId"] = TenantId,
            ["InternalApi__Clients__0__ApiKey"] = ServiceKey,
            ["AzureAd__Enabled"] = "false",
            ["StaffAuth__Enabled"] = "true",
            ["StaffAuth__TenantId"] = TenantId,
            ["StaffAuth__Users__0__Email"] = StaffEmail,
            ["StaffAuth__Users__0__Role"] = "Admin",
            ["Jwt__Key"] = JwtKey,
            ["ApiGateway__BaseUrl"] = gatewayUrl.ToString(),
            ["Database__Provider"] = "Sqlite",
            ["ConnectionStrings__DefaultConnection"] = $"Data Source={_database}"
        };
        foreach (var (key, value) in settings) start.Environment[key] = value;

        var process = Process.Start(start) ?? throw new InvalidOperationException("The Portal process did not start.");
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (_portalOutput) _portalOutput.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (_portalOutput) _portalOutput.AppendLine(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private async Task WaitForHealthyAsync()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (DateTime.UtcNow < deadline)
        {
            if (_portal!.HasExited)
                throw new InvalidOperationException($"The Portal exited ({_portal.ExitCode}).\n{OutputTail()}");
            try
            {
                if ((await http.GetAsync(new Uri(PublicUrl, "/health/live"))).IsSuccessStatusCode) return;
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }
            await Task.Delay(500);
        }
        throw new TimeoutException($"The Portal did not become healthy.\n{OutputTail()}");
    }

    // Stand-in for the Container Apps EasyAuth sidecar: injects the principal header on every
    // request, including the WebSocket upgrade that opens the Blazor circuit.
    private WebApplication StartEasyAuthProxy()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(EasyAuthUrl.ToString());
        builder.Services.AddReverseProxy()
            .LoadFromMemory(
                [new RouteConfig { RouteId = "portal", ClusterId = "portal", Match = new RouteMatch { Path = "{**catch-all}" } }],
                [new ClusterConfig
                {
                    ClusterId = "portal",
                    Destinations = new Dictionary<string, DestinationConfig> { ["portal"] = new() { Address = PublicUrl.ToString() } }
                }])
            .AddTransforms(context => context.AddRequestHeader(ContainerAppsStaffIdentity.PrincipalHeader, EasyAuthPrincipal, append: false));
        var app = builder.Build();
        app.MapReverseProxy();
        return app;
    }

    private string OutputTail()
    {
        lock (_portalOutput)
        {
            var text = _portalOutput.ToString();
            return text.Length <= 6000 ? text : text[^6000..];
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "CloudDentalOffice.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    public async Task DisposeAsync()
    {
        if (_easyAuth is not null) await _easyAuth.DisposeAsync();
        if (_portal is { HasExited: false })
        {
            _portal.Kill(entireProcessTree: true);
            await _portal.WaitForExitAsync();
        }
        _portal?.Dispose();
        if (_gateway is not null) await _gateway.DisposeAsync();
        foreach (var file in new[] { _database, _database + "-shm", _database + "-wal" })
            if (File.Exists(file)) File.Delete(file);
    }
}
