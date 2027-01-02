---
title: "Render"
description: "Deploying an Aspire app to Render, with Postgres and Redis as Render Postgres and Render Key Value."
---

Target ID: `render` (a [plugin target](/Deployify/targets/plugins/))

Deploys the Aspire app into one environment of a [Render](https://render.com) project. Projects and
containers become image-backed Render services. Postgres containers become Render Postgres
databases, and Redis and Valkey containers become Render Key Value instances, instead of
containers.

## Install

The target ships as a plugin, `Deployify.Target.Render`, which you install as a .NET tool:

```bash
dotnet tool install -g Deployify.Target.Render
deployify plugin lock render     # commit deployify-plugins.lock.json
deployify plugin list --check
```

Each release also attaches a signed package for the [plugin index](/Deployify/extending/plugins/#install-from-the-plugin-index).
Once a version is listed there, install it from the index instead:

```bash
deployify plugin install render  # also locks it; commit deployify-plugins.lock.json
```

Deployify reads the API key from the environment and never stores it. Create one under
**Account Settings → API Keys** in the Render Dashboard:

```bash
export RENDER_API_KEY=rnd_...
```

## Configure

```json
"prod": {
  "Target": "render",
  "ContainerRegistry": "ghcr.io/acme",
  "ImageTag": "v1.2.0",
  "TargetConfig": {
    "render": {
      "Project": "shop",
      "Region": "frankfurt",
      "DefaultPlan": "starter",
      "RegistryCredentialsVariable": "GHCR_PULL",
      "Services": {
        "api": { "Instances": 2, "Plan": "standard", "HealthCheckPath": "/health", "CustomDomains": ["shop.example.com"] },
        "search": { "DiskSizeGB": 10 }
      },
      "Databases": {
        "pg": { "Plan": "basic_1gb" },
        "cache": { "MaxmemoryPolicy": "allkeys_lru" }
      }
    }
  }
}
```

| Setting | Default | |
|---|---|---|
| `Project` | `deployify` | The Render project. |
| `Environment` | the Deployify environment's name | The environment in the project that everything is deployed into. |
| `CreateProject` | `true` | Create the project and environment on `apply` when they don't exist. With `false`, `plan` and `apply` stop instead. |
| `NamePrefix` | `{project}-{environment}-` | Prefix of every service and database name, so names stay unique in the workspace. |
| `OwnerId` | the only workspace | The Render workspace (`tea-…`). Needed when the API key can see more than one. |
| `TokenVariable` | `RENDER_API_KEY` | The variable holding the API key. |
| `Region` | `oregon` | `oregon`, `ohio`, `virginia`, `frankfurt` or `singapore`. Render can't move a service or database once it exists. |
| `DefaultPlan` | `starter` | Instance type of every service, e.g. `starter`, `standard`, `pro`. |
| `DefaultInstances` | `1` | Instance count. A `serviceOverrides` `Count`, `Services.<name>` and the AppHost's `WithReplicas` win, [in that order](/Deployify/reference/state-file/#replicas). |
| `Services.<name>` | | See [Services](#services). |
| `Databases.<name>` | | See [Databases](#databases). |
| `DatabaseIpAllowList` | none | CIDR blocks allowed to reach the databases from outside Render. Empty means only services on Render's private network. |
| `RegistryCredential` | | The name of a registry credential that already exists in the workspace. |
| `RegistryCredentialsVariable` | | A variable holding `username:token` for the registry in `ContainerRegistry`. Deployify keeps a registry credential named `{prefix}registry` up to date with it. |
| `Adopt` | | Resources whose service or database already exists outside the environment, under the name Deployify would give it, and that Deployify may take over. |
| `DeployTimeoutMinutes` | `20` | How long `apply` waits for the deploys it starts. |
| `DatabaseTimeoutMinutes` | `20` | How long `apply` waits for a new database to become available. |

## Services

| In the AppHost | On Render |
|---|---|
| A project or container with an external HTTP endpoint | A **web service**, public on its `onrender.com` subdomain |
| A project or container with other endpoints | A **private service**, reachable only on the private network |
| A project or container without endpoints | A **background worker** |

Set `Services.<name>.Type` to `Web`, `Private` or `Worker` to choose yourself. Render can't change
the type of a service that exists, so `plan` stops when the type changes; delete the service first.

| `Services.<name>` | |
|---|---|
| `Type` | `Web`, `Private` or `Worker`. |
| `Plan` | Instance type. Private services and workers can't use `free`. |
| `Instances` | Instance count. |
| `HealthCheckPath` | The path Render checks before a new deploy of a web service takes traffic. Default: the AppHost's [health probe](/Deployify/guides/health-probes/); `""` for no check. |
| `CustomDomains` | Custom domains of a web service. Render serves each one once its DNS record points at the service. |
| `RenderSubdomain` | `false` turns off the web service's `onrender.com` subdomain. |
| `DiskSizeGB` | Size of the disk for a resource with a volume (default 1). Disks can only grow. |
| `DiskMountPath` | Where the disk is mounted, instead of the volume's target path. |
| `PreDeployCommand` | A command Render runs in the new image before it takes traffic, such as database migrations. |

Services call each other on Render's private network at `http://<hostname>:<port>`. Render assigns
the hostname when it creates a service (`shop-prod-catalog-x1y2`), so `apply` creates services
after the services they use, and Aspire's `{catalog.bindings.http.url}` references resolve to the
real addresses. When two services use each other, the one created first is redeployed with the
other's hostname. Before the services exist, `generate` and `plan` show `http://shop-prod-catalog:9000`.

A web service gets `PORT` set to its HTTP port, which is where Render sends public traffic. Render
handles HTTPS, so the project's `https` endpoint isn't used.

A resource with a volume in the AppHost gets a persistent disk at the volume's target path. Render
attaches one disk per service, so further volumes are dropped with a warning. A service with a disk
runs one instance, and Render stops the old instance before it starts the new one, so its deploys
have a short gap. `apply` never removes a disk; deleting the service with `destroy` or
`apply --prune` deletes its disk with it.

Deployify owns every environment variable of its services: `apply` sets them to what the AppHost
and `serviceOverrides` give, which removes a variable added in the Render Dashboard.

### Images

Images Deployify builds are pushed to `ContainerRegistry`. Render pulls public images from any
registry. For a private registry, set `RegistryCredentialsVariable` (or `RegistryCredential`);
Render keeps credentials for Docker Hub, GitHub Container Registry, GitLab, Amazon ECR and Google
Artifact Registry. A credential is only used for images in its own registry, so a Docker Hub image
next to your GHCR images is pulled without one. When `publish` recorded a digest, the service
runs that exact image.

## Databases

A Postgres or Redis container isn't deployed as a container. Deployify creates a Render database
in the same environment and region, waits for it to become available, and points every reference
to it at its internal connection details:

```text
ConnectionStrings__appdb = Host=dpg-…-a;Port=5432;Username=appdb_user;Password=…;Database=appdb
ConnectionStrings__cache = red-…:6379
```

References to the server's host, port and password parameter (`{pg.bindings.tcp.host}`,
`{pg-password.value}`) resolve to Render's values too, and so do the connection properties Aspire
adds for each reference, such as `APPDB_URI`. The Postgres and Redis passwords from the AppHost
aren't used. Values that carry a password are secrets: the file Deployify writes,
`deployify-output/<prefix>.render.json`, masks them.

| `Databases.<name>` | |
|---|---|
| `Mode` | `Render` (the default) or `Container`, which deploys the container as a private service, with a disk when the AppHost gives it a volume. |
| `Plan` | For Postgres, e.g. `basic_256mb` (the default), `basic_1gb` or `pro_4gb`; for Key Value, `starter` (the default), `standard` or `pro`. |
| `Version` | Postgres major version. Defaults to the container image's, else 17. |
| `DiskSizeGB` | Postgres storage. |
| `HighAvailability` | A Postgres standby. Needs a Pro plan or higher. |
| `MaxmemoryPolicy` | Key Value eviction policy, e.g. `allkeys_lru` for a cache. |

A Render Postgres instance holds one database, named after the `AddDatabase` child, so an
AppHost that adds two databases to one server needs a second `AddPostgres`. Deployify creates
databases but never resizes or deletes them on `apply`; `plan` warns when a plan in the config
differs from the live one.

## Ownership, destroy and prune

Deployify only changes or deletes what is in its Render environment. When a service or
database of the name Deployify would use already exists elsewhere in the workspace, `plan` and
`apply` stop, unless the resource is listed in `Adopt`; then `apply` moves it into the environment
and takes it over.

`destroy` and `apply --prune` delete the environment's services that the AppHost no longer has.
`destroy` keeps Render Postgres and Key Value with their data unless you pass `--volumes`, and
always keeps the project, the environment and the registry credential.

## Plan

`plan` reads the environment and compares each service's type, region, image, plan, instance
count, health check path, disk, custom domains and environment variables. Render returns secret
values, so a changed secret shows up, as `(secret, changed)`. Render has no price API, so there's
no cost estimate.

`plan` also looks at which deploy is live. Render keeps the settings it was sent when a deploy
fails or is rolled back, so a service whose live deploy is a rollback, or is older than its newest
deploy, shows as changed (`deploy`), and the next `apply` deploys it again.

`apply` only deploys a service when something changed. It sends the new settings and variables
first and then starts one deploy of the image, so a change never deploys twice.

## Logs

`deployify logs <service>` reads the service's application logs through Render's logs API, and
`--follow` asks for new lines every two seconds.

## Rollouts

`apply`, `ci` and `aspire deploy` deploy one service at a time, as
[health-gated rollouts](/Deployify/guides/rollouts/), and wait for each deploy to go live:

- A deploy that fails to build, start or pass its health check never takes traffic: Render keeps the
  previous one live, and Deployify reports the service as reverted by the platform. The services
  that rolled out before it are rolled back.
- A rollback uses Render's own rollback to the deploy that served before the rollout, which brings
  back its image, start command, instance count and environment variables (not its plan, disk or
  custom domains). A service the rollout created is deleted.
- `deployify rollback` uses the same rollback.

Give a web service a [health probe](/Deployify/guides/health-probes/) in the AppHost, or set `HealthCheckPath`, so Render checks
it before switching traffic.

## Not supported (yet)

- Canary and blue-green: Render has no traffic splitting.
- Container `args`: Render runs the image's own command. Deployify warns about them.
- Blueprints (`render.yaml`), preview environments, cron jobs, Dapr sidecars and autoscaling.
