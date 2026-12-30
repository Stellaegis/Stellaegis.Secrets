using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Stellaegis.Primitives;
using Stellaegis.Primitives.Data;
using Stellaegis.Secrets.SqlServer;

namespace Stellaegis.Secrets.Tests;

/// <summary>The classes of the collection share one installed vault, and never run in parallel with one another.</summary>
[CollectionDefinition(SqlServerCollection.Name)]
public sealed class SqlServerCollection : ICollectionFixture<SqlServerFixture>
{
    /// <summary>The name of the collection.</summary>
    public const string Name = "SQL Server";
}

/// <summary>
/// A dedicated SQL Server database for the vault tests, on the server <c>STELLAEGIS_TEST_SQLSERVER</c> names, under a
/// login that may create databases; the tests are skipped without it. The database <c>stellaegis_secrets_tests</c> is
/// created at every run, with a case-insensitive collation as an installation would choose, and dropped after. The
/// application is a user without login, member of the role the installation created: its connections take that
/// identity by <c>EXECUTE AS USER</c>, so that an instance accepting integrated security only runs the tests.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime, IVaultFixture
{
    private const string Variable = "STELLAEGIS_TEST_SQLSERVER";
    private const string Database = "stellaegis_secrets_tests";
    private const string AppRole = "stellaegis_secrets_app";
    private const string AppUser = "stellaegis_secrets_probe";

    private string _server = string.Empty;

    /// <summary>The connection string of the installer, which owns the schema.</summary>
    public string AdminConnectionString { get; private set; } = string.Empty;

    /// <inheritdoc/>
    public string? Unavailable { get; private set; }

    /// <inheritdoc/>
    public EncryptedSecretsProvider Provider(KeySlots slots)
        => new DatabaseSecretsProvider(slots, async ct => (SqlConnection)await OpenAsync(asApplication: true, ct), NullLogger<DatabaseSecretsProvider>.Instance);

    /// <inheritdoc/>
    public async ValueTask InitializeAsync()
    {
        var configured = Environment.GetEnvironmentVariable(Variable);
        if (string.IsNullOrWhiteSpace(configured))
        {
            Unavailable = $"{Variable} is not set.";
            return;
        }

        // No pooling: a connection that took the identity of the application must not serve the installer.
        _server = new SqlConnectionStringBuilder(configured) { InitialCatalog = "master", Pooling = false }.ConnectionString;
        AdminConnectionString = new SqlConnectionStringBuilder(_server) { InitialCatalog = Database }.ConnectionString;

        try
        {
            await DropAsync();
            await using (var connection = new SqlConnection(_server))
            {
                await connection.OpenAsync();
                await ExecuteAsync(connection, $"create database [{Database}] collate French_100_CI_AS");
            }

            await DatabaseLifecycle.InstallAsync(
                [SecretsDatabase.Value], ApplicationFrame.ManyCompartments(), (_, ct) => OpenAsync(asApplication: false, ct), AppRole, Actor.Job("tests"));
            await using (var connection = await OpenAsync(asApplication: false, CancellationToken.None))
            {
                await ExecuteAsync(connection, $"create user [{AppUser}] without login");
                await ExecuteAsync(connection, $"alter role [{AppRole}] add member [{AppUser}]");
            }
        }
        catch (SqlException e)
        {
            Unavailable = $"No SQL Server for the vault tests ({Variable}): {e.Message}";
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (Unavailable is null && _server.Length > 0)
            await DropAsync();
    }

    /// <inheritdoc/>
    public async Task<DbConnection> OpenAsync(bool asApplication, CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(AdminConnectionString);
        await connection.OpenAsync(cancellationToken);
        if (asApplication)
            await ExecuteAsync(connection, $"execute as user = N'{AppUser}'", cancellationToken);
        return connection;
    }

    private async Task DropAsync()
    {
        await using var connection = new SqlConnection(_server);
        await connection.OpenAsync();
        await ExecuteAsync(connection, $"""
            if db_id(N'{Database}') is not null
            begin
              alter database [{Database}] set single_user with rollback immediate;
              drop database [{Database}];
            end
            """);
    }

    private static async Task ExecuteAsync(DbConnection connection, string sql, CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
