---
title: "Railway"
description: "Deploying an Aspire app into a Railway environment, with databases, volumes, buckets, health-gated rollouts and PR environments."
---

Target ID: `railway` (a [plugin target](/Deployify/targets/plugins/))

Deploys the Aspire app into one [Railway](https://railway.com) environment. Projects and containers
become Railway services that run images. Postgres, MySQL, MongoDB and Redis containers become Railway
databases, which have a volume and credentials that Railway generates.

Deployify uses the same change-set API as Railway's own Infrastructure as Code (`railway config plan`
and `apply`), as an IaC partial named `deployify`. Railway records which resources that partial
owns, and Deployify only changes or deletes resources it owns.

## Install

The target ships as a plugin, `Deployify.Target.Railway`, which you install as a .NET tool:

```bash
dotnet tool install -g Deployify.Target.Railway
deployify plugin lock railway          # commit deployify-plugins.lock.json
deployify plugin list --check
```

Each release also attaches a signed package for the [plugin index](/Deployify/extending/plugins/#install-from-the-plugin-index).
Once a version is listed there, install it from the index instead: Deployify checks the
package's signature first, and CI can install the locked version with a plain
`deployify plugin install`:

```bash
deployify plugin install railway       # also locks it; commit deployify-plugins.lock.json
```

Deployify reads the token from the environment and never stores it. Use either kind of token:

```bash
# An account or workspace token (https://railway.com/account/tokens). Set ProjectId too.
export RAILWAY_API_TOKEN=...

# Or a project token (Project Settings → Tokens), which names its own project and environment.
export RAILWAY_TOKEN=...
```

## Configure

```json
"prod": {
  "Target": "railway",
  "ContainerRegistry": "ghcr.io/acme",
  "ImageTag": "v1.2.0",
  "TargetConfig": {
    "railway": {
      "ProjectId": "3f1c…",
      "Environment": "production",
      "Region": "europe-west4-drams3a",
      "Services": {
        "api": { "Replicas": 2, "HealthCheckPath": "/health", "CustomDomains": ["shop.example.com"] }
      },
      "Buckets": {
        "media": { "Region": "ams", "Services": ["api"] }
      },
      "RegistryCredentialsVariable": "GHCR_CREDENTIALS"
    }
  }
}
```

| Setting | Default | |
|---|---|---|
| `ProjectId` | the project token's | The Railway project. Required with an account or workspace token. |
| `Environment` | the Deployify environment's name | The Railway environment, by name or ID. With a project token, it must be the token's environment. |
| `CreateEnvironment` | `false` | Create the Railway environment when it doesn't exist, as an ephemeral one, and delete it on `destroy --volumes`. For [PR environments](#pr-environments). |
| `Partial` | `deployify` | The IaC partial Deployify applies as. Use a different one for each app that shares a Railway environment. |
| `TokenVariable` | `RAILWAY_API_TOKEN` | The variable holding an account or workspace token. `RAILWAY_TOKEN` (a project token) is used when it isn't set. |
| `Region` | Railway's choice | The region of every service, e.g. `europe-west4-drams3a`. |
| `DefaultReplicas` | `1` | The replica count. A `serviceOverrides` `Count`, `Services.<name>` and the AppHost's `WithReplicas` win, [in that order](/Deployify/reference/state-file/#replicas). |
| `Services.<name>` | | `Replicas`, `Region`, `HealthCheckPath`, `PublicDomain`, `CustomDomains`, `TcpProxy` and `VolumeMountPath` for one resource. |
| `Databases.<name>` | see below | How a Postgres, MySQL, MongoDB or Redis resource is deployed. |
| `Buckets.<name>` | | A Railway bucket: `Region` (`sjc`, `iad`, `ams` or `sin`), the `Services` that use it, and their `VariablePrefix`. See [Buckets](#buckets). |
| `Adopt` | `[]` | Existing services Deployify may take over. See [Ownership](#ownership). |
| `RegistryCredentialsVariable` | | A variable holding `username:password`, for images Deployify built into a private registry. |
| `DeployTimeoutMinutes` | `20` | How long `apply` waits for Railway to apply the change set and for the deployments to finish. |

## How the app is built

| In the AppHost | On Railway |
|---|---|
| A project or container with an external HTTP endpoint | A **service** with a generated `*.up.railway.app` domain, and any `CustomDomains` |
| An external endpoint that isn't HTTP | A public **TCP proxy** to that port (`Services.<name>.TcpProxy` turns it off) |
| A project or container with other endpoints | A **service** on the private network only |
| A project or container without endpoints | A service with no ports (a worker) |
| A container with a volume | A **volume** named `<service>-data`, mounted at the volume's target path |
| A Postgres, MySQL, MongoDB, Redis or Valkey container | A Railway **database** |

Services call each other over Railway's private network. Aspire's `{catalog.bindings.http.url}`
references resolve to `http://${{catalog.RAILWAY_PRIVATE_DOMAIN}}:9000`, which Railway fills in.
Set `Services.<name>.PublicDomain` to `false` to keep an external service private.

Railway mounts one volume per service, so only a container's first volume is kept, and bind mounts
are dropped; Deployify warns about both.

Images Deployify builds are pushed to `ContainerRegistry`, and Railway pulls them from there: any
registry Railway can reach works, such as GitHub Container Registry or Docker Hub. When `publish`
recorded a digest, the service runs that exact image, and so does an environment that
`deployify promote` promoted the image to.

Secret parameters become service variables. The file Deployify writes,
`deployify-output/railway.<environment>.json`, masks them, so it can be kept and reviewed.

## Databases

A database container isn't deployed as a container. Deployify creates a Railway database from
Railway's template instead, and points every reference to it at
[reference variables](https://docs.railway.com/variables#reference-variables):

```text
ConnectionStrings__appdb  = Host=${{pg.PGHOST}};Port=5432;Username=${{pg.PGUSER}};Password=${{pg.PGPASSWORD}};Database=${{pg.PGDATABASE}}
ConnectionStrings__shopdb = Server=${{mysql.RAILWAY_PRIVATE_DOMAIN}};Port=3306;User ID=${{mysql.MYSQLUSER}};Password=${{mysql.MYSQLPASSWORD}};Database=${{mysql.MYSQLDATABASE}}
ConnectionStrings__events = mongodb://${{mongo.MONGOUSER}}:${{mongo.MONGOPASSWORD}}@${{mongo.RAILWAY_PRIVATE_DOMAIN}}:27017/events?authSource=admin
ConnectionStrings__cache  = ${{cache.RAILWAY_PRIVATE_DOMAIN}}:6379,password=${{cache.REDISPASSWORD}}
```

Railway generates the credentials, so the password parameters from the AppHost aren't used.
References to the server's host, port and password parameter resolve to the matching variables too.

Railway's Postgres and MySQL each hold one database, named `railway`. The database the AppHost names
with `AddDatabase` maps to it, and an AppHost that adds two databases to one of these servers is
refused. MongoDB keeps each database's own name.

| `Databases.<name>` | |
|---|---|
| `Mode` | `Railway` (the default) for a Railway database, or `Container` to run the container as a service, with a volume when the AppHost gives it one. |
| `Image` | The image Railway runs. The defaults are `ghcr.io/railwayapp-templates/postgres-ssl` at the container's major version (13 to 18, otherwise 17), `railwayapp/redis:8.2`, and the container's own image for MySQL and MongoDB. |

Deployify never changes the image of a database that exists, so a major version upgrade can't
happen by accident. If the manifest asks for a different image, `plan` says so, and you upgrade
the database in Railway.

## Buckets

A Railway bucket is S3-compatible object storage. List the services that use it, and Deployify
creates the bucket, reads its credentials from Railway and gives each of those services five
secret variables:

```text
AWS_ENDPOINT_URL  AWS_ACCESS_KEY_ID  AWS_SECRET_ACCESS_KEY  AWS_REGION  AWS_BUCKET
```

The AWS SDKs read the first four on their own. A service that uses two buckets needs a different
`VariablePrefix` for each. A new bucket has credentials only once it exists, so the first `apply`
creates it and then sets the variables in a second change set. A bucket's region can't change
after it's created.

## Custom domains

`Services.<name>.CustomDomains` adds each domain to the service's public endpoint. Railway serves a
domain once its DNS records exist, and `apply` prints the records it still needs:

```text
api answers at https://shop.example.com once its DNS records are in place: CNAME shop.example.com → x1y2.up.railway.app
```

Deployify adds custom domains, TCP proxies and volume mounts, but never removes one that's already
there: take those away in Railway.

## Plan

`plan` builds a change set from the settings Deployify manages: each service's image, variables,
replicas, region, health check path, volume mount and TCP proxies. Railway's preview then checks
the change set:

- A change set Railway rejects fails the plan, with Railway's reason. `validate` runs the same
  check when a token is set.
- Railway masks variable values when Deployify reads them. The preview compares secrets with
  their real values, so a secret counts as changed only when it did change.

Settings Deployify doesn't manage, such as sleep or restart policy, are kept as they are in Railway.
Variables added in the dashboard are removed, because the manifest decides a service's variables.

A service shows as unknown in the plan when a deployment of it is in progress, or when it has
changes staged in Railway's dashboard. `apply` refuses to run while anything is staged in the
environment, because Railway's staged changes are shared by everyone using it. Deploy or discard
them first.

## Apply

`apply` sends the change set Railway previewed, together with the environment's config etag.
If the environment changed after Deployify read it (someone edited a variable in the dashboard,
for example), Railway rejects the change set and nothing changes, so run `apply` again.
Deployify then sets up domains and waits for the deployments to finish.

By default this happens one service at a time, as a [health-gated rollout](#rollouts). With
`--no-health-gate`, `apply` sends the whole change set at once.

`apply` doesn't delete anything. A service or database that's gone from the manifest stays until
`apply --prune` removes it, with [prune's safety checks](/Deployify/guides/prune-and-destroy/).

## Rollouts

`apply`, `ci` and `aspire deploy` deploy one service at a time, as on the other targets with
[health-gated rollouts](/Deployify/guides/rollouts/). Each service gets a change set of its own,
and Deployify waits for its new deployment to succeed before moving on:

- A deployment that fails its health check never takes traffic: Railway keeps the previous one
  serving, and Deployify reports the service as reverted by the platform.
- A deployment that crashes after taking over is rolled back to the deployment that served before
  the rollout, and so are the services that rolled out before it.
- A new service whose deployment fails is taken out of service and kept for the next try.

Give a service a [health probe](/Deployify/guides/health-probes/) in the AppHost, or set `Services.<name>.HealthCheckPath`, so
Railway checks it before it takes traffic. Railway calls the port in `PORT`, which Deployify then sets to the
service's HTTP port, unless the AppHost sets it.
`deployify rollback` uses the same rollback. A rollback brings back the old deployment's image and
variables, so `plan` shows the difference with the manifest until the next deploy.

Canary and blue-green aren't available: Railway has no traffic splitting.

## Logs

`deployify logs <service>` reads the run logs of the service's latest deployment. `--follow` asks
Railway for new lines every few seconds, and moves on to a new deployment when one replaces it.
Lines a service writes to stderr show as errors.

## Ownership

On its first apply, the `deployify` partial claims every resource it creates, and from then on:

- `apply --prune` and `destroy` delete services Deployify owns. Services it doesn't own are never
  deleted.
- Databases, buckets and volumes hold data: `destroy` and `prune` delete them only with
  `--volumes`.
- A service of the same name that already exists, which Deployify didn't create, stops `plan` and
  `apply`. List it in `Adopt` to let Deployify take it over, with its volume. A service that another
  partial, or a Railway IaC file for the whole project, manages can't be adopted.

`railway config partials list` shows what the partial owns, and `railway config partials release
deployify` lets go of all of it without changing the resources.

## PR environments

Each pull request can get an environment of its own. Add an abstract environment that the PR
environments extend, with `CreateEnvironment` on:

```json
"preview": {
  "Abstract": true,
  "Target": "railway",
  "ContainerRegistry": "ghcr.io/acme",
  "TargetConfig": {
    "railway": { "ProjectId": "3f1c…", "CreateEnvironment": true }
  }
}
```

The [GitHub Action](/Deployify/guides/github-action/#pr-environments)'s `preview` mode then adds
`pr-<number>` extending `preview` and deploys it. The Railway environment `pr-<number>` doesn't
exist yet, so `apply` creates it, as an ephemeral environment. When the pull request closes,
`preview-cleanup` runs `destroy --volumes`, which deletes the whole Railway environment.

An environment made with `env add --extends` doesn't take over the base's `Environment`: it gets its own name there, so
`pr-42` extending `prod` deploys to the Railway environment `pr-42` and never over production. Without
`CreateEnvironment`, that one has to exist. An environment you add to `deployify-state.json` by hand does
inherit `Environment`, so give it its own.

Deployify only ever deletes a Railway environment that is ephemeral and that `CreateEnvironment`
allowed it to create. Each PR environment keeps its own state, release history and lock, under its
own name.

Railway's built-in PR environments copy services that build from a GitHub repository. They don't
apply to the image services Deployify deploys, which is why Deployify makes its own.

## Not supported (yet)

- Canary and blue-green rollouts.
- Removing custom domains, TCP proxies or volume mounts Deployify added.
- More than one volume per service, and bind mounts.
- Container `args`: Railway runs the image's own command. Deployify warns about them.
- Dapr sidecars.

Railway marks its change-set API as experimental. If Railway changes it, the plugin is updated
in its own release, without a new Deployify release.
