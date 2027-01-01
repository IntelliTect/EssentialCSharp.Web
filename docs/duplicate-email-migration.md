# Runbook: duplicate accounts and the `MakeNormalizedEmailUnique` migration

The `MakeNormalizedEmailUnique` migration makes `EmailIndex` on `AspNetUsers.NormalizedEmail` a unique index, so two accounts can never share an email address. (Concurrent registrations used to be able to create two; after that, sign-in, registration and password reset for that address failed with a 500.)

If the database already holds duplicates, the migration stops before changing anything, with:

> AspNetUsers has more than one account for the same NormalizedEmail. Resolve the duplicates before applying MakeNormalizedEmailUnique.

The deploy's migration job then fails, and **every later deploy is blocked** until the duplicates are resolved.

## 1. Check whether the migration has been applied

```sql
SELECT [MigrationId] FROM [__EFMigrationsHistory] WHERE [MigrationId] LIKE '%_MakeNormalizedEmailUnique';
```

A row means it's applied and there is nothing to do.

## 2. Find the duplicates

```sql
SELECT [NormalizedEmail], COUNT(*) AS [Accounts], STRING_AGG([Id], ', ') AS [UserIds]
FROM [AspNetUsers]
WHERE [NormalizedEmail] IS NOT NULL
GROUP BY [NormalizedEmail]
HAVING COUNT(*) > 1;
```

For each address, look at what each account has:

```sql
SELECT u.[Id], u.[UserName], u.[EmailConfirmed],
       CASE WHEN u.[PasswordHash] IS NOT NULL THEN 1 ELSE 0 END AS [HasPassword],
       (SELECT COUNT(*) FROM [AspNetUserLogins] l WHERE l.[UserId] = u.[Id]) AS [ExternalLogins],
       (SELECT COUNT(*) FROM [McpApiTokens] t WHERE t.[UserId] = u.[Id] AND t.[RevokedAt] IS NULL) AS [ActiveMcpTokens],
       u.[ReferralCount]
FROM [AspNetUsers] u
WHERE u.[NormalizedEmail] = @NormalizedEmail;
```

## 3. Decide which account to keep

Keep one account per address, in this order of preference:

1. The only one with `EmailConfirmed = 1`. An unconfirmed duplicate can't sign in, and was most likely created by the race (or by someone who doesn't own the address).
2. If several are confirmed, the one with external logins, active MCP tokens or a higher referral count: that is the one the person uses.
3. Otherwise, the oldest one.

If the person may be using more than one, contact them through the address before deleting anything.

## 4. Remove the others

Delete the extra accounts. Logins, claims, tokens and MCP tokens are removed with them (cascading foreign keys):

```sql
BEGIN TRANSACTION;
DELETE FROM [AspNetUsers] WHERE [Id] IN (@IdToRemove1, @IdToRemove2);
-- Re-run the query from step 2; it must return no rows.
COMMIT;
```

Move anything worth keeping (for example a referral count) to the surviving account first.

## 5. Re-run the deploy

Re-run the failed workflow run (or push again). The migration applies once step 2 returns no rows.
