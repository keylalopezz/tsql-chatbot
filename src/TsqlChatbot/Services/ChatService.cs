using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

namespace TsqlChatbot.Services;

public sealed record HistoryItem(string Question, string? Sql);
public sealed record ChatRequest(string Question, IReadOnlyList<HistoryItem>? History);
public sealed record ConfirmRequest(string Token, bool Approve);

public sealed record ChatResponse
{
    /// <summary>answer | confirm | done | cancelled | message | error</summary>
    public required string Kind { get; init; }
    public string? Sql { get; init; }
    public string? Operation { get; init; }
    public string? Explanation { get; init; }
    public string? Answer { get; init; }
    public IReadOnlyList<string>? Columns { get; init; }
    public IReadOnlyList<object?[]>? Rows { get; init; }
    public bool Truncated { get; init; }
    public int? RowsAffected { get; init; }
    public string? Token { get; init; }
    public long ElapsedMs { get; init; }
    public bool Corrected { get; init; }
}

internal sealed record ModelPlan(string Kind, string Sql, string Explanation);

/// <summary>Cambios pendientes de confirmación (en memoria, expiran a los 5 minutos).</summary>
public sealed class PendingActions
{
    public ConcurrentDictionary<string, (GuardResult Guard, string Explanation, DateTime Expires)> Items { get; } = new();
}

/// <summary>
/// Flujo del chatbot: pregunta → SQL (Gemini) → validación (SqlGuard) →
/// ejecución (QueryRunner) → respuesta en lenguaje natural. Las escrituras
/// no se aplican hasta que el usuario las confirma.
/// </summary>
public sealed class ChatService(ILanguageModel model, ISchemaCatalog schema, IQueryRunner runner, PendingActions pending, ILogger<ChatService> log)
{
    private static readonly TimeSpan PendingTtl = TimeSpan.FromMinutes(5);
    private ConcurrentDictionary<string, (GuardResult Guard, string Explanation, DateTime Expires)> _pending => pending.Items;

    internal static readonly JsonObject PlanSchema = JsonNode.Parse("""
        {
          "type": "OBJECT",
          "properties": {
            "kind": { "type": "STRING", "enum": ["select", "insert", "update", "delete", "none"] },
            "sql": { "type": "STRING" },
            "explanation": { "type": "STRING" }
          },
          "required": ["kind", "sql", "explanation"],
          "propertyOrdering": ["kind", "sql", "explanation"]
        }
        """)!.AsObject();

    internal static string SystemPrompt(string schemaText) => $"""
        Eres el asistente SQL de la base de datos TSQL (ventas de una distribuidora de alimentos) que corre en PostgreSQL 18.
        Convierte la petición del usuario, escrita en español, en UNA sola sentencia de PostgreSQL.

        Reglas:
        - Usa solo las tablas, vistas y columnas del ESQUEMA. Califica siempre con el esquema (por ejemplo sales.orders).
        - Para preguntas usa SELECT (o WITH ... SELECT). Usa INSERT, UPDATE o DELETE solo si el usuario pide agregar, cambiar o borrar datos.
        - Nunca uses DDL (CREATE, ALTER, DROP, TRUNCATE), funciones del sistema, comentarios, punto y coma ni varias sentencias.
        - UPDATE y DELETE siempre llevan un WHERE que identifique filas concretas.
        - En INSERT no envíes la columna de id (es identity) y termina con RETURNING *. En UPDATE agrega RETURNING con la clave y las columnas cambiadas.
        - En listados agrega ORDER BY y LIMIT 50, salvo que el usuario pida otra cantidad.
        - Usa alias de columna en español y snake_case (por ejemplo total_ventas, cantidad_clientes). Redondea montos con round(..., 2).
        - Para el valor de una orden usa la vista sales.ordervalues (columna val) o sum(qty * unitprice * (1 - discount)) en sales.orderdetails.
        - Los textos de la base están en inglés: traduce los valores (Alemania → 'Germany', Estados Unidos → 'USA', bebidas → 'Beverages').
          Para buscar por nombre usa ILIKE. Los nombres de clientes y productos están anonimizados, como 'Customer NRZBB' o 'Product HHYDP'.
        - Si la petición no tiene relación con la base o falta un dato indispensable, responde kind "none", sql vacío y en explanation
          pide el dato que falta o explica en una frase qué tipo de preguntas puedes responder.

        Responde en JSON con: kind (select | insert | update | delete | none), sql y explanation (una frase en español que diga qué hace el SQL).

        ESQUEMA:
        {schemaText}
        """;

    private const string SummaryPrompt = """
        Eres un analista que explica resultados de consultas SQL a personas sin conocimientos técnicos.
        Responde en español, en una a tres frases, la pregunta del usuario usando SOLO los datos recibidos.
        No inventes valores. Si hay muchas filas, resume lo más importante (primeros lugares, totales, rangos).
        No repitas el SQL ni describas la tabla columna por columna. Escribe texto plano, sin Markdown ni asteriscos.
        Escribe los montos con dos decimales.
        """;

    public async Task<ChatResponse> AskAsync(ChatRequest request, CancellationToken ct = default)
    {
        var question = (request.Question ?? "").Trim();
        if (question.Length is 0 or > 500)
            return new ChatResponse { Kind = "error", Answer = "Escribe una pregunta de hasta 500 caracteres." };

        var system = SystemPrompt(await schema.GetPromptAsync(ct));
        var turns = BuildTurns(request.History, question);

        ModelPlan plan;
        try { plan = await PlanAsync(system, turns, ct); }
        catch (ModelUnavailableException ex)
        {
            log.LogWarning(ex, "Modelo no disponible");
            return new ChatResponse { Kind = "error", Answer = "El modelo de IA no está disponible en este momento (puede que se haya agotado la cuota gratuita). Intenta en un minuto." };
        }

        if (plan.Kind == "none" || string.IsNullOrWhiteSpace(plan.Sql))
            return new ChatResponse { Kind = "message", Answer = plan.Explanation };

        var guard = SqlGuard.Check(plan.Sql);
        if (!guard.Ok)
            return new ChatResponse { Kind = "error", Sql = plan.Sql, Explanation = plan.Explanation, Answer = "No ejecuté la consulta: " + guard.Error };

        var corrected = false;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return guard.IsWrite
                    ? await PreviewWriteAsync(guard, plan.Explanation, corrected, ct)
                    : await AnswerReadAsync(question, guard, plan.Explanation, corrected, ct);
            }
            catch (PostgresException ex) when (attempt == 0 && IsFixable(ex))
            {
                // Autocorrección: se le devuelve el error al modelo una sola vez.
                log.LogInformation("SQL con error {Code}, se pide corrección: {Message}", ex.SqlState, ex.MessageText);
                var retryTurns = turns.Concat([
                    new ChatTurn("model", JsonSerializer.Serialize(new { kind = plan.Kind, sql = plan.Sql, explanation = plan.Explanation })),
                    new ChatTurn("user", $"PostgreSQL devolvió este error: {ex.MessageText}. Corrige el SQL respetando las reglas."),
                ]).ToList();
                try { plan = await PlanAsync(system, retryTurns, ct); }
                catch (ModelUnavailableException) { return ErrorFrom(ex, guard.Sql, plan.Explanation); }
                if (plan.Kind == "none" || string.IsNullOrWhiteSpace(plan.Sql))
                    return new ChatResponse { Kind = "message", Answer = plan.Explanation };
                guard = SqlGuard.Check(plan.Sql);
                if (!guard.Ok)
                    return new ChatResponse { Kind = "error", Sql = plan.Sql, Answer = "No ejecuté la consulta corregida: " + guard.Error };
                corrected = true;
            }
            catch (PostgresException ex) { return ErrorFrom(ex, guard.Sql, plan.Explanation); }
            catch (TooManyRowsException ex)
            {
                return new ChatResponse { Kind = "error", Sql = guard.Sql, Explanation = plan.Explanation, Answer = ex.Message + " Pide un cambio más específico." };
            }
        }
    }

    public async Task<ChatResponse> ConfirmAsync(ConfirmRequest request, CancellationToken ct = default)
    {
        if (!_pending.TryRemove(request.Token ?? "", out var p) || p.Expires < DateTime.UtcNow)
            return new ChatResponse { Kind = "error", Answer = "La confirmación ya no es válida (expiró o ya se usó). Vuelve a pedir el cambio." };
        if (!request.Approve)
            return new ChatResponse { Kind = "cancelled", Sql = p.Guard.Sql, Answer = "Cancelado. No se modificó ningún dato." };

        try
        {
            var w = await runner.WriteAsync(p.Guard.Sql, commit: true, ct);
            return new ChatResponse
            {
                Kind = "done", Sql = p.Guard.Sql, Operation = Op(p.Guard.Kind), Explanation = p.Explanation,
                RowsAffected = w.RowsAffected, Columns = w.Columns, Rows = w.Rows, ElapsedMs = w.ElapsedMs,
                Answer = $"Listo: {Op(p.Guard.Kind)} aplicado, {Plural(w.RowsAffected, "fila afectada", "filas afectadas")}.",
            };
        }
        catch (PostgresException ex) { return ErrorFrom(ex, p.Guard.Sql, p.Explanation); }
        catch (TooManyRowsException ex) { return new ChatResponse { Kind = "error", Sql = p.Guard.Sql, Answer = ex.Message }; }
    }

    private async Task<ChatResponse> AnswerReadAsync(string question, GuardResult guard, string explanation, bool corrected, CancellationToken ct)
    {
        var result = await runner.ReadAsync(guard.Sql, ct);
        string answer;
        if (result.Rows.Count == 0) answer = "La consulta no devolvió filas.";
        else
        {
            try
            {
                var sample = new { columnas = result.Columns, filas = result.Rows.Take(30), total_filas = result.Rows.Count, recortado = result.Truncated };
                answer = await model.GenerateAsync(SummaryPrompt,
                    [new ChatTurn("user", $"Pregunta: {question}\nSQL: {guard.Sql}\nResultado: {JsonSerializer.Serialize(sample)}")], null, ct);
            }
            catch (ModelUnavailableException)
            {
                answer = $"La consulta devolvió {Plural(result.Rows.Count, "fila", "filas")}.";
            }
        }
        return new ChatResponse
        {
            Kind = "answer", Sql = guard.Sql, Operation = "SELECT", Explanation = explanation, Answer = answer.Trim(),
            Columns = result.Columns, Rows = result.Rows, Truncated = result.Truncated, ElapsedMs = result.ElapsedMs, Corrected = corrected,
        };
    }

    private async Task<ChatResponse> PreviewWriteAsync(GuardResult guard, string explanation, bool corrected, CancellationToken ct)
    {
        // Vista previa: se ejecuta dentro de una transacción que se revierte, para saber cuántas filas cambiarían.
        var preview = await runner.WriteAsync(guard.Sql, commit: false, ct);
        foreach (var (k, v) in _pending) if (v.Expires < DateTime.UtcNow) _pending.TryRemove(k, out _);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _pending[token] = (guard, explanation, DateTime.UtcNow + PendingTtl);
        return new ChatResponse
        {
            Kind = "confirm", Sql = guard.Sql, Operation = Op(guard.Kind), Explanation = explanation, Token = token,
            RowsAffected = preview.RowsAffected, Columns = preview.Columns, Rows = preview.Rows, ElapsedMs = preview.ElapsedMs, Corrected = corrected,
            Answer = preview.RowsAffected == 0
                ? "Este cambio no afectaría ninguna fila. Revisa el SQL antes de confirmar."
                : $"Este {Op(guard.Kind)} afectaría {Plural(preview.RowsAffected, "fila", "filas")}. ¿Lo aplico?"
                  + (guard.Kind == SqlKind.Insert ? " (el id definitivo lo asigna la base al aplicar)" : ""),
        };
    }

    private async Task<ModelPlan> PlanAsync(string system, IReadOnlyList<ChatTurn> turns, CancellationToken ct)
    {
        var json = await model.GenerateAsync(system, turns, PlanSchema, ct);
        return ParsePlan(json);
    }

    internal static ModelPlan ParsePlan(string json)
    {
        var text = json.Trim();
        if (text.StartsWith("```")) text = text.Trim('`').Replace("json", "", StringComparison.OrdinalIgnoreCase).Trim();
        var node = JsonNode.Parse(text) ?? throw new ModelUnavailableException("Respuesta vacía del modelo.");
        return new ModelPlan(
            (node["kind"]?.GetValue<string>() ?? "none").ToLowerInvariant(),
            node["sql"]?.GetValue<string>()?.Trim() ?? "",
            node["explanation"]?.GetValue<string>()?.Trim() ?? "");
    }

    internal static List<ChatTurn> BuildTurns(IReadOnlyList<HistoryItem>? history, string question)
    {
        var turns = new List<ChatTurn>();
        foreach (var h in (history ?? []).TakeLast(4))
        {
            if (string.IsNullOrWhiteSpace(h.Question)) continue;
            turns.Add(new ChatTurn("user", h.Question.Length > 500 ? h.Question[..500] : h.Question));
            turns.Add(new ChatTurn("model", JsonSerializer.Serialize(new { kind = h.Sql is null ? "none" : "select", sql = h.Sql ?? "", explanation = "" })));
        }
        turns.Add(new ChatTurn("user", question));
        return turns;
    }

    private static bool IsFixable(PostgresException ex) =>
        ex.SqlState.StartsWith("42", StringComparison.Ordinal) && ex.SqlState != PostgresErrorCodes.InsufficientPrivilege
        || ex.SqlState.StartsWith("22", StringComparison.Ordinal);

    private static ChatResponse ErrorFrom(PostgresException ex, string sql, string? explanation)
    {
        var msg = ex.SqlState switch
        {
            PostgresErrorCodes.InsufficientPrivilege => "La base no permite esa operación al usuario del chatbot (por ejemplo, hr.employees es de solo lectura).",
            PostgresErrorCodes.ForeignKeyViolation => "No se puede hacer el cambio porque rompe una relación entre tablas: " + ex.MessageText,
            PostgresErrorCodes.CheckViolation or PostgresErrorCodes.NotNullViolation => "El cambio no cumple una regla de la tabla: " + ex.MessageText,
            PostgresErrorCodes.QueryCanceled => "La consulta tardó más de 5 segundos y se canceló.",
            PostgresErrorCodes.ReadOnlySqlTransaction => "Una consulta de lectura intentó modificar datos y se bloqueó.",
            _ => "PostgreSQL devolvió un error: " + ex.MessageText,
        };
        return new ChatResponse { Kind = "error", Sql = sql, Explanation = explanation, Answer = msg };
    }

    private static string Op(SqlKind k) => k.ToString().ToUpperInvariant();
    private static string Plural(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";
}
