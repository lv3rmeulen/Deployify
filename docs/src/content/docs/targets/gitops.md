---
title: "Argo CD and Flux (GitOps)"
description: "Deploying an Aspire app to Argo CD and Flux (GitOps) with Deployify."
---

Target ID: `ArgoCd` / `Flux`

Instead of applying to the cluster, Deployify commits the Kubernetes target's manifests to a config
repository and lets the GitOps controller apply them. Both targets write the same thing: a folder per
service under `{path}/{service}` with the usual manifests and a `kustomization.yaml`, a root
`kustomization.yaml` listing the services, and the controller's objects under `{path}/_registration/`.
They differ only in those objects and in how status is read:

| | Argo CD (`ArgoCd`) | Flux (`Flux`) |
|---|---|---|
| Per service | `Application` `{namespacePrefix}-{service}` in `argocd` | `Kustomization` `{namespacePrefix}-{service}` in `flux-system` |
| Shared | — (repository credentials are configured in Argo CD) | a `GitRepository` (or an existing one: `createSource: false`) |
| Removing a service | the Application's resources finalizer | `prune: true` on the Kustomization |
| `wait` watches | `status.sync.revision`, sync and health status, and that the sync operation has finished | `lastAppliedRevision` and the `Ready` condition |

```json
"target": "ArgoCd",
"targetConfig": {
  "kubernetes": { "context": "my-cluster", "namespacePrefix": "myapp", "ingressBaseDomain": "example.com" },
  "gitops": {
    "repoUrl": "https://github.com/acme/platform-config.git",
    "branch": "main",
    "path": "clusters/prod",
    "push": true,
    "register": true,
    "wait": false,
    "waitTimeoutSeconds": 300
  },
  "argocd": { "namespace": "argocd", "project": "default", "autoSync": true, "prune": true, "selfHeal": true }
}
```

For Flux, use `"target": "Flux"` and
`"flux": { "namespace": "flux-system", "sourceName": null, "createSource": true, "secretRef": null, "interval": "1m", "timeout": "5m", "prune": true }`.
`path` defaults to `deployify/{environment}`. `argocd.namespace` and `flux.namespace` must be
Kubernetes namespace names, and `flux.sourceName` and `flux.secretRef` Kubernetes object names;
plan says which setting isn't. Environments can share a repository, even with
nested paths (`deployify` and `deployify/staging`): a folder that holds another environment (it
has a `_registration` folder) is never taken for a service. Apply refuses a path inside another
environment's service folder, and a service whose folder would replace another environment.
Each environment folder names its environment in `_registration/.deployify-environment`, and plan,
apply, rollback, prune and destroy refuse a folder that names another one, before changing anything.
A folder an earlier release wrote, without that file, goes to the environment that gives its
Applications or Kustomizations the names they have. An environment added with `env add --extends` (a PR
environment) that inherits an explicit `path` gets `{path}-{environment}`, such as
`deployify/prod-pr-42`; without one, it gets `deployify/{environment}` anyway.
`repoUrl` can't start with `-`, and `branch` must be
a branch name git accepts (no spaces, `..`, `:`, `~`, `^`, `?`, `*` or `[`, and not starting with
`-`): git would read either as an option otherwise. `repoUrl` can't hold a password or token
(`https://user:token@…`) either: it is committed in the Application or GitRepository and applied
to the cluster. Give git its credentials through your credential helper or SSH agent, Argo CD
through its repository credentials, and Flux through a Secret named in `flux.secretRef`. A user
name alone (`https://deploy@…`, `git@github.com:…`) is fine. Init flags: the Kubernetes ones plus `--gitops-repo`,
`--gitops-branch` and `--gitops-path`.

Needs `git` (with access to the repository through your credential helper or SSH agent; git is never
allowed to prompt) and, to register services, put secrets or a registry login
(`kubernetes.registryCredentials`) in the cluster or wait, `kubectl`.
Deployify works in its own clone (`gitops.checkoutDirectory`, by default in your local application
data: `~/.local/share/deployify/gitops` on Linux, `%LOCALAPPDATA%\deployify\gitops` on Windows) and
resets it to the remote branch on every run. A command holds a lock on the clone while it uses it, a
`.lock` file beside the folder, so a `plan` or a drift check never resets it in the middle of an
`apply`: the second command waits, up to ten minutes, and then fails saying the clone is in use. The
operating system frees the lock when a process ends, so a crashed run never leaves it held.

**Generate, validate, plan and diff** write the folder to `deployify-output/gitops/tree/`. `validate`
builds each service folder with `kubectl kustomize`. `plan` and `diff` compare it with what is
committed on the branch — the desired state the controller works from, not the live cluster:
a service without a folder is new, one whose files differ is changed (the files are listed), and a
service folder Deployify committed that the AppHost no longer has is listed for removal. A folder
counts as a service only with its registration in `_registration/`: other folders under the path, such
as Kustomize folders of your own, are left alone, and apply refuses to replace one named like a service.

**Apply** puts secrets in their backend, copies the folders into the clone, commits
(`deployify: update {env} (…)`) and pushes; nothing is committed when nothing changed. A rejected
push (someone pushed in between) fails the run: run apply again. With `register` on, it then applies
the controller's objects from the committed folder (`kubectl apply`), fails with a hint when the
controller's CRD isn't installed, and asks the controller to look now (Argo CD's refresh annotation,
Flux's `reconcile.fluxcd.io/requestedAt`). Turn `register` off when the objects are managed elsewhere,
for instance with an app-of-apps pointing at `{path}/_registration`. With `push` off, apply only
commits, for a pipeline that pushes or opens a pull request itself: push from the clone
(`gitops.checkoutDirectory`; apply logs where it is). Until the remote has that commit, on the branch
or on a branch for a pull request, Deployify doesn't update the clone, since that would throw the
commit away: plan, apply and destroy stop and say so. To throw the commit away instead, delete the
`.unpushed` file beside the clone. Secrets still change when apply runs, not when the commit is
merged, and with `register` on the Application or Kustomization of a new service reports its folder
missing until then. With `wait` on, apply returns once
every service's object has applied the new commit, or a later one that includes it (another
environment in the same repository may push meanwhile), and is healthy, and fails a service the
controller reports as failed or degraded. `waitTimeoutSeconds` is how long it waits; on Flux it waits
at least a minute longer than `flux.timeout`, since Flux reports a service whose objects aren't ready as
failed only once that has passed. Neither controller says a service failed while its pods
crash or can't pull their image, only once a deadline has passed (Flux's `timeout`, the Deployment's
`progressDeadlineSeconds`, 10 minutes by default, on Argo CD). So once the controller has applied the
commit, the wait and the rollouts' health gate also read the Deployment and its new pods with kubectl:
a new pod in `CrashLoopBackOff`, `ImagePullBackOff` or with an invalid image name, or a Deployment past
its progress deadline, fails the service at once, with that reason. Old pods, and reasons that can
clear by themselves (one failed pull, a Secret the same sync is still creating), don't count, and a
service with a canary or blue-green strategy is left to Argo Rollouts or Flagger.

**Rollouts.** `apply`, `ci` and `aspire deploy` deploy one service at a time, as
[health-gated rollouts](/Deployify/guides/rollouts/): each service is a commit of its own, pushed,
registered and then watched until the controller has taken it up (or a later commit) and reports the
service healthy. A service that fails puts the services before it back, each in a new commit that
restores its folder and registration as they were when the rollout started; history is never
rewritten, and `deployify rollback` works the same way. A `{service}-secrets` Secret applied out of
band isn't in those commits, so the rollback applies the values it had when the rollout started: from
memory within the same run, and in a later one from the copy `{service}-secrets-rollback-g{generation}`
the rollout keeps in the service's namespace (the last five are kept, and the controller never
prunes them, since they aren't in the repository). A copy that is gone is reported, and the
repository is put back regardless. A service the rollout added is removed as prune removes it. Rollouts need `push` on and kubectl and, on Argo CD, `autoSync` on: without it
Argo CD doesn't sync a commit until someone does, so apply deploys everything at once, as with
`--no-health-gate`, and says why. `gitops.wait` only applies to `apply --no-health-gate`, which
commits everything at once as before; with `autoSync` off it doesn't wait either.

**Secrets** must stay out of git, so the `Inline` backend is refused for services with secrets: use
`KubernetesSecret`, `Vault` or `KeyVault`. As on the Kubernetes target, the `{service}-secrets` Secret
is applied out of band before the commit (it is not in the repository, so the controller never prunes
it). Deployify doesn't restart the pods itself: when the values change, it sets the
`deployify/secrets-updated` annotation on the pod template to the time, so the commit changes the
Deployment and the controller rolls the pods as it applies the commit, together with everything else
in it. The controller's health checks, `wait` and the rollout's health gate watch that as they watch
any other change, and a canary or blue-green strategy takes the new values through its steps too.
Plan doesn't read the secrets, so it doesn't list a change to their values alone; apply commits it.
If apply fails before the new version is pushed (a rejected push, say), it puts the Secret back as it
was, so the running pods don't pick up values meant for a version that never shipped when they next
restart. A rollout does the same when it rolls a service back; if the secrets can't be put back then,
it still restores the service's folder and fails, saying so.

**Destroy** and `apply --prune` delete the service's Application or Kustomization and wait while the
controller removes what it deployed (including the namespace), then remove the folder and push. With
`register` off only the folder is removed; delete the object where it is managed. On Flux, a
Kustomization with `prune` off leaves everything it applied running when it is deleted, so destroy and
prune refuse such a service and change nothing: set `flux.prune` to `true` and apply first. Argo CD
Applications always remove their resources, whatever `argocd.prune` says.

**One namespace.** With `kubernetes.namespace`, every service's manifests go into that one existing
namespace, with no Namespace in the folders, as on the
[Kubernetes target](/Deployify/targets/kubernetes/#one-namespace-for-every-service). Each service keeps
an Application or Kustomization of its own, still named `{namespacePrefix}-{service}`. The
controller needs rights in that namespace, which Argo CD's project or Flux's service account must
allow. When apply talks to the cluster (to register the services, or to put secrets there), it claims
the namespace for the environment first and stops if another environment has it. With `register`
off and no secrets in the cluster, apply doesn't talk to the cluster, so the namespace isn't claimed
until a run that does. Removing a service deletes its Application or Kustomization, then the Secret
Deployify wrote beside it; the namespace stays. Once nothing of the environment is left, destroy
gives up the claim.

Canary and blue-green are run by a controller in the cluster: Argo Rollouts with Argo CD, Flagger
with Flux. Deployify commits a `Rollout` or a Flagger `Canary` next to the service's manifests. For
canary weights with Flagger, set the provider that routes the traffic:

```json
"flux": { "flagger": { "provider": "nginx", "interval": "1m", "threshold": 2 } }
```

See [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).
