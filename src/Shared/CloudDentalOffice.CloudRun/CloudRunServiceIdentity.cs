using System.Collections.Concurrent;
using System.Net.Http.Headers;
using Google.Apis.Auth.OAuth2;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CloudDentalOffice.CloudRun;

/// <summary>
/// Cloud Run lets a private service be called only with a Google-signed ID token
/// for that service. Lists the private services this app calls, bound from
/// "CloudRun:PrivateServices" as base URLs. Empty (the default) everywhere else,
/// where nothing is attached.
/// </summary>
public sealed class CloudRunPrivateServices
{
    public const string SettingName = "CloudRun:PrivateServices";

    private readonly HashSet<string> _origins;

    public CloudRunPrivateServices(IEnumerable<string> baseUrls)
    {
        _origins = baseUrls.Where(url => !string.IsNullOrWhiteSpace(url))
            .Select(url => Audience(new Uri(url)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_origins.FirstOrDefault(origin => !origin.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) is { } insecure)
            throw new InvalidOperationException($"{SettingName} must use https; '{insecure}' does not.");
    }

    public static CloudRunPrivateServices From(IConfiguration configuration) =>
        new(configuration.GetSection(SettingName).Get<string[]>() ?? []);

    public bool Any => _origins.Count > 0;

    /// <summary>The ID token audience for a request to a listed service; null for any other host.</summary>
    public string? AudienceFor(Uri? uri) =>
        uri is { IsAbsoluteUri: true } && _origins.Contains(Audience(uri)) ? Audience(uri) : null;

    private static string Audience(Uri uri) => uri.GetLeftPart(UriPartial.Authority);
}

public interface ICloudRunIdentityTokenSource
{
    Task<string> GetTokenAsync(string audience, CancellationToken cancellationToken);
}

/// <summary>Issues ID tokens for the service account the app runs as. The Google client caches and refreshes them.</summary>
public sealed class GoogleIdentityTokenSource : ICloudRunIdentityTokenSource
{
    private readonly ConcurrentDictionary<string, OidcToken> _tokens = new();

    public async Task<string> GetTokenAsync(string audience, CancellationToken cancellationToken)
    {
        if (!_tokens.TryGetValue(audience, out var token))
        {
            var credential = await GoogleCredential.GetApplicationDefaultAsync(cancellationToken);
            token = _tokens.GetOrAdd(audience,
                await credential.GetOidcTokenAsync(OidcTokenOptions.FromTargetAudience(audience), cancellationToken));
        }
        return await token.GetAccessTokenAsync(cancellationToken);
    }
}

/// <summary>
/// Adds the ID token in X-Serverless-Authorization, which Cloud Run checks in
/// preference to Authorization, so the staff bearer token in Authorization still
/// reaches the called service. Only listed services ever receive a token.
/// </summary>
public sealed class CloudRunIdentityHandler(CloudRunPrivateServices services, ICloudRunIdentityTokenSource tokens)
    : DelegatingHandler
{
    public const string Header = "X-Serverless-Authorization";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (services.AudienceFor(request.RequestUri) is { } audience)
        {
            request.Headers.Remove(Header);
            request.Headers.Add(Header, new AuthenticationHeaderValue(
                "Bearer", await tokens.GetTokenAsync(audience, cancellationToken)).ToString());
        }
        return await base.SendAsync(request, cancellationToken);
    }
}

public static class CloudRunServiceCollectionExtensions
{
    /// <summary>Registers the token source, and the handler on every HttpClient when private services are listed.</summary>
    public static IServiceCollection AddCloudRunServiceIdentity(this IServiceCollection services, IConfiguration configuration)
    {
        var privateServices = CloudRunPrivateServices.From(configuration);
        services.AddSingleton(privateServices);
        services.AddSingleton<ICloudRunIdentityTokenSource, GoogleIdentityTokenSource>();
        if (privateServices.Any)
        {
            services.AddTransient<CloudRunIdentityHandler>();
            services.ConfigureHttpClientDefaults(client => client.AddHttpMessageHandler<CloudRunIdentityHandler>());
        }
        return services;
    }
}
