---
title: "Nomad"
description: "Deploying an Aspire app to Nomad with Deployify."
---

Target ID: `Nomad`

Generates one job file per service (`<service>.nomad.json`) using the Docker driver, and submits
it through the Nomad HTTP API. A job file is the JSON that Nomad's job API takes, so you can also
run one by hand with `nomad job run -json api.nomad.json`. When `registryPassword` is set, the
file holds a placeholder instead of the password, which Deployify fills in when it submits the job.
A job that reads secrets can't be run by hand: its template names the revision of the secrets with
a placeholder too, which only `plan` and `apply` fill in.

```json
"targetConfig": {
  "nomad": {
    "address": "http://localhost:4646",
    "token": "optional-acl-token",
    "namespace": "default",
    "datacenters": ["dc1"],
    "deploymentMode": "Docker",
    "healthCheckType": "tcp",
    "internalHostNetwork": "private",
    "registryUsername": "myuser",
    "registryPassword": "env:REGISTRY_PASSWORD"
  }
}
```

Init flags: `--nomad-address`, `--nomad-token`, `--nomad-namespace`, `--nomad-datacenter`

Notes:

- **Networking.** Each Docker or Podman task gets dynamic host ports from Nomad, mapped to the
  ports the container listens on (from the AppHost, or from `basePort`, default 8080). Services
  find each other through the service catalog, so jobs can run on any node, several on one node,
  and next to their canaries: a reference such as `{api.bindings.http.url}` is written into the
  task's template, which looks up an instance of `api` (`nomadService`, or Consul's `service`
  when `serviceProvider` is `consul`) when the task starts and takes its address and host port,
  which the service registers as a `deployify-port-<label>` tag. If a dependency moves, the task
  restarts with its new address. This needs `registerServices` (on by default) and Nomad 1.4 or
  later. A load balancer in front of the services reads them from the catalog the same way.
  Container `args` can't be templated, so a service address in `args` stays on `localhost`;
  pass it as an environment variable instead (see [known limitations](/Deployify/reference/known-limitations/#nomad-container-args)).
- **Fixed ports.** A task keeps host networking and fixed host ports when you set
  `"fixedPorts": true` (for a load balancer or firewall that expects a service on a known port of
  every node), when its service has a Dapr sidecar (which reaches it on localhost), with
  `"registerServices": false` (services then reach each other on `localhost:<port>`, which only
  works on a single node), and in `raw_exec` mode. Two services on the same fixed port never share
  a node (Deployify warns), and such a service has no canary or blue-green.
- **Dapr.** A Dapr sidecar shares the host network with its app, so each one gets its own HTTP,
  gRPC and metrics ports, which the job reserves, and the app gets `DAPR_HTTP_PORT` and
  `DAPR_GRPC_PORT`. `dapr.componentsPath` and `dapr.configPath` are either paths on the clients
  (starting with `/`, mounted into the sidecar) or files next to `deployify-state.json` that are
  shipped in the job. See [Dapr on Nomad](/Deployify/guides/dapr/#ports-on-nomad).
- **Exposure.** Without a service mesh, every host port is reachable at the node's address. Set
  `internalHostNetwork` to the name of a Nomad client `host_network` (such as a private network)
  to put the ports of bindings that the AppHost doesn't mark external there, so only external
  ones listen on the default network. For mTLS and intentions between services use the
  `NomadConsul` target.
- **Health checks.** `healthCheckType` is `tcp` (default), `http` (uses `healthCheckPath`,
  default `/health`) or `none`. Aspire's `MapDefaultEndpoints()` only maps `/health` in the
  Development environment, so `http` checks fail in production unless you map it yourself.
- **Private registries.** `registryUsername` / `registryPassword` add an `auth` block for
  images on the registry they are for: `registryServer` when set (such as
  `"https://myregistry.azurecr.io"`), otherwise the registry in `containerRegistry`, otherwise
  Docker Hub. Images on any other registry, such as Aspire's `docker.io/library/postgres`, get no
  credentials, because a registry turns down credentials meant for another one even for a public
  image. The password is never written to the generated
  job file — the file holds a placeholder and the real value is filled in, in memory, when
  the job is sent to Nomad. If `registryPassword` is empty, `DEPLOYIFY_REGISTRY_PASSWORD` is used.
- **Secrets.** Secret parameters go to the job's Nomad Variable (`nomad/jobs/<job>`) and the
  task's template reads them, so they never appear in a job file. Each set of values is a revision
  (`r<n>__<KEY>`) that only the job version deployed with it reads: new secrets roll out with the
  job, as a rolling update or canaries, instead of restarting the running allocations, `plan`
  shows the job as changed, and a version that `auto_revert` goes back to keeps its old secrets.
  The newest 5 revisions are kept, plus any the running version still reads.
  Secrets, and variables that hold another service's address, reach the task through an env
  file that Nomad reads with go-envparse. Deployify writes each value there as a quoted string,
  so `#`, quotes, backslashes and newlines arrive as they are. Their names must start with a letter
  or `_` and contain only letters, digits, `_`, `.` and `/`; `generate` refuses any other name.
- **Volumes.** Each volume a resource has in the AppHost (`WithVolume`, `WithDataVolume`) becomes a
  Nomad host volume of the same name that the job mounts, so the service always runs on the node
  that holds its data. `apply` creates a missing host volume in the job's namespace, on a node in
  `datacenters` (Nomad 1.10 or later). With `"createVolumes": false`, Deployify creates nothing and
  the host volumes must be in the Nomad clients' configuration. Bind mounts are left out with a
  warning, as they name files on your machine, and `raw_exec` tasks can't mount volumes. A
  service with a writable volume has no canary or blue-green: the new version would run next to
  the old one and write to the same data. `destroy` keeps the host volumes unless you pass
  `--volumes`.
- **Ownership.** Generated jobs carry `meta { deployify-managed = "true" }`; `plan` only ever
  proposes deleting jobs with that marker.

Canary and blue-green use Nomad's own canaries, which Deployify promotes once they are healthy. Unpromoted canaries register with the `deployify-canary` tag. See [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).
