---
title: "State file (deployify-state.json)"
description: "The configuration file Deployify reads for every environment."
---

```json
{
  "activeEnvironment": "local",
  "environments": {
    "local": {
      "target": "Nomad",
      "containerRuntime": "Docker",
      "containerRegistry": "registry.example.com/myapp",
      "imageTag": "latest",
      "outputPath": "deployify-output",
      "serviceOverrides": {
        "api": { "imageTag": "canary", "count": 2 }
      },
      "targetConfig": {
        "nomad": {
          "address": "http://localhost:4646",
          "namespace": "default",
          "datacenters": ["dc1"]
        }
      }
    },
    "prod": {
      "target": "Nomad",
      "containerRuntime": "Docker",
      "containerRegistry": "registry.example.com/myapp",
      "imageTag": "stable",
      "outputPath": "deployify-output",
      "targetConfig": {
        "nomad": {
          "address": "http://nomad.internal:4646",
          "token": "env:NOMAD_TOKEN",
          "namespace": "production",
          "datacenters": ["prod-dc1"]
        }
      }
    }
  }
}
```

## Layered environments

An environment can extend another and set only what differs, instead of repeating every
setting. `staging` and `prod` below start from `base` and keep everything they don't change:

```json
"environments": {
  "base": {
    "abstract": true,
    "target": "Nomad",
    "containerRegistry": "registry.example.com/myapp",
    "ignoreResources": ["storage", "frontend"],
    "parameters": { "db-user": "app", "region": "eu" },
    "targetConfig": {
      "nomad": { "address": "http://nomad.internal:4646", "datacenters": ["dc1"] }
    }
  },
  "staging": {
    "extends": "base",
    "imageTag": "staging",
    "targetConfig": { "nomad": { "namespace": "staging" } }
  },
  "prod": {
    "extends": "staging",
    "imageTag": "stable",
    "protected": true,
    "ignoreResources": ["storage"],
    "parameters": { "region": null },
    "targetConfig": { "nomad": { "namespace": "production", "token": "env:NOMAD_TOKEN" } }
  }
}
```

How the layers combine:

- **Objects merge key by key**, at any depth. `prod` above keeps the Nomad address from `base`
  and replaces only the namespace and token. This covers `targetConfig`, `parameters`,
  `serviceOverrides`, `secrets`, `dashboard` and every other object.
- **Everything else replaces** the base's value, lists included: `prod` ignores only `storage`.
- **`null` removes** the base's value, so the setting falls back to its default (or, in a map
  such as `parameters`, the entry is gone).
- **Chains** are allowed (`prod` → `staging` → `base`), up to 10 environments deep. A base that
  doesn't exist, or environments that extend each other in a loop, stop every command with a
  message naming the environments.
- **Not inherited:** `extends`, `abstract`, and the secret references `apply` records under
  `secrets.references`, which belong to the environment that wrote them.
- **Namespaces of its own:** on the Kubernetes targets, an environment created with
  `env add --extends` gets `targetConfig.kubernetes.namespacePrefix` set to
  `{environment}-{basePrefix}` rather than the base's, so the two never deploy over each other. Change it with
  `env set <name> --kubernetes-namespace-prefix`.
- **Jobs of its own:** on Nomad and Nomad + Consul, it gets a
  [`jobPrefix`](/Deployify/targets/nomad/#sharing-a-namespace) set to `{environment}`, or
  `{environment}-{basePrefix}` when the base has one. Change it with `env set <name> --nomad-job-prefix`.
- **Container Apps of its own:** on Azure Container Apps, it gets an
  [`appPrefix`](/Deployify/targets/azure-container-apps/) set the same way, so its apps are named
  `{prefix}-{service}`. Change it with `env set <name> --aca-app-prefix`.
- **Cloud Run services of its own:** on Google Cloud Run, it gets a
  [`servicePrefix`](/Deployify/targets/cloud-run/#sharing-a-project) set the same way, so its services and jobs
  are named `{prefix}-{service}`. Change it with `env set <name> --cloudrun-service-prefix`.
- **A Railway environment of its own:** when the base sets `targetConfig.railway.environment`, it gets its own
  name there instead, so it never deploys into the [base's environment](/Deployify/targets/railway/#pr-environments).

An `abstract` environment only holds settings to extend. Commands refuse to deploy it,
`env use` refuses to switch to it, and `env list` marks it.

Deployify keeps the layers when it saves the file. An extending environment is written back
as what it set itself plus whatever the command changed in it, so `env set staging --image-tag 2.0`
adds one key to `staging`, and `env set base --container-registry …` reaches every
environment that inherits the registry. To add a layered environment from the command line:

```bash
deployify env add canary --extends prod --image-tag canary
```

`env remove` refuses to remove an environment that others extend.

A state file in which an environment extends another is written in format version 2, which
earlier releases refuse rather than deploy an environment without its base's settings. Files
without layers stay at version 1.

## Expiring environments

`ttl` gives an environment a time to live after its last deploy: a whole number with `m`, `h`,
`d` or `w`, such as `72h` or `7d`. Environments that extend it inherit it, which is how
[PR environments](/Deployify/guides/github-action/#pr-environments) get one:

```json
"preview": {
  "abstract": true,
  "extends": "base",
  "ttl": "3d",
  "state": { "backend": "S3", "s3": { "bucket": "acme-deployify" } }
}
```

Every `apply`, `ci`, `aspire deploy`, `promote` and `rollback` of an environment with a `ttl`
records when it ran (a failed one too: it may have left something running), in the environment's
state as `expiry.json`. [`deployify env expire`](/Deployify/reference/cli/env/#env-expire) destroys the
environments whose time is up, as `destroy` would, and removes the record:

```bash
deployify env expire --dry-run                 # what has expired, and when the rest will
deployify env expire --auto-approve --volumes  # destroy the expired ones, data included
```

`env expire` asks the state backends of the environments that have a `ttl`, so it also finds an
environment the state file doesn't list, such as a PR environment that only existed in a CI run:
it rebuilds that one from the environment it extended, and its inherited `ttl` applies.

An environment the state file lists expires only by a `ttl` it sets itself. A long-lived
environment that extends the same base as your PR environments, such as a `staging` extending
`preview`, inherits the base's `ttl` but is never destroyed for it: `env expire --dry-run` and
`env list` say that its `ttl` is inherited. To let a listed environment expire, set `ttl` in it,
even when the value is the same as its base's. It reads the `ttl` from the settings when
it runs, so a longer one, `"ttl": "never"` (or `null`) in an environment, or `"protected": true`
keeps an environment. A deploy that comes in while `env expire` runs keeps it too. A local state
backend only works when the deploys and `env expire` run on the same machine; use a remote one in CI.

## Secrets

Don't put tokens and passwords in `deployify-state.json` as plain text. Any secret field
(Nomad and Consul tokens, registry passwords, artifact store credentials, the dashboard
token) accepts an environment variable reference instead:

```json
"token": "env:NOMAD_TOKEN"
```

When a secret field is left empty, Deployify also falls back to the usual variable for it:
`NOMAD_TOKEN`, `CONSUL_HTTP_TOKEN` and `DEPLOYIFY_REGISTRY_PASSWORD`. `init` masks secret
prompts and suggests the `env:` form.

Add these to your `.gitignore`:

```text
deployify-state.json
deployify-output/
**/Properties/launchSettings.json
```

Deployify prints a warning after saving the state file when it contains a literal secret and
git does not ignore the file. If `launchSettings.json` or the state file was already
committed, remove it from the index with `git rm --cached <file>` and rotate any secrets it held.

## Ignored resources

Deployify deploys projects, Dockerfile builds and containers with an image. Before planning, it
checks every other resource in the manifest and reports the ones it can't deploy: executables
(`executable.v0`), containers with neither an image nor a build, Azure and AWS
infrastructure (`azure.*`, `aws.*`), and types it doesn't know. Parameters, values, Dapr
resources and child resources such as databases need no deploying and aren't reported.

When a deployed service depends on such a resource, `plan` fails and `apply`, `ci` and
`aspire deploy` stop before changing anything. Otherwise Deployify warns and deploys the rest.
If you run a resource another way, list it under `ignoreResources` to turn the error or
warning into an info line:

```json
"ignoreResources": ["frontend", "storage"]
```

Deployify still reports names in the list that aren't in the manifest, or that it deploys
anyway, so the list doesn't go stale. Pass `--strict` to `plan`, `apply` or `ci` to fail on
warnings too.

## Service overrides

Override image tag, replica count, or environment variables per service:

```json
"serviceOverrides": {
  "api":    { "imageTag": "v1.2.3", "count": 3 },
  "worker": { "count": 2, "env": { "LOG_LEVEL": "debug" } }
}
```

A service's `rollout` replaces the environment's [rollout strategy](#rollout-strategy) for that
service.

`runOnce` makes a resource a [run-once job](/Deployify/guides/jobs/) that runs on every apply, after
the services it uses and before the others (`true`), or deploys a resource the AppHost waits for
with `WaitForCompletion` as a service instead (`false`). `schedule` makes
it a [scheduled job](/Deployify/guides/jobs/#scheduled-jobs), or changes the schedule the AppHost gives it: a cron
expression, in UTC. `jobTimeoutSeconds` is how long a job may run (default 600, or 1800 for a scheduled one).

```json
"serviceOverrides": {
  "migrations": { "runOnce": true, "jobTimeoutSeconds": 900 },
  "cleanup":    { "schedule": "0 3 * * *" }
}
```

### Replicas

How many replicas of a service run comes from the first of these that is set:

1. `count` in the environment's `serviceOverrides`;
2. the target's own setting for the service, where it has one (`aca.services`, `Services` of the plugin targets);
3. Aspire's `WithReplicas` in the AppHost;
4. the target's default for every service, such as `defaultReplicas` on Kubernetes.

```csharp
builder.AddDotnetProject("api", "../Api/Api.csproj")
    .WithReplicas(3);

builder.AddDeployify();
```

Aspire's manifest leaves replicas out, so the AppHost's number needs `AddDeployify()` from the
[Deployify.Hosting](/Deployify/guides/aspire-deploy/) package, which writes it into the manifest. It is the same for every
environment; give one that needs fewer a `count`. `deployify explain` shows what each service gets.

- **Azure Container Apps and Cloud Run** scale by themselves. There, `WithReplicas` is the least that runs, so the service
  no longer scales to zero, and raises the most when that is lower. A `count` is the most that runs.
- **Kubernetes**, and the targets that deploy to it, scale a service that has
  [autoscaling](/Deployify/targets/kubernetes/#autoscaling). There, `WithReplicas` is the least that runs unless the
  autoscaling setting has its own, and a `count` is a fixed number, which turns off autoscaling from the AppHost.
- **Docker Compose** runs one container of a service that publishes a port on the host or has a Dapr sidecar, and
  **Kubernetes** one pod of a service with a writable volume. Each warns when the AppHost asks for more; a `count` above 1
  stops the run.
- **The host target and IIS** run a service once on each host, and warn when the AppHost asks for more.
- Run-once and scheduled jobs ignore it.

## Rollout strategy

How services are replaced: `Rolling` (the platform's rolling update, the default), `Canary` or
`BlueGreen`. See [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/) for what
each target does with them.

```json
"rollout": {
  "strategy": "Canary",
  "canary": { "steps": [ { "weight": 10, "pause": "5m" }, { "weight": 50, "pause": "10m" } ] }
},
"serviceOverrides": {
  "web": { "rollout": { "strategy": "BlueGreen", "blueGreen": { "previewPause": "10m", "scaleDownDelay": "5m" } } }
}
```

## SBOMs

`sbom` turns on SBOM generation at publish and attaches each SBOM to the pushed image as a
signed cosign attestation. It needs syft and cosign installed. See
[SBOMs and attestations](/Deployify/guides/publishing-images/#sboms-and-attestations).

```json
"sbom": { "enabled": true, "format": "Spdx", "key": "awskms:///alias/deployify-signing" }
```

## Signing

`signing` turns on signing the images publish pushes with cosign, and says which signatures
`--require-signature` on `apply`, `ci` and `promote` trusts. See
[signing images](/Deployify/guides/publishing-images/#signing-images).

```json
"signing": { "enabled": true, "key": "awskms:///alias/deployify-signing" }
```

## Drift checks

`drift` says whether [`deployify drift`](/Deployify/guides/drift-alerts/) checks the environment
and where its alerts go. Without it the environment is still checked, without alerts. Webhook
URLs are secrets, so read them from environment variables with `env:`.

```json
"drift": {
  "notify": [ { "type": "Slack", "url": "env:SLACK_DRIFT_WEBHOOK" } ],
  "remindAfterHours": 24,
  "ignore": [ "*:desired_count" ]
}
```

| Key | Default | |
|---|---|---|
| `enabled` | `true` | `false` leaves the environment out of `drift --all`. |
| `notify` | `[]` | Channels: `type` (`Slack`, `Teams` or `Webhook`), `url`, optional `name`, and for `Webhook` optional `headers`. |
| `remindAfterHours` | none | Alert again about an unchanged drift after this many hours. |
| `notifyOnResolve` | `true` | Alert when the environment matches its deploy again. |
| `notifyOnError` | `true` | Alert when the check can't tell. |
| `ignore` | `[]` | `service`, `service:field` or `*:field` differences that never count as drift. |
