using Stellaegis.Primitives;

namespace Stellaegis.Secrets;

/// <summary>
/// Brings every secret of a vault under the key of its active slot — the last step of a change of key, after which
/// the former key is no longer needed. An act of administration, apart from <see cref="IMutableSecretsProvider"/> as
/// <see cref="ISecretsPurge"/> is.
/// </summary>
/// <remarks>
/// A key changes in four steps: the new key goes in the free slot, on every host that opens the vault; that slot
/// becomes the active one, on every host; the secrets are encrypted again; the former key is removed. The first two
/// are apart so that no host ever meets a secret written under a key it does not have.
/// </remarks>
public interface ISecretsReencryption
{
    /// <summary>
    /// Encrypts again every secret that is not under the active slot. The value and the date of a secret do not change.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Safe beside the reads and the writes of other hosts: a secret written meanwhile is left as it was written. An
    /// interrupted call keeps what it did, and the next one does the rest.
    /// </para>
    /// <para>
    /// With a <paramref name="limit"/>, a background job works through a large vault at its own pace, call after call:
    /// it is done when <see cref="SecretsReencryptionResult.Reencrypted"/> is less than the limit.
    /// </para>
    /// <para>
    /// A secret that cannot be read, its key lost, is logged by name, left as it is and counted in
    /// <see cref="SecretsReencryptionResult.Remaining"/>. No event is published: the call logs
    /// <paramref name="actor"/> when it starts and when it ends.
    /// </para>
    /// </remarks>
    /// <param name="actor">Who asks for it — the administrator, or a task named after itself, such as <c>job:reencrypt</c>.</param>
    /// <param name="limit">The most secrets this call encrypts again, at least 1; all of them when <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call; what is encrypted again stays so.</param>
    Task<SecretsReencryptionResult> ReencryptAsync(Actor actor, int? limit = null, CancellationToken cancellationToken = default);
}

/// <summary>What a call to <see cref="ISecretsReencryption.ReencryptAsync"/> did, and what is left.</summary>
/// <param name="Reencrypted">The number of secrets this call encrypted again.</param>
/// <param name="Remaining">The number of secrets still not under the active slot: at zero, the former key can be removed.</param>
public sealed record SecretsReencryptionResult(int Reencrypted, int Remaining);
