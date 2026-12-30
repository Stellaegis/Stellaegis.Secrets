using System.Data.Common;
using Stellaegis.Primitives;

namespace Stellaegis.Secrets.Tests;

/// <summary>A vault installed on one engine, which the tests of both engines run against under the application's role.</summary>
public interface IVaultFixture
{
    /// <summary>Why the database cannot be used, or <c>null</c> when it can.</summary>
    string? Unavailable { get; }

    /// <summary>The provider of the engine, on the keys of <paramref name="slots"/>.</summary>
    EncryptedSecretsProvider Provider(KeySlots slots);

    /// <summary>A connection as the application opens it, or as the installer does.</summary>
    Task<DbConnection> OpenAsync(bool asApplication, CancellationToken cancellationToken);
}
