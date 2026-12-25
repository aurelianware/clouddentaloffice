using Microsoft.EntityFrameworkCore;

namespace CloudDentalOffice.Portal.Data;

/// <summary>Matches AddImportRuns for PostgreSQL installations provisioned using EnsureCreated.</summary>
public static class ImportRunSchemaReconciliation
{
    public static async Task ApplyAsync(CloudDentalDbContext db, string provider, ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (!provider.Equals("PostgreSQL", StringComparison.OrdinalIgnoreCase)) return;
        const string sql = """
            CREATE TABLE IF NOT EXISTS "ImportRuns" (
                "Id" uuid NOT NULL,
                "TenantId" character varying(64) NOT NULL DEFAULT 'demo',
                "Source" character varying(32) NOT NULL,
                "Kind" character varying(32) NOT NULL,
                "FileName" character varying(255),
                "FileHash" character varying(64),
                "RowCount" integer NOT NULL,
                "IssueCount" integer NOT NULL,
                "Summary" character varying(500) NOT NULL,
                "IssuesJson" text NOT NULL,
                "RanAt" timestamp with time zone NOT NULL,
                "RanBy" character varying(255) NOT NULL,
                CONSTRAINT "PK_ImportRuns" PRIMARY KEY ("Id")
            );
            CREATE INDEX IF NOT EXISTS "IX_ImportRuns_TenantId" ON "ImportRuns" ("TenantId");
            CREATE INDEX IF NOT EXISTS "IX_ImportRuns_TenantId_RanAt" ON "ImportRuns" ("TenantId", "RanAt");
            CREATE TABLE IF NOT EXISTS "ImportLocks" (
                "Id" uuid NOT NULL,
                "TenantId" character varying(64) NOT NULL DEFAULT 'demo',
                "LockedAt" timestamp with time zone NOT NULL,
                "LockedBy" character varying(255) NOT NULL,
                CONSTRAINT "PK_ImportLocks" PRIMARY KEY ("Id")
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_ImportLocks_TenantId" ON "ImportLocks" ("TenantId");
            """;
        await db.Database.ExecuteSqlRawAsync(sql, cancellationToken);
        logger.LogInformation("Import run schema reconciliation completed");
    }
}
