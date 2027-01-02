---
title: "Generate, plan and apply"
description: "The everyday loop: write artifacts, preview the change, deploy."
---

See [Health-gated rollouts](/Deployify/guides/rollouts/) for what `apply` does while it deploys, and the [CLI reference](/Deployify/reference/cli/) for every option.

## `ping`

```bash
deployify ping
deployify ping --env prod
```

Checks that the environment's target can be reached with its settings and credentials: the cluster or API answers, and the command-line
tools the target needs are there. Some targets check more, such as an upload's folder on [Host](/Deployify/targets/host/) and
[IIS](/Deployify/targets/iis/). It doesn't read the AppHost or change anything, so you can run it before there is something to deploy. It
exits with `1` and the reason when the target can't be reached.

## `generate`

Writes artifacts (Nomad job files, Kubernetes YAML, Helm charts, `docker-compose.yml`, ECS task definitions, ACA specs) to `deployify-output/` without contacting the cluster. Use this as a standalone step in CI or to inspect outputs before planning.

```bash
deployify generate
deployify generate --env prod --target Kubernetes
deployify generate --env prod --target Helm   # one Helm chart per service, from the same settings
deployify generate --env prod --portable      # compose files that run without Deployify
```

`--portable` is for Docker Compose only; see [Run without Deployify](/Deployify/targets/compose/#run-without-deployify).

## `plan`

Generates artifacts and compares them against the live cluster state. Exits 0 even when the cluster is unreachable — the diff is best-effort. On the Kubernetes family and Docker Compose, a cluster or Docker daemon that can't be reached puts every service under **Could not be checked** rather than reporting them as new, so it can't pass for a first deploy in `--output json` or a PR comment.

A service that exists on the target but couldn't be compared is listed under **Could not be checked**, with the reason, instead of being guessed as an update. Typical reasons: the cluster can't be reached, Docker isn't running, `kubectl diff` failed (on Windows it needs a `diff` program — add Git's `usr\bin` folder to `PATH` or set `KUBECTL_EXTERNAL_DIFF`), only the in-cluster API fallback is available, Nomad's plan API returned an error, or Docker Compose is older than 2.18 and has no `up --dry-run`. `plan` and `diff` use the same comparison, so they always agree.

Manifest resources Deployify can't deploy (executables, Azure or AWS infrastructure, unknown
types) are reported before the plan and counted as **not deployed** in
its summary. When a deployed service depends on one, `plan` exits 1, and `apply` and `ci` stop
before changing anything. See [ignored resources](/Deployify/reference/state-file/#ignored-resources) to
mark the ones you deploy another way.

The same goes for a parameter a deployed service uses that has no value: `plan` and `generate` exit 1,
and `apply`, `ci` and `aspire deploy` stop, naming the parameter and the variable to set. See
[parameters and secrets](/Deployify/guides/parameters-and-secrets/).

```bash
deployify plan
deployify plan --env prod
```

## `apply`

```bash
deployify apply
deployify apply --auto-approve          # skip confirmation prompt
deployify apply --env prod --auto-approve
deployify apply --dry-run               # generate + plan only, no changes applied
```

## `diff`

```bash
deployify diff
deployify diff --env prod
```

`diff` lists each service with how it differs, then what changed where the target says: a
single value on one line (`api instance_count: 1 → 2`), or for Kubernetes and Helm the whole
`kubectl diff` or `helm diff` output under the service, with added lines in green and removed
lines in red. Secret values Deployify resolved during the run are shown as `****`; Kubernetes
Secrets are hidden by `kubectl diff` and helm-diff themselves. The same values are in
`--output json`.

A Kubernetes or Helm diff can be long. `--summary` prints only the table and the counts:

```bash
deployify diff --env prod --summary
```

## `validate`

```bash
deployify validate
deployify validate --env prod
```

## `explain` / `graph`

```bash
deployify explain
deployify graph
```

## `watch`

Watches `*.cs`, `*.csproj`, `*.json`, `*.yaml`, `*.yml`, and `*.toml` files for changes (debounced 500 ms) and re-runs generate + plan on every change. Does not apply — run `deployify apply` separately when ready.

```bash
deployify watch
deployify watch --debounce 1000         # wait 1 s after last change
deployify watch --no-generate           # re-run plan diff only
```

Press **Ctrl+C** to stop.
