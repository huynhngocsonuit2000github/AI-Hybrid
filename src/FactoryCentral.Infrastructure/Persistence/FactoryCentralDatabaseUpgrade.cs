using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Infrastructure.Persistence;

public static class FactoryCentralDatabaseUpgrade
{
    public static async Task<int> ApplyAsync(FactoryCentralDbContext db, CancellationToken ct = default)
    {
        await db.Database.MigrateAsync(ct);
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            // Early builds recorded AiDeploymentManager before these fields were added.
            // Check and repair the physical schema under the same SQLite write lock.
            await using var transaction = connection.BeginTransaction(deferred: false);
            var added = await AddMissingColumnsAsync(connection, transaction, "DeploymentConfigurations",
                [("InitializingPagesSite", "INTEGER NOT NULL DEFAULT 0")], ct);
            added += await AddMissingColumnsAsync(connection, transaction, "DeploymentJobs",
                [("ReviewedHeadSha", "TEXT NULL"), ("ReviewSummary", "TEXT NULL")], ct);
            added += await AddMissingColumnsAsync(connection, transaction, "VisualQaRuns",
                [
                    ("DesignArtifactHash", "TEXT NULL"),
                    ("ScreenResultsJson", "TEXT NULL"),
                    ("MultimodalComparisonJson", "TEXT NULL"),
                    ("ScreensExpected", "INTEGER NOT NULL DEFAULT 0"),
                    ("ScreensVerified", "INTEGER NOT NULL DEFAULT 0"),
                    ("ImagesCompared", "INTEGER NOT NULL DEFAULT 0")
                ], ct);
            added += await AddMissingColumnsAsync(connection, transaction, "ApprovedDesignArtifacts",
                [
                    ("DesignVersion", "TEXT NULL"),
                    ("ManifestPath", "TEXT NULL"),
                    ("ManifestSha256", "TEXT NULL"),
                    ("ArtifactBundleSha256", "TEXT NULL"),
                    ("ManifestJson", "TEXT NULL"),
                    ("TaskBindingsJson", "TEXT NULL"),
                    ("AssetCount", "INTEGER NOT NULL DEFAULT 0"),
                    ("TotalAssetBytes", "INTEGER NOT NULL DEFAULT 0"),
                    ("HasImageAssets", "INTEGER NOT NULL DEFAULT 0"),
                    ("HasHtmlPrototype", "INTEGER NOT NULL DEFAULT 0"),
                    ("LocalCacheRelativeDir", "TEXT NULL")
                ], ct);
            await EnsureDesignArtifactAssetsTableAsync(connection, transaction, ct);
            await transaction.CommitAsync(ct);
            return added;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static async Task<int> AddMissingColumnsAsync(SqliteConnection connection, SqliteTransaction transaction,
        string table, (string Name, string Definition)[] required, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA table_info(\"{table}\");";
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                existing.Add(reader.GetString(1));
        }
        if (existing.Count == 0)
            throw new InvalidOperationException($"Deployment table '{table}' is missing after database migration.");

        var added = 0;
        foreach (var (name, definition) in required)
        {
            if (existing.Contains(name))
                continue;
            command.CommandText = $"ALTER TABLE \"{table}\" ADD COLUMN \"{name}\" {definition};";
            await command.ExecuteNonQueryAsync(ct);
            added++;
        }
        return added;
    }

    private static async Task EnsureDesignArtifactAssetsTableAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS "DesignArtifactAssets" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_DesignArtifactAssets" PRIMARY KEY,
                "ArtifactId" TEXT NOT NULL,
                "RequirementId" TEXT NOT NULL,
                "RequirementVersion" INTEGER NOT NULL,
                "PayloadHash" TEXT NOT NULL,
                "KnowledgeCommit" TEXT NOT NULL,
                "DesignVersion" TEXT NOT NULL,
                "ScreenId" TEXT NOT NULL,
                "AssetId" TEXT NOT NULL,
                "Role" TEXT NOT NULL,
                "RepoPath" TEXT NOT NULL,
                "LocalRelativePath" TEXT NOT NULL,
                "Sha256" TEXT NOT NULL,
                "MediaType" TEXT NOT NULL,
                "SizeBytes" INTEGER NOT NULL,
                "Viewport" TEXT NOT NULL,
                "Width" INTEGER NULL,
                "Height" INTEGER NULL,
                "Theme" TEXT NOT NULL,
                "State" TEXT NOT NULL,
                "Caption" TEXT NULL,
                "ImmutableBlobUrl" TEXT NULL,
                "CreatedAt" TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_DesignArtifactAssets_ArtifactId" ON "DesignArtifactAssets" ("ArtifactId");
            CREATE INDEX IF NOT EXISTS "IX_DesignArtifactAssets_ArtifactId_ScreenId" ON "DesignArtifactAssets" ("ArtifactId", "ScreenId");
            CREATE INDEX IF NOT EXISTS "IX_DesignArtifactAssets_RequirementId_RequirementVersion_PayloadHash" ON "DesignArtifactAssets" ("RequirementId", "RequirementVersion", "PayloadHash");
            CREATE INDEX IF NOT EXISTS "IX_DesignArtifactAssets_Sha256" ON "DesignArtifactAssets" ("Sha256");
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
