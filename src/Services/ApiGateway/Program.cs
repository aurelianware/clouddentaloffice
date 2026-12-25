using CloudDentalOffice.CloudRun;
using Yarp.ReverseProxy.Transforms;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddCloudRunServiceIdentity(builder.Configuration);
builder.Services
    .AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    // On Cloud Run the caller's own ID token is addressed to this gateway, so it is
    // never forwarded; private destinations get one issued for them instead.
    .AddTransforms(context => context.AddRequestTransform(async transform =>
    {
        transform.ProxyRequest.Headers.Remove(CloudRunIdentityHandler.Header);
        var services = transform.HttpContext.RequestServices;
        if (services.GetRequiredService<CloudRunPrivateServices>()
                .AudienceFor(new Uri(transform.DestinationPrefix)) is { } audience)
        {
            var token = await services.GetRequiredService<ICloudRunIdentityTokenSource>()
                .GetTokenAsync(audience, transform.HttpContext.RequestAborted);
            transform.ProxyRequest.Headers.Add(CloudRunIdentityHandler.Header, $"Bearer {token}");
        }
    }));

builder.Services.AddHealthChecks();
builder.Services.AddCors(options =>
{
    options.AddPolicy("Portal", policy =>
        policy.WithOrigins("https://localhost:5000", "http://localhost:5000")
              .AllowAnyMethod()
              .AllowAnyHeader()
              .AllowCredentials());
});

var app = builder.Build();

app.UseCors("Portal");
app.MapHealthChecks("/health");
app.MapReverseProxy();

app.Run();
