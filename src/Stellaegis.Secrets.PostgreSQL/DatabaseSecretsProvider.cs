using System.Data;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Stellaegis.Primitives;

namespace Stellaegis.Secrets.PostgreSQL;

/// <summary>
/// The vault in a PostgreSQL table, <c>vault.secrets</c>. The secrets are encrypted in the application
/// (<see cref="EncryptedSecretsProvider"/>), and each row records the slot of the key that encrypted it: two keys,
/// <see cref="DatabaseSecretsOptions.Keys"/>, one of them active for new writes,
/// <see cref="DatabaseSecretsOptions.ActiveKeySlot"/>.
/// </summary>
/// <remarks>
/// A secret written before 5.1.0 was encrypted by pgcrypto, in the database: it is still read, by pgcrypto, until it is
/// written again or <see cref="ISecretsReencryption"/> encrypts it here. Nothing else uses the extension.
/// </remarks>
public sealed class DatabaseSecretsProvider : EncryptedSecretsProvider
{
    private const string Table = "vault.secrets";

    // What pgcrypto answers to a wrong passphrase or a corrupt message: external_routine_invocation_exception.
    private const string PgcryptoFailure = "39000";

    private readonly string _connectionString;
    private readonly KeySlots _slots;

    /// <summary>Creates the provider, validating its options.</summary>
    /// <exception cref="OptionsValidationException">The options keep the provider from working.</exception>
    public DatabaseSecretsProvider(IOptions<DatabaseSecretsOptions> options, ILogger<DatabaseSecretsProvider> logger)
        : base(Validated(options).Slots, logger)
    {
        _connectionString = options.Value.ConnectionString;
        _slots = options.Value.Slots;
    }

    /// <summary>The native names of this provider: the text form of the path, in the <c>path</c> column.</summary>
    public static ISecretNameFormat NameFormat => DottedSecretNameFormat.Instance;

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<EncryptedSecret>> ReadAsync(IReadOnlyCollection<string> names, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"select path, key_slot, secret_json from {Table} where path = any(@paths)", connection);
        command.Parameters.Add("paths", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = names.ToArray();
        return await ReadRowsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task WriteAsync(EncryptedSecret secret, CancellationToken cancellationToken)
    {
        Guard.NotNull(secret);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"""
            insert into {Table} (path, secret_json, key_slot, created_at, updated_at)
            values (@path, @value, @slot, now(), now())
            on conflict (path) do update
              set secret_json = excluded.secret_json,
                  key_slot    = excluded.key_slot,
                  updated_at  = excluded.updated_at
            """,
            connection);
        AddRow(command, secret);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"delete from {Table} where path = @path", connection);
        command.Parameters.Add("path", NpgsqlDbType.Text).Value = name;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task<int> DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"delete from {Table} where path like @pattern", connection);
        command.Parameters.Add("pattern", NpgsqlDbType.Text).Value = prefix + "%";
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<EncryptedSecret>> ReadOutdatedAsync(
        int activeSlot, string after, int take, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"""
            select path, key_slot, secret_json from {Table}
            where (key_slot <> @slot or get_byte(secret_json, 0) <> {SecretCipher.Format}) and path > @after
            order by path
            limit @take
            """,
            connection);
        command.Parameters.Add("slot", NpgsqlDbType.Smallint).Value = (short)activeSlot;
        command.Parameters.Add("after", NpgsqlDbType.Text).Value = after;
        command.Parameters.Add("take", NpgsqlDbType.Integer).Value = take;
        return await ReadRowsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task<int> CountOutdatedAsync(int activeSlot, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"select count(*)::int from {Table} where key_slot <> @slot or get_byte(secret_json, 0) <> {SecretCipher.Format}", connection);
        command.Parameters.Add("slot", NpgsqlDbType.Smallint).Value = (short)activeSlot;
        return (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <inheritdoc />
    protected override async Task<bool> ReplaceAsync(EncryptedSecret former, EncryptedSecret replacement, CancellationToken cancellationToken)
    {
        Guard.NotNull(former);
        Guard.NotNull(replacement);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"update {Table} set secret_json = @value, key_slot = @slot where path = @path and secret_json = @former", connection);
        AddRow(command, replacement);
        command.Parameters.Add("former", NpgsqlDbType.Bytea).Value = former.Value;
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc />
    /// <remarks>
    /// A query of its own, and only for such a value: a vault installed since 5.1.0 may not have the extension, and a
    /// query naming its function would fail there.
    /// </remarks>
    protected override async Task<string> DecryptFormerFormatAsync(EncryptedSecret secret, CancellationToken cancellationToken)
    {
        Guard.NotNull(secret);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("select pgp_sym_decrypt(@value, @passphrase)", connection);
        command.Parameters.Add("value", NpgsqlDbType.Bytea).Value = secret.Value;
        command.Parameters.Add("passphrase", NpgsqlDbType.Text).Value = _slots.KeyOf(secret.Slot);
        try
        {
            return (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }
        catch (PostgresException e) when (e.SqlState == PgcryptoFailure)
        {
            throw new CryptographicException($"pgcrypto cannot read '{secret.Name}' with the key of slot {secret.Slot}.", e);
        }
    }

    // Registered through AddDatabaseSecretsProvider, the options are validated before this point — at host start, or on
    // first resolution without a host. Built by hand, they are validated here.
    private static DatabaseSecretsOptions Validated(IOptions<DatabaseSecretsOptions> options)
    {
        var value = Guard.NotNull(options).Value;
        return value.FindError() is { } error
            ? throw new OptionsValidationException(Options.DefaultName, typeof(DatabaseSecretsOptions), [error])
            : value;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(_connectionString);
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
    }

    private static void AddRow(NpgsqlCommand command, EncryptedSecret secret)
    {
        command.Parameters.Add("path", NpgsqlDbType.Text).Value = secret.Name;
        command.Parameters.Add("value", NpgsqlDbType.Bytea).Value = secret.Value;
        command.Parameters.Add("slot", NpgsqlDbType.Smallint).Value = (short)secret.Slot;
    }

    private static async Task<IReadOnlyList<EncryptedSecret>> ReadRowsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var rows = new List<EncryptedSecret>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            rows.Add(new EncryptedSecret(reader.GetString("path"), reader.GetInt16("key_slot"), reader.GetFieldValue<byte[]>("secret_json")));
        return rows;
    }
}
