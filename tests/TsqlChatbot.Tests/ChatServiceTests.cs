using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TsqlChatbot.Services;

namespace TsqlChatbot.Tests;

public class ChatServiceTests
{
    private sealed class FakeModel(params string[] plans) : ILanguageModel
    {
        private readonly Queue<string> _plans = new(plans);
        public List<IReadOnlyList<ChatTurn>> Calls { get; } = [];
        public string ModelName => "fake";
        public Task<string> GenerateAsync(string system, IReadOnlyList<ChatTurn> turns, JsonObject? schema, CancellationToken ct = default)
        {
            Calls.Add(turns);
            if (schema is null) return Task.FromResult("Resumen de prueba.");
            return Task.FromResult(_plans.Count > 0 ? _plans.Dequeue() : throw new ModelUnavailableException("sin más respuestas"));
        }
    }

    private sealed class FakeSchema : ISchemaCatalog
    {
        public Task<IReadOnlyList<TableInfo>> GetTablesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TableInfo>>([]);
        public Task<string> GetPromptAsync(CancellationToken ct = default) => Task.FromResult("TABLA sales.shippers");
    }

    private sealed class FakeRunner : IQueryRunner
    {
        public int FailReadsLeft { get; set; }
        public List<(string Sql, bool Commit)> Writes { get; } = [];
        public List<string> Reads { get; } = [];
        public int WriteRows { get; set; } = 1;

        public Task<QueryResult> ReadAsync(string sql, CancellationToken ct = default)
        {
            Reads.Add(sql);
            if (FailReadsLeft-- > 0) throw new PostgresException("column \"nombre\" does not exist", "ERROR", "ERROR", PostgresErrorCodes.UndefinedColumn);
            return Task.FromResult(new QueryResult(["total"], [[91]], false, 3));
        }

        public Task<WriteResult> WriteAsync(string sql, bool commit, CancellationToken ct = default)
        {
            Writes.Add((sql, commit));
            if (WriteRows > QueryRunner.MaxWriteRows) throw new TooManyRowsException(WriteRows, QueryRunner.MaxWriteRows);
            return Task.FromResult(new WriteResult(WriteRows, commit, 4, ["shipperid"], [[4]]));
        }
    }

    private static string Plan(string kind, string sql, string explanation = "Explica") =>
        new JsonObject { ["kind"] = kind, ["sql"] = sql, ["explanation"] = explanation }.ToJsonString();

    private static ChatService Create(FakeModel model, FakeRunner runner, PendingActions? pending = null) =>
        new(model, new FakeSchema(), runner, pending ?? new PendingActions(), NullLogger<ChatService>.Instance);

    [Fact]
    public async Task Una_pregunta_ejecuta_el_select_y_resume()
    {
        var runner = new FakeRunner();
        var chat = Create(new FakeModel(Plan("select", "SELECT count(*) AS total FROM sales.customers")), runner);

        var r = await chat.AskAsync(new ChatRequest("¿Cuántos clientes hay?", null));

        Assert.Equal("answer", r.Kind);
        Assert.Equal("Resumen de prueba.", r.Answer);
        Assert.Single(runner.Reads);
        Assert.Empty(runner.Writes);
    }

    [Fact]
    public async Task Un_cambio_solo_se_simula_hasta_confirmar()
    {
        var runner = new FakeRunner();
        var chat = Create(new FakeModel(Plan("insert", "INSERT INTO sales.shippers (companyname, phone) VALUES ('X', '1') RETURNING *")), runner);

        var preview = await chat.AskAsync(new ChatRequest("Agrega el transportista X", null));

        Assert.Equal("confirm", preview.Kind);
        Assert.NotNull(preview.Token);
        var simulated = Assert.Single(runner.Writes);
        Assert.False(simulated.Commit);

        var done = await chat.ConfirmAsync(new ConfirmRequest(preview.Token!, true));
        Assert.Equal("done", done.Kind);
        Assert.Equal(1, done.RowsAffected);
        Assert.True(runner.Writes[^1].Commit);
    }

    [Fact]
    public async Task La_confirmacion_no_se_puede_reutilizar()
    {
        var runner = new FakeRunner();
        var chat = Create(new FakeModel(Plan("delete", "DELETE FROM sales.shippers WHERE shipperid = 4")), runner);
        var preview = await chat.AskAsync(new ChatRequest("Borra el transportista 4", null));

        await chat.ConfirmAsync(new ConfirmRequest(preview.Token!, true));
        var again = await chat.ConfirmAsync(new ConfirmRequest(preview.Token!, true));

        Assert.Equal("error", again.Kind);
        Assert.Equal(1, runner.Writes.Count(w => w.Commit));
    }

    [Fact]
    public async Task Cancelar_no_aplica_el_cambio()
    {
        var runner = new FakeRunner();
        var chat = Create(new FakeModel(Plan("update", "UPDATE sales.shippers SET phone = '2' WHERE shipperid = 1")), runner);
        var preview = await chat.AskAsync(new ChatRequest("Cambia el teléfono", null));

        var r = await chat.ConfirmAsync(new ConfirmRequest(preview.Token!, false));

        Assert.Equal("cancelled", r.Kind);
        Assert.DoesNotContain(runner.Writes, w => w.Commit);
    }

    [Fact]
    public async Task El_sql_peligroso_no_llega_a_la_base()
    {
        var runner = new FakeRunner();
        var chat = Create(new FakeModel(Plan("delete", "DROP TABLE sales.orders")), runner);

        var r = await chat.AskAsync(new ChatRequest("Borra todo", null));

        Assert.Equal("error", r.Kind);
        Assert.Empty(runner.Reads);
        Assert.Empty(runner.Writes);
    }

    [Fact]
    public async Task Un_error_de_columna_se_corrige_una_vez()
    {
        var runner = new FakeRunner { FailReadsLeft = 1 };
        var model = new FakeModel(
            Plan("select", "SELECT nombre FROM sales.customers"),
            Plan("select", "SELECT companyname FROM sales.customers"));
        var chat = Create(model, runner);

        var r = await chat.AskAsync(new ChatRequest("Nombres de clientes", null));

        Assert.Equal("answer", r.Kind);
        Assert.True(r.Corrected);
        Assert.Equal(2, runner.Reads.Count);
        Assert.Contains("does not exist", model.Calls[1][^1].Text);
    }

    [Fact]
    public async Task Demasiadas_filas_se_rechazan()
    {
        var runner = new FakeRunner { WriteRows = 77 };
        var chat = Create(new FakeModel(Plan("update", "UPDATE production.products SET unitprice = unitprice WHERE productid > 0")), runner);

        var r = await chat.AskAsync(new ChatRequest("Actualiza todos los productos", null));

        Assert.Equal("error", r.Kind);
        Assert.Null(r.Token);
    }

    [Fact]
    public async Task Preguntas_fuera_de_tema_no_ejecutan_sql()
    {
        var runner = new FakeRunner();
        var chat = Create(new FakeModel(Plan("none", "", "Solo respondo preguntas sobre la base TSQL.")), runner);

        var r = await chat.AskAsync(new ChatRequest("¿Cuál es la capital de Francia?", null));

        Assert.Equal("message", r.Kind);
        Assert.Empty(runner.Reads);
    }

    [Fact]
    public void El_historial_se_envia_como_turnos_previos()
    {
        var turns = ChatService.BuildTurns([new HistoryItem("Clientes de Alemania", "SELECT 1")], "¿Y de Francia?");
        Assert.Equal(3, turns.Count);
        Assert.Equal("model", turns[1].Role);
        Assert.Contains("SELECT 1", turns[1].Text);
        Assert.Equal("¿Y de Francia?", turns[^1].Text);
    }

    [Fact]
    public void Parsea_respuesta_con_bloque_de_codigo()
    {
        var plan = ChatService.ParsePlan("```json\n{\"kind\":\"SELECT\",\"sql\":\"SELECT 1\",\"explanation\":\"x\"}\n```");
        Assert.Equal("select", plan.Kind);
        Assert.Equal("SELECT 1", plan.Sql);
    }

    [Theory]
    [InlineData("postgresql://user:p%40ss@ep-x.us-east-2.aws.neon.tech/tsql?sslmode=require", "ep-x.us-east-2.aws.neon.tech", "p@ss")]
    [InlineData("postgres://user:pw@localhost:55432/tsql?sslmode=disable", "localhost", "pw")]
    public void Convierte_database_url(string url, string host, string password)
    {
        var b = new NpgsqlConnectionStringBuilder(Database.ToConnectionString(url));
        Assert.Equal(host, b.Host);
        Assert.Equal(password, b.Password);
        Assert.Equal("tsql", b.Database);
    }
}
