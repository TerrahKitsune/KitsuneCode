using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using KitsuneCode.Core.Storage;
using Microsoft.Data.Sqlite;

namespace KitsuneCode.Storage.Sqlite;

/// <summary>Brings the database up to the newest numbered script in <c>Schema\NNN_*.sql</c>, recorded in <c>schema_version</c>.</summary>
internal static partial class SchemaMigrator
{
    public static void Migrate(SqliteConnection db)
    {
        Run(db, "CREATE TABLE IF NOT EXISTS schema_version (version INTEGER NOT NULL)");
        using var tx = db.BeginTransaction(deferred: false);
        int current = Scalar(db, "SELECT coalesce(max(version), 0) FROM schema_version");
        var scripts = Scripts().ToList();

        // A database a newer kc has changed is not one this kc may write to.
        if (scripts.Count > 0 && current > scripts.Max(s => s.Version))
        {
            throw new SessionDatabaseException($"The session database is from a newer kc (schema version {current}); this kc knows up to {scripts.Max(s => s.Version)}. Update kc.");
        }

        foreach (var (version, sql) in scripts.Where(s => s.Version > current))
        {
            Run(db, sql);
            Run(db, $"INSERT INTO schema_version (version) VALUES ({version})");
        }
        tx.Commit();
    }

    private static IEnumerable<(int Version, string Sql)> Scripts()
    {
        var assembly = typeof(SchemaMigrator).Assembly;
        return assembly.GetManifestResourceNames()
            .Select(name => (Name: name, Match: ScriptName().Match(name)))
            .Where(x => x.Match.Success)
            .Select(x =>
            {
                using var stream = assembly.GetManifestResourceStream(x.Name)!;
                using var reader = new StreamReader(stream);
                return (int.Parse(x.Match.Groups[1].Value), reader.ReadToEnd());
            })
            .OrderBy(s => s.Item1);
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Migration: runs the migrator's own text and the schema scripts embedded in this assembly.")]
    private static void Run(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Migration: runs the migrator's own text.")]
    private static int Scalar(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(command.ExecuteScalar());
    }

    [GeneratedRegex(@"\.Schema\.(\d{3})_[^.]+\.sql$")]
    private static partial Regex ScriptName();
}
