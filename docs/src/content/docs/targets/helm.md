---
title: "Helm"
description: "Deploying an Aspire app to Helm with Deployify."
---

Target ID: `Helm`

Deploys the Kubernetes target's manifests as Helm releases: each service becomes a chart, installed
as release `{service}` in namespace `{namespacePrefix}-{service}` with `helm upgrade --install`.
Cluster, namespace and resource settings are the Kubernetes target's (`targetConfig.kubernetes`).
Service names follow the [Kubernetes target's rules](/Deployify/targets/kubernetes/), and as release
names Helm allows at most 53 characters; generation stops with every name that doesn't fit, before
anything is written or applied.
Needs `helm` and `kubectl` on `PATH`, and the [helm-diff](https://github.com/databus23/helm-diff)
plugin, 3.3.0 or later (`helm plugin install https://github.com/databus23/helm-diff`): without it,
ping, plan, diff and apply stop at the start with that command. Rollback, destroy and prune's
removals work without it, so a failed deploy can always be undone. Helm won't take over objects `kubectl apply` created, so to move
an environment that's already deployed with the Kubernetes target, `deployify destroy` it first (or
let Helm adopt the objects by giving them its `meta.helm.sh/*` annotations and
`app.kubernetes.io/managed-by=Helm` label).

```json
"target": "Helm",
"targetConfig": {
  "kubernetes": { "context": "my-cluster", "namespacePrefix": "myapp", "ingressBaseDomain": "example.com" },
  "helm": {
    "chartVersion": "0.1.0",
    "chartVersionFromContent": false,
    "historyMax": 10,
    "wait": false,
    "timeout": "5m"
  }
}
```

Init flags: the Kubernetes ones (`--kubernetes-context`, `--kubernetes-namespace-prefix`,
`--kubernetes-ingress-domain`); `targetConfig.helm` gets the defaults above.

**Charts.** `generate`, `validate`, `plan` and `diff` write one chart per service to
`deployify-output/helm/{service}/`. The templates are the same objects `kubectl apply` would get,
except that the image, replica count, resources and ingress host and class come from `values.yaml`,
so they can be overridden. An [autoscaled](/Deployify/targets/kubernetes/#autoscaling) service has `autoscaling.minReplicas` and
`autoscaling.maxReplicas` there instead of `replicaCount`. The [hosts a service has of its own](/Deployify/targets/kubernetes/#hosts-and-paths-of-your-own),
which can be several with paths, are in the template. `Chart.yaml`'s `version` is `chartVersion`, and with `chartVersionFromContent` that plus a hash of the
chart's files as build metadata (`0.1.0+3f2a9c1d04be`), so it changes exactly when the chart does
(the Secret is left out of the hash, as `helm list` shows the version to anyone who can list releases). Its `appVersion`, which
`helm history` shows for each revision, is the image's tag, or for an image pinned by digest the
digest's first 12 hex digits after the tag (`v1.2@sha256:0123456789ab`). The Deployment template carries the ConfigMap's hash
(`deployify/config-hash`), so a `helm upgrade` that only changes configuration still rolls the pods,
and `helm rollback` brings back pods with the earlier values:

```bash
helm upgrade --install api deployify-output/helm/api -n myapp-api --create-namespace \
  --set image.tag=1.4.3 --set replicaCount=3
```

The Namespace is not part of the chart, because Helm keeps its release record in that namespace.
Deployify creates it before installing, with its usual label; install by hand with
`--create-namespace`. Every object goes in the release's namespace (`{{ .Release.Namespace }}`), so
a chart installs in any namespace you name. What the service connects to still assumes Deployify's
layout, though: its peers' addresses name their `{namespacePrefix}-{service}` namespaces, and a Vault
role is bound to the service's own. Regenerating rewrites `templates/` from scratch. Literal `{{ }}` in the
manifests (the Vault agent's template, values that contain braces) is escaped so Helm prints it.

**Secrets** work as on the Kubernetes target. With the `Inline` backend, values are in the chart's
`templates/secret.yaml` (owner-only file permissions, as `secret.yaml` is on Kubernetes) and in
Helm's release record in the cluster. When an upgrade changes that Secret, the pods are restarted. Keys the
chart no longer has are removed after the upgrade, as Helm's merge leaves behind a key that an
earlier chart held under `stringData`. With an external backend, no value is in the chart: the
`{service}-secrets` Secret is applied out of band before the release, and the pods are restarted
when only those values changed.

**Validate** runs `helm lint` on each chart, then renders it with `helm template` and gives the
objects to `kubectl apply --dry-run`, as the Kubernetes target checks its files: on the server when
the namespace exists, otherwise on the client (before a first deploy). `helm lint` only checks the
chart's form, so this is what catches what the API server would refuse, such as a bad resource
quantity. Without kubectl or a reachable cluster only `helm lint` runs; without helm, nothing does.

**Plan and diff** compare each chart with its release using the helm-diff plugin (see above). The
comparison is with the release's objects as they are in the
cluster (`helm diff --three-way-merge`), not with the manifest Helm stored for the release, so a
`kubectl edit`, `kubectl scale` or an object deleted by hand shows as a change, which the next
`helm upgrade` puts back, and drift checks report it. What the cluster adds by itself, such as
defaults and Helm's own labels, isn't a change. A service without a release is new; a Deployify
namespace of a service the AppHost no longer has is listed for removal, as prune would delete it.

Plan reads releases only in Deployify's own namespaces, one at a time (`helm list --namespace`):
Helm keeps releases as Secrets, and listing them across the cluster would need the right to list
every Secret in it. So a deployer needs what the Kubernetes target's does: to list namespaces, and
in each service namespace the rights it deploys with, which include reading Helm's release Secrets.
A namespace whose releases can't be listed makes only its service *could not be checked*.

**One namespace.** With `kubernetes.namespace`, every release goes into that one existing namespace,
as on the [Kubernetes target](/Deployify/targets/kubernetes/#one-namespace-for-every-service), and
the deployer only needs rights in it. Helm sets `app.kubernetes.io/managed-by: Helm` on what it
installs, just as on every other team's release there, so the environment's releases are recognized
by the `deployify/environment` label the charts carry. Plan compares only those, and prune and
destroy only uninstall those. A release of the same name that isn't the environment's stops apply
rather than being upgraded with Deployify's chart.

**Rollouts** are health-gated like on Kubernetes (the Deployment's generation is watched). The
snapshot is the release revision, and a rollback is `helm rollback` to it, which also restores the
ConfigMap and an inline Secret. An out-of-band Secret is restored as on Kubernetes: from memory
within the same run, and in a later one (a run resumed after a crash or a lost lock) from the copy
`{service}-secrets-rollback-g{generation}` kept in the service's namespace (the last five are kept).
Vault and Key Vault values are restored from their recorded versions. When secrets outside
the chart were restored, or the rollback changed the inline Secret, the pods must read the restored
values. When the rollback changes the pod template, it replaces the pods itself, and the new ones
read them. When both revisions have the same pod template, `helm rollback` alone would leave the pods
running with the newer values, so they are restarted after it.
A release the rollout created is uninstalled. **Destroy** and `apply --prune` run `helm uninstall`,
then delete the labeled namespace.

**Interrupted runs.** A helm that is stopped part-way (a cancelled run, a CI job that times out)
leaves its release `pending-install`, `pending-upgrade` or `pending-rollback`, and Helm then refuses
every upgrade with *another operation (install/upgrade/rollback) is in progress*. Deployify ends such
an operation before it changes the release: an upgrade or rollback goes back to the last revision
that finished (`helm rollback`), and a first install that never finished is uninstalled (volumes are
kept). When Deployify stopped that helm itself, in the same run, this happens at once, so cancelling
a health-gated deploy still rolls back. Otherwise the release must have been pending for longer
than one helm operation can take (`timeout` with `wait`, else Helm's default of five minutes), so a
helm still running from a killed job, or one started by hand, is never cut short; until then the
service fails with the command that ends it by hand. With no finished revision left to go back to,
it is left to you, with `helm history`.

Canary works as on the Kubernetes target, with promotion as a normal `helm upgrade`. Blue-green isn't offered on Helm; see [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).
