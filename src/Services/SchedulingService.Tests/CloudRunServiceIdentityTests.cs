using CloudDentalOffice.CloudRun;
using CloudDentalOffice.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace SchedulingService.Tests;

public sealed class CloudRunServiceIdentityTests
{
    private const string Gateway = "https://api-gateway-abc.a.run.app";

    [Fact]
    public async Task Listed_service_gets_a_token_for_itself_and_keeps_the_staff_bearer_token()
    {
        var request = await Send($"{Gateway}/api/appointments?from=1");

        Assert.Equal($"Bearer token-for-{Gateway}", Assert.Single(request.Headers.GetValues(CloudRunIdentityHandler.Header)));
        Assert.Equal("Bearer staff-token", request.Headers.Authorization!.ToString());
    }

    [Theory]
    [InlineData("https://api.stripe.com/v1/charges")]
    [InlineData("https://someone-else.a.run.app/")]
    [InlineData("http://api-gateway-abc.a.run.app/")]
    public async Task Any_other_address_gets_no_token(string url) =>
        Assert.False((await Send(url)).Headers.Contains(CloudRunIdentityHandler.Header));

    [Fact]
    public void Private_services_must_use_https() =>
        Assert.Throws<InvalidOperationException>(() => new CloudRunPrivateServices(["http://api-gateway"]));

    [Fact]
    public void Pub_Sub_consumers_never_share_a_subscription()
    {
        var o = new ServiceBusOptions();
        string[] ids =
        [
            PubSubMessageSubscriber.SubscriptionId(o.BookingTopic, o.BookingSubscription),
            PubSubMessageSubscriber.SubscriptionId(o.SchedulingAvailabilityTopic, o.SchedulingAvailabilitySubscription),
            PubSubMessageSubscriber.SubscriptionId(o.ZocdocWebhookTopic, o.ZocdocWebhookSubscription),
            PubSubMessageSubscriber.SubscriptionId(o.AppointmentLifecycleTopic, o.AppointmentLifecycleSubscription),
            PubSubMessageSubscriber.SubscriptionId(o.StripeWebhookTopic, o.StripeWebhookSubscription),
            PubSubMessageSubscriber.SubscriptionId(o.CoverageIntakeTopic, o.CoverageIntakeSubscription)
        ];
        Assert.Equal(ids.Length, ids.Distinct().Count());
        // Created by infrastructure/gcp/messaging.tf; the two must match.
        Assert.Contains("booking-requests-scheduling", ids);
        Assert.Contains("coverage-intake-portal", ids);
    }

    private static async Task<HttpRequestMessage> Send(string url)
    {
        var capture = new Capture();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { [$"{CloudRunPrivateServices.SettingName}:0"] = Gateway + "/" }).Build();
        var services = new ServiceCollection().AddCloudRunServiceIdentity(configuration)
            .AddSingleton<ICloudRunIdentityTokenSource, FakeTokens>();
        services.AddHttpClient("any").ConfigurePrimaryHttpMessageHandler(() => capture);
        await using var provider = services.BuildServiceProvider();

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new("Bearer", "staff-token");
        await provider.GetRequiredService<IHttpClientFactory>().CreateClient("any").SendAsync(request);
        return capture.Request!;
    }

    private sealed class FakeTokens : ICloudRunIdentityTokenSource
    {
        public Task<string> GetTokenAsync(string audience, CancellationToken cancellationToken) =>
            Task.FromResult($"token-for-{audience}");
    }

    private sealed class Capture : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            return Task.FromResult(new HttpResponseMessage());
        }
    }
}
