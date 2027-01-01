---
title: "Nomad"
description: "Deploying an Aspire app to Nomad with Deployify."
---

:::tip
Using Consul only for service discovery? Use `Nomad` with `serviceProvider: consul`
(`deployify init --target Nomad --nomad-service-provider consul`). The
[`NomadConsul` target](/Deployify/targets/nomad-consul/) is for a full Consul Connect service mesh.
:::

Target ID: `Nomad`

Generates one job file per service (`<service>.nomad.json`) using the Docker driver, and submits
it through the Nomad HTTP API. A job file is the JSON that Nomad's job API takes, so you can also
run one by hand with `nomad job run -json api.nomad.json`. When `registryPassword` is set, the
file holds a placeholder instead of the password, which Deployify fills in when it submits the job.
A job that reads secrets can't be run by hand: its template names the revision of the secrets with
a placeholder too, which only `plan` and `apply` fill in.

```json
"targetConfig": {
  "nomad": {
    "address": "http://localhost:4646",
    "token": "env:NOMAD_TOKEN",
    "namespace": "default",
    "datacenters": ["dc1"],
    "deploymentMode": "Docker",
    "healthCheckType": "tcp",
    "internalHostNetwork": "private",
    "registryUsername": "myuser",
    "registryPassword": "env:REGISTRY_PASSWORD"
  }
}
```

Init flags: `--nomad-address`, `--nomad-token`, `--nomad-namespace`, `--nomad-datacenter`

Notes:

- **Networking.** Each Docker or Podman task gets dynamic host ports from Nomad, mapped to the
  ports the container listens on (from the AppHost, or from `basePort`, default 8080). Services
  find each other through the service catalog, so jobs can run on any node, several on one node,
  and next to their canaries: a reference such as `{api.bindings.http.url}` is written into the
  task's template, which looks up an instance of `api` (`nomadService`, or Consul's `service`
  when `serviceProvider` is `consul`) when the task starts and takes its address and host port,
  which the service registers as a `deployify-port-<label>` tag. With several instances of `api`, each
  allocation picks one by a stable hash, so callers spread over them. If the one it uses moves, or a new
  one suits it better, the task restarts with the new address. While a dependency has no registered instance at all, a running task
  keeps the address it has, and a new one waits to start: Nomad then shows
  `Missing: nomad.var.block(nomad/jobs/<job>/<service>/<service>…)` for the task, a variable that never
  exists. A dependency with `count` 0 isn't waited for. This needs `registerServices` (on by default) and Nomad 1.4 or
  later. A load balancer in front of the services reads them from the catalog the same way.
  Container `args` can't be templated, so a service address in `args` stays on `localhost`;
  pass it as an environment variable instead (see [known limitations](/Deployify/reference/known-limitations/#nomad-container-args)).
- **Fixed ports.** A task keeps host networking and fixed host ports when you set
  `"fixedPorts": true` (for a load balancer or firewall that expects a service on a known port of
  every node), when its service has a Dapr sidecar (which reaches it on localhost), with
  `"registerServices": false` (services then reach each other on `localhost:<port>`, which only
  works on a single node), and in `raw_exec` mode. Two services on the same fixed port never share
  a node (Deployify warns), and such a service has no canary or blue-green.
- **Dapr.** A Dapr sidecar shares the host network with its app, so each one gets its own HTTP,
  gRPC and metrics ports, which the job reserves, and the app gets `DAPR_HTTP_PORT` and
  `DAPR_GRPC_PORT`. `dapr.componentsPath` and `dapr.configPath` are either paths on the clients
  (starting with `/`, mounted into the sidecar) or files next to `deployify-state.json` that are
  shipped in the job. See [Dapr on Nomad](/Deployify/guides/dapr/#ports-on-nomad).
- **Exposure.** Without a service mesh, every host port is reachable at the node's address. Set
  `internalHostNetwork` to the name of a Nomad client `host_network` (such as a private network)
  to put the ports of bindings that the AppHost doesn't mark external there, so only external
  ones listen on the default network. A service with ports on both also registers each port's
  address, as a `deployify-addr-<label>` tag, and callers use the address of the port they call; a
  load balancer that reads the catalog should too, as the service's own address is that of its first
  HTTP port. For mTLS and intentions between services use the
  `NomadConsul` target.
- **Health checks.** `healthCheckType` is `tcp` (default), `http` (uses `healthCheckPath`,
  default `/health`) or `none`, for every service. Aspire's `MapDefaultEndpoints()` only maps `/health` in the
  Development environment, so `http` checks fail in production unless you map it yourself. Any
  other value is an error, so a typo can't deploy without the check you meant. A service without an
  HTTP endpoint gets a TCP check on its first TCP port, also with `http`, and one with only UDP ports
  gets none. Without a check, a rollout only waits for the tasks to keep running for `minHealthyTime`.
- **Restarts.** Nomad restarts a task whose check fails three times in a row, but not within
  `healthyDeadline` (see below) of its start, so a service that starts slowly, or whose image takes long
  to pull, gets the time it needs. A task that hangs in that time isn't restarted either: set
  `healthCheckGrace`, such as `"healthCheckGrace": "1m"`, to have Nomad step in sooner.
- **Health probes per service.** Aspire's `WithHttpProbe` in the AppHost gives one service HTTP checks of its own:

  ```csharp
  #pragma warning disable ASPIREPROBES001 // experimental in Aspire
  builder.AddDotnetProject("api", "../Api/Api.csproj")
      .WithHttpProbe(ProbeType.Readiness, "/health")
      .WithHttpProbe(ProbeType.Liveness, "/alive");
  #pragma warning restore ASPIREPROBES001

  builder.AddDeployify();
  ```

  This needs `AddDeployify()`, since Aspire's own manifest leaves probes out, and `registerServices`. The paths
  have to work in production, as above.
  - **Readiness** becomes a check that a rollout waits for and that never restarts the task. **Liveness** becomes one
    that restarts it after `failureThreshold` failures. The check of `healthCheckType` keeps doing the half the AppHost
    leaves out, and is gone when the AppHost has both. `"healthCheckType": "none"` turns all of them off.
  - **Startup**: Nomad has no such probe, so its path isn't called. The time it allows (`initialDelaySeconds` plus
    `periodSeconds` × `failureThreshold`) is the least a task gets before a failing check restarts it, also when
    `healthCheckGrace` is shorter. A rollout still gives a task no more than `healthyDeadline`.
  - `successThreshold`, and the `failureThreshold` of a readiness probe, only work with Consul
    (`"serviceProvider": "consul"`, or the `NomadConsul` target). Nomad's own services have neither, and change state on
    every result.
  - A probe on a project's `https` endpoint calls the `http` one, since its container serves plain HTTP. On a
    container it calls HTTPS, without checking the certificate.
- **Update timings.** Every job's update block waits `minHealthyTime` (default `30s`) before a new
  allocation counts as healthy, gives it `healthyDeadline` (`10m`) to get there, and fails the
  deployment when no allocation has become healthy for `progressDeadline` (`15m`, `0` for no
  deadline). Set them, as Go durations, in an `update` block, such as
  `"update": { "healthyDeadline": "20m", "progressDeadline": "30m" }`; the ones you leave out keep
  their defaults. Each must be shorter than the next. Deployify waits `--health-timeout` (600
  seconds by default) for each service, so raise it with a longer `healthyDeadline`.
- **CPU and memory.** Each task reserves `defaultCpu` MHz and `defaultMemory` MB (256 each). A
  service that needs more or less gets its own in `services`, keyed by its name in the AppHost,
  such as `"services": { "api": { "cpu": 500, "memory": 1024, "memoryMax": 2048 } }`. `memoryMax`
  (Nomad's `memory_max`) lets the task use more memory when its node has it to spare; the cluster
  must allow memory oversubscription. Settings for a name the AppHost doesn't have are ignored, with
  a warning. A Dapr sidecar reserves `defaultDaprCpu` MHz and `defaultDaprMemory` MB (50 and 64);
  a service's `dapr` block takes the same three settings for its own sidecar, such as
  `"services": { "api": { "dapr": { "memory": 128, "memoryMax": 256 } } }`.
- **Private registries.** `registryUsername` / `registryPassword` add an `auth` block for
  images on the registry they are for: `registryServer` when set (such as
  `"https://myregistry.azurecr.io"`), otherwise the registry in `containerRegistry`, otherwise
  Docker Hub. Images on any other registry, such as Aspire's `docker.io/library/postgres`, get no
  credentials, because a registry turns down credentials meant for another one even for a public
  image. If `registryPassword` is empty, `DEPLOYIFY_REGISTRY_PASSWORD` is used. `registryAuth`
  says how the tasks get the password:
  - `Secret` (the default, Nomad 1.11 or later): the job says `${secret.registry.password}`, and a
    task `secret` block reads it from the Nomad Variable `nomad/jobs/<job>/<job>`, which `apply`
    writes and the task's workload identity can read. The password is never in the job, so reading
    the job doesn't reveal it. Nomad passes the value through an unquoted env file, so a password
    with `#`, a quote, a control character, or a space at either end is refused; use a token
    without one, or another mode. On an older Nomad, `plan` and `apply` stop and say to pick another mode.
  - `JobSpec`: the password is filled into the job when it is sent to Nomad (the job file on disk
    holds a placeholder). Anyone who can read the job in Nomad can read the password.
  - `Client`: no `auth` block; the Nomad clients pull with their Docker or Podman plugin
    configuration (`plugin "docker" { config { auth { config = "/root/.docker/config.json" } } }`,
    or a credential helper), so the password never reaches Nomad at all.
- **Secrets.** Secret parameters go to the job's Nomad Variable (`nomad/jobs/<job>`) and the
  task's template reads them, so they never appear in a job file. Each set of values is a revision
  (`r<n>__<KEY>`) that only the job version deployed with it reads: new secrets roll out with the
  job, as a rolling update or canaries, instead of restarting the running allocations, `plan`
  shows the job as changed, and a version that `auto_revert` goes back to keeps its old secrets.
  The newest 5 revisions are kept, plus any the running version still reads.
  Secrets, and variables that hold another service's address, reach the task through an env
  file that Nomad reads with go-envparse. Deployify writes each value there as a quoted string,
  so `#`, quotes, backslashes and newlines arrive as they are. Their names must start with a letter
  or `_` and contain only letters, digits, `_`, `.` and `/`; `generate` refuses any other name.
- **Entrypoint and args.** A container's entrypoint and args from the AppHost (`WithEntrypoint`,
  `WithArgs`) become the task's `entrypoint` and `args`, replacing the image's `ENTRYPOINT` and `CMD` as
  Docker does. Shell syntax such as `$PORT` or `${PORT:-8080}` reaches the container's shell as written.
  Nomad fills in a `${NAME}` that the service's environment has and its own references, such as
  `${NOMAD_ALLOC_ID}` or `${node.datacenter}`. In `raw_exec` mode it fills in every `${NAME}`, also from the
  node's environment, and one that isn't set fails the task.
- **Volumes.** Each volume in the AppHost becomes a Nomad host volume of the same name, which
  `apply` creates on Nomad 1.10 or later unless `createVolumes` is `false`; the service then always
  runs on that volume's node. See [Volumes](#volumes).
- **Ownership.** Generated jobs carry `meta { deployify-managed = "true" }`; `plan` only ever
  proposes deleting jobs with that marker. Nor does Deployify replace a job without it: when a job
  with a service's name already exists in the namespace (running or stopped) and Deployify didn't
  create it, `plan` reports the service as unknown and `apply` refuses it, and a run-once job of
  that name doesn't run. Rename the service, stop and purge that job, or hand it to Deployify by
  adding `deployify-managed = "true"` to its meta.

## Sharing a namespace

A job is named after its service, so two environments in one Nomad namespace would replace each
other's jobs. `jobPrefix` keeps them apart: with `"jobPrefix": "pr-42"`, the service `api` runs as the
job `pr-42-api`. Its service registration, Nomad Variables (`nomad/jobs/pr-42-api`), rollback copies and
host volumes carry the prefix too, and its services look each other up by those names. Commands,
settings and the dashboard keep using the service's own name, `api`; `deployify explain` shows the job's.

`env add --extends`, which the GitHub Action uses for PR environments, gives each new environment its
own name as the prefix (`pr-42`, or `pr-42-shop` when the base has the prefix `shop`). Set it yourself in
`targetConfig.nomad.jobPrefix` or with `deployify env set <name> --nomad-job-prefix`. It takes lowercase
letters, digits and single `-`, and a prefixed name can have 63 characters. Changing the prefix of a
deployed environment makes new jobs and new, empty volumes, and leaves the old ones: run `destroy` first.

A prefixed job records its prefix in its meta as `deployify-job-prefix`. Only a job with exactly the
environment's prefix is its own, so `plan`, `prune` and `destroy` leave other environments' jobs alone,
and `apply` refuses to replace one.

What the prefix doesn't separate:

- **Fixed host ports.** Environments whose services take the same fixed port (a Dapr sidecar,
  `fixedPorts`, `registerServices: false` or `raw_exec`) can't share a node, so each needs a node of its own.
- **Host volumes from the clients' configuration.** With `"createVolumes": false`, each environment's
  volumes must be configured under their prefixed names.
- **Dapr app IDs.** They stay as the AppHost has them, because the apps call each other by them.

## Volumes

Each volume a resource has in the AppHost (`WithVolume`, `WithDataVolume`) becomes a Nomad host
volume of the same name, which the job's group asks for and its task mounts. `deployify explain`
lists each service's volumes and where they are mounted. Bind mounts are left out with a warning,
as they name files on your machine, and `raw_exec` tasks can't mount volumes.

**Creating them.** `apply` (and a run-once job) creates each host volume Nomad doesn't have yet in
the job's namespace, on a node in `datacenters`, and waits until it is ready. It uses Nomad's
built-in `mkdir` plugin, which makes a directory in that node's `host_volumes_dir`. This needs
Nomad 1.10 or later and a token with `host-volume-create` (or `host-volume-write`) in the namespace.
A host volume that already exists with that name is used as it is, so you can create one yourself
first, with any `single-node` access mode (`single-node-reader-only` only for services that mount it
read-only). With `single-node-single-writer`, Nomad places nothing else that mounts the volume next to
an instance that writes to it. A new volume gets the capabilities `single-node-writer` and
`single-node-reader-only`, for services that mount it writable and read-only.

**File ownership.** `mkdir` creates the directory with mode `0700`, owned by the user the Nomad
client runs as, usually root. An image that starts as root and hands its data folder to its own
user works with that. A container that runs as another user from the start, such as a .NET app
image running as its `app` user, can't write to it. Create the volume yourself, before `apply`,
with the owner the container runs as:

```hcl
# nomad volume create pg-data.volume.hcl
type      = "host"
name      = "app.apphost-0a1b2c3d4e-pg-data"   # the name `deployify explain` shows
namespace = "default"
plugin_id = "mkdir"
parameters = {
  mode = "0750"
  uid  = 1654
  gid  = 1654
}
capability {
  access_mode     = "single-node-writer"
  attachment_mode = "file-system"
}
```

**Configuring them on the clients instead.** With `"createVolumes": false`, Deployify creates
nothing, and each host volume must exist, either created by you as above, with a token that has
`host-volume-read` for Deployify, or in a Nomad client's configuration, under the same name:

```hcl
client {
  host_volume "app.apphost-0a1b2c3d4e-pg-data" {
    path      = "/srv/volumes/pg-data"
    read_only = false
  }
}
```

Use this on Nomad before 1.10, or to put the data on a disk you choose.

**One node.** A host volume lives on one node, so the service only ever runs there: if that node
goes down, the service stays down until it comes back, and Nomad won't move the data. Every
allocation of a service with a `count` above 1 runs on that node and shares the volume (Deployify
warns). A service with a writable volume has no canary or blue-green, because the new version would
run next to the old one and write to the same data; `plan` says so. Deployify doesn't back up
volumes: back up the directory on the node.

**Removing them.** `prune` always leaves host volumes in place; `destroy` and `env expire` delete
them only with `--volumes`.

## Scaling to zero

With `"count": 0` for a service, its job stays registered but runs nothing, and `apply` counts it as
healthy right away. Nomad itself shows such a job as `dead`. Scaling to 0, and back up from 0, skips a
canary or blue-green strategy and its pauses: there is no old or no new version to compare with.

When scaling back up fails, the service goes back to 0. For Nomad's own `auto_revert`, Deployify marks
the version with a count of 0 as stable before it deploys the next one; Nomad would otherwise start the
last version that ran.

## Canary and blue-green capacity

Nomad starts canaries next to the allocations that are running, and the old allocations keep
their resources until promotion. So a rollout needs free room on top of what the service uses now:

- **Canary**: enough canaries for the first step's weight `w` next to the `N` allocations running:
  `ceil(N × w / (100 − w))`, at least one.
- **Blue-green**: a full second set, `N` canaries.

| Running (`N`) | Strategy | Canaries |
|---|---|---|
| 1 | canary, 10% | 1 |
| 4 | canary, 10% | 1 |
| 10 | canary, 25% | 4 |
| 4 | canary, 50% | 4 |
| 4 | blue-green | 4 |

Each canary reserves what an allocation of the service reserves: the task's `cpu` and `memory`
(`defaultCpu` and `defaultMemory`, or the service's own in `services`), plus its Dapr sidecar if it
has one. On Nomad + Consul add one Envoy sidecar per Connect service, which Nomad gives 250 MHz and
128 MB by default. A service with four allocations of 256 MHz and 256 MB therefore needs 1,024 MHz
and 1,024 MB free for a blue-green rollout.

Without that room, Nomad can't place the canaries and they stay pending. The deployment fails when
it reaches `update.progressDeadline` (Nomad reverts it with `autoRevert`), and Deployify rolls back
the rollout. A service on fixed host ports (a Dapr sidecar, `fixedPorts`, `registerServices: false`
or `raw_exec`) or with a writable volume can't have canaries at all, and `plan` says so before
anything starts.

Unpromoted canaries register with the `deployify-canary` tag, and Deployify promotes them once they
are healthy. See [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).

## Connecting to Nomad

Deployify finds Nomad the way the `nomad` CLI does. Each setting below that isn't in
`deployify-state.json` comes from the CLI's environment variable, so a shell that already works
with `nomad` works with Deployify too:

| Setting | Variable | Meaning |
|---|---|---|
| `address` | `NOMAD_ADDR` | API address; `http://localhost:4646` when neither is set |
| `token` | `NOMAD_TOKEN` | ACL token (prefer `env:NAME` in the file) |
| `region` | `NOMAD_REGION` | Region to send requests to and register jobs in, in a multi-region federation; a job that names no region gets it |
| `caCert` | `NOMAD_CACERT` | PEM file of the CA that signed the servers' certificates |
| `caPath` | `NOMAD_CAPATH` | Folder of PEM CA files (`.pem`, `.crt`) |
| `clientCert` | `NOMAD_CLIENT_CERT` | Client certificate, for a cluster with `verify_https_client` |
| `clientKey` | `NOMAD_CLIENT_KEY` | Its key; leave out when the certificate file holds it |
| `tlsServerName` | `NOMAD_TLS_SERVER_NAME` | Name to expect on the server's certificate, such as `server.global.nomad` |
| `tlsSkipVerify` | `NOMAD_SKIP_VERIFY` | Don't verify the server's certificate (testing only) |

Paths in the file are relative to the folder that holds it:

```json
"nomad": {
  "address": "https://nomad.internal:4646",
  "region": "eu",
  "caCert": "certs/nomad-ca.pem",
  "clientCert": "certs/cli.pem",
  "clientKey": "certs/cli-key.pem",
  "tlsServerName": "server.eu.nomad"
}
```

**Permissions.** With ACLs on, the token needs `write` on the namespace, and access to the variables
that hold the jobs' secrets and their rollback copies:

```hcl
namespace "default" {
  policy = "write"

  variables {
    path "nomad/jobs/*" {
      capabilities = ["read", "write", "list", "destroy"]
    }
    path "deployify/rollback/*" {
      capabilities = ["read", "write", "list", "destroy"]
    }
  }
}

# Only when services have volumes: lets their jobs mount them.
host_volume "*" {
  policy = "write"
}
```

`destroy --volumes` also takes `capabilities = ["host-volume-delete"]` next to `policy`. No command
needs `agent`, `node` or `operator` permissions.

`deployify init` only writes an address you give it. Files written by earlier versions of `init`
set `"address": "http://localhost:4646"`; remove it to use `NOMAD_ADDR`.
