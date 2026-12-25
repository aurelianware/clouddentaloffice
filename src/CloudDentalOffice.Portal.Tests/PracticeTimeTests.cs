using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using CloudDentalOffice.Contracts.Scheduling;
using CloudDentalOffice.Portal.Models;
using CloudDentalOffice.Portal.Services;
using CloudDentalOffice.Portal.Services.Tenancy;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace CloudDentalOffice.Portal.Tests;

/// <summary>
/// Staff work in the practice's time zone whatever zone the server runs in. The expected
/// instants are fixed UTC values, so these fail on any host if the server's zone leaks in.
/// </summary>
public sealed class PracticeTimeTests
{
    // 11:30 PM on January 4 in Phoenix, already January 5 in UTC.
    private static readonly DateTimeOffset Now = new(2027, 1, 5, 6, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_nine_oclock_appointment_is_stored_as_nine_in_Phoenix_and_reads_back_as_nine()
    {
        var handler = new RecordingHandler();
        var service = Service(handler);

        var created = await service.CreateAppointmentAsync(new Appointment
        {
            PatientId = 1, ProviderId = 2, Status = "Scheduled", DurationMinutes = 60, AppointmentType = "Exam",
            AppointmentDateTime = new DateTime(2027, 1, 5) + TimeSpan.FromHours(9)
        });

        Assert.Equal(new DateTime(2027, 1, 5, 16, 0, 0, DateTimeKind.Utc), handler.Created!.StartTime.ToUniversalTime());
        Assert.Equal(new DateTime(2027, 1, 5, 17, 0, 0, DateTimeKind.Utc), handler.Created.EndTime.ToUniversalTime());
        Assert.Equal(new DateTime(2027, 1, 5, 9, 0, 0), Time("America/Phoenix").ToLocal(created.AppointmentDateTime));
    }

    [Theory]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Local)]
    public async Task A_day_on_the_schedule_is_midnight_to_midnight_in_Phoenix(DateTimeKind kind)
    {
        var handler = new RecordingHandler();

        await Service(handler).GetAppointmentsAsync(DateTime.SpecifyKind(new DateTime(2027, 1, 5), kind));

        Assert.Equal("/api/appointments?from=2027-01-05T07:00:00.0000000Z&to=2027-01-06T07:00:00.0000000Z",
            Uri.UnescapeDataString(handler.LastUri!.PathAndQuery));
    }

    [Fact]
    public void Today_is_the_practices_date_not_the_servers()
    {
        var time = Time("America/Phoenix");

        Assert.Equal(new DateTime(2027, 1, 4), time.Today);
        Assert.Equal(new DateTime(2027, 1, 4, 23, 30, 0), time.Now);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("America/Not_A_Place")]
    public void A_missing_or_unknown_zone_is_an_error_not_utc(string? zone) =>
        Assert.Throws<InvalidOperationException>(() => Time(zone));

    // Alpine images have no time zone data, which made every practice zone unknown in production.
    [Theory]
    [InlineData("Portal")]
    [InlineData("SchedulingService")]
    public void Images_that_resolve_practice_time_install_time_zone_data(string image)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "infrastructure", "docker"))) dir = dir.Parent;
        var runtimeStage = File.ReadAllText(Path.Combine(dir!.FullName, "infrastructure", "docker", $"{image}.Dockerfile"))
            .Split("AS build")[0];

        Assert.Contains("apk add --no-cache tzdata", runtimeStage);
    }

    private static PracticeTime Time(string? zone) =>
        new(Options.Create(new CoverageVerificationOptions { TimeZoneId = zone }), new Clock());

    private static AppointmentServiceHttpClient Service(HttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://gateway.test") }, new Tenant(), Mock.Of<IPatientService>(),
            Time("America/Phoenix"), NullLogger<AppointmentServiceHttpClient>.Instance);

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Tenant : ITenantProvider
    {
        public string TenantId => "tenant-a";
        public ClaimsPrincipal? User => null;
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public Uri? LastUri { get; private set; }
        public CreateAppointmentRequest? Created { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(Array.Empty<AppointmentDto>()) };
            Created = await request.Content!.ReadFromJsonAsync<CreateAppointmentRequest>(cancellationToken);
            return new(HttpStatusCode.Created)
            {
                Content = JsonContent.Create(new AppointmentDto
                {
                    Id = Guid.NewGuid(), PatientId = 1, ProviderId = 2, StartTime = Created!.StartTime,
                    EndTime = Created.EndTime, Status = AppointmentStatus.Scheduled
                })
            };
        }
    }
}
