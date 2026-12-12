using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TsqlChatbot.Services;

namespace TsqlChatbot.Tests;

/// <summary>
/// Pruebas contra un PostgreSQL real con los scripts de db/ cargados y el rol chatbot_app.
/// En CI las provee un contenedor de servicio; localmente se omiten si falta TEST_DATABASE_URL.
/// </summary>
public class DatabaseTests
{
    private static readonly string? Url = Environment.GetEnvironmentVariable("TEST_DATABASE_URL");

    private static NpgsqlDataSource Db()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Url), "TEST_DATABASE_URL no está definida");
        return new NpgsqlDataSourceBuilder(Database.ToConnectionString(Url!)).Build();
    }

    [Fact]
    public async Task Lee_los_datos_migrados_de_TSQL()
    {
        await using var db = Db();
        var r = await new QueryRunner(db).ReadAsync(
            "SELECT count(*) AS ordenes, round(sum(val), 2) AS total FROM sales.ordervalues");
        Assert.Equal(830L, Convert.ToInt64(r.Rows[0][0]));
        Assert.Equal(1265793.22m, Convert.ToDecimal(r.Rows[0][1]));
    }

    [Fact]
    public async Task La_lectura_corre_en_transaccion_de_solo_lectura()
    {
        await using var db = Db();
        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            new QueryRunner(db).ReadAsync("UPDATE sales.shippers SET phone = phone WHERE shipperid = 1"));
        Assert.Equal(PostgresErrorCodes.ReadOnlySqlTransaction, ex.SqlState);
    }

    [Fact]
    public async Task La_vista_previa_no_guarda_cambios()
    {
        await using var db = Db();
        var runner = new QueryRunner(db);
        var before = await Count(db, "sales.shippers");

        var preview = await runner.WriteAsync(
            "INSERT INTO sales.shippers (companyname, phone) VALUES ('Prueba CI', '000') RETURNING *", commit: false);

        Assert.Equal(1, preview.RowsAffected);
        Assert.Contains("shipperid", preview.Columns);
        Assert.Equal(before, await Count(db, "sales.shippers"));
    }

    [Fact]
    public async Task Rechaza_cambios_que_afectan_demasiadas_filas()
    {
        await using var db = Db();
        await Assert.ThrowsAsync<TooManyRowsException>(() => new QueryRunner(db).WriteAsync(
            "UPDATE production.products SET unitprice = unitprice WHERE productid > 0", commit: true));
    }

    [Fact]
    public async Task El_rol_de_la_app_no_puede_modificar_empleados_ni_tablas()
    {
        await using var db = Db();
        var runner = new QueryRunner(db);
        var e1 = await Assert.ThrowsAsync<PostgresException>(() =>
            runner.WriteAsync("UPDATE hr.employees SET city = 'Tacna' WHERE empid = 1", commit: false));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, e1.SqlState);

        var e2 = await Assert.ThrowsAsync<PostgresException>(() =>
            runner.WriteAsync("DELETE FROM sales.orders WHERE orderid = 10248", commit: false));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, e2.SqlState);
    }

    [Fact]
    public async Task El_catalogo_describe_tablas_y_vistas()
    {
        await using var db = Db();
        var catalog = new SchemaCatalog(db, NullLogger<SchemaCatalog>.Instance);
        var tables = await catalog.GetTablesAsync();
        Assert.Contains(tables, t => t.FullName == "sales.orderdetails" && t.Columns.Any(c => c.Name == "discount"));
        Assert.Contains(tables, t => t.FullName == "sales.ordervalues" && t.Kind == "vista");
        var prompt = await catalog.GetPromptAsync();
        Assert.Contains("FK->sales.orders", prompt);
        Assert.Contains("Beverages", prompt);
    }

    private static async Task<long> Count(NpgsqlDataSource db, string table)
    {
        await using var cmd = db.CreateCommand($"SELECT count(*) FROM {table}");
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}
