using CloudDentalOffice.Portal.Data;
using CloudDentalOffice.Portal.Models;
using CloudDentalOffice.Portal.Services.Auth;
using CloudDentalOffice.Portal.Services.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace CloudDentalOffice.Portal.Services;

/// <summary>One line of a comparison: the same count in Dentrix and here.</summary>
public sealed record ComparisonLine(string Label, int Dentrix, int Cdo)
{
    public bool Matches => Dentrix == Cdo;
}

public sealed record ComparisonResult(IReadOnlyList<ComparisonLine> Lines, IReadOnlyList<ImportIssue> Differences)
{
    public bool Matches => Differences.Count == 0 && Lines.All(l => l.Matches);

    public string Summary => Matches
        ? "Everything in the report matches."
        : $"{Differences.Count} differences to review. " +
          string.Join(", ", Lines.Select(l => $"{l.Label}: Dentrix {l.Dentrix}, here {l.Cdo}")) + ".";
}

/// <summary>Totals staff read from Dentrix's own screens. They catch rows the export itself left out.</summary>
public sealed record DentrixTotals(int? Patients = null, int? ActivePatients = null);

/// <summary>
/// Compares a Dentrix report with the records already here and changes nothing but the import history.
/// Differences name the fields that differ, never their values.
/// </summary>
public sealed class DentrixComparisonService(DbContextOptions<CloudDentalDbContext> options, ITenantProvider tenant, TimeProvider time)
{
    private ITenantProvider Practice(ImportTarget target)
    {
        if (string.IsNullOrWhiteSpace(tenant.TenantId) || !StaffRoles.CanManagePayers(tenant.User))
            throw new UnauthorizedAccessException("Only practice staff can compare imports.");
        return TrialCopyTenant.For(tenant, target);
    }

    public async Task<ComparisonResult> ComparePatientsAsync(PatientImportPreview report, DentrixTotals totals,
        ImportTarget target = ImportTarget.Live, ImportFile? file = null, CancellationToken cancellationToken = default)
    {
        var practice = Practice(target);
        await using var db = new CloudDentalDbContext(options, practice);
        var patients = await db.Patients.AsNoTracking().ToDictionaryAsync(p => p.PatientId, cancellationToken);
        var links = await db.ImportedRecordLinks.AsNoTracking()
            .Where(x => x.Source == ImportSources.Dentrix && x.EntityType == ImportedEntityTypes.Patient)
            .ToDictionaryAsync(x => x.ExternalId, StringComparer.OrdinalIgnoreCase, cancellationToken);

        var differences = new List<ImportIssue>(report.Issues.Where(i => i.Message.StartsWith("Skipped")));
        var skipped = differences.Count;
        var seen = new HashSet<int>();
        foreach (var source in report.Patients)
        {
            var link = (source.ChartNumber is { } chart ? links.GetValueOrDefault(chart) : null) ?? links.GetValueOrDefault(source.NameKey);
            if (link is null || !patients.TryGetValue(link.LocalId, out var patient))
            {
                differences.Add(new(source.Row, source.ChartNumber, "In the Dentrix report but not imported here."));
                continue;
            }
            seen.Add(patient.PatientId);
            var fields = DifferingFields(patient, source);
            if (fields.Count > 0) differences.Add(new(source.Row, source.ChartNumber, $"Different here: {string.Join(", ", fields)}."));
        }
        foreach (var link in links.Values.Where(l => !seen.Contains(l.LocalId) && patients.ContainsKey(l.LocalId)))
            differences.Add(new(0, link.ExternalId.StartsWith(DentrixPatientCsv.NameKeyPrefix, StringComparison.Ordinal) ? null : link.ExternalId,
                $"Imported earlier as patient {link.LocalId} but no longer in the Dentrix report. It may have been merged or removed in Dentrix."));

        // Counted over patients that came from Dentrix; people added here first aren't expected in the report.
        var imported = links.Values.Select(l => patients.GetValueOrDefault(l.LocalId)).OfType<Patient>().ToList();
        var reportRows = report.Patients.Count + skipped;
        var lines = new List<ComparisonLine>
        {
            new("Patients in the report", reportRows, imported.Count),
            new("Active patients in the report", report.Patients.Count(p => p.Status == "Active"), imported.Count(p => p.Status == "Active"))
        };
        if (totals.Patients is { } all) lines.Add(new("Patients shown in Dentrix", all, imported.Count));
        if (totals.ActivePatients is { } active) lines.Add(new("Active patients shown in Dentrix", active, imported.Count(p => p.Status == "Active")));
        return await SaveAsync(db, practice, ImportRunKinds.PatientComparison, file, reportRows, new(lines, differences), cancellationToken);
    }

    public async Task<ComparisonResult> CompareInsuranceAsync(InsuranceImportPreview report,
        ImportTarget target = ImportTarget.Live, ImportFile? file = null, CancellationToken cancellationToken = default)
    {
        var practice = Practice(target);
        await using var db = new CloudDentalDbContext(options, practice);
        var patients = await db.Patients.AsNoTracking().Include(p => p.Insurances).ThenInclude(i => i.InsurancePlan)
            .ToListAsync(cancellationToken);
        var differences = new List<ImportIssue>(report.Issues.Where(i => i.Message.StartsWith("Skipped")));
        var skipped = differences.Count;
        var matched = await DentrixPatientImportService.MatchRowsAsync(db, report.Rows, patients, differences, cancellationToken);

        var found = new HashSet<int>();
        foreach (var (row, patient) in matched)
        {
            var expected = row.Coverage;
            var current = patient.Insurances.FirstOrDefault(i => i.IsActive && !found.Contains(i.PatientInsuranceId) &&
                string.Equals(i.MemberId, expected.MemberId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(i.InsurancePlan.PayerId, expected.PayerId, StringComparison.OrdinalIgnoreCase));
            if (current is null)
            {
                differences.Add(new(row.Row, row.ChartNumber, "This plan is in the Dentrix report but not active here."));
                continue;
            }
            found.Add(current.PatientInsuranceId);
            var fields = new List<string>();
            if (expected.SequenceNumber != 0 && expected.SequenceNumber != current.SequenceNumber) fields.Add("primary or secondary order");
            if (!Same(expected.GroupNumber, current.GroupNumber)) fields.Add("group number");
            if (expected.Relationship != current.RelationshipToSubscriber) fields.Add("relationship to subscriber");
            if (fields.Count > 0) differences.Add(new(row.Row, row.ChartNumber, $"Different here: {string.Join(", ", fields)}."));
        }
        var active = patients.SelectMany(p => p.Insurances).Where(i => i.IsActive).ToList();
        foreach (var extra in active.Where(i => !found.Contains(i.PatientInsuranceId)))
            differences.Add(new(0, null, $"Patient {extra.PatientId} has an active plan here that isn't in the Dentrix report."));

        var reportRows = report.Rows.Count + skipped;
        return await SaveAsync(db, practice, ImportRunKinds.InsuranceComparison, file, reportRows,
            new([new("Current insurance plans", reportRows, active.Count)], differences), cancellationToken);
    }

    private async Task<ComparisonResult> SaveAsync(CloudDentalDbContext db, ITenantProvider practice, string kind, ImportFile? file,
        int rows, ComparisonResult result, CancellationToken cancellationToken)
    {
        ImportRunService.Record(db, practice, kind, file, rows, result.Summary, result.Differences, time.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(cancellationToken);
        return result;
    }

    /// <summary>A blank contact cell in the report isn't a difference, because the import keeps what is here.</summary>
    private static List<string> DifferingFields(Patient patient, ImportedPatient source)
    {
        var fields = new List<string>();
        void Check(string label, bool same) { if (!same) fields.Add(label); }
        Check("name", Same(patient.FirstName, source.FirstName) && Same(patient.LastName, source.LastName) &&
            Same(patient.MiddleName, source.MiddleName) && Same(patient.PreferredName, source.PreferredName));
        Check("birth date", patient.DateOfBirth.Date == source.DateOfBirth.Date);
        Check("gender", patient.Gender == source.Gender);
        Check("status", patient.Status == source.Status);
        Check("email", source.Email is null || Same(patient.Email, source.Email));
        Check("phone", (source.PrimaryPhone is null || Same(patient.PrimaryPhone, source.PrimaryPhone)) &&
            (source.SecondaryPhone is null || Same(patient.SecondaryPhone, source.SecondaryPhone)));
        Check("address", source.Address1 is null || Same(patient.Address1, source.Address1) && Same(patient.Address2, source.Address2) &&
            Same(patient.City, source.City) && Same(patient.State, source.State) && Same(patient.ZipCode, source.ZipCode));
        return fields;
    }

    private static bool Same(string? a, string? b) =>
        string.Equals(string.IsNullOrWhiteSpace(a) ? null : a.Trim(), string.IsNullOrWhiteSpace(b) ? null : b.Trim(), StringComparison.OrdinalIgnoreCase);
}
