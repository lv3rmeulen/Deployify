---
title: "Jobs (database migrations, scheduled work)"
description: "Run a migration or seed project once on every apply, after what it needs and before the services that wait for it, or a project on a schedule."
---

Many Aspire apps have a project that does one thing and exits, such as applying database
migrations, and services that wait for it to finish:

```csharp
var db = builder.AddPostgres("postgres").AddDatabase("db");

var migrations = builder.AddDotnetProject("migrations", "../Shop.Migrations/Shop.Migrations.csproj")
    .WithReference(db)
    .WaitFor(db);

builder.AddDotnetProject("api", "../Shop.Api/Shop.Api.csproj")
    .WithReference(db)
    .WaitForCompletion(migrations);

builder.AddDeployify();
```

Deployify runs such a project as a **run-once job**. On every `apply`, `ci` and `aspire deploy`:

1. The services the job uses (here `postgres`) are deployed first, and Deployify waits until
   they are healthy.
2. The job runs once, to completion. When there are several jobs, a job that waits for another
   runs after it.
3. Everything else is deployed.

If a job fails or runs out of time, the apply stops. The services after it are not deployed, and
the output shows the end of the job's output. With a [health-gated
rollout](/Deployify/guides/rollouts/), the services deployed before the job are rolled back.

A job's image is built, pushed, pinned by digest, signed and promoted like a service's. Jobs never
appear as services, so `plan` doesn't list them under create, update or removal (also on the
Kubernetes targets, where a job runs in a namespace of its own), and `destroy` doesn't look for them.
When a service becomes a job, the job's first run removes that service (on Helm, by uninstalling its
release, which keeps its volumes), and `prune` leaves the job's name alone.

## Telling Deployify which projects are jobs

Aspire's manifest leaves out `WaitFor` and `WaitForCompletion`. `AddDeployify()` (the
[Deployify.Hosting](/Deployify/guides/aspire-deploy/) package) writes them into the manifest
itself, as an entry of type `deployify.v0`. The Deployify CLI and `aspire deploy` both read it
from there, so with `AddDeployify()` in the AppHost, **every resource another one waits for with
`WaitForCompletion` is a job**. Nothing else needs setting.

Without Deployify.Hosting, or to change what the AppHost says, use `runOnce` in the environment's
service overrides:

```json
"serviceOverrides": {
  "migrations": { "runOnce": true, "jobTimeoutSeconds": 900 },
  "seeder":     { "runOnce": false }
}
```

| Setting | |
|---|---|
| `runOnce: true` | Run it as a job. It runs after the services it uses and before every other service. |
| `runOnce: false` | Deploy it as a service, although the AppHost waits for it with `WaitForCompletion`. |
| `jobTimeoutSeconds` | How long the job may run before the apply stops it and fails. Default 600. |

`plan` lists the jobs, in the order they run:

```
▸ Runs once on every apply
  migrations after postgres; before api
```

`plan --output json` has them under [`jobs`](/Deployify/reference/json-output/#plan).

## Scheduled jobs

A project that has to run at set times, such as a nightly clean-up, can be a scheduled job instead of a service
with a timer. Azure Container Apps is the only target that runs them so far. On any other, a deploy with a scheduled job
stops before anything changes.

```csharp
builder.AddDotnetProject("cleanup", "../Shop.Cleanup/Shop.Cleanup.csproj")
    .WithReference(db)
    .WithDeployifySchedule("0 3 * * *"); // every night at 03:00 UTC

builder.AddDeployify();
```

Locally nothing changes: the project runs when the AppHost starts.

The schedule is a cron expression of five fields, **in UTC**: minute, hour, day of the month, month and day of the week
(0-6 from Sunday, or `MON`). Deployify checks it before it deploys. An environment can set another one, or make a resource a
scheduled job without Deployify.Hosting:

```json
"serviceOverrides": {
  "cleanup": { "schedule": "0 */6 * * *", "jobTimeoutSeconds": 3600 }
}
```

Aspire's own `PublishAsScheduledAzureContainerAppJob("0 3 * * *")` works too on Azure Container Apps: Deployify takes over its
schedule, and `WithDeployifySchedule` and the environment go before it. Retries and time limits from its callback aren't taken over:
`jobTimeoutSeconds` sets the time limit.
A job from `PublishAsAzureContainerAppJob`, which somebody starts by hand, stops the deploy, unless another service waits for it with
`WaitForCompletion`. Say in the environment when it runs: `runOnce: true` for every apply, or a `schedule`.

- **Deploying** creates or updates the job and doesn't start a run. That happens last, when every service is deployed
  and healthy. So a deploy that fails before it leaves the job as it was.
- **A run** may take `jobTimeoutSeconds` (default 1800), after which the platform stops it. A run that fails isn't tried
  again until the next time on the schedule, and doesn't show up in Deployify. Watch the job's executions in Azure.
- **Make it safe to run twice**, and short enough to finish before the next run starts.
- Nothing can wait for it or use its address: both stop the deploy.
- `runOnce: true` runs it on every apply instead, and `runOnce: false` deploys it as a service. An
  environment can't leave it out yet. Where it should hardly ever run, such as in staging, give it a schedule of once a
  year: `"0 0 1 1 *"`.
- **Removing it** from the AppHost doesn't stop it: it keeps running on its schedule until `deployify prune` (or
  `apply --prune`) removes it.
- `deployify rollback` doesn't bring back an earlier version of a job.

## Writing a job

- **Make it safe to run again.** A job runs on every apply, not only when it changed. EF Core's
  `Database.MigrateAsync()` and most migration tools already skip what was applied.
- **Exit when you're done.** Exit code `0` means success; anything else fails the apply. A job
  that keeps running is stopped at `jobTimeoutSeconds`.
- **Don't serve anything.** A job gets the configuration and secrets a service of its name would
  get, but no port, ingress or health check. A service that refers to a job's address is an error.

## What each target runs

| Target | A run is | Notes |
|---|---|---|
| Kubernetes, Helm, OpenShift | a `batch/v1` Job in the job's namespace, `backoffLimit: 0`, deleted a day after it finishes | Applied with kubectl, also on Helm (not as a release). OpenShift runs it under the same pod security as its services. The job container's exit code is the result, and the Job is stopped then, so a sidecar (Dapr, a service mesh's proxy) doesn't keep it running until the timeout. On Vault, the agent renders the secrets once, before the job starts. |
| Docker Compose | `docker compose run --rm` of the job's own compose file (`{output}/{job}/compose.yml`) in the project | It reaches the other services by name. |
| AWS ECS | a standalone task (`ecs run-task`) of the job's task definition, on the services' subnets | A standalone task can't use Service Connect: give the job the database's own address (an RDS endpoint), not a service's name. |
| Azure Container Apps | a Container Apps job (`triggerType: Manual`) in the environment, started once | Its output is in the environment's Log Analytics workspace. The job stays between runs, with its executions' history, and the next run updates it. `prune` removes it once the project is no longer a job, `destroy` removes it, and it is removed when the project becomes a service. A Container App or job of the job's name that this environment didn't deploy stops the run before anything changes. |
| Google Cloud Run | a Cloud Run job, executed once, on the services' network | Secrets come from Secret Manager, pinned like a service's. The job stays between runs, with its executions, and the next run replaces it. `prune` removes it once the project is no longer a job, `destroy` removes it, and it is removed when the project becomes a service. A service or job of the job's name that this environment didn't deploy stops the run before anything changes. |
| Nomad, Nomad + Consul | a `batch` job under the job's name, no restarts or rescheduling | It reads its secrets from `nomad/jobs/{job}` as a service would, and the variable is deleted when the run ends; with Consul Connect it keeps its sidecar and upstreams. Nomad's garbage collector removes the finished batch job. |
| Host | the job's package, run once on the first host in `host.hosts` | No systemd unit or Windows service is installed. On Linux it runs as the deploy user; on Windows as the PowerShell session's account. |
| IIS | the job's package, run once on the server | No site or app pool is created. It runs as the PowerShell session's account, not an app pool identity. |

For [scheduled jobs](#scheduled-jobs), Container Apps uses the same kind of job with `triggerType: Schedule`. A job that
switches between run-once and scheduled is removed and created again, which drops its executions' history.

Plugin targets, Argo CD and Flux, Radius, Railway, Render, Fly.io and DigitalOcean can't run jobs
yet: a deploy with jobs stops before anything changes, with an error naming the job. Set its
`runOnce` to `false` to deploy it as a service, or use the platform's own release step (Fly.io's
`ReleaseCommand`, Render's `PreDeployCommand`).

A project that used to be deployed as a service is cleaned up the first time it runs as a job:
Deployify removes the Deployment, ECS service, Container App, Cloud Run service, Nomad service job,
host service or IIS site that ran it before.

On Nomad, the other way around works too: when a run-once job becomes a service, `apply` first
removes the batch job of its last run. While that run is still going, the apply fails instead of
stopping it halfway.
