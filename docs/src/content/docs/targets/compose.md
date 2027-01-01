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
    "generateHealthChecks": false
  }
}
```

Init flags: `--compose-project`, `--compose-restart`

## Network

Every service, and every [run-once job](/Deployify/guides/jobs/), joins one Docker network named after
`projectName`, and they reach each other by service name. Deployify creates the network before it runs Compose, and the
compose files declare it `external`, so running one of them with `docker compose` by hand needs the network to exist
(`docker network create <projectName>`). `deployify destroy` removes it.

Deployify versions before this one let Compose create the services' network, as `<projectName>_<projectName>`. The first
apply after upgrading connects the running containers to the new network and then removes the old one.

`generateHealthChecks` writes a healthcheck for each service with a [health probe](/Deployify/guides/health-probes/) in the
AppHost. It is off by default: Compose runs the check inside the container, so the image needs a shell. .NET's
default images have one, chiseled images don't, and a container without one would always be unhealthy.

Only the `Rolling` strategy is available: there's no traffic splitting on one host. See [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).
