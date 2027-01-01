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

`generateHealthChecks` writes a healthcheck for each service with a [health probe](/Deployify/guides/health-probes/) in the
AppHost. It is off by default: Compose runs the check inside the container, so the image needs a shell. .NET's
default images have one, chiseled images don't, and a container without one would always be unhealthy.

Only the `Rolling` strategy is available: there's no traffic splitting on one host. See [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).
