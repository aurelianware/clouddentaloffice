using CloudDentalOffice.Portal.Data;
using CloudDentalOffice.Portal.Services;
using CloudDentalOffice.Portal.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CloudDentalOffice.Portal.Tests;

/// <summary>The chart never shows invented medical history, and never presents a blank as a clean bill of health.</summary>
public sealed class ClinicalSafetyTests
{
    [Fact]
    public async Task Medical_history_is_empty_because_none_is_recorded()
    {
        var tenant = Mock.Of<ITenantProvider>(t => t.TenantId == "tenant-a");
        await using var db = new CloudDentalDbContext(
            new DbContextOptionsBuilder<CloudDentalDbContext>().UseSqlite("Data Source=:memory:").Options, tenant);

        var info = await new ClinicalChartService(db, tenant, NullLogger<ClinicalChartService>.Instance).GetPatientMedicalInfoAsync(1);

        Assert.Empty(info.Allergies);
        Assert.Empty(info.MedicalConditions);
        Assert.Empty(info.Medications);
        Assert.Equal(("", null, null), (info.BloodPressure, info.HeartRate, info.Temperature));
    }
}
