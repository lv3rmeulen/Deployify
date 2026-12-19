---
title: "Dapr"
description: "Injecting Dapr sidecars into every service."
---

Deployify can inject a [Dapr](https://dapr.io) sidecar alongside every service at deployment time — no changes to your application code or Aspire AppHost required.

## Enable

```bash
# During init
deployify init --non-interactive --target Nomad --deploy-dapr

# Or update an existing environment
deployify env set local --deploy-dapr true

# With custom version and components path
deployify init --non-interactive --target Nomad \
    --deploy-dapr \
    --dapr-version 1.13 \
    --dapr-components-path /etc/dapr/components \
    --dapr-config-path /etc/dapr/config.yaml
```

## How it works

When `deployDapr: true`, every `generate`/`plan`/`apply`/`ci` run injects Dapr sidecar annotations (`dapr/enabled`, `dapr/app-id`, `dapr/app-port`, `dapr/http-port`, `dapr/grpc-port`) into resources that don't already have them. Resources that already carry Dapr annotations from the Aspire Dapr integration are left untouched.

Each target then handles the sidecar in the platform-native way:

| Target | Dapr implementation |
|---|---|
| **Nomad** | Extra `daprd` task in the same task group with `lifecycle { hook = "prestart"; sidecar = true }` |
| **NomadConsul** | Same as Nomad, shares the bridge network with the app and Connect sidecar |
| **Kubernetes** | `dapr.io/*` annotations on the pod template — Dapr control plane injects the sidecar automatically |
| **Compose** | `<service>-dapr` container with `network_mode: service:<name>` so it shares the app's network namespace |
| **ACA** | Native `dapr:` property on the Container App spec |
| **ECS** | `<service>-dapr` essential=false sidecar container in the task definition |

## Aspire Dapr integration

If you use the Aspire Dapr integration (`builder.AddDapr()`), your manifest will already contain `dapr/enabled` annotations. Deployify reads these automatically — you do not need to set `deployDapr: true`. The annotations from the manifest take precedence over any defaults from `DaprConfig`.

## State file

```json
{
  "environments": {
    "prod": {
      "deployDapr": true,
      "dapr": {
        "daprVersion": "1.13",
        "daprHttpPort": 3500,
        "daprGrpcPort": 50001,
        "componentsPath": "/etc/dapr/components",
        "configPath": "/etc/dapr/config.yaml",
        "logLevel": "info"
      }
    }
  }
}
```

## Options

| Option | Default | Description |
|---|---|---|
| `deployDapr` | `false` | Inject Dapr sidecars into all services |
| `dapr.daprVersion` | `latest` | Tag for `daprio/daprd` |
| `dapr.daprHttpPort` | `3500` | Base Dapr HTTP port (incremented per service) |
| `dapr.daprGrpcPort` | `50001` | Base Dapr gRPC port (incremented per service) |
| `dapr.componentsPath` | `null` | Path to Dapr components directory. On Nomad and Nomad + Consul, see [components on Nomad](#components-and-configuration-on-nomad) |
| `dapr.configPath` | `null` | Path to Dapr config file. On Nomad and Nomad + Consul, see [components on Nomad](#components-and-configuration-on-nomad) |
| `dapr.logLevel` | `info` | Sidecar log level |

## Ports on Nomad

On Nomad, the `daprd` task shares the host network with its app, so each sidecar gets its own
ports: the HTTP and gRPC ports the AppHost gives it, or the next free ones from
`dapr.daprHttpPort` and `dapr.daprGrpcPort`, and a metrics port from 9090. The job reserves
them (`dapr_http`, `dapr_grpc`, `dapr_metrics`), so Nomad places no two allocations that want
the same port on one node. On Nomad + Consul each allocation has its own network namespace;
the sidecar gets the same ports there.

The app gets `DAPR_HTTP_PORT` and `DAPR_GRPC_PORT`, which the Dapr SDKs read to find their
sidecar, unless the AppHost or a service override sets them already.

Each sidecar reserves 50 MHz of CPU and 64 MB of memory. Change that for every sidecar with the
target's `defaultDaprCpu` and `defaultDaprMemory`, or for one service's with its `dapr` block in
`services` (see [CPU and memory on Nomad](/Deployify/targets/nomad/)).

## Components and configuration on Nomad

On Nomad and Nomad + Consul, `dapr.componentsPath` and `dapr.configPath` take two kinds of
path:

- **A path that starts with `/`** is a path on the Nomad clients. It is bind-mounted, read-only,
  at the same path in the sidecar, so the folder or file must exist on every client that may run
  the job. With the Docker driver, the clients' Docker plugin needs `volumes { enabled = true }`.
- **Any other path** is relative to the folder that holds `deployify-state.json`:
  `componentsPath` names a folder and `configPath` a file. The folder's `.yaml` and `.yml` files,
  and the configuration file, are shipped in each Dapr job and written into the sidecar
  (`/local/dapr/components`, `/local/dapr/config.yaml`) as they are. A change to them rolls the
  jobs out again. If the folder or file doesn't exist, `generate`, `plan` and `apply` stop.

```json
"dapr": {
  "componentsPath": "./dapr/components",
  "configPath": "./dapr/config.yaml"
}
```

Shipped files are part of the job, so anyone who can read the job in Nomad can read them. Keep
passwords and keys out of them: point a component at a Dapr secret store with `secretKeyRef`.
