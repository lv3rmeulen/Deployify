---
title: "Docker Compose"
description: "Deploying an Aspire app to Docker Compose with Deployify."
---

Target ID: `Compose`

Generates a `docker-compose.yml` (and optionally a merged override file and `.env`). Applies via `docker compose up`.

```json
"targetConfig": {
  "compose": {
    "projectName": "myapp",
    "restartPolicy": "unless-stopped",
    "generateProfiles": false,
    "generateEnvFile": false,
    "generateMergedFile": true,
    "generateHealthChecks": false,
    "publishInternalPorts": false
  }
}
```

Init flags: `--compose-project`, `--compose-restart`

`generateHealthChecks` writes a healthcheck for each service with a [health probe](/Deployify/guides/health-probes/) in the
AppHost. It is off by default: Compose runs the check inside the container, so the image needs a shell. .NET's
default images have one, chiseled images don't, and a container without one would always be unhealthy.

Only the `Rolling` strategy is available: there's no traffic splitting on one host. See [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).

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
