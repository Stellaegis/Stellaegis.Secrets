using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Stellaegis.Primitives;

namespace Stellaegis.Secrets;

/// <summary>A secret as a vault stores it: its native name, the slot of the key that encrypted it, the encrypted value.</summary>
public sealed record EncryptedSecret(string Name, int Slot, byte[] Value);

/// <summary>
/// The vault kept in a database, whatever its engine: the secrets are encrypted here, by <see cref="SecretCipher"/>,
/// and an adapter only stores the rows. Names are the text form of the paths (<see cref="DottedSecretNameFormat"/>).
/// </summary>
public abstract class EncryptedSecretsProvider : IMutableSecretsProvider, ISecretsPurge, ISecretsReencryption
{
    private const int BatchSize = 200;
    private const int ShortKey = 32;

    private readonly SecretCipher _cipher;
    private readonly ILogger _logger;

    /// <summary>Creates the provider on the keys of <paramref name="slots"/>, which hold.</summary>
    /// <exception cref="InvalidOperationException">The slots do not hold: <see cref="KeySlots.FindError"/> says why.</exception>
    protected EncryptedSecretsProvider(KeySlots slots, ILogger logger)
    {
        _cipher = new SecretCipher(slots);
        _logger = Guard.NotNull(logger);

        if (slots.ActiveKey.Length < ShortKey)
            _logger.LogWarning(
                "The key of the active slot {Slot} has fewer than {Length} characters. Generate it, 32 random bytes in base64 for instance: a key that can be guessed opens every secret to whoever reads the table.",
                slots.ActiveKeySlot, ShortKey);
    }

    /// <inheritdoc />
    public async Task<string> GetSecretAsync(SecretPath path, CancellationToken cancellationToken = default)
    {
        Guard.NotNull(path);

        var rows = await ReadAsync([DottedSecretNameFormat.Instance.Join(path)], cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            _logger.LogError("Secret not found in database for path '{Path}'", path);
            throw new SecretNotFoundException(path);
        }

        var secret = await DecryptAsync(rows[0], cancellationToken).ConfigureAwait(false);
        _logger.LogDebug("Retrieved secret from database for path '{Path}'", path);
        return secret;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<SecretPath, string>> GetSecretsAsync(
        IEnumerable<SecretPath> paths, CancellationToken cancellationToken = default)
    {
        Guard.NotNull(paths);

        // Native name → requested path: rows map back to what was asked, never parsed from the table.
        var requested = new Dictionary<string, SecretPath>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (path is not null)
                requested[DottedSecretNameFormat.Instance.Join(path)] = path;
        }

        var secrets = new Dictionary<SecretPath, string>();
        if (requested.Count == 0)
            return secrets;

        foreach (var row in await ReadAsync(requested.Keys, cancellationToken).ConfigureAwait(false))
            secrets.Add(requested[row.Name], await DecryptAsync(row, cancellationToken).ConfigureAwait(false));
        return secrets;
    }

    /// <inheritdoc />
    public async Task SetSecretAsync(SecretPath path, string value, CancellationToken ct = default)
    {
        Guard.NotNull(path);
        Guard.NotWhiteSpace(value);

        await WriteAsync(Encrypt(DottedSecretNameFormat.Instance.Join(path), value), ct).ConfigureAwait(false);
        _logger.LogDebug("Set secret in database for path '{Path}' (slot {Slot})", path, _cipher.ActiveSlot);
    }

    /// <inheritdoc />
    public async Task DeleteSecretAsync(SecretPath path, CancellationToken ct = default)
    {
        Guard.NotNull(path);

        await DeleteAsync(DottedSecretNameFormat.Instance.Join(path), ct).ConfigureAwait(false);
        _logger.LogDebug("Deleted secret from database for path '{Path}'", path);
    }

    /// <inheritdoc />
    public async Task<int> PurgeCompartmentAsync(Compartment compartment, Actor actor, CancellationToken cancellationToken = default)
    {
        var prefix = SecretPath.TextPrefixOf(compartment);
        Guard.NotNull(actor);

        // Logged before anything is deleted: an interrupted purge still names its author.
        _logger.LogInformation("Purging the secrets of compartment {Compartment}, by {Actor}.", compartment, actor);
        var purged = await DeleteByPrefixAsync(prefix, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Purged {SecretCount} secrets of compartment {Compartment}, by {Actor}.", purged, compartment, actor);
        return purged;
    }

    /// <inheritdoc />
    public async Task<SecretsReencryptionResult> ReencryptAsync(Actor actor, int? limit = null, CancellationToken cancellationToken = default)
    {
        Guard.NotNull(actor);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit ?? 1, 1, nameof(limit));
        var most = limit ?? int.MaxValue;
        var slot = _cipher.ActiveSlot;
        _logger.LogInformation("Encrypting the secrets again under the key of slot {Slot}, by {Actor}.", slot, actor);

        var reencrypted = 0;
        var after = string.Empty;
        while (reencrypted < most)
        {
            // By name, past the last one read: a secret that cannot be read does not hold back those that follow.
            var rows = await ReadOutdatedAsync(slot, after, BatchSize, cancellationToken).ConfigureAwait(false);
            foreach (var row in rows)
            {
                if (reencrypted == most)
                    break;

                string secret;
                try
                {
                    secret = await DecryptAsync(row, cancellationToken).ConfigureAwait(false);
                }
                catch (CryptographicException e)
                {
                    _logger.LogError(e, "The secret '{Name}' cannot be read under the key of slot {Slot}: it is left as it is.", row.Name, row.Slot);
                    continue;
                }

                if (await ReplaceAsync(row, Encrypt(row.Name, secret), cancellationToken).ConfigureAwait(false))
                    reencrypted++;
            }

            if (rows.Count < BatchSize)
                break;
            after = rows[^1].Name;
        }

        var remaining = await CountOutdatedAsync(slot, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation(
            "Encrypted {SecretCount} secrets again under the key of slot {Slot}, {Remaining} remaining, by {Actor}.", reencrypted, slot, remaining, actor);
        return new SecretsReencryptionResult(reencrypted, remaining);
    }

    /// <summary>The rows of <paramref name="names"/>, those that exist, in any order.</summary>
    protected abstract Task<IReadOnlyList<EncryptedSecret>> ReadAsync(IReadOnlyCollection<string> names, CancellationToken cancellationToken);

    /// <summary>Creates or replaces a row.</summary>
    protected abstract Task WriteAsync(EncryptedSecret secret, CancellationToken cancellationToken);

    /// <summary>Deletes the row of <paramref name="name"/>, if there is one.</summary>
    protected abstract Task DeleteAsync(string name, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the rows whose name starts with <paramref name="prefix"/>, and answers how many. The prefix is a
    /// compartment and a dot: it holds no wildcard of <c>like</c>.
    /// </summary>
    protected abstract Task<int> DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken);

    /// <summary>
    /// The first <paramref name="take"/> rows, by name after <paramref name="after"/>, that are not under
    /// <paramref name="activeSlot"/> or not in the format of <see cref="SecretCipher"/>.
    /// </summary>
    protected abstract Task<IReadOnlyList<EncryptedSecret>> ReadOutdatedAsync(int activeSlot, string after, int take, CancellationToken cancellationToken);

    /// <summary>The number of rows <see cref="ReadOutdatedAsync"/> would read, all of them.</summary>
    protected abstract Task<int> CountOutdatedAsync(int activeSlot, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces <paramref name="former"/> by <paramref name="replacement"/>, its date unchanged, unless the row changed
    /// or went since it was read.
    /// </summary>
    /// <returns>Whether the row was replaced.</returns>
    protected abstract Task<bool> ReplaceAsync(EncryptedSecret former, EncryptedSecret replacement, CancellationToken cancellationToken);

    /// <summary>
    /// Reads a value <see cref="SecretCipher"/> did not write. An adapter whose table holds none keeps this one, which refuses.
    /// </summary>
    /// <exception cref="CryptographicException">The value cannot be read.</exception>
    protected virtual Task<string> DecryptFormerFormatAsync(EncryptedSecret secret, CancellationToken cancellationToken)
        => throw new CryptographicException($"The value of '{Guard.NotNull(secret).Name}' has an unknown format.");

    private EncryptedSecret Encrypt(string name, string secret) => new(name, _cipher.ActiveSlot, _cipher.Encrypt(name, secret));

    private async Task<string> DecryptAsync(EncryptedSecret row, CancellationToken cancellationToken)
        => SecretCipher.IsEncrypted(row.Value)
            ? _cipher.Decrypt(row.Name, row.Slot, row.Value)
            : await DecryptFormerFormatAsync(row, cancellationToken).ConfigureAwait(false);
}
