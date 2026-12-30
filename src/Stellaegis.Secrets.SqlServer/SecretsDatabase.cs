using Stellaegis.Primitives.Data;

namespace Stellaegis.Secrets.SqlServer;

/// <summary>
/// What the SQL Server provider declares about its database: the schema <c>vault</c> and its numbered scripts, the same
/// table as on PostgreSQL. An installer applies it under a login that owns the schema
/// (<see cref="DatabaseLifecycle.InstallAsync"/>); the application verifies it at startup under its own role
/// (<see cref="DatabaseLifecycle.VerifyAsync"/>, registered by <c>AddSqlServerSecretsProvider</c>).
/// </summary>
public static class SecretsDatabase
{
    /// <summary>The schema holding the vault, <c>vault</c>.</summary>
    public const string Schema = "vault";

    /// <summary>The declaration of the vault's database.</summary>
    public static ModuleDatabase Value { get; } = ModuleDatabase.SqlServer<SecretsModule>(Schema)
        .WithScripts(SqlScripts.FromResources(typeof(SecretsDatabase).Assembly, "Stellaegis.Secrets.SqlServer.Sql.SqlServer"));
}
