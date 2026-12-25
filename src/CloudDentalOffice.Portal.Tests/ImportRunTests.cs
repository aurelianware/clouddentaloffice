using System.Security.Claims;
using CloudDentalOffice.Portal.Data;
using CloudDentalOffice.Portal.Models;
using CloudDentalOffice.Portal.Services;
using CloudDentalOffice.Portal.Services.Tenancy;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace CloudDentalOffice.Portal.Tests;

public sealed class ImportRunTests : IAsyncLifetime
{
    private static readonly DateTime Today = new(2026, 10, 27);

    // Synthetic patients only. Real exports contain PHI and must never be committed.
    private const string Csv = """
        Chart Number,First Name,Last Name,Birth Date,Gender,Home Phone,Email,Status
        T1,Alpha,Testone,01/02/1980,F,5550100001,alpha@example.com,Active
        T2,Beta,Testtwo,03/04/1990,M,5550100002,,Active
        ,Gamma,Testthree,05/06/2000,F,,,Inactive
        """;

    private const string InsuranceCsv = """
        Chart Number,Patient,Birth Date,Insurance Carrier,Payer ID,Subscriber ID #,Subscriber,Insurance Plan Order,Group Number
        T1,"Testone, Alpha",01/02/1980,Delta Dental of Test,DDTST,M1,"Testone, Alpha",1,G1
        T2,"Testtwo, Beta",03/04/1990,Test Mutual,TMUT1,M2,"Testtwo, Beta",1,G2
        """;

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private DbContextOptions<CloudDentalDbContext> _options = null!;
    private readonly Tenant _tenant = new("practice-a");

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _options = new DbContextOptionsBuilder<CloudDentalDbContext>().UseSqlite(_connection).Options;
        await using var db = Db();
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task ImportsAreRecordedWithFilePersonAndIssuesButNoPatientNames()
    {
        var file = ImportFile.From("C:/exports/patients.csv", Csv);
        await Importer().ImportAsync(Patients(Csv + "\nT9,Nobirthday,Testnine,,F,,,Active"), ImportTarget.Live, file);
        var run = Assert.Single(await Runs().ListAsync(ImportTarget.Live));
        Assert.Equal((ImportRunKinds.Patients, "patients.csv", file.Hash, 3, 1, "staff@example.com"),
            (run.Kind, run.FileName, run.FileHash, run.RowCount, run.IssueCount, run.RanBy));
        Assert.Contains("Imported 3 new", run.Summary);
        Assert.Contains("T9", run.IssuesJson);
        Assert.DoesNotContain("Testnine", run.IssuesJson);
        Assert.Empty(await Runs(new Tenant("practice-b")).ListAsync(ImportTarget.Live));
    }

    [Fact]
    public async Task FeeScheduleImportsAreRecorded()
    {
        var preview = DentrixFeeScheduleCsv.Parse("Fee Schedule,Test fees\nCode,Description,Fee,No Write-off,Paid In Full,Active\nD0120,Exam,50.00,False,False,True");
        await new FeeScheduleService(_options, _tenant).ImportAsync([preview], null, new Dictionary<string, ImportFile> { ["Test fees"] = new("fees.csv", "abc") });
        var run = Assert.Single(await Runs().ListAsync(ImportTarget.Live));
        Assert.Equal((ImportRunKinds.FeeSchedule, "fees.csv", 1), (run.Kind, run.FileName, run.RowCount));
    }

    [Fact]
    public async Task LockStopsLiveImportsUntilAnAdministratorUnlocks()
    {
        var staff = new Tenant("practice-a", "Staff");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Runs(staff).LockAsync());
        await Runs().LockAsync();
        await Runs().LockAsync();
        Assert.Equal("staff@example.com", (await Runs(staff).GetLockAsync())?.LockedBy);

        await Assert.ThrowsAsync<ImportsLockedException>(() => Importer().ImportAsync(Patients()));
        await Assert.ThrowsAsync<ImportsLockedException>(() => Importer().ImportCoveragesAsync(Insurance()));
        await using (var db = Db())
        {
            Assert.Equal(0, await db.Patients.CountAsync());
            Assert.Equal(0, await db.ImportRuns.CountAsync());
        }
        // The trial copy and other practices are unaffected.
        Assert.Equal(3, (await Importer().ImportAsync(Patients(), ImportTarget.Trial)).Created);
        Assert.Equal(3, (await Importer(new Tenant("practice-b")).ImportAsync(Patients())).Created);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Runs(staff).UnlockAsync());
        await Runs().UnlockAsync();
        Assert.Equal(3, (await Importer().ImportAsync(Patients())).Created);
    }

    [Fact]
    public async Task TrialCopyIsSeparateAndEmptyingItLeavesLiveRecordsAlone()
    {
        await Importer().ImportAsync(Patients());
        await Importer().ImportCoveragesAsync(Insurance());
        await Importer(new Tenant("practice-b")).ImportAsync(Patients(), ImportTarget.Trial);
        Assert.Equal(3, (await Importer().ImportAsync(Patients(), ImportTarget.Trial)).Created);
        Assert.Equal(2, (await Importer().ImportCoveragesAsync(Insurance(), ImportTarget.Trial)).CoveragesAdded);

        await using (var db = Db()) Assert.Equal(3, await db.Patients.CountAsync());
        await Runs().ClearTrialAsync();
        await using (var db = Db())
        {
            Assert.Equal((3, 2, 2, 3), (await db.Patients.CountAsync(), await db.PatientInsurances.CountAsync(),
                await db.InsurancePlans.CountAsync(), await db.ImportedRecordLinks.CountAsync()));
            Assert.Equal(["practice-a", "practice-b~trial"], await db.Patients.IgnoreQueryFilters().Select(p => p.TenantId).Distinct().OrderBy(x => x).ToListAsync());
        }
        Assert.Equal(2, (await Runs().ListAsync(ImportTarget.Trial)).Count);
        Assert.Equal(3, (await Importer().ImportAsync(Patients(), ImportTarget.Trial)).Created);
        Assert.Throws<InvalidOperationException>(() => new TrialCopyTenant(new Tenant("practice-a~trial")));
    }

    [Fact]
    public async Task PatientComparisonMatchesRightAfterAnImportThenFindsEveryKindOfDifference()
    {
        await Importer().ImportAsync(Patients());
        var same = await Comparer().ComparePatientsAsync(Patients(), new(3, 2));
        Assert.True(same.Matches, same.Summary);
        Assert.Equal(4, same.Lines.Count);

        await using (var db = Db())
        {
            var alpha = await db.Patients.SingleAsync(p => p.FirstName == "Alpha");
            alpha.PrimaryPhone = "5550109999";
            alpha.Status = "Inactive";
            // Added here first, so it isn't expected in Dentrix.
            db.Patients.Add(new Patient { TenantId = "practice-a", FirstName = "Online", LastName = "Booking", DateOfBirth = Today, Gender = "U" });
            await db.SaveChangesAsync();
        }
        // Beta is gone from the report, Delta is new, and Dentrix's screen shows one patient the export left out.
        var report = Patients(Csv.Replace("T2,Beta,Testtwo,03/04/1990", "T4,Delta,Testfour,07/08/1970"));
        var result = await Comparer().ComparePatientsAsync(report, new(4));
        Assert.False(result.Matches);
        Assert.Contains(result.Differences, d => d is { ChartNumber: "T1", Message: "Different here: status, phone." });
        Assert.Contains(result.Differences, d => d.ChartNumber == "T4" && d.Message.Contains("not imported"));
        Assert.Contains(result.Differences, d => d.ChartNumber == "T2" && d.Message.Contains("no longer in the Dentrix report"));
        Assert.Equal(3, result.Differences.Count);
        Assert.Contains(result.Lines, l => l is { Label: "Patients shown in Dentrix", Dentrix: 4, Cdo: 3, Matches: false });
        Assert.Contains(result.Lines, l => l is { Label: "Active patients in the report", Dentrix: 2, Cdo: 1 });
        Assert.Equal(2, (await Runs().ListAsync(ImportTarget.Live)).Count(r => r.Kind == ImportRunKinds.PatientComparison));
    }

    [Fact]
    public async Task RowsThatCannotBeReadCountAgainstTheComparison()
    {
        await Importer().ImportAsync(Patients());
        var result = await Comparer().ComparePatientsAsync(Patients(Csv + "\nT9,Nobirthday,Testnine,,F,,,Active"), new());
        Assert.Contains(result.Lines, l => l is { Label: "Patients in the report", Dentrix: 4, Cdo: 3 });
        Assert.Equal("T9", Assert.Single(result.Differences).ChartNumber);
    }

    [Fact]
    public async Task InsuranceComparisonFindsMissingChangedAndExtraPlans()
    {
        await Importer().ImportAsync(Patients(), ImportTarget.Trial);
        await Importer().ImportCoveragesAsync(Insurance(), ImportTarget.Trial);
        Assert.True((await Comparer().CompareInsuranceAsync(Insurance(), ImportTarget.Trial)).Matches);
        // The live practice has no patients, so nothing matches there.
        Assert.Equal(2, (await Comparer().CompareInsuranceAsync(Insurance())).Differences.Count);

        var report = Insurance(InsuranceCsv.Replace(",1,G1", ",2,G9").Replace("TMUT1,M2", "TMUT1,M7"));
        var result = await Comparer().CompareInsuranceAsync(report, ImportTarget.Trial);
        Assert.Contains(result.Differences, d => d is { ChartNumber: "T1", Message: "Different here: primary or secondary order, group number." });
        Assert.Contains(result.Differences, d => d.ChartNumber == "T2" && d.Message.Contains("not active here"));
        Assert.Contains(result.Differences, d => d.Row == 0 && d.Message.Contains("isn't in the Dentrix report"));
        Assert.Equal(3, result.Differences.Count);
    }

    [Fact]
    public async Task PatientsCannotCompareSeeHistoryOrEmptyTheTrialCopy()
    {
        var patient = new Tenant("practice-a", "Patient");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Comparer(patient).ComparePatientsAsync(Patients(), new()));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Runs(patient).ListAsync(ImportTarget.Live));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Runs(patient).ClearTrialAsync());
    }

    private static PatientImportPreview Patients(string csv = Csv) => DentrixPatientCsv.Parse(csv, Today);
    private static InsuranceImportPreview Insurance(string csv = InsuranceCsv) => DentrixInsuranceCsv.Parse(csv, Today);
    private CloudDentalDbContext Db() => new(_options, _tenant);
    private ImportRunService Runs(ITenantProvider? tenant = null) => new(_options, tenant ?? _tenant, TimeProvider.System);
    private DentrixComparisonService Comparer(ITenantProvider? tenant = null) => new(_options, tenant ?? _tenant, TimeProvider.System);
    private DentrixPatientImportService Importer(ITenantProvider? tenant = null) =>
        new(_options, tenant ?? _tenant, TimeProvider.System, NullLogger<DentrixPatientImportService>.Instance);

    private sealed class Tenant(string id, string role = "Admin") : ITenantProvider
    {
        public string TenantId => id;
        public ClaimsPrincipal User => new(new ClaimsIdentity([new System.Security.Claims.Claim(ClaimTypes.Role, role),
            new System.Security.Claims.Claim(ClaimTypes.Email, "staff@example.com")], "test"));
    }
}
