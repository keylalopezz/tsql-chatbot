using System.Text;
using Npgsql;

namespace TsqlChatbot.Services;

public sealed record ColumnInfo(string Name, string Type, bool Nullable, bool IsKey, string? References);
public sealed record TableInfo(string Schema, string Name, string Kind, string? Comment, long Rows, IReadOnlyList<ColumnInfo> Columns)
{
    public string FullName => $"{Schema}.{Name}";
}

public interface ISchemaCatalog
{
    Task<IReadOnlyList<TableInfo>> GetTablesAsync(CancellationToken ct = default);
    Task<string> GetPromptAsync(CancellationToken ct = default);
}

/// <summary>
/// Lee el esquema real de la base (tablas, columnas, claves y comentarios) para
/// describírselo al modelo. Así el prompt siempre coincide con la base desplegada.
/// </summary>
public sealed class SchemaCatalog(NpgsqlDataSource db, ILogger<SchemaCatalog> log) : ISchemaCatalog
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IReadOnlyList<TableInfo>? _tables;
    private string? _prompt;
    private DateTime _loadedAt;

    // Columnas de texto con pocos valores distintos: el modelo necesita saber cómo
    // están escritos (por ejemplo, los países y categorías están en inglés).
    private static readonly (string Table, string Column)[] SampleColumns =
    [
        ("production.categories", "categoryname"),
        ("sales.customers", "country"),
        ("sales.shippers", "companyname"),
        ("hr.employees", "title"),
    ];

    public async Task<IReadOnlyList<TableInfo>> GetTablesAsync(CancellationToken ct = default)
    {
        await EnsureLoadedAsync(ct);
        return _tables!;
    }

    public async Task<string> GetPromptAsync(CancellationToken ct = default)
    {
        await EnsureLoadedAsync(ct);
        return _prompt!;
    }

    private async Task EnsureLoadedAsync(CancellationToken ct)
    {
        if (_tables is not null && DateTime.UtcNow - _loadedAt < TimeSpan.FromMinutes(30)) return;
        await _lock.WaitAsync(ct);
        try
        {
            if (_tables is not null && DateTime.UtcNow - _loadedAt < TimeSpan.FromMinutes(30)) return;
            _tables = await LoadAsync(ct);
            _prompt = await BuildPromptAsync(_tables, ct);
            _loadedAt = DateTime.UtcNow;
            log.LogInformation("Esquema cargado: {Count} tablas y vistas", _tables.Count);
        }
        finally { _lock.Release(); }
    }

    private async Task<IReadOnlyList<TableInfo>> LoadAsync(CancellationToken ct)
    {
        const string sql = """
            SELECT n.nspname, c.relname, c.relkind::text, obj_description(c.oid, 'pg_class'),
                   GREATEST(c.reltuples, 0)::bigint,
                   a.attname, format_type(a.atttypid, a.atttypmod), NOT a.attnotnull,
                   EXISTS (SELECT 1 FROM pg_constraint pk WHERE pk.conrelid = c.oid AND pk.contype = 'p' AND a.attnum = ANY (pk.conkey)),
                   (SELECT rn.nspname || '.' || rc.relname
                      FROM pg_constraint fk
                      JOIN pg_class rc ON rc.oid = fk.confrelid
                      JOIN pg_namespace rn ON rn.oid = rc.relnamespace
                     WHERE fk.conrelid = c.oid AND fk.contype = 'f' AND a.attnum = ANY (fk.conkey) LIMIT 1)
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
            WHERE n.nspname IN ('hr', 'production', 'sales') AND c.relkind IN ('r', 'v')
            ORDER BY n.nspname, c.relkind, c.relname, a.attnum
            """;
        var map = new Dictionary<string, (string Schema, string Name, string Kind, string? Comment, long Rows, List<ColumnInfo> Cols)>();
        await using var cmd = db.CreateCommand(sql);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var key = r.GetString(0) + "." + r.GetString(1);
            if (!map.TryGetValue(key, out var t))
            {
                t = (r.GetString(0), r.GetString(1), r.GetString(2) == "v" ? "vista" : "tabla",
                     r.IsDBNull(3) ? null : r.GetString(3), r.GetInt64(4), new List<ColumnInfo>());
                map[key] = t;
            }
            t.Cols.Add(new ColumnInfo(r.GetString(5), r.GetString(6), r.GetBoolean(7), r.GetBoolean(8), r.IsDBNull(9) ? null : r.GetString(9)));
        }
        return map.Values.Select(t => new TableInfo(t.Schema, t.Name, t.Kind, t.Comment, t.Rows, t.Cols)).ToList();
    }

    private async Task<string> BuildPromptAsync(IReadOnlyList<TableInfo> tables, CancellationToken ct)
    {
        var sb = new StringBuilder();
        foreach (var t in tables)
        {
            sb.Append(t.Kind == "vista" ? "VISTA " : "TABLA ").Append(t.FullName);
            if (t.Comment is not null) sb.Append(" -- ").Append(t.Comment);
            sb.AppendLine();
            foreach (var c in t.Columns)
            {
                sb.Append("  ").Append(c.Name).Append(' ').Append(c.Type);
                if (c.IsKey) sb.Append(" PK");
                if (c.References is not null) sb.Append(" FK->").Append(c.References);
                if (!c.Nullable) sb.Append(" NOT NULL");
                sb.AppendLine();
            }
        }

        sb.AppendLine().AppendLine("Valores reales de algunas columnas de texto:");
        foreach (var (table, column) in SampleColumns)
        {
            try
            {
                await using var cmd = db.CreateCommand($"SELECT string_agg(DISTINCT {column}, ', ' ORDER BY {column}) FROM {table}");
                var values = await cmd.ExecuteScalarAsync(ct) as string;
                if (values is not null) sb.Append("  ").Append(table).Append('.').Append(column).Append(": ").AppendLine(values);
            }
            catch (PostgresException ex)
            {
                log.LogWarning(ex, "No se pudieron leer valores de {Table}.{Column}", table, column);
            }
        }
        return sb.ToString();
    }
}
