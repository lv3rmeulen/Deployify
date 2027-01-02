---
title: "GitHub Action"
description: "Plan on pull requests, deploy on merge, with the Deployify GitHub Action."
---

The Deployify action installs the CLI and, by default:

- on a **pull request**, runs `deployify plan` and posts the plan as a comment, updated in place
  on every push;
- on a **push to the default branch** (a merged pull request), runs `deployify ci`: generate,
  validate, plan, publish and apply.

```yaml
# .github/workflows/deploy.yml
name: Deploy

on:
  pull_request:
  push:
    branches: [main]

# One deploy per environment at a time; a newer push waits rather than cancelling a deploy.
concurrency:
  group: deploy-prod-${{ github.event_name }}-${{ github.event.pull_request.number || github.ref }}
  cancel-in-progress: ${{ github.event_name == 'pull_request' }}

permissions:
  contents: read
  pull-requests: write   # the plan comment
  packages: write        # pushing images to GHCR

jobs:
  deploy:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v6
        with:
          fetch-depth: 0

      - uses: docker/login-action@v3
        with:
          registry: ghcr.io
          username: ${{ github.actor }}
          password: ${{ secrets.GITHUB_TOKEN }}

      - uses: lv3rmeulen/Deployify@v1
        with:
          project-path: src/MyApp.AppHost
          env: prod
        env:
          # Whatever your target needs, as for the CLI; for Nomad:
          NOMAD_TOKEN: ${{ secrets.NOMAD_TOKEN }}
```

To require an approval before a deploy, move the deploy into its own job with an
[environment](https://docs.github.com/actions/deployment/targeting-different-environments/using-environments-for-deployment)
that has required reviewers, and keep the plan job without one.

The plan job needs to reach the target, just like `deployify plan` on your machine: give it the
same credentials as the deploy. To sign in to AWS or Azure without stored keys, see
[signing in from CI](/Deployify/guides/ci-cloud-sign-in/).

## The plan comment

The comment shows what `apply` would create, update and delete, services that couldn't be
checked, manifest findings, and, from `deployify diff`, each service's changes in a collapsed
block. Each environment and AppHost gets its own comment, so a workflow that plans `staging` and
`prod` keeps two.

When the plan is blocked (for example, a parameter a deployed service uses has no value) or
fails, the comment says why and the job fails, so a required check stops the merge.

Secret parameter values Deployify resolved are masked in the diff (see
[JSON output](/Deployify/reference/json-output/#diff)). Turn the diff off with `diff: false` if
your services' configuration shouldn't appear in pull requests at all.

Pull requests from forks get a read-only token and no secrets: the plan can't reach the target
and the comment can't be posted. The action warns instead of failing on the comment.

## Choosing the version

`lv3rmeulen/Deployify@v1.2.0` installs Deployify 1.2.0 and `@v1` the newest 1.x. Pin a
version with the `version` input instead when you reference the action by commit SHA.

## Inputs

| Input | Default | |
|---|---|---|
| `version` | the action's tag | Deployify version to install. `latest` for the newest release. |
| `source` | | Extra NuGet source (feed URL or folder) to install Deployify from. |
| `mode` | `auto` | `auto`, `plan`, `deploy`, `drift`, `preview`, `preview-cleanup` or `preview-expire`. `auto` plans on `pull_request`, deploys on a push to the default branch and on `workflow_dispatch`, plans without deploying on a push to another branch, and checks for drift on `schedule`. It never picks the [PR environment](#pr-environments) modes. |
| `project-path` | | Path to the AppHost `.csproj` or its directory. |
| `env` | active environment | Deployify environment. In `drift` mode, empty checks every environment. |
| `target` | the environment's | Deployment target override. |
| `working-directory` | `.` | Directory to run Deployify in. |
| `comment` | `true` | Post the plan on the pull request. |
| `diff` | `true` | Include each service's changes in the comment. |
| `image-tag` | the commit SHA | Image tag for the deploy (`ci --image-tag`). |
| `skip-validate` | `false` | `ci --skip-validate`. |
| `strict` | `false` | `--strict` for plan and deploy. |
| `plan-args` | | Extra `plan` arguments, space-separated. |
| `deploy-args` | | Extra `ci` arguments, space-separated, for example `--require-signature --prune`. |
| `drift-args` | | Extra `drift` arguments, space-separated. |
| `notify` | `true` | `drift`: send the alerts in `drift.notify`. `false` only reports. |
| `issue` | `true` | `drift`: open an issue per drifted environment, and close it once the environment matches its deploy again. Needs `issues: write`. |
| `fail-on-drift` | `true` | `drift`: fail the job when an environment drifted. A check or alert that failed always fails it. |
| `preview-base` | `preview` | PR environments: the environment each one extends. |
| `preview-env` | `pr-<number>` | PR environments: the environment's name. |
| `setup-dotnet` | `true` | Install the .NET SDK (from `global.json` if there is one, otherwise 10.0.x). |
| `github-token` | `github.token` | Token for the comment (needs `pull-requests: write`) and the drift issues (needs `issues: write`). |

## Outputs

| Output | |
|---|---|
| `mode` | `plan`, `deploy`, `drift`, `preview`, `preview-cleanup` or `preview-expire`. |
| `plan-json` | Path to the `deployify plan --output json` document. |
| `up-to-date` | `true` when the plan has no changes. |
| `comment-url` | The plan comment. |
| `drift-json` | Path to the `deployify drift --output json` document. |
| `drifted` | `true` when an environment drifted. |
| `drifted-environments` | The environments that drifted, comma-separated. |
| `preview-env` | The PR environment's name. |
| `preview-url` | The PR environment's public address, when the target printed one. |
| `version` | The Deployify version that ran. |

## PR environments

`preview` deploys a pull request to an environment of its own, and `preview-cleanup` removes it
when the pull request closes. The environment is named `pr-<number>` and extends `preview-base`, so
define that one in `deployify-state.json`, usually as an abstract environment. The action adds
`pr-<number>` for the run with `deployify env add pr-<number> --extends <base>`; its state, release
history and lock live in the state backend under its own name, so pull requests don't share them.
On the Kubernetes targets each PR environment also gets namespaces of its own: `env add` gives an
extending environment the namespace prefix `{environment}-{basePrefix}`, so `pr-42` extending a
`preview` with prefix `shop` deploys to `pr-42-shop-{service}`, and destroying it can't touch
another pull request's namespaces or the base's. Its Ingress hosts are its own too, `{service}-pr-42.{domain}`
(the base's `*.{domain}` wildcard DNS covers them), and an explicit Key Vault or Secret Manager
`secretPrefix` becomes `pr-42-{prefix}`, so it doesn't write the base's secrets.
On Nomad and Nomad + Consul each PR environment gets a `jobPrefix` of its own, so `pr-42` runs
`pr-42-{service}` next to the base's jobs, with its own secrets and host volumes. See
[Sharing a namespace](/Deployify/targets/nomad/#sharing-a-namespace) for what it still shares.
On Azure Container Apps it gets an `appPrefix` of its own, so `pr-42` runs the apps `pr-42-{service}` in the
base's resource group and Container Apps environment, next to the base's apps, with Key Vault secrets of
its own.
On Google Cloud Run it gets a `servicePrefix` of its own, so `pr-42` runs the services `pr-42-{service}` in the
base's project and region, next to the base's services, with Secret Manager secrets of its own.
On DigitalOcean App Platform it gets an app of its own: an explicit `AppName` becomes `{app}-pr-42`, and an
explicit `ClusterName` of a database `{cluster}-pr-42`, which apply creates (and bills) unless `Create` is false.

`preview` runs `deployify ci` against it and comments where the preview is. `preview-cleanup` runs
`deployify destroy --auto-approve --volumes`, which takes the environment's data with it.

```yaml
# .github/workflows/preview.yml
name: Preview

on:
  pull_request:
    types: [opened, synchronize, reopened, closed]

concurrency:
  group: preview-${{ github.event.pull_request.number }}

permissions:
  contents: read
  pull-requests: write
  packages: write

jobs:
  preview:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v6
      - uses: docker/login-action@v3
        if: github.event.action != 'closed'
        with:
          registry: ghcr.io
          username: ${{ github.actor }}
          password: ${{ secrets.GITHUB_TOKEN }}
      - uses: lv3rmeulen/Deployify@v1
        with:
          project-path: src/MyApp.AppHost
          mode: ${{ github.event.action == 'closed' && 'preview-cleanup' || 'preview' }}
        env:
          RAILWAY_API_TOKEN: ${{ secrets.RAILWAY_API_TOKEN }}
```

The target has to make each environment separate. The [Railway target](/Deployify/targets/railway/#pr-environments)
does it with `CreateEnvironment`: each PR gets an ephemeral Railway environment, which
`preview-cleanup` deletes. Use a state backend that CI can reach, not a local file, so the cleanup
run finds what the preview run deployed.

### Expiring PR environments

A pull request that goes quiet keeps its environment running, and one whose cleanup run never
happened (a failed job, a closed fork PR) keeps it for good. Give the base a
[`ttl`](/Deployify/reference/state-file/#expiring-environments), such as `"ttl": "3d"`, and run the
action in `preview-expire` mode on a schedule. It runs `deployify env expire --auto-approve
--volumes`, which destroys every PR environment whose last deploy is older than its `ttl`, with its
data. The next push to the pull request deploys it again. Environments listed in
`deployify-state.json` don't expire through the base's `ttl`, only through one they set
themselves, so a `staging` that extends the same base is safe.

```yaml
# .github/workflows/preview-expire.yml
name: Expire PR environments

on:
  schedule:
    - cron: '41 * * * *'
  workflow_dispatch:

permissions:
  contents: read

jobs:
  expire:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v6
      - uses: lv3rmeulen/Deployify@v1
        with:
          project-path: src/MyApp.AppHost
          mode: preview-expire
        env:
          RAILWAY_API_TOKEN: ${{ secrets.RAILWAY_API_TOKEN }}
```

## Drift checks

On a `schedule`, the action runs [`deployify drift`](/Deployify/guides/drift-alerts/) against
every environment (or the one in `env`), writes the result to the job summary and, for each
environment that drifted, opens an issue labeled `deployify-drift` that lists what changed. When
what drifted changes, the issue is updated with a comment; when the environment matches its
deploy again, the issue is closed. A failed check opens no issue, but fails the job.

```yaml
# .github/workflows/drift.yml
on:
  schedule:
    - cron: '17 * * * *'

permissions:
  contents: read
  issues: write

jobs:
  drift:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v6
      - uses: lv3rmeulen/Deployify@v1
        env:
          SLACK_DRIFT_WEBHOOK: ${{ secrets.SLACK_DRIFT_WEBHOOK }}
```

The job needs the same target, remote-state and parameter credentials as the deploy job, since
the check reads the deployment state and asks the target for its live state. Alerts configured
under `drift.notify` are sent as well; set `issue: false` to rely on those alone.

## Build once, promote

For staging-then-production with the same images, run the action in `deploy` mode for staging
and promote in a later job; see
[build once, promote to production](/Deployify/guides/ci-cd/#github-actions--build-once-promote-to-production):

```yaml
- uses: lv3rmeulen/Deployify@v1
  with:
    mode: deploy
    env: prod
    deploy-args: --no-publish --require-digest
```
