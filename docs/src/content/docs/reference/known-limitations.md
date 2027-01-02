---
title: "Known limitations"
description: "Things Deployify can't do yet, how it tells you, and what to do instead."
---

These are gaps in what Deployify supports today, not bugs. Each section says how Deployify
reacts and what to do instead.

## Nomad container `args`

On the [Nomad](/Deployify/targets/nomad/) and [Nomad + Consul](/Deployify/targets/nomad-consul/)
targets, a resource's arguments (`WithArgs`) are written into the task's `args` as they are.
Nomad renders templates into files and environment variables, not into `args`, which has two
consequences:

- **Service addresses (Nomad).** An argument that refers to another service, such as
  `api.GetEndpoint("http")`, can't be looked up in the service catalog when the task starts, as
  environment variables are. Deployify sets it to `localhost` and warns, which only works when
  both services run on the same node.
- **Secrets (both targets).** An argument that contains a secret parameter is written into the
  job file in plain text, and Deployify warns. Secrets in environment variables are kept in Nomad
  Variables instead.

The same applies to the `raw_exec` mode.

**Instead:** pass the value as an environment variable (`WithEnvironment`) and have the service
read it from there.

## Elsewhere in the docs

Smaller limitations are described on the page they apply to:

- On Kubernetes, rollouts need `kubectl`; without it there is no health gate.
  ([Rollouts](/Deployify/guides/rollouts/))
- On Azure Container Apps, rollbacks restore the revision template and Key Vault secrets, not
  app-level settings such as ingress. ([Rollouts](/Deployify/guides/rollouts/))
- On Nomad with `registerServices: false`, services reach each other on `localhost`, which only
  works on a single node. ([Nomad](/Deployify/targets/nomad/))
- On Nomad and Nomad + Consul, a service with a volume always runs on the node that holds its host
  volume, so it can't move to another node when that one is down, and it has no canary or
  blue-green. Creating the host volume needs Nomad 1.10 or later; on older Nomad, configure the
  host volumes on the clients and set `createVolumes` to `false`. ([Nomad](/Deployify/targets/nomad/))
- On Nomad and Nomad + Consul, a secret, or a variable that holds another service's address, is
  set from an env file: its name must start with a letter or `_` and contain only letters, digits,
  `_`, `.` and `/`, and if its value is empty, the variable is left unset rather than set to an
  empty string. ([Nomad](/Deployify/targets/nomad/))
- On Nomad, a service with a Dapr sidecar, `fixedPorts`, `registerServices: false` or `raw_exec`
  uses fixed host ports: two such services on the same port never share a node, and it has no
  canary or blue-green. Without `internalHostNetwork`, every service's host ports are reachable
  at its node's address. ([Nomad](/Deployify/targets/nomad/))
- Canary and blue-green aren't available on Docker Compose, IIS, the host target, DigitalOcean App
  Platform, Fly.io, Radius, Railway, Render or plugin targets, and Helm has no blue-green. On Kubernetes, canary weights are rounded to whole
  pods; on Nomad, the canaries' share is fixed for the whole rollout. With Key Vault on the Kubernetes targets,
  the candidate's new secrets reach the CSI driver's shared Secret at the start, so a running pod
  that restarts before promotion reads them.
  ([Canary and blue-green](/Deployify/guides/rollout-strategies/))
- On OpenShift, a project per service needs an account that can create and label namespaces. With
  `kubernetes.namespace` every service goes into one existing project instead, which needs only
  `admin` on it, but one environment per project. Container images that need root or a fixed user
  ID don't start under the default `restricted-v2` SCC.
  ([OpenShift](/Deployify/targets/openshift/))
- Cloud Run runs only HTTP services; containers such as databases have to run elsewhere.
  ([Google Cloud Run](/Deployify/targets/cloud-run/))
- On Fly.io and Radius, a rollback doesn't put back secret values the rollout changed: Fly doesn't
  version secrets, and Radius keeps none of a secret store's history.
  ([Rollouts](/Deployify/guides/rollouts/))
- Railway (plugin) has no canary or blue-green, mounts one volume per service, and never removes a
  custom domain, TCP proxy or volume mount it added; `apply` refuses while changes are staged in
  Railway's dashboard. ([Railway](/Deployify/targets/railway/))
- Render (plugin) has no canary or blue-green. It attaches one disk per service (and a service with a
  disk runs one instance), never resizes or deletes a database, never removes a custom domain it
  added, and replaces each service's environment variables with what the AppHost sets.
  ([Render](/Deployify/targets/render/))
- Fly.io (plugin) has no step-by-step canary or blue-green across `apply` runs;
  its `Strategy` setting (rolling, canary, blue-green) replaces each app's Machines within one
  `apply`. A Machine mounts one volume of its own, so Machines don't share data. Private images are
  copied into registry.fly.io, which needs crane, skopeo or docker buildx. A public app's endpoint
  ports are reachable on its public IPv6 address too. ([Fly.io](/Deployify/targets/fly/))
- [Run-once jobs](/Deployify/guides/jobs/) run on Kubernetes, Helm, OpenShift, Docker Compose, AWS ECS, Azure
  Container Apps, Google Cloud Run, Nomad, Nomad + Consul, the host target and IIS. Elsewhere a
  deploy with jobs stops before anything changes; set the job's `runOnce` to `false` to deploy it as
  a service. On ECS a job is a standalone task, which can't use Service Connect. A job runs on every
  apply, not only when it changed. ([Run-once jobs](/Deployify/guides/jobs/))
- Only Azure Container Apps creates the [Azure resources of an AppHost](/Deployify/targets/azure-container-apps/#azure-resources-from-the-apphost).
  On any other target, create them yourself and pass their connection details in as parameters.
- Only Docker Compose puts the AppHost's [files](/Deployify/targets/compose/#container-files) (`WithContainerFiles`) in containers. On any
  other target, Deployify warns that they are left out. Add them to the image instead.
- Only Azure Container Apps runs [scheduled jobs](/Deployify/guides/jobs/#scheduled-jobs). On any other target, a deploy
  with one stops before anything changes.
- Radius (plugin) runs databases as plain containers without persistent storage, doesn't use recipes
  yet, and a changed secret doesn't show in `plan`. ([Radius](/Deployify/targets/radius/))
