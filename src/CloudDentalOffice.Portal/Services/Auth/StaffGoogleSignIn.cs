using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace CloudDentalOffice.Portal.Services.Auth;

/// <summary>
/// Staff sign-in handled by the Portal itself, for hosts that don't put a sign-in
/// proxy in front of the app (Google Cloud Run). Azure Container Apps does, and
/// passes the user in <see cref="ContainerAppsStaffIdentity.PrincipalHeader"/>;
/// without that proxy anyone could send the header, so it is ignored here and the
/// user comes only from a cookie issued after Google confirmed who they are. The
/// allowlist is checked on every request, not just at sign-in.
/// </summary>
public static class StaffGoogleSignIn
{
    public const string Provider = "Google";
    public const string CookieScheme = "StaffCookie";
    public const string GoogleScheme = "StaffGoogle";
    public const string CallbackPath = "/signin-google";
    public const string SignOutPath = "/staff/sign-out";
    public const string AuthenticationType = "GoogleStaff";

    public static bool IsEnabled(IConfiguration configuration) =>
        configuration.GetValue("StaffAuth:Enabled", false) &&
        string.Equals(configuration["StaffAuth:Provider"], Provider, StringComparison.OrdinalIgnoreCase);

    public static void Add(WebApplicationBuilder builder, AuthenticationBuilder authentication)
    {
        var configuration = builder.Configuration;
        if (!IsEnabled(configuration))
        {
            // Cloud Run sets K_SERVICE. Any other mode there would trust a header that callers control.
            if (!string.IsNullOrEmpty(configuration["K_SERVICE"]))
                throw new InvalidOperationException(
                    "The Portal on Cloud Run requires StaffAuth:Enabled=true and StaffAuth:Provider=Google.");
            return;
        }

        var clientId = configuration["StaffAuth:Google:ClientId"];
        var clientSecret = configuration["StaffAuth:Google:ClientSecret"];
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            throw new InvalidOperationException(
                "StaffAuth:Provider=Google requires StaffAuth:Google:ClientId and StaffAuth:Google:ClientSecret.");

        authentication.AddCookie(CookieScheme, options =>
        {
            options.Cookie.Name = "__Host-cdo-staff";
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.ExpireTimeSpan = TimeSpan.FromHours(configuration.GetValue("StaffAuth:SessionHours", 12));
            options.SlidingExpiration = true;
        });
        authentication.AddOpenIdConnect(GoogleScheme, options =>
        {
            options.SignInScheme = CookieScheme;
            options.Authority = "https://accounts.google.com";
            options.ClientId = clientId;
            options.ClientSecret = clientSecret;
            options.ResponseType = OpenIdConnectResponseType.Code;
            options.UsePkce = true;
            options.CallbackPath = CallbackPath;
            options.MapInboundClaims = false;
            options.Scope.Clear();
            options.Scope.Add("openid");
            options.Scope.Add("email");
            options.Scope.Add("profile");
            // Shared front-desk computers: always let people choose the account.
            options.Prompt = "select_account";
            options.Events = new OpenIdConnectEvents
            {
                OnTokenValidated = context =>
                {
                    context.Principal = VerifiedIdentity(context.Principal);
                    if (context.Principal is null) context.Fail("Google did not return a verified email address.");
                    return Task.CompletedTask;
                },
                OnRemoteFailure = async context =>
                {
                    context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                        .CreateLogger(typeof(StaffGoogleSignIn))
                        .LogWarning("Google staff sign-in failed ({FailureKind}).", context.Failure?.GetType().Name);
                    context.HandleResponse();
                    await WritePageAsync(context.HttpContext, StatusCodes.Status400BadRequest,
                        "Sign-in didn't finish.", "Try again");
                }
            };
        });
    }

    /// <summary>Keeps only the id, name and email from Google, and only when Google has verified the email.</summary>
    public static ClaimsPrincipal? VerifiedIdentity(ClaimsPrincipal? google)
    {
        var email = google?.FindFirst("email")?.Value.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(email) ||
            !string.Equals(google!.FindFirst("email_verified")?.Value, "true", StringComparison.OrdinalIgnoreCase))
            return null;

        var claims = new List<Claim> { new("email", email) };
        foreach (var type in new[] { "sub", "name" })
            if (google.FindFirst(type)?.Value is { Length: > 0 } value) claims.Add(new Claim(type, value));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, GoogleScheme));
    }

    public static async Task AuthorizeAsync(HttpContext context, IConfiguration configuration, ILogger logger, RequestDelegate next)
    {
        context.Request.Headers.Remove(ContainerAppsStaffIdentity.PrincipalHeader);

        if (context.Request.Path.StartsWithSegments("/health") || InternalPatientApi.IsInternalServiceRequest(context))
        {
            await next(context);
            return;
        }

        if (context.Request.Path.Equals(SignOutPath, StringComparison.OrdinalIgnoreCase))
        {
            await context.SignOutAsync(CookieScheme);
            await WritePageAsync(context, StatusCodes.Status200OK, "You're signed out.", "Sign in");
            return;
        }

        var session = await context.AuthenticateAsync(CookieScheme);
        if (session.Principal?.FindFirst("email")?.Value is not { Length: > 0 } email)
        {
            // Only a page load can follow the redirect to Google. The browser's background
            // calls get a 401, and the page asks for a reload, which signs in again.
            if (HttpMethods.IsGet(context.Request.Method) &&
                context.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase))
                await context.ChallengeAsync(GoogleScheme, new AuthenticationProperties
                {
                    RedirectUri = context.Request.PathBase + context.Request.Path + context.Request.QueryString
                });
            else
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var staff = StaffAllowlist.Resolve(configuration, AuthenticationType, email,
            session.Principal.FindFirst("name")?.Value, session.Principal.FindFirst("sub")?.Value, "google");
        if (staff is null)
        {
            logger.LogWarning("Denied Portal request because the signed-in Google account is not on the staff allowlist");
            await context.SignOutAsync(CookieScheme);
            await WritePageAsync(context, StatusCodes.Status403Forbidden,
                "This Google account is not authorized for CloudDentalOffice.", "Use another account");
            return;
        }

        context.User = staff;
        await next(context);
    }

    private static Task WritePageAsync(HttpContext context, int statusCode, string message, string link)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.WriteAsync(
            "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
            "<title>Cloud Dental Office</title></head><body style=\"font-family:sans-serif;text-align:center;padding:4rem 1rem\">" +
            $"<p>{message}</p><p><a href=\"/\">{link}</a></p></body></html>");
    }
}
