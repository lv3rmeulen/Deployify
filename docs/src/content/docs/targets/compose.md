---
title: "Docker Compose"
description: "Deploying an Aspire app to Docker Compose with Deployify."
---

Target ID: `Compose`

Runs the app on one Docker host with Docker Compose. Deployify writes the compose files, then runs
`docker compose up` with them. It needs the Docker Compose plugin, 2.24.4 or later; Compose v1 is deprecated
and support for it goes away in a later release.

## Files

The files go to the environment's output folder (`outputPath` on the environment, `deployify-output` next to
the AppHost by default):

| File | What it is |
| --- | --- |
| `compose.yml` | Every service, with dependencies. `apply`, rollouts and rollbacks run it. |
| `<service>/compose.yml` | One service, without its dependencies. Run-once jobs run theirs. |
| `<service>/.env` | The service's environment variables, secrets included (with `generateEnvFile`). |
| `.env` | The secret parameters `compose.yml` refers to as `${...}` (without `generateEnvFile`). |
| `.deployify-rollback/` | The last versions of each service that were deployed, so a rollback can restore them. |

The `.env` files and the rollback files hold secrets: on Linux and macOS, only their owner can read them.
Files of a service that's no longer in the AppHost are deleted. Don't commit any of them.

## Settings

```json
"targetConfig": {
  "compose": {
    "projectName": "shop",
    "restartPolicy": "unless-stopped",
    "generateEnvFile": true,
    "generateProfiles": true,
    "generateHealthChecks": false,
    "publishInternalPorts": false,
    "basePort": 8080,
    "volumes": { "uploads": "local" },
    "bindMounts": { "api": [ "uploads:/app/uploads" ] }
  }
}
```

| Key | Default | What it does |
| --- | --- | --- |
| `projectName` | `deployify` | The Compose project, and the name of its network. Lowercase letters, digits, `-` and `_`, starting with a letter or digit. |
| `restartPolicy` | `unless-stopped` | Compose's `restart` for every service. |
| `generateEnvFile` | `true` | Environment variables in `<service>/.env`. With `false`, they're in `compose.yml`, and secrets are `${...}` references filled from `.env`. |
| `generateProfiles` | `true` | Compose profiles: your own code (projects, Dockerfile builds) in `prod`; containers in `dev` and `prod`. Deployify runs `prod`. |
| `generateHealthChecks` | `false` | A healthcheck for each service with a health probe; see below. |
| `publishInternalPorts` | `false` | Also publish endpoints that aren't external, on `127.0.0.1` only; see [Ports](#ports). |
| `basePort` | `8080` | The first port given to an endpoint that has none in the AppHost. |
| `volumes` | none | More named volumes, with their driver; see [Volumes](#volumes). |
| `bindMounts` | none | More mounts per service, in Compose's short syntax; see [Volumes](#volumes). |
| `services` | none | Settings for single services; see [Settings per service](#settings-per-service). |
| `generateMergedFile` | `true` | Deprecated and ignored: `compose.yml` is always written. |
| `outputPath` | | Deprecated and not used: files go to the environment's `outputPath`. |

Init flags: `--compose-project`, `--compose-restart`

A container's arguments (`WithArgs`) and entrypoint (`WithEntrypoint`) are its `command` and `entrypoint`. An argument
with a secret parameter is a `${...}` reference, filled from the `.env` file next to the compose file; with
`generateEnvFile`, that is the service's own `.env`, so the container also gets the parameter as `Parameters__<name>`.

A service's `count`, or `WithReplicas` in the AppHost, runs that many containers. More than one isn't possible for a
service that publishes a port on the host or has a Dapr sidecar: a `count` above 1 then stops the run, and `WithReplicas`
gives a warning and one container. See [replicas](/Deployify/reference/state-file/#replicas).

`generateHealthChecks` writes a healthcheck for each service with a [health probe](/Deployify/guides/health-probes/) in the
AppHost. It is off by default: Compose runs the check inside the container, so the image needs a shell. .NET's
default images have one, chiseled images don't, and a container without one would always be unhealthy.

Only the `Rolling` strategy is available: there's no traffic splitting on one host. See [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).

## Settings per service

A service gets Compose fields of its own in the AppHost, with the [Deployify.Hosting](/Deployify/guides/aspire-deploy/) package:

```csharp
using System.Text.Json.Nodes;

builder.AddDotnetProject("web", "../Web/Web.csproj")
    .WithDeployifyCompose(compose =>
    {
        compose.Memory = "512m";
        compose.Labels["traefik.enable"] = "true";
        compose.Labels["traefik.http.routers.web.rule"] = "Host(`shop.example.com`)";

        // Any other field, by its name in the Compose file format.
        compose.Service["networks"] = new JsonArray("traefik");
        compose.Service["cap_drop"] = new JsonArray("ALL");
    });

builder.AddDeployify();
```

`AddDeployify()` writes the settings into the manifest, so they apply to `aspire deploy` and to Deployify's own CLI. Other
targets ignore them.

An environment changes them, or sets them without an AppHost callback, in `services`. It wins over the AppHost:

```json
"compose": {
  "services": {
    "web": {
      "memory": "2g",
      "service": { "logging": { "driver": "json-file", "options": { "max-size": "10m" } } }
    }
  }
}
```

| In the AppHost | In `services` | Compose field |
|---|---|---|
| `Cpus`, `Memory` | `cpus`, `memory` | `cpus`, `mem_limit`: the most a container gets, as text (`"0.5"`, `"512m"`) |
| `User` | `user` | `user` |
| `PullPolicy` | `pullPolicy` | `pull_policy` |
| `Labels` | `labels` | `labels` |
| `Service` | `service` | Anything else: `cap_add`, `logging`, `extra_hosts`, `healthcheck`, `networks`, … |

- The names and shapes are those of the [Compose file format](https://docs.docker.com/reference/compose-file/services/).
  Deployify doesn't know them all, so run `deployify validate` to have Compose check what you set.
- Objects merge with what Deployify generates, other values and lists replace it, and `null` removes a field.
- `networks` is added to the project's network, which the service needs to reach the others. Such a network must exist already, as the one
  of a reverse proxy in another Compose project does. For Traefik, also set its `traefik.docker.network` label, since
  the service is on two networks.
- A string can hold a parameter: `token.Resource.ValueExpression` for `var token = builder.AddParameter("token", secret: true)`.
  A secret one is a `${...}` reference in `compose.yml`, but anyone who can use Docker on the host can read a container's
  labels. A `$` is a plain dollar, not a Compose variable.
- Fields Deployify manages itself stop the run, with what to use instead: `image`, `build`, `container_name`, `environment`, `env_file`, `ports`,
  `volumes`, `configs`, `secrets`, `depends_on`, `network_mode`, `profiles`, `scale`, `deploy.replicas` and `extends`.
- A run-once job takes them too, except `restart`, `healthcheck` and `deploy`. A Dapr sidecar doesn't.

`PublishAsDockerComposeService` in the AppHost (from `Aspire.Hosting.Docker`) changes the compose file that Aspire's own
deployment generates. Deployify generates its own, so it leaves those changes out and, with `AddDeployify()`, warns
for each service that has them.

## Network

Every service, and every [run-once job](/Deployify/guides/jobs/), joins one Docker network named after
`projectName`, and they reach each other by service name. Deployify creates the network before it runs Compose, and the
compose files declare it `external`, so running one of them with `docker compose` by hand needs the network to exist
(`docker network create <projectName>`). `deployify destroy` removes it.

Deployify versions before this one let Compose create the services' network, as `<projectName>_<projectName>`. The first
apply after upgrading connects the running containers to the new network and then removes the old one.

## Ports

Only the endpoints the AppHost marks external are published on the Docker host, on every address: an endpoint of a
resource with `WithExternalHttpEndpoints()`, or one added with `isExternal: true`. The others, such as a database's, are
reached over the project network and aren't published. Docker writes its own firewall rules for a published port, so a host
firewall such as ufw doesn't block it: an endpoint published by mistake is open to anyone who can reach the host.

To reach the internal endpoints from the Docker host itself, with a database client say, set `publishInternalPorts` to
`true`. They are then published on `127.0.0.1` only. `deployify explain` lists each service's ports and whether they are
published.

```csharp
builder.AddProject<Projects.Web>("web")
    .WithExternalHttpEndpoints(); // published on the host
builder.AddPostgres("pg");        // reached over the project network only
```

A published endpoint gets the host port set in the AppHost (`port`), and otherwise its container port. When another
endpoint already has that host port (two databases on 5432, say), it takes the next free one, with a warning; set `port`
to choose it. Two endpoints that set the same `port` stop plan and apply. Services reach each other on container ports,
so the host port never changes what they connect to.

## Volumes

Volumes and bind mounts from the AppHost are mounted where it says. A volume (`WithVolume`, `WithDataVolume`) becomes a
named volume of the Compose project, created as `<projectName>_<name>`; one without a name gets `<service>-volume-<n>`, so
its data survives a redeploy. A bind mount (`WithBindMount`) mounts its folder from the Docker host, with a relative path
resolved next to the AppHost's manifest.

```csharp
builder.AddPostgres("pg").WithDataVolume(); // its data at /var/lib/postgresql/data, in a named volume
```

`volumes` in the target config declares more named volumes, with their driver (`null` for Docker's default). A declared
volume isn't mounted anywhere by itself: mount it into a service with `bindMounts`, which takes Compose's short syntax.

```json
"compose": {
  "volumes": { "uploads": "local" },
  "bindMounts": { "api": [ "uploads:/app/uploads", "./config:/app/config:ro" ] }
}
```

`deployify destroy --volumes` removes the volumes Compose made for this project, and no other volume.

Plan stops when a service would start on a new, empty volume while a container of that service keeps data at the same
path somewhere else. A database deployed with a Deployify version before this one kept its data in the image's own,
unnamed volume, for example. The message gives the commands that copy the data into the new volume, or that create it
empty on purpose. Once the volume exists, plan goes on, and the next apply moves the service onto it.

## Container files

Files the AppHost puts in a container with `WithContainerFiles` become Compose `configs`, with their permissions and
owner. It takes `AddDeployify()`, as Aspire's manifest leaves them out.

```csharp
builder.AddContainer("web", "nginx")
    .WithContainerFiles("/etc/nginx/conf.d",
    [
        new ContainerFile { Name = "default.conf", Contents = "server { listen 80; }" }
    ]);
```

- **Changes.** A change to a file recreates the container, and `plan` shows it. A file that comes from disk (`SourcePath`) is read on
  every run.
- **Secrets.** The value of a secret parameter in `Contents` is replaced by a reference to the parameter, so it stays out of the
  manifest and `compose.yml`, and the container gets the environment's own value. That works for a value that is in the text as it
  is and has at least 4 characters, not for one that is encoded first. Other parameters keep the value they have
  when the AppHost writes the manifest.
- **Text only.** Binary files and files over 1 MB are left out with a warning. So are files whose callback fails.
- **Rollback.** A rollback restores the files too.

`WithContainerFiles` with the path of a file or folder (`WithContainerFiles("/import", "./realms")`) is different: Aspire
makes it a read-only bind mount when it publishes. See [Volumes](#volumes).

## Start order

A service starts after the services it waits for (`WaitFor`, with `AddDeployify()`) and the ones it refers to
(`WithReference`). Compose refuses services that depend on each other in a circle, so when two services refer to each
other, one of them starts first. `WaitFor` goes before a reference. Compose waits until the other container has started, not until it is
healthy.

## Run-once jobs

A [run-once job](/Deployify/guides/jobs/) runs with `docker compose run --rm` from its own compose file, on the
project's network, with the environment and secrets a service of that name would get. It reaches the services
by name, and its container is removed when it finishes.

## Logs, destroy and prune

`deployify logs` reads `docker logs` of the service's containers, found by Compose's labels: the running ones,
or the most recent one when none runs. `destroy` removes the project's containers and its network, and with
`--volumes` the volumes Compose made for the project. Images stay in the local image store. `prune` removes the
containers of services that are no longer in the AppHost.

## Run without Deployify

The files in the output folder are for Deployify: they hold the values of secrets, and need a network that Deployify creates. To start the
app on a server without Deployify, or to give it to someone else, generate portable files:

```bash
deployify generate --env prod --portable
```

This writes two files to a folder next to the output folder (`deployify-output-portable` by default). Copy them to any machine with
Docker Compose 2.24.4 or later, and fill in the values:

```bash
cp .env.example .env    # then edit .env
docker compose up -d
```

- **Secrets.** No file has the value of a secret parameter, and the secrets don't need a value where you run `generate`. Each one is an
  empty line in `.env.example`. Compose stops and names the ones you left empty. A secret in a connection URI has a second, percent-encoded
  line. Parameters that aren't secret keep their value. Deployify warns about a variable whose name looks like a secret but that doesn't come
  from a secret parameter: its value is in `compose.yml`.
- **Your `.env`.** Deployify never writes or changes it, so you can generate again next to it.
- **Images.** The server has to be able to pull them. Set `containerRegistry` and publish first, or carry the images over with `docker save` and
  `docker load`.
- **Bind mounts** from the AppHost are lines in `.env.example` too, for their path on the server. The folders themselves aren't copied. Paths in
  `bindMounts` of the target config stay as they are.
- **Run-once jobs** are services that the others wait for. They run again on each `docker compose up`. Compose doesn't wait until
  a database is healthy, so a job that fails starts again, up to 10 times. Scheduled jobs are left out.
- **Extra networks** in a service's settings, such as a reverse proxy's, must exist on the server.

There is no health gate, rollback or history for an app you run this way.

## Podman

With `containerRuntime` set to `Podman` on the environment, the target deploys with `podman compose` instead of Docker:

```json
"prod": {
  "target": "Compose",
  "containerRuntime": "Podman"
}
```

- It needs Podman 5.4.0 or later and Docker Compose 2.24.4 or later, which `podman compose` runs. With an older Podman,
  Compose can recreate every container on each apply, and `plan` can show every service as changed; Deployify warns about it. The
  separate `podman-compose` tool isn't supported, since it lacks what plan and rollback need.
- Docker Compose talks to Podman's API. On Linux, start it with `systemctl --user enable --now podman.socket` (without
  `--user` for root). `deployify ping` checks it.
- Podman starts containers again after a reboot only with its `podman-restart` service enabled, and older versions then
  only start those whose restart policy is `always`. Set `restartPolicy` to `always` to be sure.
- Deployify never switches to Podman by itself here, as it does when it builds images: when Docker is only stopped, that
  would start a second copy of the app.
- Files from `WithContainerFiles` belong to root in the container, whatever owner the AppHost gives them. Give them a mode that lets the
  service read them.
