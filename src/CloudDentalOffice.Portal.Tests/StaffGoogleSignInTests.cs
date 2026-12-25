using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using CloudDentalOffice.Portal.Services.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace CloudDentalOffice.Portal.Tests;

/// <summary>Google Cloud staff sign-in: the Portal has no sign-in proxy in front of it there.</summary>
public sealed class StaffGoogleSignInTests : IDisposable
{
    private const string StaffEmail = "staff@example.test";
    private readonly PortalFactory _factory = new(Configure);

    [Fact]
    public async Task Page_load_without_a_session_goes_to_Google_with_an_https_callback()
    {
        var response = await Get("/patients?tab=all", accept: "text/html");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("accounts.google.com", response.Headers.Location!.Host);
        Assert.Contains("redirect_uri=https%3A%2F%2Flocalhost%2Fsignin-google", response.Headers.Location.Query);
        Assert.Contains("code_challenge=", response.Headers.Location.Query);
    }

    [Theory]
    [InlineData(StaffEmail, true, HttpStatusCode.OK)]
    [InlineData("stranger@example.test", true, HttpStatusCode.Forbidden)]
    [InlineData(StaffEmail, false, HttpStatusCode.Unauthorized)]
    public async Task Signing_in_with_Google_opens_the_Portal_only_for_verified_staff(
        string email, bool verified, HttpStatusCode expected)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false
        });
        using var page = new HttpRequestMessage(HttpMethod.Get, "/patients");
        page.Headers.Add("Accept", "text/html");
        var challenge = QueryHelpers.ParseQuery((await client.SendAsync(page)).Headers.Location!.Query);
        FakeGoogle.IdToken = FakeGoogle.Issue(email, verified, challenge["nonce"]!);

        // Google sends the browser back with a code, which the Portal exchanges for the ID token.
        var callback = await client.PostAsync(StaffGoogleSignIn.CallbackPath, new FormUrlEncodedContent(
            new Dictionary<string, string> { ["code"] = "code", ["state"] = challenge["state"]! }));

        if (verified) Assert.Equal("/patients", callback.Headers.Location?.OriginalString);
        else Assert.Equal(HttpStatusCode.BadRequest, callback.StatusCode);
        Assert.Equal(expected, (await client.GetAsync("/api/patient-statements")).StatusCode);
    }

    [Theory]
    [InlineData("/_blazor/negotiate")]
    [InlineData("/api/patient-statements")]
    public async Task Background_call_without_a_session_gets_401(string path) =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(path)).StatusCode);

    [Fact]
    public async Task Container_Apps_principal_header_never_signs_anyone_in() =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/api/patient-statements",
            request => request.Headers.Add(ContainerAppsStaffIdentity.PrincipalHeader,
                Convert.ToBase64String("{\"claims\":[{\"typ\":\"email\",\"val\":\"staff@example.test\"}]}"u8)))).StatusCode);

    [Fact]
    public async Task Allowlisted_session_is_served() =>
        Assert.Equal(HttpStatusCode.OK, (await Get("/api/patient-statements", WithSession(StaffEmail))).StatusCode);

    [Fact]
    public async Task Session_that_is_not_on_the_allowlist_is_refused_on_every_request() =>
        Assert.Equal(HttpStatusCode.Forbidden,
            (await Get("/api/patient-statements", WithSession("former@example.test"))).StatusCode);

    [Fact]
    public async Task Signing_out_expires_the_session_cookie()
    {
        var response = await Get(StaffGoogleSignIn.SignOutPath, WithSession(StaffEmail), "text/html");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"),
            cookie => cookie.StartsWith("__Host-cdo-staff=;") && cookie.Contains("expires=Thu, 01 Jan 1970"));
    }

    [Fact]
    public async Task Health_probe_needs_no_session() =>
        Assert.Equal(HttpStatusCode.OK, (await Get("/health/ready")).StatusCode);

    [Fact]
    public void Session_survives_a_restart_when_keys_are_kept_in_the_database()
    {
        var database = Path.Combine(Path.GetTempPath(), $"cdo-keys-{Guid.NewGuid():N}.db");
        void Persist(IWebHostBuilder builder)
        {
            builder.UseSetting("DataProtection:PersistToDatabase", "true");
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={database}");
        }
        try
        {
            string sealedBefore;
            using (var before = new PortalFactory(Persist))
                sealedBefore = Protector(before).Protect("session");
            using var after = new PortalFactory(Persist);
            Assert.Equal("session", Protector(after).Unprotect(sealedBefore));
        }
        finally { File.Delete(database); }

        static IDataProtector Protector(PortalFactory factory) =>
            factory.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test");
    }

    [Fact]
    public void Internal_copy_of_the_Portal_runs_no_background_workers()
    {
        static int Workers(PortalFactory factory) => factory.Services.GetServices<IHostedService>()
            .Count(service => service.GetType().Assembly == typeof(Program).Assembly);

        using var internalCopy = new PortalFactory(builder => builder.UseSetting("BackgroundWorkers:Enabled", "false"));
        Assert.Equal(0, Workers(internalCopy));
        Assert.NotEqual(0, Workers(_factory));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData(null, false)]
    public void Only_a_verified_email_is_accepted(string? verified, bool accepted)
    {
        var claims = new List<Claim> { new("email", "Staff@Example.test"), new("sub", "1") };
        if (verified is not null) claims.Add(new("email_verified", verified));

        var principal = StaffGoogleSignIn.VerifiedIdentity(new ClaimsPrincipal(new ClaimsIdentity(claims)));

        Assert.Equal(accepted ? StaffEmail : null, principal?.FindFirstValue("email"));
    }

    [Fact]
    public void Cloud_Run_refuses_to_start_when_it_would_trust_the_Container_Apps_header()
    {
        using var factory = new PortalFactory(builder =>
        {
            builder.UseSetting("K_SERVICE", "portal");
            builder.UseSetting("StaffAuth:Enabled", "true");
        });
        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("StaffAuth:Provider=Google", error.ToString());
    }

    private static void Configure(IWebHostBuilder builder)
    {
        foreach (var (key, value) in new Dictionary<string, string>
        {
            ["K_SERVICE"] = "portal",
            ["StaffAuth:Enabled"] = "true",
            ["StaffAuth:Provider"] = "Google",
            ["StaffAuth:Google:ClientId"] = "client-id",
            ["StaffAuth:Google:ClientSecret"] = "client-secret",
            ["StaffAuth:Users:0:Email"] = StaffEmail,
            ["StaffAuth:Users:0:Role"] = "Admin"
        }) builder.UseSetting(key, value);
        // Google's published endpoints, without fetching them.
        builder.ConfigureTestServices(services => services.PostConfigure<OpenIdConnectOptions>(StaffGoogleSignIn.GoogleScheme,
            options =>
            {
                var configuration = new OpenIdConnectConfiguration
                {
                    Issuer = "https://accounts.google.com",
                    AuthorizationEndpoint = "https://accounts.google.com/o/oauth2/v2/auth",
                    TokenEndpoint = "https://oauth2.googleapis.com/token"
                };
                configuration.SigningKeys.Add(FakeGoogle.Key);
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                options.Backchannel = new HttpClient(new FakeGoogle());
            }));
    }

    private sealed class FakeGoogle : HttpMessageHandler
    {
        public static readonly SymmetricSecurityKey Key = new("fake-google-signing-key-1234567890"u8.ToArray());
        public static string IdToken { get; set; } = "";

        public static string Issue(string email, bool verified, string nonce) =>
            new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = "https://accounts.google.com",
                Audience = "client-id",
                Expires = DateTime.UtcNow.AddHours(1),
                SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256),
                Claims = new Dictionary<string, object>
                {
                    ["sub"] = "1", ["name"] = "Staff User", ["email"] = email, ["email_verified"] = verified, ["nonce"] = nonce
                }
            });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage
            {
                Content = JsonContent.Create(new { access_token = "access", token_type = "Bearer", id_token = IdToken })
            });
    }

    private Action<HttpRequestMessage> WithSession(string email) => request =>
    {
        var options = _factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(StaffGoogleSignIn.CookieScheme);
        var identity = new ClaimsIdentity([new Claim("email", email)], StaffGoogleSignIn.GoogleScheme);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity),
            new AuthenticationProperties { IssuedUtc = DateTimeOffset.UtcNow, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) },
            StaffGoogleSignIn.CookieScheme);
        request.Headers.Add("Cookie", $"{options.Cookie.Name}={options.TicketDataFormat.Protect(ticket)}");
    };

    private async Task<HttpResponseMessage> Get(string path, Action<HttpRequestMessage>? configure = null, string accept = "*/*")
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Accept", accept);
        configure?.Invoke(request);
        return await client.SendAsync(request);
    }

    public void Dispose() => _factory.Dispose();
}
