using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudDentalOffice.Portal.Data;
using CloudDentalOffice.Portal.Models;
using CloudDentalOffice.Portal.Services.Auth;
using CloudDentalOffice.Portal.Services.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace CloudDentalOffice.Portal.Services;

public enum ImportTarget { Live, Trial }

/// <summary>The uploaded file, for the import history.</summary>
public sealed record ImportFile(string Name, string Hash)
{
    public static ImportFile From(string name, string text)
    {
        var fileName = Path.GetFileName(name);
        return new(fileName.Length <= 255 ? fileName : fileName[..255],
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant());
    }
}

/// <summary>
/// The practice's trial copy: the same database under a separate tenant ID that no one signs in as,
/// so trial records never show in the live practice's schedule, billing or patient list.
/// </summary>
public sealed class TrialCopyTenant : ITenantProvider
{
    public const string Suffix = "~trial";

    public TrialCopyTenant(ITenantProvider practice)
    {
        if (practice.TenantId.EndsWith(Suffix, StringComparison.Ordinal))
            throw new InvalidOperationException("A trial copy can't have its own trial copy.");
        TenantId = practice.TenantId + Suffix;
        if (TenantId.Length > 64) throw new InvalidOperationException("The practice ID is too long for a trial copy.");
        User = practice.User;
    }

    public string TenantId { get; }
    public ClaimsPrincipal? User { get; }

    public static ITenantProvider For(ITenantProvider practice, ImportTarget target) =>
        target == ImportTarget.Trial ? new TrialCopyTenant(practice) : practice;
}

public sealed class ImportsLockedException() : InvalidOperationException(
    "Imports are locked because the practice has gone live. Importing now would replace changes staff made here.");

/// <summary>Import history, the go-live lock and the trial copy.</summary>
public sealed class ImportRunService(DbContextOptions<CloudDentalDbContext> options, ITenantProvider tenant, TimeProvider time)
{
    private void RequireStaff()
    {
        if (string.IsNullOrWhiteSpace(tenant.TenantId) || !StaffRoles.CanManagePayers(tenant.User))
            throw new UnauthorizedAccessException("Only practice staff can see imports.");
    }

    private void RequireAdmin()
    {
        RequireStaff();
        if (tenant.User?.IsInRole("Admin") != true)
            throw new UnauthorizedAccessException("Only an administrator can lock or unlock imports.");
    }

    public async Task<List<ImportRun>> ListAsync(ImportTarget target, CancellationToken cancellationToken = default)
    {
        RequireStaff();
        await using var db = new CloudDentalDbContext(options, TrialCopyTenant.For(tenant, target));
        return await db.ImportRuns.AsNoTracking().OrderByDescending(x => x.RanAt).Take(50).ToListAsync(cancellationToken);
    }

    public async Task<ImportLock?> GetLockAsync(CancellationToken cancellationToken = default)
    {
        RequireStaff();
        await using var db = new CloudDentalDbContext(options, tenant);
        return await db.ImportLocks.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
    }

    public async Task LockAsync(CancellationToken cancellationToken = default)
    {
        RequireAdmin();
        await using var db = new CloudDentalDbContext(options, tenant);
        if (await db.ImportLocks.AnyAsync(cancellationToken)) return;
        db.ImportLocks.Add(new ImportLock { TenantId = tenant.TenantId, LockedAt = time.GetUtcNow().UtcDateTime, LockedBy = Person(tenant.User) });
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task UnlockAsync(CancellationToken cancellationToken = default)
    {
        RequireAdmin();
        await using var db = new CloudDentalDbContext(options, tenant);
        await db.ImportLocks.ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>Empties the trial copy so the next trial starts from nothing. Its history is kept; the live practice isn't touched.</summary>
    public async Task ClearTrialAsync(CancellationToken cancellationToken = default)
    {
        RequireStaff();
        await using var db = new CloudDentalDbContext(options, new TrialCopyTenant(tenant));
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.ImportedRecordLinks.ExecuteDeleteAsync(cancellationToken);
        await db.PatientInsurances.ExecuteDeleteAsync(cancellationToken);
        await db.Patients.ExecuteDeleteAsync(cancellationToken);
        await db.InsurancePlans.ExecuteDeleteAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>Adds the run to <paramref name="db"/>; the caller saves it with the imported records.</summary>
    internal static void Record(CloudDentalDbContext db, ITenantProvider target, string kind, ImportFile? file,
        int rows, string summary, IReadOnlyList<ImportIssue> issues, DateTime now) =>
        db.ImportRuns.Add(new ImportRun
        {
            TenantId = target.TenantId, Source = ImportSources.Dentrix, Kind = kind, FileName = file?.Name, FileHash = file?.Hash,
            RowCount = rows, IssueCount = issues.Count, Summary = summary.Length <= 500 ? summary : summary[..500],
            IssuesJson = JsonSerializer.Serialize(issues), RanAt = now, RanBy = Person(target.User)
        });

    internal static async Task RequireUnlockedAsync(CloudDentalDbContext db, CancellationToken cancellationToken)
    {
        // The trial copy never has a lock of its own, so it can still be used after go-live.
        if (await db.ImportLocks.AnyAsync(cancellationToken)) throw new ImportsLockedException();
    }

    private static string Person(ClaimsPrincipal? user)
    {
        var name = user?.FindFirst(ClaimTypes.Email)?.Value ?? user?.Identity?.Name ?? "Unknown";
        return name.Length <= 255 ? name : name[..255];
    }
}
