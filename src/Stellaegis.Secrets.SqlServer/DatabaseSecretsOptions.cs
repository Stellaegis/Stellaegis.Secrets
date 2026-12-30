using Stellaegis.Primitives;
using Stellaegis.Primitives.Hosting;

namespace Stellaegis.Secrets.SqlServer;

/// <summary>
/// Options for <see cref="DatabaseSecretsProvider"/>, the vault in a SQL Server table. The same settings as on
/// PostgreSQL, under the same names.
/// </summary>
/// <remarks>
/// The keys rotate by slots, the shape of <see cref="KeySlots"/>: two slots, 1 and 2, one active for new writes, each
/// row recording the slot that encrypted it.
/// <code>
/// Stellaegis:Secrets:ConnectionString = Server=...;Database=...
/// Stellaegis:Secrets:ActiveKeySlot = 1
/// Stellaegis:Secrets:Keys:1        = key-of-slot-1
/// Stellaegis:Secrets:Keys:2        = key-of-slot-2  (empty until first rotation)
/// </code>
/// Validated when the host starts: a missing connection string or an active slot without a key stops the start, naming
/// the setting.
/// </remarks>
public sealed class DatabaseSecretsOptions : IValidatableOptions
{
    /// <summary>Default configuration section: <c>Stellaegis:Secrets</c>.</summary>
    public const string SectionName = "Stellaegis:Secrets";

    /// <summary>
    /// Connection string to the SQL Server database hosting the vault table, under a member of the application's role.
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// The keys by slot number, 1 or 2: 32 random bytes in base64, for instance. Read from the environment or a secret
    /// store, never from a committed file.
    /// </summary>
    public Dictionary<int, string> Keys { get; set; } = [];

    /// <summary>Slot currently used for new writes, 1 or 2.</summary>
    public int ActiveKeySlot { get; set; } = 1;

    /// <summary>The keys as slots, the shape every rotating secret of the family shares.</summary>
    internal KeySlots Slots => new() { Keys = Keys, ActiveKeySlot = ActiveKeySlot };

    /// <inheritdoc/>
    public string? FindError()
        => string.IsNullOrWhiteSpace(ConnectionString) ? "ConnectionString is required." : Slots.FindError();
}
