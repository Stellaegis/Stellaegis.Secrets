-- ============================================================================
-- Stellaegis.Secrets — the vault schema on SQL Server, script 0001
-- ============================================================================
-- Applied by the installation of the application (DatabaseLifecycle.InstallAsync of
-- Stellaegis.Primitives.Data), under a login that owns the schema; the schema is created by the
-- installation before this script. The application connects as a member of the database role the
-- installation grants its data rights.
--
-- The same table as the PostgreSQL script of Stellaegis.Secrets.PostgreSQL, the same names.
-- What differs, and why:
--   * the path carries a binary collation. A database of SQL Server is usually case-insensitive:
--     without it, two paths differing only by case would be one secret;
--   * the path is bounded at 450 characters, the 900 bytes a clustered key can hold.
--
-- The values are encrypted by the application, under keys that come from its configuration
-- (Stellaegis:Secrets:Keys:{1|2} by default): neither a key nor a value in clear reaches the server.
--
-- No row-level security: a secret carries its space in its path, under one prefix per compartment,
-- and the vault is reached by the application's own code, never in a space of a request.
-- ============================================================================

-- path:        the text form of a SecretPath, {space}.{module}.{name}... joined by '.'
--              (e.g. acme.billing.smtp.password). The names after the module belong to it.
-- secret_json: the encrypted secret, any text — often a JSON document.
-- key_slot:    the slot of the key that encrypted the row, 1 or 2.

create table vault.secrets (
  path        nvarchar(450) collate Latin1_General_100_BIN2 not null,
  secret_json varbinary(max)    not null,
  key_slot    smallint          not null,
  created_at  datetimeoffset(3) not null constraint df_vault_secrets_created_at default sysdatetimeoffset(),
  updated_at  datetimeoffset(3) not null constraint df_vault_secrets_updated_at default sysdatetimeoffset(),

  constraint pk_vault_secrets          primary key clustered (path),
  constraint ck_vault_secrets_key_slot check (key_slot in (1, 2))
);
