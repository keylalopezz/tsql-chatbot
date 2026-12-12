using System.Text;
using System.Text.RegularExpressions;

namespace TsqlChatbot.Services;

public enum SqlKind { Select, Insert, Update, Delete }

public sealed record GuardResult(bool Ok, SqlKind Kind, string Sql, string? Error)
{
    public bool IsWrite => Kind != SqlKind.Select;
    public static GuardResult Fail(string sql, string error) => new(false, SqlKind.Select, sql, error);
}

/// <summary>
/// Primera barrera de seguridad: revisa el SQL que propone el modelo antes de
/// enviarlo a PostgreSQL. Solo deja pasar UNA sentencia SELECT, INSERT, UPDATE
/// o DELETE sobre los esquemas de la demo. La segunda barrera son los permisos
/// del rol chatbot_app (db/004_app_role.sql).
/// </summary>
public static partial class SqlGuard
{
    public const int MaxLength = 4000;

    private static readonly HashSet<string> Forbidden = new(StringComparer.Ordinal)
    {
        "DROP", "ALTER", "TRUNCATE", "CREATE", "GRANT", "REVOKE", "COPY", "VACUUM", "ANALYZE",
        "CALL", "DO", "EXECUTE", "PREPARE", "DEALLOCATE", "LISTEN", "NOTIFY", "UNLISTEN", "LOCK",
        "RESET", "COMMENT", "REINDEX", "CLUSTER", "REFRESH", "IMPORT", "MERGE", "BEGIN",
        "COMMIT", "ROLLBACK", "SAVEPOINT", "RELEASE", "DISCARD", "CHECKPOINT", "LOAD", "SECURITY",
        "OWNER", "DBLINK", "LO_IMPORT", "LO_EXPORT", "INFORMATION_SCHEMA", "SET_CONFIG", "PUBLIC"
    };

    public static GuardResult Check(string? input)
    {
        var sql = (input ?? "").Trim();
        while (sql.EndsWith(';')) sql = sql[..^1].TrimEnd();

        if (sql.Length == 0) return GuardResult.Fail(sql, "La consulta está vacía.");
        if (sql.Length > MaxLength) return GuardResult.Fail(sql, $"La consulta supera {MaxLength} caracteres.");

        if (!TryExtractCode(sql, out var code, out var lexError))
            return GuardResult.Fail(sql, lexError!);

        var words = WordRegex().Matches(code.ToUpperInvariant()).Select(m => m.Value).ToList();
        if (words.Count == 0) return GuardResult.Fail(sql, "No se reconoce ninguna instrucción SQL.");

        var bad = words.FirstOrDefault(w => Forbidden.Contains(w) || w.StartsWith("PG_", StringComparison.Ordinal));
        if (bad is not null)
            return GuardResult.Fail(sql, $"La instrucción usa «{bad.ToLowerInvariant()}», que no está permitida en el chatbot.");

        var first = words[0];
        SqlKind kind;
        switch (first)
        {
            case "SELECT":
            case "WITH":
                if (words.Any(w => w is "INSERT" or "UPDATE" or "DELETE"))
                    return GuardResult.Fail(sql, "Una consulta de lectura no puede modificar datos (ni usar FOR UPDATE).");
                if (words.Contains("INTO"))
                    return GuardResult.Fail(sql, "SELECT ... INTO crearía una tabla nueva y no está permitido.");
                kind = SqlKind.Select;
                break;
            case "INSERT": kind = SqlKind.Insert; break;
            case "UPDATE": kind = SqlKind.Update; break;
            case "DELETE": kind = SqlKind.Delete; break;
            default:
                return GuardResult.Fail(sql, $"Solo se permiten SELECT, INSERT, UPDATE y DELETE (se recibió {first}).");
        }

        if (kind is SqlKind.Update or SqlKind.Delete && !words.Contains("WHERE"))
            return GuardResult.Fail(sql, "Un UPDATE o DELETE debe tener WHERE para no afectar toda la tabla.");

        if (kind != SqlKind.Select && words.Skip(1).Any(w => w is "INSERT" or "UPDATE" or "DELETE" && w != first))
            return GuardResult.Fail(sql, "Solo se permite una operación de escritura por instrucción.");

        return new GuardResult(true, kind, sql, null);
    }

    /// <summary>
    /// Devuelve el texto fuera de cadenas y comentarios. Rechaza comentarios,
    /// varias sentencias (;) y dollar quoting, que suelen usarse para esconder SQL.
    /// </summary>
    internal static bool TryExtractCode(string sql, out string code, out string? error)
    {
        var sb = new StringBuilder(sql.Length);
        error = null;
        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];
            if (c == '\'')
            {
                var end = i + 1;
                while (true)
                {
                    if (end >= sql.Length) { code = ""; error = "Hay una cadena de texto sin cerrar."; return false; }
                    if (sql[end] == '\'')
                    {
                        if (end + 1 < sql.Length && sql[end + 1] == '\'') { end += 2; continue; }
                        break;
                    }
                    end++;
                }
                sb.Append(" '' ");
                i = end;
                continue;
            }
            if (c == '"')
            {
                var end = sql.IndexOf('"', i + 1);
                if (end < 0) { code = ""; error = "Hay un identificador entre comillas sin cerrar."; return false; }
                sb.Append(sql, i, end - i + 1);
                i = end;
                continue;
            }
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-' || c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                code = ""; error = "No se permiten comentarios dentro del SQL."; return false;
            }
            if (c == '$' && i + 1 < sql.Length && (sql[i + 1] == '$' || char.IsLetter(sql[i + 1])))
            {
                code = ""; error = "No se permite dollar quoting ($$)."; return false;
            }
            if (c == ';')
            {
                code = ""; error = "Solo se permite una instrucción a la vez."; return false;
            }
            sb.Append(c);
        }
        code = sb.ToString();
        return true;
    }

    [GeneratedRegex(@"\b[A-Z_][A-Z0-9_]*\b")]
    private static partial Regex WordRegex();
}
