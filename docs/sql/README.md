# The vault's SQL

The schema of the vault is no longer a script to run by hand: `Stellaegis.Secrets.PostgreSQL` and
`Stellaegis.Secrets.SqlServer` each embed theirs, `0001_initial.sql`, and declare it to Primitives as
`SecretsDatabase.Value`. It is applied by the
installation of the application, `DatabaseLifecycle.InstallAsync` of `Stellaegis.Primitives.Data`, under a role
that owns the schema, and verified by the application at every startup under its own role. The README of the
repository, § *The database vault*, says how.

The comments of the PostgreSQL script still speak of pgcrypto, which encrypted the secrets before 5.1.0: a script that
was applied is never edited.

`reset-vault.sql` deletes every secret, on either engine, for development only.
