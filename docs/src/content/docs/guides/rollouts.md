---
title: "Health-gated rollouts and rollback"
description: "How apply deploys in waves, gates on health, and rolls back."
---

On every target (**AWS ECS**, **Nomad**, **Nomad + Consul**, **Kubernetes**, **Azure Container Apps**, **Google Cloud Run**, **Docker Compose**, **IIS**, **Host**, **Argo CD** and **Flux**, and the **Railway**, **Render**, **Fly.io**, **DigitalOcean** and **Radius** plugins), `apply` and `ci` deploy services in
dependency order, one wave at a time, and wait for each wave to become healthy before moving on.
If a service fails, doesn't become healthy within the timeout, or the run is canceled with
Ctrl+C, every service the rollout touched is put back on the revision it ran before, in reverse
order, and each restored service is checked for health again.

```bash
deployify apply --auto-approve --health-timeout 300   # seconds per service (default 600)
deployify apply --auto-approve --no-rollback          # gate on health, leave a failure in place
deployify apply --auto-approve --no-health-gate       # old behavior: deploy and return
deployify apply --auto-approve --rollback-timeout 600 # budget for the whole rollback (default 900)
```

Services are replaced with each platform's rolling update unless they use a
[canary or blue-green strategy](/Deployify/guides/rollout-strategies/), which the same health gate
runs step by step.

Exit codes: `0` healthy, `1` failed (nothing rolled back), `2` failed and rolled back,
`3` failed and the rollback did not complete — check the services listed in the output.

Every rollout writes a journal to `.deployify/rollouts/<id>.json` next to `deployify-state.json`
with what ran before, what was deployed and what happened; a lock file there stops two rollouts
to the same environment from running at once. Add `.deployify/` to your `.gitignore`.

Use a unique image tag per release: with `latest`, a rollback re-deploys the same tag, which may
already point at the new image. The rollout warns when it sees a mutable tag.

On ECS the deployment circuit breaker with rollback is turned on by default
(`"deploymentCircuitBreaker": false` under `targetConfig.ecs` turns it off). When ECS reverts a
service itself, Deployify waits for the old task definition to be healthy instead of rolling back
a second time. Rolling back also puts the service's SSM parameters back: the journal records each
parameter's version (never its value), and the rollback writes that version's value back as the
newest version before the tasks restart. SSM keeps a parameter's last 100 versions. With the
`SecretsManager` backend there's nothing to put back: each task definition revision is pinned to
the secret version it was deployed with, so the previous revision reads the previous values.

On Nomad, jobs get `auto_revert = true` in their update block by default (`"autoRevert": false`
under `targetConfig.nomad` or `targetConfig.nomadconsul` turns it off), and Nomad's own deadlines
(`update.healthyDeadline` and `update.progressDeadline`; see [Nomad](/Deployify/targets/nomad/)) decide when
it gives up on a version. A revision is a job
version; rolling back reverts the job, which Nomad registers as a new version, and Deployify waits
for that one. Each job version reads its own revision of the job's secrets in Nomad Variables, so
new secrets never reach the version that is running, and a version Nomad's `auto_revert` goes back
to still finds the secrets it was deployed with. Job secrets are also put back first. Nomad keeps no history of a
variable, so before a rollout changes a job, Deployify copies its secrets to
`deployify/rollback/<job>/v<version>` (a path the job's own tasks can't read; the newest 5 copies
are kept) and the journal records only that path, which lets `deployify rollback` restore them
later too. The Deployify token needs write access to `deployify/*` variables; without it, secrets
are only restored by a rollback in the same run. With Nomad + Consul, a service that registers a Consul check must also have a
passing instance in Consul before it counts as healthy.

On Kubernetes, rollouts need `kubectl` (without it, `apply` uses the API fallback as before, with no
health gate). A service is healthy when its Deployment has caught up with the change and every pod
is updated and available, the same test `kubectl rollout status` uses; a Deployment that exceeds its
progress deadline fails. Rolling back puts the service's ConfigMap and Secret back first, then runs
`kubectl rollout undo` to the captured revision and restores the replica count (an
[autoscaled](/Deployify/targets/kubernetes/#autoscaling) service keeps pods the autoscaler added); a Deployment that
the rollout created is scaled to zero. So that a later `deployify rollback` can restore them too,
the rollout keeps copies of the ConfigMap and Secret in the service's namespace
(`<service>-config-rollback-g<generation>`, `<service>-secrets-rollback-g<generation>`, labeled
`deployify/rollback-of=<service>`; the newest 5 are kept), and the journal records only their
names. Secrets in Vault or Key Vault are put back too: the journal records their versions (the KV
entry's version, each Key Vault secret's version id, never a value), and the rollback writes those
versions' values back as the newest version, so a later `deployify rollback` restores them as well.
A version Vault or Key Vault no longer has fails the rollback. When nothing replaces the pods (the
rollout changed only secrets), the rollback restarts them. Kubernetes keeps 10 old ReplicaSets by default (`revisionHistoryLimit`); older revisions can't be
rolled back to.

On Azure Container Apps, a revision is the Container Apps revision name. A revision is healthy once
it is provisioned, active and running (scaled to zero counts), isn't reported unhealthy, and the
app has made it its latest ready revision. Rolling back runs `az containerapp revision copy` from
the captured revision, which creates a new revision with the old template, and waits for that one;
an app the rollout created is deleted. With the Key Vault secret backend, the app's secrets are put
back first: the journal records each secret's version (never its value), and the rollback writes
that version's value back as the newest version, since apps reference secrets without a version.
Other app-level settings outside the revision template (ingress, secret definitions) are not
rolled back. Without [HTTP probes](/Deployify/targets/azure-container-apps/#health-probes),
Container Apps only checks that the app's port is open (or, without ingress, that its container
starts), so add them to get a meaningful gate.

On Google Cloud Run, a deploy is identified by the service's generation until Cloud Run names the
new revision; it is healthy once Cloud Run has picked up the change, the new revision is ready and
it has all the traffic. Rolling back sends all traffic back to the revision that served before,
which Cloud Run keeps along with the secret versions it was deployed with. A service the rollout
created is deleted.

On Docker Compose, a revision is the image ID (`sha256:…`) the service's containers run, so a
rollback works even with a `latest` tag as long as the old image is still in the local image store
(don't `docker image prune` between deploys). Services are brought up one at a time with
`up -d --no-deps`, and once all are healthy a final whole-project `up -d --remove-orphans` removes
services no longer in the manifest, as a plain apply does. A service is healthy when its containers
run the new image, aren't restarting, and pass their healthcheck if they have one
(`generateHealthChecks`); a container that exits, restarts twice or turns unhealthy fails the
rollout. Rolling back removes the containers of a service the rollout created, and brings any other
service back up as it was deployed before: its image, environment, arguments, mounts, ports, files and
other settings.

For that, each deploy saves every service as Compose resolved it, in `.deployify-rollback/<service>.<hash>.yml`
next to the compose files. It's owner-readable only, like the generated `.env` files, since it holds the
same secrets, and the newest 5 per service are kept. A small `rollback.<service>.override.yml` pins the old
image ID. What is in the folder of a bind mount isn't saved, only the mount itself.

Without a saved file, which is the case for a service deployed by a Deployify version that didn't
save them yet, only the image and the environment come back, with a warning. The environment then comes from the
container that ran before the rollout, and the override uses Compose's `!override` tag, which needs Docker
Compose 2.24.4 or later.

On IIS, a revision is a release folder on the server (`{tag}-{fingerprint}`), so rolling back
switches the site back to the folder it ran from before. The site's settings come back with it:
each apply also keeps that release's bindings and environment variables, secrets included, in
`settings/{release}.json` next to the releases, readable by Administrators and SYSTEM only. The
journal only records the release name. A site is healthy when it runs the new release, its site and
application pool are started, and a request from the server to `healthPath` (default `/`) gets a
response below 500. The ASP.NET Core Module's "app failed to start" pages (`500.3x`, `502.5`), a
pool stopped by rapid-fail protection, or a site IIS couldn't start (a port in use) fail the rollout
at once. A site the rollout created is removed. A rollback can only go back to a release still on
the server: the newest `keepReleases` (default 3, at least 2) are kept.

On the host target, a revision is a release folder on each host, and rolling back switches the
service back to the folder it ran from before, on every host, with that release's environment
(an environment file on Linux, saved settings on Windows). With several hosts, `apply` deploys host
by host and waits for the service to be healthy on one before it moves on, so a failing build
stops at the first host. See [the host target](/Deployify/targets/host/#health-checks-and-rollback)
for what counts as healthy.

On Argo CD and Flux, each service is a commit of its own, pushed and then watched through the
controller's status: the service is healthy once its Application or Kustomization has taken up that
commit (or a later one, since the next service's commit follows) and reports it healthy. The commits
must be pushed (`gitops.push`), and kubectl must be able to read the controller's objects. Rolling
back is a new commit that puts the service's folder and registration back as they were when the
rollout started; history is never rewritten. A service's Secret (with the `KubernetesSecret`
backend, for example) is applied with kubectl rather than committed, so the rollback also applies
the values it had when the
rollout started (from memory in the same run, and in a later one, such as `deployify rollback`, from
the copy `<service>-secrets-rollback-g<generation>` kept in the service's namespace, as on
Kubernetes) and restarts the service's pods when that changed it. Vault and Key Vault values are restored from
their recorded versions, as on Kubernetes, also in a later run. A service the rollout added is removed as prune removes it. `gitops.wait` doesn't apply to a rollout, which always waits.

On the Render plugin, a revision is a Render deploy. A deploy that fails to build, start or pass its
health check never takes traffic: Render keeps the previous one live, which counts as reverted by the
platform. Rolling back uses Render's rollback to the deploy that served before, which brings back its
image, start command, instance count and environment variables. A service the rollout created is
deleted. Databases count as healthy once they exist.

On the Fly.io plugin, each app is deployed the way `apply` deploys it (Machines replaced with the
app's `Strategy`, each waited on until its checks pass), and a revision is the Machine config every
Machine carries. Rolling back puts each Machine back on the config it had: updated Machines are
updated back, Machines the rollout added are destroyed and Machines it replaced are started again.
Fly doesn't version secrets, so a secret the rollout changed keeps its new value. An app the rollout
created is deleted.

On the DigitalOcean plugin, App Platform deploys a whole app at a time, so a rollout updates the app
once per component: the spec that serves, with only that component changed. A deployment that fails
never goes live, which counts as reverted by the platform, and the next component is built on the
spec that serves, not on the failed change. Rolling back deploys the spec that serves with the
component put back as it was in the deployment that served before the rollout. A component the
rollout added is removed (the app too, when it was the only one).

On the Radius plugin, each container is a `rad deploy` of a Bicep file with only that container in
it, so the others aren't touched; the gateway keeps the routes of the containers that exist. A
container is healthy once Radius reports it provisioned with the new image. Radius keeps no history,
so the journal holds the container as `rad resource show` printed it (secret values are references to
secret stores, not values), and rolling back deploys that again. Secret store values aren't rolled
back. A container the rollout added is deleted.

```bash
deployify status                        # recent rollouts in this environment
deployify status --rollout <id>         # per service: before, deployed, restored, detail
deployify rollback --auto-approve       # undo the latest rollout from its journal
deployify rollback --rollout <id>       # undo a specific one
```

`rollback` restores every service the rollout touched that isn't already back, in reverse order,
and waits for each one to be healthy. Where a rollout can't run (the target's CLI or API token is
missing, say, or Argo CD's `autoSync` is off), it refuses before restoring anything and says why;
`--dry-run` does too. It exits `0` when everything is restored and `3` when a
service could not be.
