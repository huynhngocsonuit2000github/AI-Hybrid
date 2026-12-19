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
}
