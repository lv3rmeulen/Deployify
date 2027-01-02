---
title: "Google Cloud Run"
description: "Deploying an Aspire app to Google Cloud Run with Deployify."
---

Target ID: `CloudRun`

Each Aspire service with an HTTP endpoint becomes a Cloud Run service. Deployify generates a
service spec per service (`<service>.service.json`, a Knative `serving.knative.dev/v1` Service)
and applies it with `gcloud run services replace`. Every deploy creates a revision, so a rollback
only has to send the traffic back to the revision that ran before.

```json
"targetConfig": {
  "cloudrun": {
    "projectId": "shop-prod",
    "projectNumber": "123456789012",
    "region": "europe-west1",
    "servicePrefix": "shop",
    "serviceAccount": "run@shop-prod.iam.gserviceaccount.com",
    "minInstances": 0,
    "maxInstances": 3,
    "cpu": "1",
    "memory": "512Mi",
    "concurrency": 80,
    "internalIngress": "internal",
    "allowUnauthenticated": true,
    "vpcConnector": "projects/shop-prod/locations/europe-west1/connectors/run",
    "vpcEgress": "all-traffic"
  }
},
"secrets": { "backend": "GcpSecretManager" }
```

| Setting | Default | Meaning |
|---|---|---|
| `projectId` | | The Google Cloud project. Required. |
| `projectNumber` | looked up | Part of every service's address; looked up with `gcloud projects describe` when not set |
| `region` | `us-central1` | |
| `servicePrefix` | none | Names the services and jobs `{servicePrefix}-{service}`; see [Sharing a project](#sharing-a-project) |
| `serviceAccount` | the default compute service account | What the services run as |
| `minInstances`, `maxInstances` | `0`, `3` | A service's `count` override replaces `maxInstances`, and `WithReplicas` in the AppHost `minInstances` (see [replicas](/Deployify/reference/state-file/#replicas)) |
| `cpu`, `memory` | `1`, `512Mi` | Limits per instance |
| `concurrency` | Cloud Run's (80) | Requests per instance |
| `internalIngress` | `internal` | Ingress of services whose endpoint isn't external: `internal`, `internal-and-cloud-load-balancing` or `all` |
| `allowUnauthenticated` | `true` | Grant `allUsers` the Cloud Run Invoker role, or take it away again with `false` |
| `vpcConnector`, or `network` and `subnet` | | VPC egress: a Serverless VPC Access connector, or Direct VPC egress |
| `vpcEgress` | `private-ranges-only` | `all-traffic` sends everything through the VPC |

- **Addresses.** Services reach each other at their `https://<name>-<projectNumber>.<region>.run.app`
  address, where the name is `<servicePrefix>-<service>`, or the service's name without a prefix. That's what Aspire's endpoint references (`{api.bindings.http.url}`) resolve to.
- **Ingress.** An endpoint marked external in the AppHost gets ingress `all`. Everything else gets
  `internalIngress`. With `internal`, only traffic from the project's VPC networks gets in, so a
  service that calls an internal one needs VPC egress (`vpcConnector`, or `network` and `subnet`) with
  `vpcEgress: all-traffic`. Without it, its calls to the `run.app` address leave over the internet and
  Cloud Run turns them away. `validate` and `ci` stop on such a service, and `plan` and `generate` warn.
  A reference from one service to another in the AppHost counts as a call.
- **Authentication.** Aspire apps call each other with plain HTTP requests, without Google identity
  tokens, so `allowUnauthenticated` is on by default, and ingress decides who can reach a service.
  An organization policy that forbids `allUsers` makes the grant, and so the deploy, fail; then set
  `allowUnauthenticated: false` and have callers send identity tokens. With `allowUnauthenticated: false`
  each deploy takes the role from `allUsers` again, so turning it off closes services that were open.
- **Only HTTP services.** Cloud Run runs HTTP services. A container such as Redis or Postgres stops
  `plan` with an error: run it as a managed service (Memorystore, Cloud SQL), pass its address in
  as a parameter, and list it in `ignoreResources`.
- `PORT`, `K_SERVICE`, `K_REVISION` and `K_CONFIGURATION` are set by Cloud Run and left out of the
  spec.

## Sharing a project

Services and jobs are named after their Aspire service, in the environment's project and region. So
two environments in the same project and region need different `servicePrefix` values, or they would
deploy over each other. An environment added with `env add --extends` (a PR environment) gets a
prefix of its own: `{environment}`, or `{environment}-{prefix}` when its base has one. So `pr-42` runs
`pr-42-api` next to its base's `api`. Change it with `env set <name> --cloudrun-service-prefix`.

Every service and job carries the labels `deployify-managed-by`, `deployify-env` and `deployify-service`.
`apply` stops, before it changes anything, when a service of the same name belongs to another
environment or has no `deployify-managed-by` label, and `destroy`, `prune` and `plan` only see the
environment's own services. Changing `servicePrefix` on an environment that is already deployed
deploys new services next to the old ones. Destroy it first, or delete the old services yourself.

## Secrets

Cloud Run reads secret values from Google Secret Manager, so a service with secret parameters
needs `"secrets": { "backend": "GcpSecretManager" }`. `init` and `env add` set it for a Cloud Run
environment. `apply` writes each secret env var to its
own secret, `<prefix>-<service>-<VAR>` (the prefix defaults to `deployify-<environment>`; set
`secrets.gcpSecretManager.secretPrefix` and `projectId` to change it or the project). An
environment added with `env add --extends` turns an explicit prefix into `{environment}-{prefix}`. A new
version is only added when the value changed. The spec in the output folder references
`latest`, and the deployed revision is pinned to the version just written. Secrets in another project are
read through an alias that the revision's `run.googleapis.com/secrets` annotation maps to
`projects/<number>/secrets/<name>`: Deployify looks the number up with `gcloud projects describe`, or takes
it from `secrets.gcpSecretManager.projectNumber`. The services' service account needs the Secret Accessor
role in that project. So each revision keeps
the secrets it was deployed with, and a rollback to an older revision brings back the older
values too. Generated values (`default.generate`) live in one secret,
`<prefix>-generated`. The services' service account needs the Secret Manager Secret Accessor
role. Destroy and prune delete a service's secrets unless `--keep-secrets` is given.

## Rollouts

A deploy is healthy when Cloud Run has picked up the change, the new revision is ready and it has
all the traffic. `gcloud run services replace --async` hands the change to Cloud Run, and the
[health gate](/Deployify/guides/rollouts/) watches it. Rolling back sends all traffic back to the
revision that served before (`gcloud run services update-traffic --to-revisions`). A service the
rollout created is deleted.

The AppHost's [health probes](/Deployify/guides/health-probes/) become the revision's startup, readiness and liveness probes.
Without a startup probe, Cloud Run only waits for the port to open.

[Canary and blue-green](/Deployify/guides/rollout-strategies/) use exact traffic splits between
revisions. The candidate is tagged `candidate`, which makes it reachable at
`https://candidate---<service host>` before it gets any traffic.

## Plan, diff and logs

`plan` and `diff` compare a hash of each generated spec with the `deployify-spec` label on the
live service. When the label matches, a service still shows as changed when its traffic is pinned to
a revision by name (after a rollback, or during a canary), or when a setting Deployify sets (image,
env vars, CPU, memory, scaling, ingress, service account, concurrency or VPC egress) was changed in the
console or with `gcloud`. `deployify drift` reports both. Only services carrying Deployify's labels for the environment are listed for
removal. `deployify logs <service>` reads the services' stdout and stderr from Cloud Logging, and
`--follow` asks for new lines every five seconds. Each look starts 30 seconds before the newest line
shown, so lines Cloud Logging takes in late still show, once each. The tail is the service's most recent lines as a
whole, not per instance. Cloud Logging looks back one day unless `--since` is given.

Init flags: `--cloudrun-project`, `--cloudrun-region`, `--cloudrun-service-account`

Requires the [Google Cloud CLI](https://cloud.google.com/sdk/docs/install) (`gcloud`) on `PATH`,
signed in with access to the project (a user, a service account key, or workload identity
federation in CI). The images must be in a registry Cloud Run can pull from, such as Artifact
Registry (`containerRegistry: "europe-docker.pkg.dev/shop-prod/apps"`).
