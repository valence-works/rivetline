# Rivetline Studio Cloud Preview

Choose **Create an account** to sign up with email and password or GitHub through Rivetline’s hosted sign-in page. Create a workspace to start from the stock CShells host, or import an existing Studio backup from **Backups**.

For your first workspace, Studio suggests a name such as **Sipke’s workspace** from your sign-in profile, or **My workspace** if no suitable name is available. You can edit it before selecting **Create workspace**. Invited members can see the name.

A workspace owns its recipes, base image pins, package sources, build history, and artifacts. Use the **Workspaces** menu to switch between them. Workspace owners can create a single-use invitation link. An invitation expires after 24 hours and grants the member access to that workspace after sign-in.

Studio Cloud Preview builds Linux AMD64 images. It supports the bundled Hello package, uploaded archives, and approved HTTPS package sources and base images. You can import the configuration of a local folder source, then upload its packages to use them on the hosted service. Backups can include private package files and approved dependency reviews. Reconnect private feeds after import. Build-time feed credentials and deployment-time Nuplane credentials are separate.

Run a recipe from Studio and download its verified OCI archive, lock, receipt, or CI replay bundle. See [Rivetline Studio](studio.md) for the recipe and build workflow.

## Preview limits

Hosted Studio loads the Entitlements feature at startup. If its policy is missing, the cloud host cannot start.

- Each account can own up to five workspaces. Joining someone else's workspace uses no ownership slot.
- Each workspace can have one queued or running build at a time and start up to three builds in a rolling 24-hour window. Failed and archived builds still count during that window.
- Each workspace catalog ZIP can occupy up to 2 GiB. Downloadable build artifacts are stored separately.

Studio checks ownership while holding the account lock and checks build capacity while holding the workspace lock. It checks the catalog size before uploading a replacement. The [local hosting modes](studio.md#hosting-modes) omit Entitlements.

## Azure layout

The public app runs in Azure Container Apps. PostgreSQL stores accounts, workspace memberships, invitations, and durable build records. The app uses the OIDC issuer and subject to identify a person, so accounts with the same email address remain separate. Azure Blob Storage stores the workspace catalog and build artifacts. Key Vault stores private feed credentials and protects the web session key ring.

The app prepares an immutable build input archive. It identifies the build in a PostgreSQL record and publishes that identifier to Service Bus. The dispatcher submits the job to Azure Batch. Batch creates a temporary pool with one VM for that job. Every job receives short-lived URLs scoped to its exact blobs. The Ubuntu HPC VM runs a host task that loads the private worker archive into Docker and starts the bundled Rivetline SDK without the Studio app’s identity. Leave Batch container mode off for this pool. Enabling it requires a container image in the task definition and prevents the host launcher from running. The build downloads become available after the worker produces and verifies the distribution receipt.

## Deploy

Use the [Azure templates](../deploy/azure). Use the same Azure environment origin in the Auth0 application’s allowed callback URLs and the Studio deployment. Its callback is `/signin-oidc`. Enable self-service signup on the database connection and enable the GitHub social connection for this application. The hosted login page can expose additional connections without changing the Studio identity or membership model.

Set the web application secret in Key Vault under `studio-oidc`. Publish the hosted container image to the instance’s private registry, pin its digest in the deployment, and provide the per-job Docker worker image archive in the private artifact container. The worker archive uses the local image name `rivetline-cloud-task:worker`.

Deploy `storage.bicep` and `platform.bicep` in the dedicated resource group. If PostgreSQL has no local capacity, set `postgresLocation` to an available EU region. The template supplies private DNS and VNet peering. Pass `databasePassword` through a secure parameter. Copy the platform output values into the `app.bicep` deployment parameters. Provide the Auth0 issuer, client ID, exact web image digest, and the blob name of the matching worker image archive. The platform template stores the database connection in Key Vault and assigns permissions to the application managed identity.
