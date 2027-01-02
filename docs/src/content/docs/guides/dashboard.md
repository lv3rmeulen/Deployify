---
title: "Aspire Dashboard"
description: "Deploying the Aspire Dashboard alongside your services."
---

Deployify can optionally inject the [Aspire Dashboard](https://learn.microsoft.com/en-us/dotnet/aspire/fundamentals/dashboard/overview) container into every deployment so you can monitor your services' telemetry in production.

## Enable

```bash
# During init
deployify init --non-interactive --target Nomad --deploy-dashboard

# Or update an existing environment
deployify env set local --deploy-dashboard true

# With a browser auth token, read from DEPLOYIFY_DASHBOARD_TOKEN at deploy time
deployify init --non-interactive --target Nomad \
    --deploy-dashboard \
    --dashboard-port 18888 \
    --dashboard-otlp-port 18889 \
    --dashboard-token env:DEPLOYIFY_DASHBOARD_TOKEN
```

`--dashboard-token` takes an `env:NAME` reference, so the token stays out of
`deployify-state.json`. A literal token is refused unless you pass `--allow-plaintext-secrets`.

## How it works

When `deployDashboard: true`, every `generate`/`plan`/`apply`/`ci` run injects a synthetic `aspire-dashboard` container resource into the manifest before passing it to the target generator. The resource is treated like any other container — it gets a job file, a compose service, a Kubernetes deployment, etc. depending on the active target.

The dashboard is configured with:
- `ASPNETCORE_URLS` — the UI port
- `ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL` (and `DOTNET_DASHBOARD_OTLP_ENDPOINT_URL`, for older images) — the port that takes telemetry
- `DASHBOARD__FRONTEND__AUTHMODE` + `DASHBOARD__FRONTEND__BROWSERTOKEN` — when a token is set

## Telemetry from your services

On Docker Compose, the Kubernetes targets (Kubernetes, Helm, Argo CD, Flux, OVHcloud and OpenShift), Nomad + Consul and
Azure Container Apps, Deployify points your services at the dashboard. It sets `OTEL_EXPORTER_OTLP_ENDPOINT`,
`OTEL_EXPORTER_OTLP_PROTOCOL` (`grpc`) and `OTEL_SERVICE_NAME` on:

- every project;
- any other resource with `WithOtlpExporter()`, when the AppHost calls `AddDeployify()`. Aspire's manifest doesn't say which
  resources those are.

A service that has `OTEL_EXPORTER_OTLP_ENDPOINT` already, from the AppHost or from `serviceOverrides`, keeps its own settings. So
does one that must export over HTTP (`WithOtlpExporter(OtlpProtocol.HttpProtobuf)`): Deployify sets up the dashboard's gRPC
endpoint only.

On Azure Container Apps, the dashboard always runs one replica, whatever `minReplicas` and `maxReplicas` say for your services: it
keeps telemetry in memory, and telemetry doesn't wake an app that has scaled to zero. To let it scale to zero anyway, set its own
`minReplicas` to `0` under `aca.services`; see [settings per service](/Deployify/targets/azure-container-apps/#settings-per-service).

On other targets, set the variables yourself:

- **Nomad**: a task waits for the address of a service it refers to, and restarts when that moves, so your services would depend
  on the dashboard.
- **AWS ECS**: Service Connect serves only the first port of a service, which is the dashboard's UI.
- **Google Cloud Run** serves one HTTP port per service, and **IIS** and **Host** don't run containers.
- **Plugin targets** aren't covered.

## Who can send telemetry

The OTLP port takes telemetry from anyone who can reach it, so it isn't an external endpoint: Compose doesn't publish it on the
Docker host, and no target makes it public. Your services reach it over the private network. On Nomad it is still a host port, like
those of every service; see [Nomad](/Deployify/targets/nomad/). To reach it from the Docker host itself, set
`compose.publishInternalPorts`, which publishes it on `127.0.0.1`.

## State file

```json
{
  "environments": {
    "prod": {
      "deployDashboard": true,
      "dashboard": {
        "imageTag": "latest",
        "port": 18888,
        "otlpPort": 18889,
        "browserToken": "env:DEPLOYIFY_DASHBOARD_TOKEN"
      }
    }
  }
}
```

## Options

| Option | Default | Description |
|---|---|---|
| `deployDashboard` | `false` | Inject the dashboard into every deployment |
| `dashboard.imageTag` | `latest` | Tag for `mcr.microsoft.com/dotnet/aspire-dashboard` |
| `dashboard.port` | `18888` | Port of the dashboard UI |
| `dashboard.otlpPort` | `18889` | Port that takes telemetry (OTLP over gRPC) |
| `dashboard.browserToken` | `null` | Auth token as `"env:NAME"`. Without one, the dashboard makes up a token each time it starts and writes it to its log |
