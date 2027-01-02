# Stellaegis.Secrets

Stellaegis.Secrets is a small .NET library for reading and writing application secrets —
connection strings, API keys, client secrets — through one interface, whatever vault holds them.
Your code depends on `ISecretsProvider`. An adapter connects that interface to a concrete store:
your configuration, an encrypted table in PostgreSQL or SQL Server, Scaleway Secret Manager, or a
remote host reached over HTTP.

The library targets .NET 10 and is released under the MIT license.

## Packages

The library is split so that you only take the dependencies of the stores you use.

| Package | Contents | Depends on |
| --- | --- | --- |
| `Stellaegis.Secrets` | The interfaces, `SecretPath`, the module `SecretsModule`, and two providers for development: in memory and from configuration | `Stellaegis.Primitives`, `Stellaegis.Primitives.Hosting` |
| `Stellaegis.Secrets.PostgreSQL` | A self-hosted vault: secrets encrypted in a PostgreSQL table | `Stellaegis.Primitives.Data`, Npgsql |
| `Stellaegis.Secrets.SqlServer` | The same vault in a SQL Server table | `Stellaegis.Primitives.Data`, Microsoft.Data.SqlClient |
| `Stellaegis.Secrets.Scaleway` | A read-only provider for Scaleway Secret Manager | `Microsoft.Extensions.Http` |
| `Stellaegis.Secrets.AspNetCore` | The routes of the module, which expose a provider over HTTP | `Stellaegis.Primitives.AspNetCore` |
| `Stellaegis.Secrets.Client` | A provider that calls those routes from another process | `Microsoft.Extensions.Http` |

The six packages share one version. They started at the major version of
[Stellaegis.Primitives](https://github.com/Stellaegis/Stellaegis.Primitives), 5; 5.1.0 runs on
Primitives 6.0.0.

## Identifying a secret: `SecretPath`

A secret is identified by a `SecretPath`. A path has a fixed shape: the space the secret belongs to,
then the module that gives the secret its meaning, then one or more names that this module chooses.

```text
{space}.{module}.{name}…      e.g.  acme.billing.smtp.password
```

You build a path from a space and a module type:

```csharp
public sealed class BillingModule : IStellaegisModule
{
    public static string Name => "billing";
}

var acme     = Compartment.Parse("acme");
var password = SecretPath.For<BillingModule>(acme, "smtp", "password");   // acme.billing.smtp.password
var fallback = SecretPath.For<BillingModule>(Space.Shared, "smtp");       // _shared.billing.smtp
var apiKey   = SecretPath.ForAssembly<BillingModule>("api-key");          // _assembly.billing.api-key
var same     = SecretPath.Parse("acme.billing.smtp.password");
```

`Compartment`, `Space` and `IStellaegisModule` come from
[Stellaegis.Primitives](https://github.com/Stellaegis/Stellaegis.Primitives), which this package
depends on.

### The space

The first segment says where the secret belongs. It takes one of three forms.

- **A compartment**, such as `acme`. A compartment is the boundary your application isolates its data
  by: a customer, an organization, a tenant. A secret of `acme` serves only `acme`'s data, for
  instance the connection string of its database or the credentials of its mail server.
- **`_shared`**, the shared space. Its secrets serve every compartment, for instance a default mail
  server.
- **`_assembly`**, for a secret of the application itself, which belongs to no space: the connection
  string of the database your application runs on, or the API key of a service it calls. The word
  refers to the application as assembled from its modules and adapters, not to a .NET assembly.

A compartment name never starts with `_`, so no compartment can reach the shared space or the
application's own secrets. An application without compartments only builds paths with
`ForAssembly`, and never handles a space.

Every secret of a compartment lies under one prefix, `acme.`, which `SecretPath.TextPrefixOf` gives.
A vault can therefore find every secret of a compartment, and remove them all when the compartment
goes away.

### The module

The second segment is the name of the module that writes and reads the secret: only that module
knows what the secret means. A module is a type implementing `IStellaegisModule`, whose name is 3 to
63 lowercase letters and digits, starting with a letter. Passing the type rather than a string
writes the name in one place. Your application keeps its own secrets under a module that it declares
for itself in the same way.

Each module writes under its own name, so two modules with distinct names never write over each
other's secrets.

### The names

The segments after the module belong to it. There is at least one. Each is non-empty and uses only
letters, digits, `_` and `-`. No segment ever contains a dot, so the text form — produced by
`ToString()` and read by `Parse` — cannot be ambiguous. That text form is convenient in
configuration files and logs. `Parse` refuses a text whose first segment is not a space or whose
second is not a module name.

### Why a fixed shape

A fixed shape costs freedom: you cannot organise paths your own way, and each path names a module
type. In return, the library knows where the space of every secret is. With paths shaped freely, each
part of an application would place the compartment where it sees fit, and a secret written under
another convention would escape the removal of its compartment without any error.

### Native names: `ISecretNameFormat`

Vaults name their secrets in different ways. HashiCorp Vault and Scaleway organise them in folders
separated by `/`. Azure Key Vault and Google Secret Manager use flat names with a restricted set of
characters. A path made of segments lets each adapter build the name its vault expects, so your code
never handles a separator.

Each adapter translates a path into its vault's native name through an `ISecretNameFormat`. The
format is public, so that you can find a secret in the vault's console from its path, or move
secrets from one vault to another.

| Provider | Native name of `acme.billing.smtp.password` |
| --- | --- |
| Configuration, PostgreSQL, SQL Server | `acme.billing.smtp.password` |
| Scaleway | the secret `password` in the folder `/acme/billing/smtp` |

In a vault with folders, each compartment is a top-level folder.

`Join` turns a path into a native name, and `Split` turns a native name back into a path.
`Split(Join(path))` always returns the original path. A format that cannot represent a path refuses
it with an error, rather than give two different paths the same name.

To migrate between two vaults, read the native names from the first one, convert each of them with
the first format's `Split`, then write the secrets to the second vault, which applies its own format.

Flat vaults restrict the characters of a name. Azure Key Vault, for instance, accepts only letters,
digits and `-`. A format joining segments with `-` could represent neither a compartment whose name
contains `-` nor the segments `_shared` and `_assembly`. An adapter for such a vault would have to
escape these characters, and the library provides no such adapter today.

## The module

Secrets is a module of the Stellaegis family, `SecretsModule`, named `secrets`. Every registration —
`AddDatabaseSecretsProvider`, `AddSqlServerSecretsProvider`, `AddScalewaySecretsProvider`,
`AddStellaegisHttpVaultClient`, or `AddStellaegisSecrets()` on its own for the in-memory and configuration providers — declares it to the
application once, and the application's startup reads the declaration against its frame:

- the module serves an application **with or without compartments**: a vault of one application keeps
  its secrets under `_assembly`, a vault of a platform keeps one prefix per compartment;
- it **accepts the shared space**, whose secrets lie under `_shared`;
- it performs five operations, `secrets.read`, `secrets.write`, `secrets.delete`, `secrets.purge` and
  `secrets.reencrypt`, which its routes carry and an application grants;
- it declares `owner_isolation` as a compatibility: no secret belongs to an actor, so an application
  that isolates data by owner changes nothing for the vault.

A secret that does not exist is a `SecretNotFoundException`, a `UserFacingException` of Primitives
with the code `Secret.NotFound`, from every provider and from the client alike. The code lets a caller
recognize it, in process or across the wire, without reading the message.

## Choosing a provider

**In memory** (`InMemorySecretsProvider`). Secrets live in a dictionary that you fill with
`AddSecret`. It suits tests and local development. Nothing persists, and the provider logs a warning
at creation so that it is not used in production by mistake.

**Configuration** (`ConfigurationSecretsProvider`). Secrets are keys of one configuration section,
`Stellaegis:Secrets:Configuration` by default. Combined with .NET User Secrets or environment
variables, it keeps secrets out of source control without running a vault. The secrets are as safe
as the configuration source that holds them, and the provider is read-only.

```json
{
  "Stellaegis": {
    "Secrets": {
      "Configuration": {
        "acme.billing.database": "Host=localhost;Database=acme;..."
      }
    }
  }
}
```

**PostgreSQL** and **SQL Server** (`DatabaseSecretsProvider`, one per package). A self-hosted vault: each
secret is encrypted by the application and stored in the table `vault.secrets`. The provider reads and
writes. You operate the database, and you keep the keys outside it. See § *The database vault*.

**Scaleway** (`ScalewaySecretsProvider`). Reads from Scaleway Secret Manager, a managed vault. The
provider is read-only: secrets are created with Scaleway's tools. Register it with
`AddScalewaySecretsProvider(builder.Configuration)`; it reads `ProjectId`, `ApiToken` and `Region`
from the section `Stellaegis:Secrets:Scaleway`.

**Remote** (`Stellaegis.Secrets.Client` and `Stellaegis.Secrets.AspNetCore`). One process hosts a
provider and exposes it over HTTP; other processes use it through the client, which implements the
same interface. Your code does not change between the in-process and the remote setups — only the
registration at startup does. The cost is one network call per read, and a host to secure.

### Where the keys live

A provider running in your application's process holds what opens the vault. For a database
vault, that is the connection string to the table and the keys, which are in the configuration of the
host — its environment, or a store of its own — and never in the database. Any code that runs with
these settings can read every secret of every compartment, with or without this library. The library cannot prevent it. What protects the vault is where these
settings live.

A vault exposed over HTTP keeps them on its own host. Your applications then hold only the credential
they call the vault with, which you can revoke and trace caller by caller, and the host can be
reachable from your own services only. In return, the routes are authorized by operation today: a
caller allowed to read reads every secret, whatever its space or module. Authorizing each call by the
space and the module of the path it asks for is not available yet.

## The database vault

The vault in a database is one table, `vault.secrets`, on PostgreSQL or on SQL Server. The two adapters take the same
settings under the same names and behave alike; only the registration and the connection string differ. Everything below
holds for both.

Each adapter declares the vault's database to Primitives, as its `SecretsDatabase.Value`: the schema `vault`, and its
script embedded in the package. The database is **installed** by `DatabaseLifecycle.InstallAsync` of
`Stellaegis.Primitives.Data`, from an installer or the provisioner of your application, under a role that owns the
schema — it creates the schema, applies the script, records it, and grants the application's role what it needs, never a
DDL right. The application connects under that ordinary role, and **verifies** the vault at every startup with the other
databases it declares:

```csharp
// The installer, under a role that may create the schema.
await DatabaseLifecycle.InstallAsync([SecretsDatabase.Value], frame, OpenAsAdminAsync, "myapp_app");

// The application, at startup, under its own role.
builder.Services.AddDatabaseSecretsProvider(builder.Configuration);    // PostgreSQL
builder.Services.AddSqlServerSecretsProvider(builder.Configuration);   // or SQL Server
builder.Services.AddStellaegisDatabaseVerification();
```

The registration declares the database beside the provider, and the verification opens the vault with the provider's
connection string. [`docs/sql/reset-vault.sql`](https://github.com/Stellaegis/Stellaegis.Secrets/blob/main/docs/sql/reset-vault.sql)
deletes every secret, for development only.

```json
{
  "Stellaegis": {
    "Secrets": {
      "ConnectionString": "Host=localhost;Database=vault;...",
      "ActiveKeySlot": 1,
      "Keys": { "1": "set from an environment variable, never committed" }
    }
  }
}
```

The options are read from the section `Stellaegis:Secrets`; pass `sectionName` to read another one.
To set an option from code instead — a connection string kept elsewhere, for instance — follow the
registration with `services.PostConfigure<DatabaseSecretsOptions>(o => ...)`. The Scaleway provider
and the HTTP client follow the same pattern.

The options are checked when the host starts. A missing connection string, an active slot other than
1 or 2, or no key for the active slot stops the start with an `OptionsValidationException`
that names the setting. The Scaleway provider checks `ProjectId` and `ApiToken` the same way. An
application without a .NET host, such as a desktop application, gets the same exception the first
time it resolves the provider.

### How a secret is encrypted

The application encrypts, and the database stores bytes: neither a key nor a secret in clear is ever sent to the server,
where a log of its queries would keep it. Each value is encrypted with AES-256-GCM under a key derived from the
configured one, and bound to its path: a value altered, or copied onto the row of another secret, does not open.

**Generate the keys**, 32 random bytes each, and never choose them as you would a password: whoever reads the table can
try guesses at will, and the derivation does not slow them down. A provider whose active key has fewer than 32
characters logs a warning.

```sh
openssl rand -base64 32
```

**Back the keys up apart from the database.** A backup of the table without its keys is worth nothing to a thief, and
nothing to you either.

### Changing the key

The provider holds two keys, in slots 1 and 2 — the `KeySlots` of Primitives, bound from
`ActiveKeySlot`, `Keys:1` and `Keys:2`. New writes are encrypted with the active slot's key,
and each row records the slot it was encrypted with. Reads use whichever slot the row names. To change the key:

1. Put the new key in the inactive slot, **on every host** that opens the vault.
2. Make that slot active, on every host. Secrets written from then on use the new key, and the others still read.
3. Encrypt the existing secrets again, with `ISecretsReencryption.ReencryptAsync`, until it answers that none remain.
4. Remove the former key.

```csharp
var result = await reencryption.ReencryptAsync(Actor.Job("reencrypt"));
// result.Reencrypted: what this call did; result.Remaining: at zero, the former key can go.
```

The first two steps are apart so that no host meets a secret written under a key it does not have yet. The third runs
beside the reads and the writes of every host: a secret written meanwhile is never overwritten, and an interrupted call
is completed by the next one. A secret whose key is lost is logged by name and left as it is; it stays in `Remaining`
until you write it again or delete it.

There are two slots: a change of key is finished, `Remaining` at zero, before the next one begins. Putting a new key in a
slot some secrets still use loses them.

A call without a limit does the whole vault: about half a millisecond a secret was measured, on either engine. For a
large vault, a background job passes a limit, `ReencryptAsync(actor, limit: 1000)`, and calls again until
`Reencrypted` is less than it.

The registration of the provider registers `ISecretsReencryption`, which only the code in charge of administration
takes, as it does the purge. Over HTTP, it is the route `POST secrets/reencrypt`, with an optional `?limit=`, of `MapSecretsAdminEndpoints`, and the
client implements it.

### Secrets encrypted by pgcrypto

Before 5.1.0, the PostgreSQL adapter had the server encrypt, with the extension pgcrypto. A vault written then keeps
working under the same keys: its secrets are read by pgcrypto until they are written again, the key
sent to the server for each of them. `ReencryptAsync` brings them all to the present form, with or without a change of
key. Once it answers that none remain, no key reaches the server and nothing uses the extension any more.

### Purging a compartment

When a compartment goes away — a customer leaves, for instance — its secrets go with it.
`ISecretsPurge.PurgeCompartmentAsync(compartment, actor)` deletes every secret under the
compartment's prefix, whatever module wrote it, and answers how many it deleted. The shared space and
the application's own secrets stay. A replayed purge completes an interrupted one, and answers `0`
once nothing is left. The purge publishes no event: it logs its actor when it starts and when it
ends.

```csharp
var purged = await purge.PurgeCompartmentAsync(Compartment.Parse("acme"), Actor.Parse("job:purge"));
```

The registration of a database vault registers `ISecretsPurge` next to the other interfaces, and
`InMemorySecretsProvider` implements it too. The purge has an interface of its own, apart from
`IMutableSecretsProvider`. Every module writes its secrets through `IMutableSecretsProvider`, while
only the code in charge of administration takes `ISecretsPurge`: a module that keeps its own secrets
cannot erase those of the others.

Over HTTP, the purge is an administration route of the module, mapped apart from the others by
`MapSecretsAdminEndpoints`, and the client implements `ISecretsPurge` against it. The actor recorded
is the one the host authenticated, read from its request context: the actor the client passes is
not sent.

## Exposing a vault over HTTP

The routes of the module return secret values in clear, so the host always declares who may call
them: the startup check of `Stellaegis.Primitives.AspNetCore` refuses a route left without
authorization. Require a policy on the group, or one per operation, or open the routes deliberately
with `AllowAnonymous()` on a host that only a trusted network can reach.

The routes act **on** spaces — the path of a secret is their object — so the host declares a frame
with compartments and a request context, from which the routes read the actor:

```csharp
builder.Services.AddStellaegisFrame(ApplicationFrame.ManyCompartments().WithSharedSpace());
builder.Services.AddStellaegisRequestContext(c => c.CompartmentFromRoute("org"));
builder.Services.AddDatabaseSecretsProvider(builder.Configuration);
builder.Services.AddAuthentication(/* your scheme */);
builder.Services.AddAuthorization(o =>
{
    o.AddPolicy("vault", p => p.RequireAuthenticatedUser());
    o.AddPolicy("vault-admin", p => p.RequireRole("platform-admin"));
});

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapGroup("/api/vault").MapSecretsEndpoints().RequireAuthorization("vault");
app.MapGroup("/api/vault").MapSecretsAdminEndpoints().RequireAuthorization("vault-admin");
```

| Route | Operation | Answer |
| --- | --- | --- |
| `POST secrets/read` | `secrets.read` | the value, as text; `404` with the code `Secret.NotFound` |
| `POST secrets/get` | `secrets.read` | the values found, by path; a missing secret is absent |
| `POST secrets/set` | `secrets.write` | `204`; `501` when the provider is read-only |
| `POST secrets/delete` | `secrets.delete` | `204`; `501` when the provider is read-only |
| `DELETE secrets/compartments/{compartment}` | `secrets.purge` | the number of secrets deleted; `501` without `ISecretsPurge` |
| `POST secrets/reencrypt` | `secrets.reencrypt` | `{ reencrypted, remaining }`; `501` without `ISecretsReencryption` |

A request whose path is missing or malformed answers `400` with the code `SecretPath.Invalid`. The
routes carry no name, so you can map them more than once in one host.

Everything else about the host is yours to configure: the authentication scheme, CORS, rate
limiting, forwarded headers, health checks. The library makes no assumption about how your services
authenticate one another.

On the calling side, register the client and attach the authentication your host expects as a
`DelegatingHandler`. The client implements the four interfaces, reconstructs `SecretNotFoundException`
from the error the host answers, and checks the path before sending it, as the host does:

```csharp
builder.Services.AddStellaegisHttpVaultClient(builder.Configuration)
    .AddHttpMessageHandler<MyTokenHandler>();
```

```json
{
  "Stellaegis": {
    "Secrets": {
      "Client": { "BaseUrl": "https://vault.example.com/api/vault/", "Timeout": "00:00:10" }
    }
  }
}
```

The client's options are the `StellaegisClientOptions` of Primitives: `BaseUrl`, required and
validated at host start, and `Timeout`, ten seconds by default. The purge is called under the same
base URL as the other routes, so a host that serves one client maps `MapSecretsAdminEndpoints` under
the same prefix as `MapSecretsEndpoints`.

## Being notified of changes

The providers publish no events. To react when a secret changes — for instance to evict a cached
connection string — decorate `IMutableSecretsProvider`: forward each call to the inner provider,
then publish on the transport you already use.

## Building and testing

```sh
dotnet test --solution Stellaegis.Secrets.slnx
```

The PostgreSQL tests need a server. By default they connect to `127.0.0.1` as `postgres`, and create
a database named `stellaegis_secrets_tests` if it does not exist. Set
`STELLAEGIS_SECRETS_TEST_POSTGRES` to another connection string to change that. The SQL Server tests run
when `STELLAEGIS_TEST_SQLSERVER` names a server, under a login that may create databases: they create
`stellaegis_secrets_tests` there, and drop it. The tests install the
vault as an application does, with `DatabaseLifecycle.InstallAsync` under that connection, then run
under an ordinary role they create, `stellaegis_secrets_app`. When a server does not answer, its tests are
skipped and the others still run.

## Security

Report a vulnerability in private, as [the security policy](https://github.com/Stellaegis/Stellaegis.Secrets/security/policy) says,
and not in a public issue.

## License

MIT — see [LICENSE](https://github.com/Stellaegis/Stellaegis.Secrets/blob/main/LICENSE). The packages depend on third-party components listed in
[THIRD-PARTY-NOTICES.md](https://github.com/Stellaegis/Stellaegis.Secrets/blob/main/THIRD-PARTY-NOTICES.md).
