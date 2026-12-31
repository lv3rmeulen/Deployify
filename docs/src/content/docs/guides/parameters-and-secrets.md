---
title: "Parameters and secrets"
description: "How Aspire parameters are resolved and where secret values go on each target."
---

Aspire `parameter.v0` resources (`builder.AddParameter(...)`, generated database passwords, …) are
resolved for every target. Values are looked up in this order:

1. `parameters` in the environment's config — use `"env:NAME"` for anything secret
2. A `Parameters__<name>` environment variable (Aspire's convention; a `-` in the name may be written as `_`)
3. The manifest's `default.value`
4. A generated value for inputs with `default.generate`, saved in `deployify-parameters.json` next to
   the state file so every deploy reuses the same password

When none of these has a value for a parameter that a deployed service uses, directly or through a
connection string, `plan` reports an error and exits 1, `generate` writes nothing and exits 1, and
`apply`, `ci` and `aspire deploy` stop before changing anything.

```json
"environments": {
  "prod": {
    "parameters": {
      "api-key": "env:API_KEY",
      "region": "westeurope"
    }
  }
}
```

`deployify-parameters.json` holds generated secrets in plain text — add it to `.gitignore`.

Env vars whose value contains a **secret** parameter never go into plain-text artifacts. Each target
stores them its own way:

| Target | Where secret values go |
|---|---|
| Compose | The service's `.env` file (`generateEnvFile`), or `${Parameters__name}` in `compose.yml` with the values in a `.env` next to it |
| Kubernetes | A `<service>-secrets` Secret, loaded with `envFrom.secretRef` |
| AzureContainerApps | `configuration.secrets`, referenced with `secretRef` |
| digitalocean (plugin) | `SECRET` environment variables in the app spec, which App Platform encrypts; the spec file Deployify writes masks them |
| AwsEcs | SSM Parameter Store SecureStrings under `secretsPrefix` (default `/deployify/<cluster>`), written by `apply` and referenced from the task definition's `secrets`. The execution role needs `ssm:GetParameters` |
| Nomad / NomadConsul | Nomad Variables at `nomad/jobs/<job>`, written by `apply` and read by the job's template (Nomad 1.4+). Each set of values is a revision (`r<n>__<KEY>`) that only the job version deployed with it reads, so new secrets roll out with the job instead of restarting the running allocations |

`explain` masks secret values.

To pass a literal `{name.property}` through without resolving it, double the braces: `{{name.property}}`.

## Credentials Deployify uses

Tokens and passwords Deployify itself needs (a Nomad or Consul ACL token, a registry password, the
dashboard's browser token) are read from environment variables, not stored in `deployify-state.json`:

| Setting | Variable read when the setting is empty |
|---|---|
| Nomad ACL token | `NOMAD_TOKEN` |
| Consul ACL token | `CONSUL_HTTP_TOKEN` |
| Registry password (Nomad, NomadConsul) | `DEPLOYIFY_REGISTRY_PASSWORD` |
| IIS password | `IIS_PASSWORD` |
| Host target: WinRM password, Windows service account password | `HOST_PASSWORD`, `HOST_SERVICE_PASSWORD` |

To read a different variable, store a reference such as `"token": "env:PROD_NOMAD_TOKEN"`.

`deployify init` and `deployify env add` ask where each credential comes from instead of asking for
the value: the default variable, another variable, or (after a confirmation) plain text in the state
file. Their flags (`--nomad-token`, `--nomad-registry-password`, `--nc-nomad-token`,
`--nc-consul-token`, `--dashboard-token`) take `env:NAME` references; a literal value is refused unless
you pass `--allow-plaintext-secrets`.

If an older state file already holds plain-text credentials, `deployify state migrate-secrets` replaces
each one with an `env:NAME` reference and prints the commands to set those variables. Run it with
`--dry-run` first to see what it would change. If the file was ever committed, rotate the old values.

## Secret backends: keeping values out of output and state

The table above is the default `Inline` backend: secret values end up in files in
`deployify-output/` (`secret.yaml`, `.env`) and generated values in `deployify-parameters.json`.
An external backend keeps every secret value out of both. Generated artifacts and
`deployify-state.json` then only hold *references*, and the value is joined to the reference by the
platform at run time.

```json
"prod": {
  "secrets": {
    "backend": "Vault",
    "vault": { "address": "https://vault.example.com:8200", "token": "env:VAULT_TOKEN" }
  }
}
```

| `backend` | Targets | Generated artifacts hold | Generated values (`default.generate`) live in |
|---|---|---|---|
| `Inline` (default) | all | the values (see table above) | `deployify-parameters.json` |
| `KubernetesSecret` | Kubernetes | `secretKeyRef`s; values are server-side applied by `apply` from memory | Secret `deployify-parameters` in `<prefix>-system` |
| `Vault` | Kubernetes | Vault Agent annotations and a template | KV v2 `<mount>/<pathPrefix>/<prefix>/_parameters` |
| `Ssm` | AwsEcs | SSM parameter names (as with `Inline`) | SecureStrings under `<secretsPrefix>/_parameters/` |
| `SecretsManager` | AwsEcs | Secrets Manager ARNs with a JSON key, pinned to a version by `apply` | Secret `<secretsPrefix>/_parameters` (one JSON document) |
| `KeyVault` | AzureContainerApps, Kubernetes | ACA: `keyVaultUrl` references. Kubernetes: a `SecretProviderClass` and `secretKeyRef`s | Key Vault secrets `<prefix>-parameters-*`, tagged |
| `GcpSecretManager` | CloudRun | Secret Manager `secretKeyRef`s, pinned to a version by `apply` | Secret `<prefix>-generated` (one JSON document) |

**Kubernetes Secrets.** A value that is exactly one secret becomes a `secretKeyRef`. A value that embeds one, such as
a connection string, uses Kubernetes dependent variables: the secret is loaded into
`Parameters__<name>` first, and the value refers to it as `$(Parameters__<name>)`. The kubelet
expands it when the container starts. `apply` writes the Secret before the Deployment and restarts the
pods when its data changed. With `Inline` on the Kubernetes targets, the generated `secret.yaml`
describes the Secret (its values base64 under `data`), and `apply` restarts the pods when the Secret
changed. Either way, `apply` writes the Secret server-side from memory rather than applying the file
with kubectl: a client-side apply would keep a copy of every value in kubectl's
`last-applied-configuration` annotation. A Secret that still has that annotation, from an earlier
version or a manual `kubectl apply`, loses it on the next `apply`, as it loses any key the service no
longer has. `diff` and `plan` show which of its keys change, never their values. They do the same
for the other backends, which `apply` writes without the generated files changing: they compare the
out-of-band Secret, the service's Vault entry or its Key Vault secrets with the values `apply` would
write, and list what would change (`~ Vault secret/deployify/shop/api: pg-password changed`). A
backend `plan` can't read makes the service Unknown, with the reason.

**Vault.** `apply` writes each service's secrets to `<mount>/data/<pathPrefix>/<prefix>/<service>`.
With `manageAuth` (default `true`) it also writes a read-only policy and a Kubernetes auth role
`<prefix>-<service>`, bound to the service's own ServiceAccount, so a pod can read only its own path.
The Vault Agent Injector renders a .NET configuration file into the pod at
`/vault/secrets/appsettings.secrets.json`. Load it in the app (the path is in `DEPLOYIFY_SECRETS_FILE`):

```csharp
builder.Configuration.AddJsonFile(
    Environment.GetEnvironmentVariable("DEPLOYIFY_SECRETS_FILE") ?? "/vault/secrets/appsettings.secrets.json",
    optional: true, reloadOnChange: true);
```

Container resources (postgres, redis, …) can't read that file. They fall back to a Kubernetes Secret
with `secretKeyRef`, as with `KubernetesSecret`. Each service folder also gets a `vault-policy.hcl`
showing the policy, useful when `manageAuth` is off and roles are managed elsewhere. The policy
also allows `<path>/_candidate`, where a canary or blue-green candidate reads the new values until
promotion ([canary and blue-green](/Deployify/guides/rollout-strategies/)).

| `vault` setting | Default | |
|---|---|---|
| `address` | `VAULT_ADDR` | |
| `token` | `VAULT_TOKEN` | Token Deployify writes with. Use `"env:NAME"`; pods never see it |
| `namespace` | `VAULT_NAMESPACE` | Enterprise namespace |
| `mount` | `secret` | KV v2 mount |
| `pathPrefix` | `deployify` | |
| `authMount` | `kubernetes` | Kubernetes auth method mount |
| `manageAuth` | `true` | Write policies and roles |
| `secretsFileName` | `appsettings.secrets.json` | |
| `agentAnnotations` | | Extra `vault.hashicorp.com/*` annotations |

**SSM.** ECS already references secrets from SSM. With `Ssm`, `apply` also skips values that haven't
changed (instead of creating a new parameter version on every deploy) and generated values move from
`deployify-parameters.json` into SSM.

**AWS Secrets Manager.** Each service's secret env vars become one JSON secret,
`<secretsPrefix>/<service>` without the leading slash (by default `deployify/<cluster>/<service>`),
with one key per env var. The task definition reads each key with ECS's
`<secret ARN>:<key>::<version ID>` reference. One secret per service rather than one per value
keeps the monthly per-secret charge down.

```json
"prod": {
  "secrets": { "backend": "SecretsManager" },
  "targetConfig": {
    "ecs": {
      "clusterName": "shop",
      "secretsPrefix": "/apps/shop",
      "secretsKmsKeyId": "alias/shop-secrets"
    }
  }
}
```

- The `.taskdef.json` file Deployify generates names the secret with `ACCOUNT_ID` in place of the
  account. The account ID and the random suffix of a secret's ARN aren't known until the secret
  exists. `apply` writes the secret, then registers the task definition with the full ARN and the
  version ID it just wrote.
- Pinning means a task definition revision always reads the values it was deployed with. Rolling
  back to the previous revision (Deployify's rollout or the ECS circuit breaker) brings its secrets
  back too. Secrets Manager removes versions that have no staging label once a secret has more
  than about 100 versions, so a revision that is a hundred deploys old can't start any more.
- `apply` writes a new version only when a value changed, and creates the secret on the first
  deploy, tagged `deployify-managed-by` and `deployify-env`. `secretsKmsKeyId` encrypts new secrets
  with your own KMS key instead of `aws/secretsmanager`.
- Generated values (`default.generate`) are kept in the secret `<secretsPrefix>/_parameters`.
  When you switch from `Ssm`, Deployify keeps reading the generated values from SSM until the first
  `apply` copies them across, so a database password doesn't change.
- `destroy` schedules the service's secret for deletion with a 7-day recovery window, unless you
  pass `--keep-secrets`. Deploying the service again within those 7 days restores the secret.

The execution role reads the secrets when a task starts. It needs `secretsmanager:GetSecretValue`
on them, and `kms:Decrypt` when they use your own key:

```json
{
  "Effect": "Allow",
  "Action": "secretsmanager:GetSecretValue",
  "Resource": "arn:aws:secretsmanager:eu-west-1:111122223333:secret:apps/shop/*"
}
```

Whoever runs `apply` needs `secretsmanager:GetSecretValue`, `PutSecretValue`, `CreateSecret` and
`TagResource` on the same secrets, plus `DeleteSecret` and `RestoreSecret` to destroy a service and
redeploy it. `plan` needs `GetSecretValue` on `<secretsPrefix>/_parameters`. See
[signing in from CI](/Deployify/guides/ci-cloud-sign-in/#a-permissions-policy-for-the-ecs-target)
for a complete policy.

**Azure Key Vault.** Each secret env var of a container app becomes a Key Vault secret named
`<prefix>-<app>-<name>` (prefix defaults to `deployify-<environmentName>`, so environments can share
a vault). The app spec's `configuration.secrets` holds only a `keyVaultUrl` and the identity used to
read it. `apply` writes changed values before deploying, then restarts the latest revision when an
existing secret changed. Container Apps would otherwise only pick up a new value on its next periodic refresh.

```json
"secrets": {
  "backend": "KeyVault",
  "keyVault": {
    "vaultName": "shop-kv",
    "identityResourceId": "/subscriptions/…/resourceGroups/…/providers/Microsoft.ManagedIdentity/userAssignedIdentities/shop-apps"
  }
}
```

Give the identity the **Key Vault Secrets User** role on the vault (or a `get` access policy). Give
whoever runs `deployify apply` **Key Vault Secrets Officer**. Without `identityResourceId` the apps
use their system-assigned identity, which only exists once the app does. `apply` then first creates a new
app with a public placeholder image, gives its identity **Key Vault Secrets User** on the vault (or a `get`
access policy, for a vault that uses access policies), and then deploys the app. If the role was only just
assigned, `apply` tries the deploy again for a few minutes, while the role takes effect. This needs the right to
assign roles on the vault (Owner or User Access Administrator), or to change its access policies. A
user-assigned identity that already has access needs neither. Set `vaultUri` for sovereign clouds
(e.g. `https://shop-kv.vault.azure.cn`) and `secretPrefix` to choose the name prefix. It defaults to
`deployify-{environment}`, after the Deployify environment, so environments can share a vault. An
environment added with `env add --extends` gets `{environment}-{secretPrefix}`, so PR environments don't
write their base's secrets. Set `secretPrefix` when several projects share a vault and use the same
environment names.

Earlier releases named Container Apps secrets after the Container Apps environment
(`deployify-{aca.environmentName}`), so environments that kept the default `deployify-env` shared, and
overwrote, each other's secrets. Each environment now writes its own. Generated values kept under the
old prefix, such as database passwords, are carried over: the next `apply` copies them to the
environment's own prefix, so they don't change. The old secrets stay in the vault, since another
environment may still read them; delete them once every environment that shares the vault has been
applied.

**Azure Key Vault on Kubernetes (AKS).** This uses the Azure Key Vault provider for the Secrets
Store CSI driver: the AKS add-on `azure-keyvault-secrets-provider`, or the Helm chart elsewhere.
`apply` writes each secret parameter a service uses to `<prefix>-<service>-<parameter>` (prefix
defaults to `deployify-<namespacePrefix>`). Each service gets a `SecretProviderClass` that mounts
those secrets and syncs them into a `<service>-secrets` Secret. Env vars read that Secret with
`secretKeyRef`, and connection strings use `$(VAR)` as with `KubernetesSecret`, so containers such as
postgres work too. The synced Secret only exists while a pod mounts the volume, which every deployment
that needs it does.

```json
"secrets": {
  "backend": "KeyVault",
  "keyVault": {
    "vaultName": "shop-kv",
    "tenantId": "<tenant id>",
    "clientId": "<client id of the identity pods read secrets with>"
  }
}
```

| `keyVault` setting (Kubernetes) | Default | |
|---|---|---|
| `kubernetesIdentity` | `WorkloadIdentity` | `WorkloadIdentity`: each service gets a ServiceAccount annotated with `clientId`, and pods are labeled `azure.workload.identity/use`. `VmManagedIdentity`: the node pool's identity (e.g. the add-on's), no ServiceAccount |
| `cloudName` | public cloud | e.g. `AzureChinaCloud` |
| `subscriptionId` | `az` default | Subscription of the vault, for `apply` |

With workload identity, enable the OIDC issuer and workload identity on the cluster. Then create a
federated credential on the identity for each service's ServiceAccount (`system:serviceaccount:<prefix>-<service>:<service>`):

```bash
az identity federated-credential create --name shop-api --identity-name shop-apps --resource-group shop-rg \
  --issuer "$(az aks show -n shop-aks -g shop-rg --query oidcIssuerProfile.issuerUrl -o tsv)" \
  --subject system:serviceaccount:shop-api:api
```

Rotation works like the other backends: `apply` only writes changed values and restarts the
deployments whose secrets changed, which makes the driver fetch and sync the new values.

**Safety rails**, active with any external backend:

- Generated values are reused from the backend, never regenerated. New ones are written by `apply`
  *before* anything that uses them is deployed. If the backend can't be read, `plan` warns and `apply`
  refuses to run, so a password a database already uses is never replaced.
- Switching from `Inline` carries existing values over from `deployify-parameters.json` on the next
  `apply`. After that, the file can be deleted.
- After writing artifacts, Deployify scans them for every secret value it resolved. If one is found, the
  file is deleted and the command fails. The state file is checked the same way before it's saved.
- `apply` records where each secret went, never its value, under `secrets.references`
  (`backend`, `location`, `key`, backend `version`).
