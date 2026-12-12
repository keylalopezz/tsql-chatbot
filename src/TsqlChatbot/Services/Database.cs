using Npgsql;

namespace TsqlChatbot.Services;

/// <summary>Crea la fuente de conexiones a PostgreSQL (Neon) a partir de DATABASE_URL.</summary>
public static class Database
{
    public static string ToConnectionString(string urlOrConnString)
    {
        if (!urlOrConnString.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) &&
            !urlOrConnString.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
            return urlOrConnString;

        var uri = new Uri(urlOrConnString);
        var userInfo = uri.UserInfo.Split(':', 2);
        var b = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.IsDefaultPort || uri.Port <= 0 ? 5432 : uri.Port,
            Database = uri.AbsolutePath.Trim('/'),
            Username = Uri.UnescapeDataString(userInfo[0]),
            Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : null,
            SslMode = SslMode.Require,
            MaxPoolSize = 10,
            Timeout = 15,
            CommandTimeout = 10,
        };
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        if (query["sslmode"] is { } ssl && Enum.TryParse<SslMode>(ssl, true, out var mode)) b.SslMode = mode;
        return b.ConnectionString;
    }
}
