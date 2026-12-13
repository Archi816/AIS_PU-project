using Microsoft.EntityFrameworkCore;

namespace Lems;

/// <summary>
/// The project has no EF migrations: EnsureCreated builds a NEW database only. Columns that were added after the first
/// release are added here to databases that already exist. Every statement is idempotent (safe to run on every start).
/// CORE: columns added after the first release. OPS: the three demand-module tables (Ops()), because EnsureCreated
/// does not add new tables to an Ops database that already exists.
/// </summary>
public static class SchemaUpgrade
{
    // (table, column, SQL Server type, Postgres type, SQLite type, default literal)
    static readonly (string Table, string Column, string SqlServer, string Postgres, string Sqlite, string Default)[] Columns =
    {
        ("Equipment", "specifications", "nvarchar(1000)", "varchar(1000)", "TEXT", "''"),
        ("Equipment", "contact_name", "nvarchar(50)", "varchar(50)", "TEXT", "''"),
        ("Equipment", "contact_email", "nvarchar(100)", "varchar(100)", "TEXT", "''"),
        ("Users", "email_notifications", "bit", "boolean", "INTEGER", "1"),
    };

    public static void Core(CoreDb core, ILogger log)
    {
        var provider = core.Database.ProviderName ?? "";
        foreach (var c in Columns)
        {
            try
            {
                if (provider.Contains("SqlServer"))
                    core.Database.ExecuteSqlRaw($"IF COL_LENGTH('{c.Table}', '{c.Column}') IS NULL ALTER TABLE [{c.Table}] ADD [{c.Column}] {c.SqlServer} NOT NULL CONSTRAINT [DF_{c.Table}_{c.Column}] DEFAULT {c.Default}");
                else if (provider.Contains("Npgsql"))
                    core.Database.ExecuteSqlRaw($"ALTER TABLE \"{c.Table}\" ADD COLUMN IF NOT EXISTS \"{c.Column}\" {c.Postgres} NOT NULL DEFAULT {c.Default}");
                else if (provider.Contains("Sqlite") && !SqliteHasColumn(core, c.Table, c.Column))
                    core.Database.ExecuteSqlRaw($"ALTER TABLE \"{c.Table}\" ADD COLUMN \"{c.Column}\" {c.Sqlite} NOT NULL DEFAULT {c.Default}");
            }
            catch (Exception ex)
            {
                log.LogWarning("Schema upgrade of {Table}.{Column} failed: {Msg}", c.Table, c.Column, ex.Message);
            }
        }
    }

    // ---------- OPS: demand module tables ----------
    // Kind: int | str:N | text | date | dt (a trailing ? = nullable). Column names follow ModelRules.SnakeColumns.
    static readonly (string Table, (string Name, string Kind)[] Cols, (string Index, bool Unique, string[] Cols)[] Indexes)[] OpsTables =
    {
        ("DemandRequests", new[] {
            ("id", "id"), ("user_id", "int"), ("equipment_id", "int"), ("requested_start", "dt"), ("requested_end", "dt"),
            ("result", "str:30"), ("data_source", "str:20"), ("created_at", "dt") },
         new[] { ("ux_demand_requests_user_equipment_start", true, new[] { "user_id", "equipment_id", "requested_start" }) }),
        ("DemandForecasts", new[] {
            ("id", "id"), ("run_id", "str:32"), ("equipment_type", "str:10"), ("forecast_date", "date"), ("predicted_demand", "int"),
            ("capacity_hours", "int"), ("available_units", "int"), ("deficit_hours", "int"), ("model", "str:50"),
            ("model_version", "str:30"), ("data_source", "str:20"), ("created_by", "int"), ("created_at", "dt") },
         new[] { ("ix_demand_forecasts_type_date", false, new[] { "equipment_type", "forecast_date" }) }),
        ("DemandRecommendations", new[] {
            ("id", "id"), ("run_id", "str:32"), ("rec_type", "str:30"), ("equipment_type", "str:10"), ("equipment_id", "int?"),
            ("alternative_equipment_id", "int?"), ("target_date", "date"), ("window_start", "dt?"), ("window_end", "dt?"),
            ("title", "str:100"), ("rationale", "str:1000"), ("factors", "text"), ("predicted_demand", "int"),
            ("capacity_hours", "int"), ("deficit_hours", "int"), ("status", "str:20"), ("decided_by", "int?"),
            ("decided_at", "dt?"), ("decision_note", "str:500?"), ("created_at", "dt") },
         new[] { ("ix_demand_recommendations_status_type", false, new[] { "status", "equipment_type" }) }),
    };

    static string ColType(string provider, string kind)
    {
        var k = kind.TrimEnd('?');
        var sqlServer = provider.Contains("SqlServer"); var pg = provider.Contains("Npgsql");
        if (k == "int") return pg ? "integer" : sqlServer ? "int" : "INTEGER";
        if (k == "date") return pg ? "date" : sqlServer ? "date" : "TEXT";
        if (k == "dt") return pg ? "timestamp without time zone" : sqlServer ? "datetime2" : "TEXT";
        if (k == "text") return pg ? "text" : sqlServer ? "nvarchar(max)" : "TEXT";
        if (k.StartsWith("str:")) { var n = k[4..]; return pg ? $"varchar({n})" : sqlServer ? $"nvarchar({n})" : "TEXT"; }
        throw new ArgumentException("Unknown column kind " + kind);
    }

    public static void Ops(OpsDb ops, ILogger log)
    {
        var provider = ops.Database.ProviderName ?? "";
        var sqlServer = provider.Contains("SqlServer"); var pg = provider.Contains("Npgsql");
        string Q(string n) => sqlServer ? $"[{n}]" : $"\"{n}\"";
        foreach (var t in OpsTables)
        {
            try
            {
                var cols = string.Join(", ", t.Cols.Select(c =>
                {
                    if (c.Kind == "id") return pg ? $"{Q(c.Name)} integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY"
                        : sqlServer ? $"{Q(c.Name)} int IDENTITY(1,1) PRIMARY KEY" : $"{Q(c.Name)} INTEGER PRIMARY KEY AUTOINCREMENT";
                    return $"{Q(c.Name)} {ColType(provider, c.Kind)} {(c.Kind.EndsWith('?') ? "NULL" : "NOT NULL")}";
                }));
                ops.Database.ExecuteSqlRaw(sqlServer
                    ? $"IF OBJECT_ID(N'{t.Table}', N'U') IS NULL CREATE TABLE {Q(t.Table)} ({cols})"
                    : $"CREATE TABLE IF NOT EXISTS {Q(t.Table)} ({cols})");
                foreach (var ix in t.Indexes)
                {
                    var list = string.Join(", ", ix.Cols.Select(Q));
                    var unique = ix.Unique ? "UNIQUE " : "";
                    ops.Database.ExecuteSqlRaw(sqlServer
                        ? $"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{ix.Index}' AND object_id = OBJECT_ID(N'{t.Table}')) CREATE {unique}INDEX {Q(ix.Index)} ON {Q(t.Table)} ({list})"
                        : $"CREATE {unique}INDEX IF NOT EXISTS {Q(ix.Index)} ON {Q(t.Table)} ({list})");
                }
            }
            catch (Exception ex)
            {
                log.LogWarning("Schema upgrade of table {Table} failed: {Msg}", t.Table, ex.Message);
            }
        }
    }

    static bool SqliteHasColumn(CoreDb core, string table, string column)
    {
        var conn = core.Database.GetDbConnection();
        var wasClosed = conn.State != System.Data.ConnectionState.Open;
        if (wasClosed) conn.Open();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}'";   // constants only, no user input
            return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
        }
        finally { if (wasClosed) conn.Close(); }
    }
}
