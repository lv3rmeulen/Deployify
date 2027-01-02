---
title: "Radius"
description: "Deploying an Aspire app to Radius as one application, with the rad CLI."
---

Target ID: `radius` (a [plugin target](/Deployify/targets/plugins/))

:::caution[Experimental]
This plugin covers containers, secrets and a gateway; it doesn't use Radius recipes yet.
Try it on a test environment first.
:::

Deploys the whole Aspire app as one [Radius](https://radapp.io/) application. Every project and
container becomes an `Applications.Core/containers` resource, secret values go in an
`Applications.Core/secretStores` resource, and services with an external HTTP binding are routed by
one `Applications.Core/gateways` resource. Deployify writes the Bicep and runs `rad deploy`; Radius
provisions it on the Kubernetes cluster its environment points at.

## Install

The target ships as a plugin, `Deployify.Target.Radius`, which you install as a .NET tool:

```bash
dotnet tool install -g Deployify.Target.Radius
deployify plugin lock radius           # commit deployify-plugins.lock.json
deployify plugin list --check
```

You also need the [Radius CLI](https://docs.radapp.io/getting-started/) (`rad`) on PATH, a workspace
that points at your control plane (`rad init` or `rad workspace create`), and a Radius environment.
Deployify uses whatever `rad` is signed in to; it stores no credentials.

## Configure

```json
"prod": {
  "Target": "radius",
  "ContainerRegistry": "ghcr.io/acme",
  "ImageTag": "v1.2.0",
  "TargetConfig": {
    "radius": {
      "ApplicationName": "shop",
      "Environment": "prod",
      "Group": "shop-prod",
      "Namespace": "shop",
      "DefaultReplicas": 2,
      "Services": {
        "api": { "Replicas": 3, "HealthCheckPath": "/health" },
        "admin": { "Route": "/admin" }
      }
    }
  }
}
```

| Setting | Meaning |
|---|---|
| `ApplicationName` | The Radius application. Default `deployify-{environment}`. |
| `Environment` | Radius environment to deploy into (`rad deploy -e`). Default: the workspace's. |
| `Group` | Radius resource group (`-g`). Default: the workspace's. |
| `Workspace` | Radius workspace (`-w`). Default: the current one. |
| `Namespace` | Kubernetes namespace for the application's objects. Default: Radius chooses. |
| `RadPath` | The `rad` executable. Default `rad`. |
| `DefaultReplicas` | Replicas of every service without an override. A `serviceOverrides` `Count`, `Services.<name>` and the AppHost's `WithReplicas` win, [in that order](/Deployify/reference/state-file/#replicas). |
| `GatewayHostname` | Public host name of the gateway. Default: Radius assigns one. |
| `Services.<name>` | `Replicas`, `Route` (public path prefix) and `HealthCheckPath`, which replaces the AppHost's readiness [probe](/Deployify/guides/health-probes/) (`""` turns its probes off). |
| `BicepExtension` | The line that loads Radius's Bicep types. Default `extension radius`; older Radius releases need `import radius as radius`. |
| `WriteBicepConfig` | Write a `bicepconfig.json` next to the Bicep file when there is none. Default `true`. |
| `DeployTimeoutMinutes` | How long `rad deploy` may run. Default 30. |

Radius names are unique per resource group, so give each Deployify environment its own `Group`.
Deployify treats the application as its own: `destroy` and `apply --prune` remove the containers in
it, so don't point it at an application you manage another way.

## What gets generated

`deployify generate` writes `{ApplicationName}.bicep` (and `bicepconfig.json` when absent) into the
output folder. The Bicep never holds a secret value: secrets are `@secure()` parameters.

- Services reach each other at `http://{name}:{port}`, the Kubernetes Service Radius creates for
  each container with a port.
- Environment variables with a secret parameter in them go in a secret store per container and are
  referenced with `secretRef`. At apply, Deployify passes the values to `rad deploy` in a temporary
  parameters file readable only by you, and deletes it afterwards.
- The first service with an external HTTP binding is routed at `/`; others at `/{name}`, or at the
  `Route` you set.
- Container arguments from the AppHost are passed on. Volumes and bind mounts aren't deployed
  (a warning says which); Dapr sidecars aren't added.

## Commands

| Command | What it does |
|---|---|
| `plan`, `diff` | Radius has no preview, so Deployify compares the Bicep with `rad resource show` for each container: image, replicas, ports and environment variables. A changed secret isn't visible. A container it can't read back is reported as unknown, never as unchanged. |
| `apply` | One container at a time, as a [health-gated rollout](/Deployify/guides/rollouts/): `rad deploy` on a Bicep file with only that container (the gateway keeps the routes of the containers that exist), then a wait until Radius reports it provisioned with the new image. When one fails, the containers before it are deployed again as `rad resource show` printed them before the rollout; secret store values stay as the rollout set them. `apply --no-health-gate` deploys the whole Bicep in one `rad deploy`. |
| `destroy`, `apply --prune` | Delete containers (and their secret stores) with `rad resource delete`; `destroy` then runs `rad app delete`. The environment, recipes and registry images stay. |
| `logs` | `rad resource logs containers`. `--since` isn't supported; `--tail` is applied by Deployify when not following. |

Not supported yet: canary and blue-green, `dashboard`, recipe-backed databases
(Postgres and Redis run as containers without persistent storage).

## Limits to know about

- Deployify checks the `rad` commands it runs against the Radius CLI reference, but not against every
  Radius release. If a command or flag differs on your version, `deployify plan` shows the `rad` error.
- Gateway routes of a service you delete stay until the next `apply`, which regenerates the gateway.
