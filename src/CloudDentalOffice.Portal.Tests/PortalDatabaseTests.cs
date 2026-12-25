using CloudDentalOffice.Contracts.Patients;
using CloudDentalOffice.Portal.Data;
using CloudDentalOffice.Portal.Services;
using CloudDentalOffice.Portal.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CloudDentalOffice.Portal.Tests;

public sealed class PortalDatabaseTests
{
    // A retrying execution strategy throws on every user-initiated transaction, which the billing services
    // and Stripe webhook processors depend on. Production runs PostgreSQL, so this must hold there.
    [Theory]
    [InlineData("PostgreSQL", "Host=localhost;Database=cdo;Username=cdo;Password=not-used")]
    [InlineData("SqlServer", "Server=localhost;Database=cdo;User Id=sa;Password=not-used;TrustServerCertificate=True")]
    [InlineData("Sqlite", "Data Source=:memory:")]
    public void Provider_allows_user_initiated_transactions(string provider, string connectionString)
    {
        var options = new DbContextOptionsBuilder<CloudDentalDbContext>();
        PortalDatabase.Configure(options, provider, connectionString, isDevelopment: false);
        using var db = new CloudDentalDbContext(options.Options, new DefaultTenantProvider());

        Assert.False(db.Database.CreateExecutionStrategy().RetriesOnFailure);
    }

    // SQLite accepts any DateTime, so only a real PostgreSQL server shows a comparison it refuses.
    [SkippableFact]
    public async Task External_patients_are_matched_on_PostgreSQL()
    {
        var server = Environment.GetEnvironmentVariable("INTAKE_TEST_POSTGRES");
        Skip.If(string.IsNullOrEmpty(server), "INTAKE_TEST_POSTGRES is not set.");
        var options = new DbContextOptionsBuilder<CloudDentalDbContext>();
        PortalDatabase.Configure(options, "PostgreSQL",
            new NpgsqlConnectionStringBuilder(server) { Database = $"portal_{Guid.NewGuid():N}" }.ToString(), isDevelopment: false);
        await using var db = new CloudDentalDbContext(options.Options, new DefaultTenantProvider());
        await db.Database.EnsureCreatedAsync();
        try
        {
            var matcher = new ExternalPatientMatcher(db);
            var request = new MatchOrCreateExternalPatientRequest
            {
                FirstName = "Kim", LastName = "Cloud", DateOfBirth = new DateOnly(1988, 8, 8)
            };

            var created = await matcher.MatchOrCreateAsync("tenant-a", request);
            var matched = await matcher.MatchOrCreateAsync("tenant-a", request);

            Assert.True(created!.Created);
            Assert.Equal(new MatchOrCreateExternalPatientResult(created.PatientId, false), matched);
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    [Fact]
    public void Unknown_provider_is_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => PortalDatabase.Configure(
            new DbContextOptionsBuilder<CloudDentalDbContext>(), "Oracle", "x", isDevelopment: false));
    }
}
