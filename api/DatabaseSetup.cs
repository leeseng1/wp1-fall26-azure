using Azure.Core;
using Azure.Identity;
using Npgsql;

/// <summary>
/// Creates the PostgreSQL data source used throughout the application.
/// It supports both password-based local Docker connections and Microsoft Entra
/// token-based Azure PostgreSQL connections.
/// </summary>
public static class DatabaseSetup
{
    /// <summary>
    /// The OAuth scope Azure PostgreSQL accepts for database access tokens.
    /// </summary>
    private static readonly string[] PostgresScopes =
        { "https://ossrdbms-aad.database.windows.net/.default" };

    /// <summary>
    /// Builds a connection pool configured from the application's configuration.
    /// </summary>
    public static NpgsqlDataSource BuildDataSource(IConfiguration config)
    {
        // ASP.NET maps environment variables containing double underscores to configuration
        // separators: Database__Host becomes Database:Host.
        var connection = new NpgsqlConnectionStringBuilder
        {
            Host = config["Database:Host"] ?? "localhost",
            Port = config.GetValue("Database:Port", 5432),
            Database = config["Database:Name"],
            Username = config["Database:Username"],

            // Limit pool growth and keep a small set of connections ready. Timeout
            // applies to waiting for an available pooled connection, in seconds.
            MaxPoolSize = 10,
            MinPoolSize = 1,
            Timeout = 10
        };

        var password = config["Database:Password"];

        // When a password is present, use a normal connection-string authentication
        // flow. This is the intended path for local Docker PostgreSQL.
        if (!string.IsNullOrEmpty(password))
        {
            connection.Password = password;
            return NpgsqlDataSource.Create(connection.ConnectionString);
        }

        // Azure deployments do not supply a password. Instead, Npgsql uses an
        // Entra access token. VerifyFull authenticates the server certificate to
        // prevent connecting to an impostor PostgreSQL endpoint.
        connection.SslMode = SslMode.VerifyFull;

        // DefaultAzureCredential can obtain credentials from a deployed managed
        // identity in Azure or from a developer credential while running locally.
        // AZURE_CLIENT_ID selects the specific user-assigned managed identity.
        var credential = new DefaultAzureCredential(new DefaultAzureCredentialOptions
        {
            ManagedIdentityClientId = config["AZURE_CLIENT_ID"]
        });

        var builder = new NpgsqlDataSourceBuilder(connection.ConnectionString);

        // Npgsql calls this provider when it needs a password. Although Azure tokens
        // are treated as passwords by Npgsql, the provider returns a short-lived
        // Entra access token rather than storing a durable secret.
        builder.UsePeriodicPasswordProvider(
            async (_, cancellationToken) =>
            {
                AccessToken token = await credential.GetTokenAsync(
                    new TokenRequestContext(PostgresScopes), cancellationToken);
                return token.Token;
            },
            TimeSpan.FromHours(4),      // Refresh after a successful token request.
            TimeSpan.FromSeconds(10));  // Retry sooner when token acquisition fails.

        return builder.Build();
    }
}
