using TsqlChatbot.Services;

namespace TsqlChatbot.Tests;

public class SqlGuardTests
{
    [Theory]
    [InlineData("SELECT count(*) FROM sales.customers", SqlKind.Select)]
    [InlineData("select country, count(*) from sales.customers group by country order by 2 desc;", SqlKind.Select)]
    [InlineData("WITH t AS (SELECT custid, sum(val) AS v FROM sales.ordervalues GROUP BY custid) SELECT * FROM t ORDER BY v DESC LIMIT 5", SqlKind.Select)]
    [InlineData("SELECT companyname FROM sales.customers WHERE companyname ILIKE '%; DROP TABLE x --%'", SqlKind.Select)]
    [InlineData("INSERT INTO sales.shippers (companyname, phone) VALUES ('Rapido Tacna', '(052) 555-0101') RETURNING *", SqlKind.Insert)]
    [InlineData("UPDATE production.products SET unitprice = round(unitprice * 1.05, 2) WHERE categoryid = 1 RETURNING productid, unitprice", SqlKind.Update)]
    [InlineData("DELETE FROM sales.shippers WHERE shipperid = 4", SqlKind.Delete)]
    [InlineData("SELECT 'it''s ok' AS texto", SqlKind.Select)]
    public void Acepta_sentencias_validas(string sql, SqlKind expected)
    {
        var r = SqlGuard.Check(sql);
        Assert.True(r.Ok, r.Error);
        Assert.Equal(expected, r.Kind);
        Assert.False(r.Sql.EndsWith(';'));
    }

    [Theory]
    [InlineData("DROP TABLE sales.orders", "drop")]
    [InlineData("SELECT 1; DELETE FROM sales.orders WHERE orderid = 1", "una instrucción")]
    [InlineData("SELECT * FROM sales.orders -- comentario", "comentarios")]
    [InlineData("SELECT * FROM sales.orders /* x */", "comentarios")]
    [InlineData("UPDATE production.products SET unitprice = 0", "WHERE")]
    [InlineData("DELETE FROM sales.orderdetails", "WHERE")]
    [InlineData("SELECT * INTO copia FROM sales.orders", "INTO")]
    [InlineData("SELECT pg_sleep(10)", "pg_sleep")]
    [InlineData("SELECT * FROM information_schema.tables", "information_schema")]
    [InlineData("SELECT * FROM pg_catalog.pg_roles", "pg_catalog")]
    [InlineData("SELECT * FROM public.algo", "public")]
    [InlineData("SELECT * FROM sales.orders FOR UPDATE", "modificar")]
    [InlineData("WITH x AS (DELETE FROM sales.orders WHERE orderid = 1 RETURNING *) SELECT * FROM x", "modificar")]
    [InlineData("TRUNCATE sales.orders", "truncate")]
    [InlineData("ALTER ROLE chatbot_app SUPERUSER", "alter")]
    [InlineData("GRANT ALL ON sales.orders TO public", "grant")]
    [InlineData("COPY sales.customers TO '/tmp/x.csv'", "copy")]
    [InlineData("SELECT $$x$$", "dollar")]
    [InlineData("EXPLAIN SELECT 1", "Solo se permiten")]
    [InlineData("SELECT 'sin cerrar", "sin cerrar")]
    [InlineData("", "vacía")]
    public void Rechaza_sentencias_peligrosas(string sql, string fragment)
    {
        var r = SqlGuard.Check(sql);
        Assert.False(r.Ok);
        Assert.Contains(fragment, r.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Rechaza_sql_demasiado_largo()
    {
        var sql = "SELECT " + string.Join(", ", Enumerable.Repeat("1", 3000));
        Assert.False(SqlGuard.Check(sql).Ok);
    }

    [Fact]
    public void Ignora_palabras_peligrosas_dentro_de_cadenas()
    {
        var r = SqlGuard.Check("SELECT custid FROM sales.customers WHERE address ILIKE '%drop%'");
        Assert.True(r.Ok, r.Error);
    }
}
