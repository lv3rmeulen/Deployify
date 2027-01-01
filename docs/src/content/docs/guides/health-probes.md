---
title: "Health probes"
description: "How Aspire's WithHttpProbe reaches each deployment target: which probes become which checks, their limits, and how to change or turn them off per environment."
---

Give a service its health probes in the AppHost, with Aspire's own `WithHttpProbe`. They then decide when a
[rollout](/Deployify/guides/rollouts/) calls the service healthy, and on most targets when it's restarted:

```csharp
#pragma warning disable ASPIREPROBES001 // experimental in Aspire
builder.AddDotnetProject("api", "../Api/Api.csproj")
    .WithHttpProbe(ProbeType.Readiness, "/health")
    .WithHttpProbe(ProbeType.Liveness, "/alive");
#pragma warning restore ASPIREPROBES001

builder.AddDeployify();
```

Aspire's manifest leaves probes out, so this needs `AddDeployify()` from the
[Deployify.Hosting](/Deployify/guides/aspire-deploy/) package, which writes them into it.

- **Readiness** says whether the service can take traffic. Use a path that checks what it needs, such as its database.
- **Liveness** says whether to restart it. Use a path that doesn't check a database or another service: a restart
  doesn't bring those back, and when one is down every replica would restart.
- **Startup** gives a slow service time to start before liveness counts.

## Before you deploy them

- **The paths have to work in production.** Aspire's ServiceDefaults map `/health` and `/alive` only in the
  Development environment. A service that answers them with a 404 never becomes healthy, or keeps restarting. Only the
  host target and IIS accept a 404, as they accept any status below 500.
- **Aspire's default timing is short**: a call every 5 seconds, 1 second to answer, and 3 failures. A startup probe
  with those gives a service about 20 seconds. Raise `failureThreshold` for one that needs longer.
- Aspire turns down two probes with the same path on one service.

## What each target does with them

| Target | Readiness | Liveness | Startup | Turn off or change |
| --- | --- | --- | --- | --- |
| [Kubernetes](/Deployify/targets/kubernetes/#health-probes), Helm, OpenShift, OVHcloud, GitOps | Readiness probe | Liveness probe | Startup probe | `healthCheckType: "none"` |
| [Azure Container Apps](/Deployify/targets/azure-container-apps/#health-probes) | Readiness probe | Liveness probe | Startup probe | `container.probes` per service |
| [Nomad](/Deployify/targets/nomad/), Nomad + Consul | Check that never restarts | Check that restarts | Least time before a restart | `healthCheckType: "none"` |
| [Cloud Run](/Deployify/targets/cloud-run/) | Readiness probe | Liveness probe | Startup probe | In the AppHost |
| [DigitalOcean](/Deployify/targets/digitalocean/) | `health_check` | `liveness_health_check` | Delays liveness | `HealthCheckPath` |
| [Radius](/Deployify/targets/radius/) | Readiness probe | Liveness probe | Delays liveness | `HealthCheckPath` |
| [Fly](/Deployify/targets/fly/) | The Machine check | Only without readiness | The check's grace period | `HealthCheckPath` |
| [Render](/Deployify/targets/render/) | Only without liveness | The health check | Only without the others | `HealthCheckPath` |
| [Railway](/Deployify/targets/railway/) | Only without liveness | The health check | Only without the others | `HealthCheckPath` |
| [Host](/Deployify/targets/host/), [IIS](/Deployify/targets/iis/) | What the health gate requests | Only without readiness | Only without the others | In the AppHost |
| [Compose](/Deployify/targets/compose/) | The healthcheck | Only without readiness | `start_period` | `generateHealthChecks`, off by default |
| [AWS ECS](/Deployify/targets/aws-ecs/) | Only without liveness | The health check | `startPeriod` | `generateHealthChecks`, off by default |

`deployify explain` shows what each service gets. Run-once jobs get no probes.

### Platforms with one check

Where a platform has a single check, Deployify picks the probe that fits what it does. On Render, Railway and ECS a
failing check also restarts the service, so liveness comes first. With only a readiness probe, Deployify uses that
and warns, since a database that is down then restarts the service. On the others nothing restarts, so readiness
comes first.

### `HealthCheckPath`

On DigitalOcean, Radius, Fly, Render and Railway, `Services.<name>.HealthCheckPath` in an environment's settings wins
over the AppHost: a path replaces the check (on DigitalOcean and Radius, the readiness one), and `""` turns the
AppHost's probes off for that service. On Railway, a check that is already set there stays until you clear it
in its dashboard.

### Checks that run inside the container

Compose and ECS run a command in the container. Deployify writes one that makes the request with `curl`, `wget` or
`bash`, whichever the image has; .NET's default images have `bash`. It is off by default, because an image without
a shell, such as a chiseled .NET image, can't run it and would always be unhealthy. Deployify warns when it leaves
probes out. To turn it on, when every service with a probe has a shell:

```json
"compose": { "generateHealthChecks": true }
```

```json
"ecs": { "generateHealthChecks": true }
```

### Limits

- A probe on a project's `https` endpoint calls its `http` one, since its container serves plain HTTP. For a
  container that serves HTTPS, Cloud Run, DigitalOcean, Radius, Render and Railway can't call it, and Deployify leaves
  the probe out with a warning.
- Cloud Run, Render and Railway only call the service's main HTTP port. Render only calls web services.
- Cloud Run gives a startup probe at most 600 seconds (`failureThreshold` × `periodSeconds`); `plan` stops on a longer
  one. Its readiness probe has no initial delay.
- Timings outside what DigitalOcean and ECS accept are brought within their limits. ECS retries at most 10 times and
  waits at most 300 seconds for a start.
- Render and Railway use their own timing. Railway calls the port in `PORT`, which Deployify sets when there's a check.
