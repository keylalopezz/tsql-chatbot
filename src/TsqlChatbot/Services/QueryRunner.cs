using System.Globalization;
using Npgsql;

namespace TsqlChatbot.Services;

public sealed record QueryResult(IReadOnlyList<string> Columns, IReadOnlyList<object?[]> Rows, bool Truncated, long ElapsedMs);
public sealed record WriteResult(int RowsAffected, bool Committed, long ElapsedMs,
    IReadOnlyList<string> Columns, IReadOnlyList<object?[]> Rows);

public sealed class TooManyRowsException(int rows, int max)
    : Exception($"La instrucción afectaría {rows} filas y el máximo permitido es {max}.")
{
    public int Rows { get; } = rows;
}

public interface IQueryRunner
{
    Task<QueryResult> ReadAsync(string sql, CancellationToken ct = default);
    Task<WriteResult> WriteAsync(string sql, bool commit, CancellationToken ct = default);
}

/// <summary>
/// Ejecuta el SQL ya validado. Las lecturas corren en una transacción READ ONLY
/// y las escrituras en una transacción que se revierte si afectan demasiadas filas.
/// Con commit=false la escritura se simula (vista previa) y siempre se revierte.
/// </summary>
public sealed class QueryRunner(NpgsqlDataSource db) : IQueryRunner
{
    public const int MaxRows = 200;
    public const int MaxWriteRows = 25;

    public async Task<QueryResult> ReadAsync(string sql, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL statement_timeout = '5s'", conn, tx))
            await setup.ExecuteNonQueryAsync(ct);

        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
        var rows = new List<object?[]>();
        var truncated = false;
        while (await reader.ReadAsync(ct))
        {
            if (rows.Count == MaxRows) { truncated = true; break; }
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++) row[i] = ToJsonValue(reader.IsDBNull(i) ? null : reader.GetValue(i));
            rows.Add(row);
        }
        await reader.CloseAsync();
        await tx.RollbackAsync(ct);
        return new QueryResult(columns, rows, truncated, sw.ElapsedMilliseconds);
    }

    public async Task<WriteResult> WriteAsync(string sql, bool commit, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var setup = new NpgsqlCommand("SET LOCAL statement_timeout = '5s'", conn, tx))
            await setup.ExecuteNonQueryAsync(ct);

        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        var columns = new List<string>();
        var rows = new List<object?[]>();
        int affected;
        // Se usa un reader para mostrar las filas de RETURNING, si la instrucción lo tiene.
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            columns.AddRange(Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
            while (await reader.ReadAsync(ct))
            {
                if (rows.Count >= MaxWriteRows) continue;
                var row = new object?[reader.FieldCount];
                for (var i = 0; i < reader.FieldCount; i++) row[i] = ToJsonValue(reader.IsDBNull(i) ? null : reader.GetValue(i));
                rows.Add(row);
            }
            await reader.CloseAsync();
            affected = reader.RecordsAffected;
        }
        if (affected > MaxWriteRows)
        {
            await tx.RollbackAsync(ct);
            throw new TooManyRowsException(affected, MaxWriteRows);
        }
        if (commit) await tx.CommitAsync(ct);
        else await tx.RollbackAsync(ct);
        return new WriteResult(affected, commit, sw.ElapsedMilliseconds, columns, rows);
    }

    internal static object? ToJsonValue(object? value) => value switch
    {
        null => null,
        DateTime d when d.TimeOfDay == TimeSpan.Zero => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime d => d.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        decimal m => decimal.Round(m, 4) == decimal.Round(m, 2) ? decimal.Round(m, 2) : m,
        bool or int or long or short or double or float or string => value,
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };
}
