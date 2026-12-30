using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Stellaegis.Primitives;
using Stellaegis.Secrets.PostgreSQL;

namespace Stellaegis.Secrets.Tests;

/// <summary>The vault in a database, the same on every engine: each engine runs these tests against its own.</summary>
public abstract class DatabaseSecretsProviderTests(IVaultFixture database)
{
    protected const string Key1 = "key-of-slot-1";
    protected const string Key2 = "key-of-slot-2";

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected EncryptedSecretsProvider Provider(int activeSlot, params (int Slot, string Key)[] keys)
    {
        Assert.SkipWhen(database.Unavailable is not null, database.Unavailable ?? "");
        return database.Provider(new KeySlots { ActiveKeySlot = activeSlot, Keys = keys.ToDictionary(k => k.Slot, k => k.Key) });
    }

    /// <summary>A path no other test writes: the tests share one table.</summary>
    protected static SecretPath UniquePath() => SecretPath.ForAssembly<BillingModule>("test", Guid.NewGuid().ToString("N"));

    protected async Task<object?> ScalarAsync(string sql, bool asApplication = true)
    {
        await using var connection = await database.OpenAsync(asApplication, Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(Ct);
    }

    [Fact]
    public async Task A_written_secret_reads_back()
    {
        var provider = Provider(1, (1, Key1));
        var path     = UniquePath();

        await provider.SetSecretAsync(path, "{\"connectionString\":\"Host=été\"}", Ct);

        Assert.Equal("{\"connectionString\":\"Host=été\"}", await provider.GetSecretAsync(path, Ct));
    }

    [Fact]
    public async Task A_long_secret_reads_back_whole()
    {
        var provider = Provider(1, (1, Key1));
        var path     = UniquePath();
        var secret   = new string('x', 100_000);

        await provider.SetSecretAsync(path, secret, Ct);

        Assert.Equal(secret, await provider.GetSecretAsync(path, Ct));
    }

    [Fact]
    public async Task The_value_is_stored_encrypted()
    {
        var provider = Provider(1, (1, Key1));
        var path     = UniquePath();

        await provider.SetSecretAsync(path, "plain-value", Ct);

        var stored = (byte[])(await ScalarAsync($"select secret_json from vault.secrets where path = '{path}'"))!;
        Assert.True(SecretCipher.IsEncrypted(stored));
        Assert.DoesNotContain("plain-value", Encoding.UTF8.GetString(stored));
    }

    [Fact]
    public async Task A_value_copied_onto_another_path_does_not_open()
    {
        var provider = Provider(1, (1, Key1));
        var source   = UniquePath();
        var target   = UniquePath();
        await provider.SetSecretAsync(source, "of the source", Ct);
        await provider.SetSecretAsync(target, "of the target", Ct);

        await ScalarAsync($"update vault.secrets set secret_json = (select secret_json from vault.secrets where path = '{source}') where path = '{target}'");

        await Assert.ThrowsAnyAsync<CryptographicException>(() => provider.GetSecretAsync(target, Ct));
        await provider.DeleteSecretAsync(target, Ct);
    }

    [Fact]
    public async Task A_write_replaces_the_previous_value()
    {
        var provider = Provider(1, (1, Key1));
        var path     = UniquePath();

        await provider.SetSecretAsync(path, "first", Ct);
        await provider.SetSecretAsync(path, "second", Ct);

        Assert.Equal("second", await provider.GetSecretAsync(path, Ct));
    }

    [Fact]
    public async Task Paths_that_differ_only_by_case_are_two_secrets()
    {
        var provider = Provider(1, (1, Key1));
        var marker   = Guid.NewGuid().ToString("N");
        var lower    = SecretPath.ForAssembly<BillingModule>(marker, "key");
        var upper    = SecretPath.ForAssembly<BillingModule>(marker, "KEY");

        await provider.SetSecretAsync(lower, "lower", Ct);
        await provider.SetSecretAsync(upper, "upper", Ct);

        Assert.Equal(new Dictionary<SecretPath, string> { [lower] = "lower", [upper] = "upper" }, await provider.GetSecretsAsync([lower, upper], Ct));
    }

    [Fact]
    public async Task Concurrent_first_writes_of_one_path_all_succeed()
    {
        var provider = Provider(1, (1, Key1));

        for (var round = 0; round < 5; round++)
        {
            var path = UniquePath();
            await Task.WhenAll(Enumerable.Range(0, 12).Select(i => provider.SetSecretAsync(path, $"value-{i}", Ct)));
            Assert.StartsWith("value-", await provider.GetSecretAsync(path, Ct));
        }
    }

    [Fact]
    public async Task A_wrong_key_fails_rather_than_returning_garbage()
    {
        var path = UniquePath();
        await Provider(1, (1, Key1)).SetSecretAsync(path, "value", Ct);

        await Assert.ThrowsAnyAsync<CryptographicException>(() => Provider(1, (1, "not-the-key")).GetSecretAsync(path, Ct));
    }

    [Fact]
    public async Task After_switching_slots_old_and_new_secrets_both_read()
    {
        var before = UniquePath();
        var after  = UniquePath();
        await Provider(1, (1, Key1)).SetSecretAsync(before, "written-with-slot-1", Ct);

        var rotated = Provider(2, (1, Key1), (2, Key2));
        await rotated.SetSecretAsync(after, "written-with-slot-2", Ct);

        Assert.Equal(
            new Dictionary<SecretPath, string> { [before] = "written-with-slot-1", [after] = "written-with-slot-2" },
            await rotated.GetSecretsAsync([before, after], Ct));
    }

    [Fact]
    public async Task A_missing_secret_throws_on_single_read_and_is_absent_from_batch_read()
    {
        var provider = Provider(1, (1, Key1));
        var present  = UniquePath();
        var missing  = UniquePath();
        await provider.SetSecretAsync(present, "value", Ct);

        var error = await Assert.ThrowsAsync<SecretNotFoundException>(() => provider.GetSecretAsync(missing, Ct));
        Assert.Equal(missing, error.Path);

        var batch = await provider.GetSecretsAsync([present, missing], Ct);
        Assert.Equal(new Dictionary<SecretPath, string> { [present] = "value" }, batch);
    }

    [Fact]
    public async Task A_deleted_secret_is_gone()
    {
        var provider = Provider(1, (1, Key1));
        var path     = UniquePath();
        await provider.SetSecretAsync(path, "value", Ct);

        await provider.DeleteSecretAsync(path, Ct);

        await Assert.ThrowsAsync<SecretNotFoundException>(() => provider.GetSecretAsync(path, Ct));
    }

    [Fact]
    public async Task A_purge_deletes_every_secret_of_its_compartment_and_nothing_else()
    {
        var provider = Provider(1, (1, Key1));
        // Compartments no other test writes: the tests share one table.
        var target   = Compartment.Parse("p" + Guid.NewGuid().ToString("N"));
        var sibling  = Compartment.Parse(target.Value + "-2");
        var marker   = Guid.NewGuid().ToString("N");

        var purged = new[]
        {
            SecretPath.For<BillingModule>(target, marker, "a"),
            SecretPath.For<DesktopModule>(target, marker, "b"),
        };
        var kept = new[]
        {
            SecretPath.For<BillingModule>(sibling, marker),
            SecretPath.For<BillingModule>(Space.Shared, marker),
            SecretPath.ForAssembly<BillingModule>(marker),
        };
        foreach (var path in purged.Concat(kept))
            await provider.SetSecretAsync(path, "value", Ct);

        Assert.Equal(2, await provider.PurgeCompartmentAsync(target, Actor.Job("purge"), Ct));

        Assert.Empty(await provider.GetSecretsAsync(purged, Ct));
        Assert.Equal(kept.Length, (await provider.GetSecretsAsync(kept, Ct)).Count);
        Assert.Equal(0, await provider.PurgeCompartmentAsync(target, Actor.Job("purge"), Ct));
    }

    [Fact]
    public async Task After_a_reencryption_the_former_key_is_no_longer_needed()
    {
        var former = Provider(1, (1, Key1));
        await ScalarAsync("delete from vault.secrets");
        // More than one batch, so that the pages follow one another.
        var paths = Enumerable.Range(0, 450).Select(i => SecretPath.ForAssembly<BillingModule>("rotation", $"{i:000}")).ToArray();
        foreach (var path in paths)
            await former.SetSecretAsync(path, $"value of {path}", Ct);
        var written = await ScalarAsync("select max(updated_at) from vault.secrets");

        var rotated = Provider(2, (1, Key1), (2, Key2));
        Assert.Equal(new SecretsReencryptionResult(450, 0), await rotated.ReencryptAsync(Actor.Job("reencrypt"), cancellationToken: Ct));
        Assert.Equal(new SecretsReencryptionResult(0, 0), await rotated.ReencryptAsync(Actor.Job("reencrypt"), cancellationToken: Ct));

        var read = await Provider(2, (2, Key2)).GetSecretsAsync(paths, Ct);
        Assert.Equal(paths.ToDictionary(p => p, p => $"value of {p}"), read);
        Assert.Equal(written, await ScalarAsync("select max(updated_at) from vault.secrets"));
    }

    [Fact]
    public async Task A_secret_whose_key_is_lost_is_counted_and_does_not_hold_back_the_others()
    {
        var rotated = Provider(2, (1, Key1), (2, Key2));
        await ScalarAsync("delete from vault.secrets");
        var lost  = SecretPath.ForAssembly<BillingModule>("a-lost");
        var found = SecretPath.ForAssembly<BillingModule>("b-found");
        await Provider(1, (1, "a-key-nobody-has")).SetSecretAsync(lost, "lost", Ct);
        await Provider(1, (1, Key1)).SetSecretAsync(found, "found", Ct);

        Assert.Equal(new SecretsReencryptionResult(1, 1), await rotated.ReencryptAsync(Actor.Job("reencrypt"), cancellationToken: Ct));

        Assert.Equal("found", await Provider(2, (2, Key2)).GetSecretAsync(found, Ct));
        Assert.Equal("lost", await Provider(1, (1, "a-key-nobody-has")).GetSecretAsync(lost, Ct));
        await rotated.DeleteSecretAsync(lost, Ct);
    }

    [Fact]
    public async Task Bounded_calls_work_through_the_vault_past_a_secret_that_cannot_be_read()
    {
        var rotated = Provider(2, (1, Key1), (2, Key2));
        await ScalarAsync("delete from vault.secrets");
        await Provider(1, (1, "a-key-nobody-has")).SetSecretAsync(SecretPath.ForAssembly<BillingModule>("a-lost"), "lost", Ct);
        for (var i = 0; i < 5; i++)
            await Provider(1, (1, Key1)).SetSecretAsync(SecretPath.ForAssembly<BillingModule>($"b-{i}"), "value", Ct);

        Assert.Equal(new SecretsReencryptionResult(2, 4), await rotated.ReencryptAsync(Actor.Job("reencrypt"), 2, Ct));
        Assert.Equal(new SecretsReencryptionResult(2, 2), await rotated.ReencryptAsync(Actor.Job("reencrypt"), 2, Ct));
        Assert.Equal(new SecretsReencryptionResult(1, 1), await rotated.ReencryptAsync(Actor.Job("reencrypt"), 2, Ct));
        Assert.Equal(new SecretsReencryptionResult(0, 1), await rotated.ReencryptAsync(Actor.Job("reencrypt"), 2, Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => rotated.ReencryptAsync(Actor.Job("reencrypt"), 0, Ct));
        await ScalarAsync("delete from vault.secrets");
    }

    /// <summary>What <see cref="EncryptedSecretsProvider.ReencryptAsync"/> asks of an engine, called on its own: the race cannot be staged from outside.</summary>
    [Fact]
    public async Task A_secret_written_during_the_reencryption_is_not_overwritten()
    {
        var provider = Provider(1, (1, Key1));
        var path     = UniquePath();
        await provider.SetSecretAsync(path, "read by the reencryption", Ct);
        var read     = new EncryptedSecret(path.ToString(), 1, (byte[])(await ScalarAsync($"select secret_json from vault.secrets where path = '{path}'"))!);
        var replace  = typeof(EncryptedSecretsProvider).GetMethod("ReplaceAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await provider.SetSecretAsync(path, "written meanwhile", Ct);

        var replaced = await (Task<bool>)replace.Invoke(provider, [read, read with { Value = [1, 2, 3] }, Ct])!;

        Assert.False(replaced);
        Assert.Equal("written meanwhile", await provider.GetSecretAsync(path, Ct));
    }
}

[Collection(SqlServerCollection.Name)]
public sealed class SqlServerSecretsProviderTests(SqlServerFixture database) : DatabaseSecretsProviderTests(database);

[Collection(PostgreSqlCollection.Name)]
public sealed class PostgreSqlSecretsProviderTests(PostgreSqlFixture database) : DatabaseSecretsProviderTests(database)
{
    /// <summary>A secret as the versions before 5.1.0 wrote it: encrypted by pgcrypto, in the database.</summary>
    private async Task WriteWithPgcryptoAsync(SecretPath path, string value, int slot, string passphrase)
    {
        await ScalarAsync("create extension if not exists pgcrypto", asApplication: false);
        await ScalarAsync($"insert into vault.secrets (path, secret_json, key_slot) values ('{path}', pgp_sym_encrypt('{value}', '{passphrase}'), {slot})");
    }

    [Fact]
    public async Task A_vault_works_without_pgcrypto()
    {
        var provider = Provider(1, (1, Key1));
        await ScalarAsync("delete from vault.secrets");
        await ScalarAsync("drop extension if exists pgcrypto", asApplication: false);
        var path = UniquePath();

        await provider.SetSecretAsync(path, "value", Ct);

        Assert.Equal("value", await provider.GetSecretAsync(path, Ct));
        Assert.Equal(new SecretsReencryptionResult(0, 0), await provider.ReencryptAsync(Actor.Job("reencrypt"), cancellationToken: Ct));
    }

    [Fact]
    public async Task A_secret_written_by_pgcrypto_is_read_and_reencrypted_without_a_change_of_key()
    {
        var provider = Provider(1, (1, Key1), (2, Key2));
        await ScalarAsync("delete from vault.secrets");
        var first  = UniquePath();
        var second = UniquePath();
        var recent = UniquePath();
        await WriteWithPgcryptoAsync(first, "été 1", 1, Key1);
        await WriteWithPgcryptoAsync(second, "été 2", 2, Key2);
        await provider.SetSecretAsync(recent, "été 3", Ct);
        var expected = new Dictionary<SecretPath, string> { [first] = "été 1", [second] = "été 2", [recent] = "été 3" };

        Assert.Equal(expected, await provider.GetSecretsAsync([first, second, recent], Ct));
        Assert.Equal(new SecretsReencryptionResult(2, 0), await provider.ReencryptAsync(Actor.Job("reencrypt"), cancellationToken: Ct));

        await ScalarAsync("drop extension pgcrypto", asApplication: false);
        Assert.Equal(expected, await Provider(1, (1, Key1)).GetSecretsAsync([first, second, recent], Ct));
    }

    [Fact]
    public async Task A_secret_written_by_pgcrypto_under_another_key_fails_as_any_other()
    {
        var provider = Provider(1, (1, "not-the-key"));
        var path = UniquePath();
        await WriteWithPgcryptoAsync(path, "value", 1, Key1);

        await Assert.ThrowsAnyAsync<CryptographicException>(() => provider.GetSecretAsync(path, Ct));
        await provider.DeleteSecretAsync(path, Ct);
    }

    [Fact]
    public void No_key_for_the_active_slot_fails_at_construction()
    {
        var options = new DatabaseSecretsOptions { ConnectionString = "Host=db", ActiveKeySlot = 2, Keys = { [1] = Key1 } };

        var error = Assert.Throws<OptionsValidationException>(
            () => new DatabaseSecretsProvider(Options.Create(options), NullLogger<DatabaseSecretsProvider>.Instance));

        Assert.Contains("Keys:2", error.Message);
    }
}
