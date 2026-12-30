using System.Security.Cryptography;
using System.Text;
using Stellaegis.Primitives;

namespace Stellaegis.Secrets;

/// <summary>
/// Encrypts the secrets a vault stores, in the application rather than in the database: it holds the same on every
/// engine, and neither a key nor a value in clear ever reaches the server. AES-256-GCM, the key of each slot of
/// <see cref="KeySlots"/> derived by HKDF, the name of the secret bound as associated data — a value copied onto
/// another name does not open.
/// </summary>
/// <remarks>
/// An encrypted value is <c>format (1 byte), nonce (12), ciphertext, tag (16)</c>. The slot it was encrypted under is
/// kept beside it, not in it. The derivation does not strengthen a weak key: a key is generated, 32 random bytes in
/// base64 for instance, never chosen as a password is.
/// </remarks>
public sealed class SecretCipher
{
    /// <summary>
    /// The first byte of an encrypted value. An OpenPGP message, which pgcrypto wrote before 5.1.0, always starts with
    /// a byte whose high bit is set: the two are never mistaken for one another.
    /// </summary>
    public const byte Format = 1;

    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] Info = Encoding.UTF8.GetBytes("Stellaegis.Secrets.Vault");

    // By slot, 1 and 2: null when the slot has no key.
    private readonly byte[]?[] _keys = new byte[]?[KeySlots.SlotCount + 1];

    /// <summary>Creates the cipher, deriving the key of each slot once.</summary>
    /// <exception cref="InvalidOperationException">The slots do not hold: <see cref="KeySlots.FindError"/> says why.</exception>
    public SecretCipher(KeySlots slots)
    {
        ActiveSlot = Guard.NotNull(slots).ActiveKeySlot;
        for (var slot = 1; slot <= KeySlots.SlotCount; slot++)
        {
            if (slots.KeyOf(slot) is { Length: > 0 } key)
                _keys[slot] = HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(key), KeySize, salt: [], info: Info);
        }
    }

    /// <summary>The slot new values are encrypted under.</summary>
    public int ActiveSlot { get; }

    /// <summary>Whether <paramref name="value"/> has the format this cipher writes.</summary>
    public static bool IsEncrypted(ReadOnlySpan<byte> value) => value.Length >= 1 + NonceSize + TagSize && value[0] == Format;

    /// <summary>Encrypts <paramref name="secret"/>, kept under <paramref name="name"/>, with the key of the active slot.</summary>
    public byte[] Encrypt(string name, string secret)
    {
        Guard.NotWhiteSpace(name);
        var plain = Encoding.UTF8.GetBytes(Guard.NotNull(secret));

        var value = new byte[1 + NonceSize + plain.Length + TagSize];
        value[0] = Format;
        var nonce = value.AsSpan(1, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(KeyOf(ActiveSlot), TagSize);
        aes.Encrypt(nonce, plain, value.AsSpan(1 + NonceSize, plain.Length), value.AsSpan(value.Length - TagSize), Encoding.UTF8.GetBytes(name));
        return value;
    }

    /// <summary>The secret <paramref name="value"/> holds, encrypted for <paramref name="name"/> under <paramref name="slot"/>.</summary>
    /// <exception cref="CryptographicException">
    /// The slot has no key or another one, the value was encrypted for another name, or it is altered.
    /// </exception>
    public string Decrypt(string name, int slot, ReadOnlySpan<byte> value)
    {
        Guard.NotWhiteSpace(name);
        if (!IsEncrypted(value))
            throw new CryptographicException($"The value of '{name}' is not one this cipher wrote.");

        var cipher = value[(1 + NonceSize)..^TagSize];
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(KeyOf(slot), TagSize);
        aes.Decrypt(value.Slice(1, NonceSize), cipher, value[^TagSize..], plain, Encoding.UTF8.GetBytes(name));
        return Encoding.UTF8.GetString(plain);
    }

    private byte[] KeyOf(int slot)
        => (slot is >= 1 and <= KeySlots.SlotCount ? _keys[slot] : null)
           ?? throw new CryptographicException($"No key is configured for slot {slot}: what was encrypted under it cannot be read.");
}
