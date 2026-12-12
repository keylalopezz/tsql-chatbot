using System.Threading.RateLimiting;
using Npgsql;
using TsqlChatbot.Services;

var builder = WebApplication.CreateBuilder(args);

// Render indica el puerto en la variable PORT.
var port = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrEmpty(port)) builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

var databaseUrl = builder.Configuration["DATABASE_URL"]
    ?? throw new InvalidOperationException("Falta la variable DATABASE_URL.");

builder.Services.AddSingleton(_ => new NpgsqlDataSourceBuilder(Database.ToConnectionString(databaseUrl)).Build());
builder.Services.AddSingleton<ISchemaCatalog, SchemaCatalog>();
builder.Services.AddSingleton<IQueryRunner, QueryRunner>();
builder.Services.AddSingleton<PendingActions>();
builder.Services.AddHttpClient<ILanguageModel, GeminiClient>(c => c.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddScoped<ChatService>();

// La cuota gratuita de Gemini es limitada: máximo 8 preguntas por minuto por visitante.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("chat", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Request.Headers["X-Forwarded-For"].FirstOrDefault()?.Split(',')[0].Trim()
            ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "anon",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 8, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();

app.MapGet("/health", async (NpgsqlDataSource db, CancellationToken ct) =>
{
    try
    {
        await using var cmd = db.CreateCommand("SELECT count(*) FROM sales.orders");
        var orders = (long)(await cmd.ExecuteScalarAsync(ct))!;
        return Results.Ok(new { status = "ok", database = "ok", orders });
    }
    catch (Exception ex)
    {
        return Results.Json(new { status = "error", database = ex.GetType().Name }, statusCode: 503);
    }
});

app.MapGet("/api/info", (ILanguageModel model, IConfiguration config) => Results.Ok(new
{
    model = model.ModelName,
    database = "PostgreSQL en Neon",
    version = config["APP_VERSION"] ?? config["RENDER_GIT_COMMIT"] ?? "dev",
    maxRows = QueryRunner.MaxRows,
    maxWriteRows = QueryRunner.MaxWriteRows,
}));

app.MapGet("/api/schema", async (ISchemaCatalog schema, CancellationToken ct) =>
    Results.Ok((await schema.GetTablesAsync(ct)).Select(t => new
    {
        name = t.FullName,
        kind = t.Kind,
        comment = t.Comment,
        columns = t.Columns.Select(c => new { c.Name, c.Type, key = c.IsKey, fk = c.References }),
    })));

app.MapPost("/api/chat", (ChatRequest req, ChatService chat, CancellationToken ct) => chat.AskAsync(req, ct))
   .RequireRateLimiting("chat");

app.MapPost("/api/confirm", (ConfirmRequest req, ChatService chat, CancellationToken ct) => chat.ConfirmAsync(req, ct))
   .RequireRateLimiting("chat");

app.Run();

public partial class Program;
