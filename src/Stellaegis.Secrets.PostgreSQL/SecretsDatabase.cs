using Stellaegis.Primitives.Data;

namespace Stellaegis.Secrets.PostgreSQL;

/// <summary>
/// What the PostgreSQL provider declares about its database: the schema <c>vault</c> and its numbered
/// scripts. An installer applies it under the role that owns the schema
/// (<see cref="DatabaseLifecycle.InstallAsync"/>); the application verifies it at startup under its own role
/// (<see cref="DatabaseLifecycle.VerifyAsync"/>, registered by <c>AddDatabaseSecretsProvider</c>).
/// </summary>
/// <remarks>
/// The pgcrypto extension is no longer required since 5.1.0: the secrets are encrypted in the application. A vault
/// installed before has it, and needs it as long as it holds a secret written then.
/// </remarks>
public static class SecretsDatabase
{
    /// <summary>The schema holding the vault, <c>vault</c>.</summary>
    public const string Schema = "vault";

    /// <summary>The declaration of the vault's database.</summary>
    public static ModuleDatabase Value { get; } = ModuleDatabase.PostgreSql<SecretsModule>(Schema)
        .WithScripts(SqlScripts.FromResources(typeof(SecretsDatabase).Assembly, "Stellaegis.Secrets.PostgreSQL.Sql.PostgreSql"));
}
