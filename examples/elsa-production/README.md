# Bake your own Elsa server for production

A repository to copy: a recipe on the published [Elsa Foundation image](https://hub.docker.com/r/elsaworkflows/elsa-foundation-host), and an Azure pipeline that bakes, publishes and migrates it. The server runs on PostgreSQL, in a cluster, with background jobs on every host. It needs an Elsa version whose image contains `/app/package-versions.json`; `update-elsa.cs` fails on an older one.

| File | What you edit |
| --- | --- |
| `recipe.json` | The packages in the image. `update-elsa.cs` writes the versions. |
| `context/shells.json` | The features that are on, and every setting that isn't a secret. |
| `NuGet.config` | The feeds. |
| `azure-pipelines.yml` | The variables at the top, and your deployment at the end. |

## First build

You need the .NET 10 SDK and Docker with Buildx.

```bash
dotnet tool restore
dotnet run update-elsa.cs -- 4.0.0-preview.N
rm -rf recipe.lock.json out
dotnet tool run rivetline -- prepare --recipe recipe.json --lock recipe.lock.json --output out
```

Commit `recipe.json` and `recipe.lock.json`, set up the [database accounts](#database-accounts), then create the pipeline, whose first run migrates the database. It bakes exactly what the lock names, so every later change of the recipe or of `context` needs the last two commands again.

## Add your own activities

1. Add your feed to `NuGet.config`, with a `packageSource` pattern for your package IDs. A private feed also needs `NuGetAuthenticate@1` before the bake step.
2. Add your package with its version to `packages` in `recipe.json`.
3. Add its feature to `Features` in `context/shells.json`.
4. Make a new lock with the last two commands of [First build](#first-build), and commit it.

## Move to another Elsa version

Run the last three commands of [First build](#first-build) with that version, and commit both files. The script names the packages that the new version no longer has. Read that version's release notes for renamed features and settings, and for whether it needs a new database.

A fix of your preview is a version like any other: `4.0.0-preview.4001.1` fixes `4.0.0-preview.4001` and keeps its database. The script writes exact versions, the fixed ones included. Elsa packages that the recipe doesn't name get the version that belongs to the image too.

The pipeline applies new migrations before you deploy. Replace the hosts one at a time.

## Database accounts

The hosts don't create or change tables, so give them an account of their own without that right. The pipeline's `ELSA_EF_CONNECTION` uses the account that owns the database. Create both accounts and the database, then run this once with the owner's account, before the first migration. `elsa_app` is the hosts' account:

```sql
CREATE SCHEMA "Identity";
GRANT USAGE ON SCHEMA public, "Identity" TO elsa_app;
ALTER DEFAULT PRIVILEGES IN SCHEMA public, "Identity" GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO elsa_app;
ALTER DEFAULT PRIVILEGES IN SCHEMA public, "Identity" GRANT USAGE, SELECT ON SEQUENCES TO elsa_app;
```

A database made with PostgreSQL 14 or older lets every account create tables in `public`. There, a superuser also runs `REVOKE CREATE ON SCHEMA public FROM PUBLIC;` and gives the owner's account that right.

## Run it

Give every host the same values, from your secret store:

| Environment variable | Value |
| --- | --- |
| `ConnectionStrings__Elsa` | The PostgreSQL connection string of the hosts' account |
| `CShells__Shells__default__Features__FoundationIdentityOpenIddict__Issuer` | The public address of the server, ending in `/` |
| `CShells__Shells__default__Features__FoundationIdentityOpenIddict__SigningKey` | An RSA key: `openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 \| openssl pkcs8 -topk8 -nocrypt -outform DER \| openssl base64 -A` |
| `CShells__Shells__default__Features__FoundationIdentityAspNetCoreIdentityEntityFrameworkCore__SeedAdminPassword` | The password of the first administrator, `admin` |
| `CShells__Shells__default__Features__WorkflowsRuntimeArtifactsEntityFrameworkCorePersistence__RecoveryContinuationSigningKey` | `openssl rand -hex 32` |
| `CShells__Shells__default__Features__Secrets__EncryptionKey` | `openssl rand -hex 32` |
| `Elsa__ModuleManagement__ApiKey` | `openssl rand -hex 32` |

Give each host its own `Elsa__Cluster__Membership__HostId`, such as the pod name. The server listens on port 8080, and `/health/ready` answers 200 once it can take work.

A host that doesn't start because Nuplane refused a package logs only the package's name. The reason is in the stopped container: `docker cp <container>:/app/.nuplane/store-state.json .`, under `lastFailureById`.

The data protection keys are in the database unencrypted until you set a certificate with `Elsa__DataProtection__Certificate__Path` and `…__Password`.

If the build agent can't reach the database, run the command from `migrate.sh` as a job beside the server. It only needs the image and `ELSA_EF_CONNECTION`.
