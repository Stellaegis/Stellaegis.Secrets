using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Stellaegis.Primitives;

namespace Stellaegis.Secrets.SqlServer;

/// <summary>
/// The vault in a SQL Server table, <c>vault.secrets</c>. The secrets are encrypted in the application
/// (<see cref="EncryptedSecretsProvider"/>), and each row records the slot of the key that encrypted it: two keys,
/// <see cref="DatabaseSecretsOptions.Keys"/>, one of them active for new writes,
/// <see cref="DatabaseSecretsOptions.ActiveKeySlot"/>.
/// </summary>
public sealed class DatabaseSecretsProvider : EncryptedSecretsProvider
{
    private const string Table = "vault.secrets";

    private readonly Func<CancellationToken, Task<SqlConnection>> _open;

    /// <summary>Creates the provider, validating its options.</summary>
    /// <exception cref="OptionsValidationException">The options keep the provider from working.</exception>
    public DatabaseSecretsProvider(IOptions<DatabaseSecretsOptions> options, ILogger<DatabaseSecretsProvider> logger)
        : this(Validated(options).Slots, OpenFrom(options.Value.ConnectionString), logger)
    {
    }

    /// <summary>Creates the provider on connections <paramref name="open"/> opens — the tests take the application's identity on them.</summary>
    internal DatabaseSecretsProvider(KeySlots slots, Func<CancellationToken, Task<SqlConnection>> open, ILogger<DatabaseSecretsProvider> logger)
        : base(slots, logger)
        => _open = Guard.NotNull(open);

    /// <summary>The native names of this provider: the text form of the path, in the <c>path</c> column.</summary>
    public static ISecretNameFormat NameFormat => DottedSecretNameFormat.Instance;

    /// <summary>Opens a connection under the application's role, as the verification of the database needs one.</summary>
    internal Task<SqlConnection> OpenConnectionAsync(CancellationToken cancellationToken) => _open(cancellationToken);

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<EncryptedSecret>> ReadAsync(IReadOnlyCollection<string> names, CancellationToken cancellationToken)
    {
        await using var connection = await _open(cancellationToken).ConfigureAwait(false);
        // The segments of a path hold no comma. The values take the collation of the column: that of the database differs.
        await using var command = new SqlCommand(
            $"""
            select path, key_slot, secret_json from {Table}
            where path in (select value collate Latin1_General_100_BIN2 from string_split(@paths, N','))
            """,
            connection);
        command.Parameters.Add("@paths", SqlDbType.NVarChar, -1).Value = string.Join(',', names);
        return await ReadRowsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task WriteAsync(EncryptedSecret secret, CancellationToken cancellationToken)
    {
        Guard.NotNull(secret);
        await using var connection = await _open(cancellationToken).ConfigureAwait(false);
        // The range of the key is locked by the update, found or not: two first writes of one path queue, and the
        // second updates.
        await using var command = new SqlCommand(
            $"""
            set xact_abort on;
            begin transaction;
            update {Table} with (updlock, serializable)
            set secret_json = @value, key_slot = @slot, updated_at = sysdatetimeoffset()
            where path = @path;
            if @@rowcount = 0
              insert into {Table} (path, secret_json, key_slot) values (@path, @value, @slot);
            commit;
            """,
            connection);
        AddRow(command, secret);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        await using var connection = await _open(cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand($"delete from {Table} where path = @path", connection);
        command.Parameters.Add("@path", SqlDbType.NVarChar, 4000).Value = name;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task<int> DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken)
    {
        await using var connection = await _open(cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand($"delete from {Table} where path like @pattern", connection);
        command.Parameters.Add("@pattern", SqlDbType.NVarChar, 4000).Value = prefix + "%";
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<EncryptedSecret>> ReadOutdatedAsync(
        int activeSlot, string after, int take, CancellationToken cancellationToken)
    {
        await using var connection = await _open(cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand(
            $"""
            select top (@take) path, key_slot, secret_json from {Table}
            where key_slot <> @slot and path > @after
            order by path
            """,
            connection);
        command.Parameters.Add("@slot", SqlDbType.SmallInt).Value = (short)activeSlot;
        command.Parameters.Add("@after", SqlDbType.NVarChar, 4000).Value = after;
        command.Parameters.Add("@take", SqlDbType.Int).Value = take;
        return await ReadRowsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task<int> CountOutdatedAsync(int activeSlot, CancellationToken cancellationToken)
    {
        await using var connection = await _open(cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand($"select count(*) from {Table} where key_slot <> @slot", connection);
        command.Parameters.Add("@slot", SqlDbType.SmallInt).Value = (short)activeSlot;
        return (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <inheritdoc />
    protected override async Task<bool> ReplaceAsync(EncryptedSecret former, EncryptedSecret replacement, CancellationToken cancellationToken)
    {
        Guard.NotNull(former);
        Guard.NotNull(replacement);
        await using var connection = await _open(cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand(
            $"update {Table} set secret_json = @value, key_slot = @slot where path = @path and secret_json = @former", connection);
        AddRow(command, replacement);
        command.Parameters.Add("@former", SqlDbType.VarBinary, -1).Value = former.Value;
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    // Registered through AddSqlServerSecretsProvider, the options are validated before this point — at host start, or on
    // first resolution without a host. Built by hand, they are validated here.
    private static DatabaseSecretsOptions Validated(IOptions<DatabaseSecretsOptions> options)
    {
        var value = Guard.NotNull(options).Value;
        return value.FindError() is { } error
            ? throw new OptionsValidationException(Options.DefaultName, typeof(DatabaseSecretsOptions), [error])
            : value;
    }

    private static Func<CancellationToken, Task<SqlConnection>> OpenFrom(string connectionString) => async cancellationToken =>
    {
        var connection = new SqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    };

    private static void AddRow(SqlCommand command, EncryptedSecret secret)
    {
        command.Parameters.Add("@path", SqlDbType.NVarChar, 4000).Value = secret.Name;
        command.Parameters.Add("@value", SqlDbType.VarBinary, -1).Value = secret.Value;
        command.Parameters.Add("@slot", SqlDbType.SmallInt).Value = (short)secret.Slot;
    }

    private static async Task<IReadOnlyList<EncryptedSecret>> ReadRowsAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        var rows = new List<EncryptedSecret>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            rows.Add(new EncryptedSecret(reader.GetString("path"), reader.GetInt16("key_slot"), reader.GetFieldValue<byte[]>("secret_json")));
        return rows;
    }
}
