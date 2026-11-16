using System.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Stellaegis.Primitives;

namespace Stellaegis.Secrets.PostgreSQL;

/// <summary>
/// Reads secrets from a PostgreSQL table encrypted with pgcrypto (pgp_sym_encrypt/decrypt).
/// Supports a modulo-2 key rotation pattern: two passphrases (slots 1 and 2) alternate
/// as the active slot — <see cref="DatabaseSecretsOptions.ActiveKeySlot"/> controls which
/// slot is used for new writes; <see cref="DatabaseSecretsOptions.Keys"/> provides both.
/// </summary>
public sealed class DatabaseSecretsProvider : IMutableSecretsProvider, ISecretsPurge
{
    private const string Table = "vault.secrets";

    private readonly string _connectionString;
    private readonly DatabaseSecretsOptions _opts;
    private readonly ILogger<DatabaseSecretsProvider> _logger;

    /// <summary>Creates the provider, validating its options.</summary>
    /// <exception cref="OptionsValidationException">The options keep the provider from working.</exception>
    public DatabaseSecretsProvider(IOptions<DatabaseSecretsOptions> options, ILogger<DatabaseSecretsProvider> logger)
    {
        _logger = Guard.NotNull(logger);
        _opts   = Guard.NotNull(options).Value;

        // Registered through AddDatabaseSecretsProvider, the options are validated before this point — at host
        // start, or on first resolution without a host. Built by hand, they are validated here.
        if (_opts.FindError() is { } error)
            throw new OptionsValidationException(Options.DefaultName, typeof(DatabaseSecretsOptions), [error]);

        _connectionString = _opts.ConnectionString;
    }

    /// <summary>The native names of this provider: the text form of the path, in the <c>path</c> column.</summary>
    public static ISecretNameFormat NameFormat => DottedSecretNameFormat.Instance;

    /// <inheritdoc />
    public async Task<string> GetSecretAsync(SecretPath path, CancellationToken cancellationToken = default)
    {
        Guard.NotNull(path);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = new NpgsqlCommand(
            $"""
            SELECT CASE key_slot
                WHEN 1 THEN pgp_sym_decrypt(secret_json, @pass1)
                WHEN 2 THEN pgp_sym_decrypt(secret_json, @pass2)
            END::text
            FROM {Table}
            WHERE path = @path
            """,
            connection);
        command.Parameters.Add("path", NpgsqlDbType.Text).Value = NameFormat.Join(path);
        AddPassphrases(command);

        // One row at most, the path being the key of the table: no row reads as null.
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string result)
        {
            _logger.LogError("Secret not found in database for path '{Path}'", path);
            throw new SecretNotFoundException(path);
        }

        _logger.LogDebug("Retrieved secret from database for path '{Path}'", path);
        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<SecretPath, string>> GetSecretsAsync(
        IEnumerable<SecretPath> paths,
        CancellationToken cancellationToken = default)
    {
        Guard.NotNull(paths);

        // Native name → requested path: rows map back to what was asked, never parsed from the table.
        var requested = new Dictionary<string, SecretPath>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (path is not null)
                requested[NameFormat.Join(path)] = path;
        }

        if (requested.Count == 0)
            return new Dictionary<SecretPath, string>();

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = new NpgsqlCommand(
            $"""
            SELECT path, CASE key_slot
                WHEN 1 THEN pgp_sym_decrypt(secret_json, @pass1)
                WHEN 2 THEN pgp_sym_decrypt(secret_json, @pass2)
            END::text AS secret
            FROM {Table}
            WHERE path = ANY(@paths)
            """,
            connection);
        command.Parameters.Add("paths", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = requested.Keys.ToArray();
        AddPassphrases(command);

        var secrets = new Dictionary<SecretPath, string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            secrets.Add(requested[reader.GetString("path")], reader.GetString("secret"));
        return secrets;
    }

    /// <inheritdoc />
    public async Task SetSecretAsync(SecretPath path, string value, CancellationToken ct = default)
    {
        Guard.NotNull(path);
        Guard.NotWhiteSpace(value);

        var slot = _opts.ActiveKeySlot;
        var passphrase = _opts.ActivePassphrase;

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = new NpgsqlCommand(
            $"""
            INSERT INTO {Table} (path, secret_json, key_slot, created_at, updated_at)
            VALUES (@path, pgp_sym_encrypt(@value, @passphrase), @slot, now(), now())
            ON CONFLICT (path) DO UPDATE
              SET secret_json = pgp_sym_encrypt(@value, @passphrase),
                  key_slot    = @slot,
                  updated_at  = now()
            """,
            connection);
        command.Parameters.Add("path", NpgsqlDbType.Text).Value = NameFormat.Join(path);
        command.Parameters.Add("value", NpgsqlDbType.Text).Value = value;
        command.Parameters.Add("passphrase", NpgsqlDbType.Text).Value = passphrase;
        command.Parameters.Add("slot", NpgsqlDbType.Smallint).Value = (short)slot;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        _logger.LogDebug("Set secret in database for path '{Path}' (slot {Slot})", path, slot);
    }

    /// <inheritdoc />
    public async Task DeleteSecretAsync(SecretPath path, CancellationToken ct = default)
    {
        Guard.NotNull(path);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = new NpgsqlCommand($"DELETE FROM {Table} WHERE path = @path", connection);
        command.Parameters.Add("path", NpgsqlDbType.Text).Value = NameFormat.Join(path);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        _logger.LogDebug("Deleted secret from database for path '{Path}'", path);
    }

    /// <inheritdoc />
    public async Task<int> PurgeCompartmentAsync(Compartment compartment, Actor actor, CancellationToken cancellationToken = default)
    {
        var prefix = SecretPath.TextPrefixOf(compartment);
        Guard.NotNull(actor);

        // Logged before anything is deleted: an interrupted purge still names its author.
        _logger.LogInformation("Purging the secrets of compartment {Compartment}, by {Actor}.", compartment, actor);

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        // The prefix holds no LIKE wildcard: a compartment is made of lowercase letters, digits and hyphens.
        await using var command = new NpgsqlCommand($"DELETE FROM {Table} WHERE path LIKE @pattern", connection);
        command.Parameters.Add("pattern", NpgsqlDbType.Text).Value = prefix + "%";
        var purged = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Purged {SecretCount} secrets of compartment {Compartment}, by {Actor}.", purged, compartment, actor);
        return purged;
    }

    // Both passphrases travel with every read: each row names the slot that decrypts it.
    private void AddPassphrases(NpgsqlCommand command)
    {
        command.Parameters.Add("pass1", NpgsqlDbType.Text).Value = _opts.GetPassphrase(1);
        command.Parameters.Add("pass2", NpgsqlDbType.Text).Value = _opts.GetPassphrase(2);
    }
}
