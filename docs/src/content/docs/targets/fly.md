---
title: "Fly.io"
description: "Deploying an Aspire app to Fly.io as apps running Machines, with Postgres as Fly Managed Postgres."
---

Target ID: `fly` (a [plugin target](/Deployify/targets/plugins/))

Deploys the Aspire app to a [Fly.io](https://fly.io) organization. Each project and container
becomes a Fly app running Machines, either public on `<app>.fly.dev` or private on the
organization's network at `<app>.flycast`. Postgres containers become
[Managed Postgres](https://fly.io/docs/mpg/) clusters instead of containers.

Deployify talks to the Fly Machines API directly. You don't need flyctl, and Deployify does what
`fly deploy` would otherwise do on your machine: it replaces Machines one strategy at a time, waits
for health checks, and runs release commands.

## Install

The target ships as a plugin, `Deployify.Target.Fly`, which you install as a .NET tool:

```bash
dotnet tool install -g Deployify.Target.Fly
deployify plugin lock fly        # commit deployify-plugins.lock.json
deployify plugin list --check
```

Each release also attaches a signed package for the [plugin index](/Deployify/extending/plugins/#install-from-the-plugin-index).
Once a version is listed there, you can install it from the index instead:

```bash
deployify plugin install fly     # also locks it; commit deployify-plugins.lock.json
```

Deployify reads the API token from the environment and never stores it. Create an organization
token with flyctl:

```bash
export FLY_API_TOKEN="$(fly tokens create org -o acme)"
```

## Configure

```json
"prod": {
  "Target": "fly",
  "ContainerRegistry": "ghcr.io/acme",
  "ImageTag": "v1.2.0",
  "TargetConfig": {
    "fly": {
      "Org": "acme",
      "Project": "shop",
      "PrimaryRegion": "ams",
      "Strategy": "Rolling",
      "Services": {
        "api": {
          "Instances": 2,
          "Regions": ["ams", "iad"],
          "MemoryMb": 1024,
          "HealthCheckPath": "/health",
          "CustomDomains": ["shop.example.com"],
          "ReleaseCommand": "dotnet Shop.Api.dll migrate"
        },
        "search": { "VolumeSizeGB": 10 }
      },
      "Databases": {
        "pg": { "Plan": "basic" }
      }
    }
  }
}
```

| Setting | Default | |
|---|---|---|
| `Org` | `personal` | The Fly organization's slug. |
| `Project` | (required) | The first part of every app name. Fly app names are global across all of Fly, so choose something distinctive. |
| `Environment` | the Deployify environment's name | The second part of every app name. |
| `NamePrefix` | `{project}-{environment}-` | Prefix of every app and cluster name, instead of `Project` and `Environment`. |
| `TokenVariable` | `FLY_API_TOKEN` | The variable holding the API token. |
| `PrimaryRegion` | `iad` | Where Machines, volumes and clusters go unless a service says otherwise, e.g. `ams`, `iad` or `syd`. |
| `DefaultCpuKind` | `shared` | `shared` or `performance`. |
| `DefaultCpus` | `1` | CPUs per Machine. |
| `DefaultMemoryMb` | `512` | Memory per Machine, a multiple of 256 (shared) or 1024 (performance). |
| `DefaultInstances` | `1` | Machines per app. A `serviceOverrides` `Count`, `Services.<name>` and the AppHost's `WithReplicas` win, [in that order](/Deployify/reference/state-file/#replicas). |
| `Strategy` | `Rolling` | How `apply` replaces the Machines of an app that changed: `Rolling`, `Canary`, `BlueGreen` or `Immediate`. See [Strategies](#strategies). |
| `Images` | `FlyRegistry` | Where Machines pull the images Deployify builds. See [Images](#images). |
| `Services.<name>` | | See [Apps](#apps). |
| `Databases.<name>` | | See [Databases](#databases). |
| `Adopt` | | Resources whose app already exists in the organization, under the name Deployify would give it, that Deployify may take over. |
| `DeployTimeoutMinutes` | `10` | How long `apply` waits for an app's Machines to become healthy, release command included. |
| `DatabaseTimeoutMinutes` | `20` | How long `apply` waits for a new Managed Postgres cluster. |

## Apps

| In the AppHost | On Fly |
|---|---|
| A project or container with an external HTTP endpoint | A **public** app: HTTPS on `<app>.fly.dev` (and any custom domain), plus a private Flycast address |
| A project or container with other endpoints | A **private** app, with only a Flycast address |
| A project or container without endpoints | An app with no services, such as a worker |

You can set `Services.<name>.Expose` to `Public`, `Private` or `None` to choose the kind yourself.

| `Services.<name>` | |
|---|---|
| `Expose` | `Public`, `Private` or `None`. |
| `Instances` | Machine count. |
| `Regions` | The regions the Machines are spread over, in turn (default: the primary region). Three Machines over `["ams", "iad"]` puts two in `ams` and one in `iad`. |
| `CpuKind`, `Cpus`, `MemoryMb` | The Machine size, instead of the defaults. `plan` checks it against Fly's limits. |
| `HealthCheckPath` | An HTTP path Fly checks. A Machine only counts as healthy once its check passes. Default: the AppHost's [health probe](/Deployify/guides/health-probes/); `""` for no check. |
| `AutoStop` | `Off` (the default), `Stop` or `Suspend`. Fly Proxy stops idle Machines and starts them again on the next request. |
| `MinMachinesRunning` | With `AutoStop`, how many Machines stay running in the primary region. |
| `CustomDomains` | Custom domains of a public app. Fly issues the certificate once each domain's DNS record points at the app (`fly certs check <domain> --app <app>` shows what's missing). |
| `ReleaseCommand` | A command run before any Machine is updated, such as database migrations. See [Release commands](#release-commands). |
| `VolumeSizeGB` | Size of each Machine's volume, for a resource with a volume in the AppHost (default 1). Volumes can only grow. |
| `VolumeMountPath` | Where the volume is mounted, instead of the volume's target path. |

Apps call each other through Fly Proxy on the organization's private network, at
`http://<app>.flycast:<port>`. Fly app names are known before anything is created, so references
such as `{catalog.bindings.http.url}` resolve to their final addresses in `generate` and `plan`
too. Every app with endpoints gets a Flycast address, and Fly Proxy forwards each endpoint's port,
with HTTP handling for HTTP endpoints and as plain TCP for the rest (Redis, for example).

A public app also gets a shared IPv4 and an IPv6 address, and its HTTP endpoint is served on 443
(port 80 redirects to HTTPS). Fly routes all of an app's services on its public addresses, so the
endpoint ports themselves are reachable over the public IPv6 address too. `plan` warns when that
includes an endpoint other than the HTTP one.

A container's entrypoint and `args` become the Machine's command. An argument that holds a secret
is refused, because anyone in the organization can read a Machine's config; pass it in an
environment variable instead.

### Variables and secrets

Plain values go into the Machine config. Values that hold a secret (a secret parameter, a database
password) become app secrets, which Fly injects into the Machines as environment variables.
Deployify owns all of an app's secrets: `apply` deletes any secret that the AppHost doesn't set,
apart from `DEPLOYIFY_OWNER` (see [Ownership](#ownership-destroy-and-prune)). When secrets change,
the Machines restart with the new values, and Deployify tells Fly not to start them with the old ones.

`plan` compares secret values when the token may read them back. When it can't, `plan` says so,
and every `apply` sets the secrets again and restarts the app's Machines.

### Volumes

A resource with a volume in the AppHost gets a volume per Machine, mounted at the volume's target
path. A Fly volume belongs to one Machine, so Machines of the same app don't share data. A Machine
mounts one volume, so further volumes are dropped with a warning. Removing an app with `destroy`
or `apply --prune` deletes its volumes with it.

### Images

Fly pulls public images from any registry, but private images only from its own registry. With
`Images` set to `FlyRegistry` (the default), Deployify pushes the images it builds to
`ContainerRegistry` as usual. `apply` then copies each one into the app's own repository,
`registry.fly.io/<app>`, by digest, using crane, skopeo or docker buildx (whichever is installed).
It signs that tool in to registry.fly.io with the API token, as `fly auth docker` does.

`ContainerRegistry` itself can't be registry.fly.io, because Fly's registry holds one repository per
app, named after the app. Set `Images` to `Direct` to have Machines pull straight from
`ContainerRegistry`, which only works for public images.

## Strategies

| `Strategy` | What `apply` does for an app that changed |
|---|---|
| `Rolling` | Creates any new Machines first, then updates the others one at a time, each healthy before the next. If one fails, the Machines it already updated go back to their previous config. |
| `Canary` | Starts one extra Machine with the new version. If it becomes healthy, it is removed and a rolling update follows; if not, nothing changes. |
| `BlueGreen` | Starts a full set of new Machines next to the old ones. Once all are healthy the old ones are destroyed; if any fails, the new ones are removed. Not for apps with a volume. |
| `Immediate` | Updates every Machine at once, then waits for them. |

An app's first deploy always starts all its Machines at once. Apps with a volume get a rolling
update when `Strategy` is `Canary`. A Machine counts as healthy once it runs the new version and all
its checks pass. `apply` waits up to `DeployTimeoutMinutes` per app.

A Machine can't gain or lose a volume through an update. When the AppHost adds or removes one, the
Machine is replaced: the new one is created first, and the old one is destroyed with its volume left
in place.

These strategies are about replacing Machines within one `apply`. Deployify's own
[canary and blue-green rollouts](/Deployify/guides/rollout-strategies/), which shift traffic step by
step across `deployify apply` runs, aren't supported on Fly yet.

### Rollouts

`apply`, `ci` and `aspire deploy` deploy one app at a time, as
[health-gated rollouts](/Deployify/guides/rollouts/): each app with its `Strategy`, and the next only
once every Machine of the last one runs the new config and passes its checks. When an app fails, the
apps that rolled out before it are put back:

- Each Machine goes back on the config it had: Machines the rollout updated are updated back, ones it
  added are destroyed, and ones it replaced (blue-green) are started again.
- Fly doesn't version secrets, so a secret the rollout changed keeps its new value.
- An app the rollout created is deleted.
- `deployify rollback` uses the same rollback.

### Release commands

`ReleaseCommand` runs in a temporary Machine with the new image, variables and secrets, before any
Machine of the app changes. It only runs when the app has something to update. The command is split
like a shell would split it, but isn't run by a shell. If it exits with anything other than 0, the
app isn't updated and `apply` reports the exit code. The temporary Machine is always destroyed.

## Databases

A Postgres container isn't deployed as a container. Deployify creates a Managed Postgres cluster
with the same name an app would get, waits until it is ready, and creates the databases the AppHost
adds with `AddDatabase`. A Managed Postgres cluster holds several databases, so one `AddPostgres`
with two databases is one cluster. References to the server and its databases resolve to the
cluster's real address and the credentials of its `fly-user` user:

```text
ConnectionStrings__appdb = Host=direct.<id>.flympg.net;Port=5432;Username=fly-user;Password=…;Database=appdb
```

References to the server's host, port and password parameter resolve to the cluster's values too,
and so do the connection properties Aspire adds for each reference, such as `APPDB_URI`. The
Postgres password from the AppHost isn't used. Deployify also records which apps use the cluster,
as `fly mpg attach` does, so the Fly dashboard shows it.

| `Databases.<name>` | |
|---|---|
| `Mode` | `Managed` (the default) or `Container`, which deploys the container as a private app, with a volume when the AppHost gives it one. |
| `Plan` | `dev-256`, `basic` (the default), `starter`, `launch` or `scale`. |
| `Region` | The cluster's region, instead of the primary region. Managed Postgres isn't offered in every region. |
| `Version` | Postgres major version. Defaults to the container image's. |
| `DiskSizeGB` | Storage. Defaults to the plan's. |
| `UsePooler` | Connect through the cluster's PgBouncer instead of straight to the primary. The pooler runs in transaction mode, which some clients and migrations don't support. |

Deployify never changes a cluster's plan or deletes one on `apply`; `plan` warns when the plan in
the config differs from the live one. Redis and other containers run as private apps.

## Ownership, destroy and prune

Deployify only changes or deletes apps it created for this environment. It creates each app with an
app secret, `DEPLOYIFY_OWNER`, that holds the name prefix. When an app of the name Deployify would
use already exists without it, `plan` and `apply` stop, unless the resource is listed in `Adopt`.
They also stop when the name is taken outside your organization, which Fly reports because app names
are global, or when the app belongs to another Deployify environment.

`destroy` and `apply --prune` delete the environment's apps that the AppHost no longer has, with
their Machines, volumes, addresses and certificates. `destroy` keeps Managed Postgres clusters with
their data unless you pass `--volumes`. Clusters carry no marker, so `--volumes` deletes the
clusters whose name starts with the prefix, but skips any cluster that an app of another
environment uses.

## Plan

`plan` reads each app's Machines, secrets, addresses, certificates and volumes. It compares Machine
count, regions, image, size, variables, secrets, custom domains, addresses and volume sizes. Each
Machine also carries a hash of the config Deployify gave it, so a Machine on an older config shows
up even for a setting the comparison doesn't list. Fly has no price API, so there's no cost
estimate.

`apply` only touches an app when something changed, and leaves an app that's up to date alone.

`generate` writes `deployify-output/<prefix>.fly.json`, what will be deployed with secrets masked,
and a `fly.toml` per app under `deployify-output/fly/`. That's for deploying an app with flyctl
instead of Deployify. It lists the secrets to set first, but not their values.

## Logs

`deployify logs <service>` reads the app's recent logs through Fly's logs API, the one `fly logs`
uses. `--follow` asks for new lines every two seconds. Each line names its Machine and region.

## Not supported (yet)

- Deployify's step-by-step canary and blue-green rollouts. The `Strategy` setting covers replacing
  Machines within one `apply`.
- Upstash Redis and Tigris storage: Redis runs as a private app.
- Process groups, Fly Machines' `files`, statics, scheduled Machines and autoscaling by metrics.
- Dapr sidecars.
