using System.Security.Cryptography;
using Stellaegis.Primitives;

namespace Stellaegis.Secrets.Tests;

public sealed class SecretCipherTests
{
    private const string Name = "acme.billing.smtp.password";

    private static SecretCipher Cipher(int active, params (int Slot, string Key)[] keys)
        => new(new KeySlots { ActiveKeySlot = active, Keys = keys.ToDictionary(k => k.Slot, k => k.Key) });

    [Theory]
    [InlineData("s3cret")]
    [InlineData("mot de passe à clé — 密码 🔑")]
    public void A_value_reads_back_under_its_name_and_its_slot(string secret)
    {
        var cipher = Cipher(2, (1, "one"), (2, "two"));

        var value = cipher.Encrypt(Name, secret);

        Assert.True(SecretCipher.IsEncrypted(value));
        Assert.Equal(secret, cipher.Decrypt(Name, 2, value));
        Assert.Equal(secret, Cipher(1, (1, "other"), (2, "two")).Decrypt(Name, 2, value));
    }

    [Fact]
    public void Two_encryptions_of_one_value_differ()
    {
        var cipher = Cipher(1, (1, "one"));

        Assert.NotEqual(cipher.Encrypt(Name, "s3cret"), cipher.Encrypt(Name, "s3cret"));
    }

    [Fact]
    public void A_value_does_not_open_under_another_name_another_key_or_altered()
    {
        var cipher = Cipher(1, (1, "one"), (2, "two"));
        var value = cipher.Encrypt(Name, "s3cret");
        var altered = value.ToArray();
        altered[^20] ^= 1;

        Assert.ThrowsAny<CryptographicException>(() => cipher.Decrypt("other.billing.smtp.password", 1, value));
        Assert.ThrowsAny<CryptographicException>(() => cipher.Decrypt(Name, 2, value));
        Assert.ThrowsAny<CryptographicException>(() => cipher.Decrypt(Name, 1, altered));
    }

    [Fact]
    public void A_slot_without_a_key_is_named_rather_than_tried()
    {
        var value = Cipher(2, (2, "two")).Encrypt(Name, "s3cret");

        var error = Assert.Throws<CryptographicException>(() => Cipher(1, (1, "one")).Decrypt(Name, 2, value));

        Assert.Contains("slot 2", error.Message);
    }

    /// <summary>The first byte of every OpenPGP packet has its high bit set: 0xC3 opens what pgcrypto writes.</summary>
    [Theory]
    [InlineData(0xC3)]
    [InlineData(0x8C)]
    public void A_message_of_pgcrypto_is_not_taken_for_a_value_of_the_cipher(byte first)
    {
        var message = new byte[80];
        message[0] = first;

        Assert.False(SecretCipher.IsEncrypted(message));
    }

    /// <summary>What a vault holds must open under every later version: the format and the derivation are frozen here, by a value another implementation computed.</summary>
    [Fact]
    public void A_value_written_by_this_version_still_opens()
    {
        var value = Convert.FromBase64String("AQABAgMEBQYHCAkKCyhwdUwVOF0H8NeJOSwBsiMUUdeTVd0=");

        Assert.Equal("s3cret", Cipher(1, (1, "a-key-frozen-by-this-test")).Decrypt(Name, 1, value));
    }
}
