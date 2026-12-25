using System.ComponentModel.DataAnnotations;

namespace CloudDentalOffice.Portal.Models;

/// <summary>
/// One completed import or comparison: which file, who ran it and what it did.
/// Saved in the same transaction as the imported records, so a run exists only if its data does.
/// </summary>
public sealed class ImportRun : ITenantEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [MaxLength(64)] public string TenantId { get; set; } = string.Empty;
    [MaxLength(32)] public string Source { get; set; } = string.Empty;
    [MaxLength(32)] public string Kind { get; set; } = string.Empty;
    [MaxLength(255)] public string? FileName { get; set; }
    /// <summary>SHA-256 of the file's text, to tell whether two runs used the same export.</summary>
    [MaxLength(64)] public string? FileHash { get; set; }
    public int RowCount { get; set; }
    public int IssueCount { get; set; }
    [MaxLength(500)] public string Summary { get; set; } = string.Empty;
    /// <summary>Issues by row and chart number. Never holds patient names.</summary>
    public string IssuesJson { get; set; } = "[]";
    public DateTime RanAt { get; set; }
    [MaxLength(255)] public string RanBy { get; set; } = string.Empty;
}

public static class ImportRunKinds
{
    public const string Patients = "Patients";
    public const string Insurance = "Insurance";
    public const string FeeSchedule = "FeeSchedule";
    public const string PatientComparison = "PatientComparison";
    public const string InsuranceComparison = "InsuranceComparison";
}

/// <summary>Present once the practice has gone live: patient and insurance imports into the live practice are refused.</summary>
public sealed class ImportLock : ITenantEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [MaxLength(64)] public string TenantId { get; set; } = string.Empty;
    public DateTime LockedAt { get; set; }
    [MaxLength(255)] public string LockedBy { get; set; } = string.Empty;
}
