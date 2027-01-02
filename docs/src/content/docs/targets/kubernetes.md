---
title: "Kubernetes"
description: "Deploying an Aspire app to Kubernetes with Deployify."
---

Target ID: `Kubernetes`

Generates `Deployment`, `Service`, and optionally `Ingress` or Gateway API `HTTPRoute` manifests. Applies via `kubectl`.

```json
"targetConfig": {
  "kubernetes": {
    "context": "my-cluster",
    "namespacePrefix": "myapp",
    "ingressBaseDomain": "example.com",
    "generateIngress": true,
    "defaultReplicas": 2,
    "cpuRequest": "100m",
    "cpuLimit": "500m",
    "memoryRequest": "128Mi",
    "memoryLimit": "512Mi",
    "ingressClassName": "nginx"
  }
}
```

Init flags: `--kubernetes-context`, `--kubernetes-namespace-prefix`, `--kubernetes-ingress-domain`

Deployify talks to the cluster through `kubectl`, with your kubeconfig and `context`. Without kubectl
it can still apply from inside a cluster (a pod with a service account, such as a CI runner), straight
to the Kubernetes API of the cluster it runs in. It refuses to when `context` or `kubeConfigPath` is
set, since those name a cluster only kubectl can reach. When kubectl is there and an apply fails,
that is the result, with kubectl's error.

`defaultReplicas` is for services without a number of their own, from `WithReplicas` in the AppHost or a
`count` override; see [replicas](/Deployify/reference/state-file/#replicas).

Probes default to `tcpSocket`; set `"healthCheckType": "http"` (with `"healthCheckPath"`) for an
`httpGet` readiness probe, or `"none"` to omit them; any other value is an error. Liveness stays
`tcpSocket` unless you also set `"healthCheckLivenessPath"`, such as `"/alive"` for Aspire's
ServiceDefaults: `/health` runs every check, a database's included, and a failing liveness probe
restarts the pod, so a database outage would restart every replica. Both paths must start with `/`. An `Ingress` is only
generated for HTTP endpoints marked external in the AppHost (`WithExternalHttpEndpoints()`). All resources carry the
`app.kubernetes.io/managed-by=deployify` label.

The pods read their configuration from the `{service}-config` ConfigMap, which a running pod never
reads again. So the pod template carries a hash of the ConfigMap's values as the
`deployify/config-hash` annotation: when a value changes, the template changes and the pods roll
(under the health gate, when it's on), and a rollback to an earlier template brings back the earlier
values. The hash covers the ConfigMap only, never a secret value.

Service names must be valid Kubernetes names: lowercase letters, digits and `-`, starting with a
letter and ending with a letter or digit, and short enough that `{namespacePrefix}-{service}` stays
within 63 characters (55 for the name itself with a canary or blue-green rollout, whose candidate adds
`-preview`). Generation stops with every name that doesn't fit, before anything is applied; rename the
resource in the AppHost. Endpoint names are turned into valid port names on their own.

`apply` also removes what a service no longer generates. After applying a service, it deletes the
objects in the service's namespace that carry Deployify's label but aren't in its generated files: an
`Ingress` once the endpoint stops being external or `generateIngress` is turned off, the `Secret` of
secret values that moved to Vault, a `ServiceAccount` no longer needed. `plan` and `diff` list these
deletions. Kept are the Secret Deployify applies from memory, the registry Secret, rollback copies,
canary and preview objects, run-once Jobs, and PersistentVolumeClaims, which hold data. A run-once
job removes the Service and Ingress left from when it ran as a service. Files a service no longer
has are deleted from its output folder too. Without kubectl, the in-cluster API fallback doesn't
remove anything.

Two settings exist for OpenShift and are off by default: `"routes": {}` generates an OpenShift
`Route` instead of an `Ingress`, and `"restrictedPodSecurity": true` gives every pod the restricted
Pod Security Standard's security context. A pod whose container listens below port 1024 then also
gets the `net.ipv4.ip_unprivileged_port_start` sysctl, a safe one the restricted standard allows,
so the container can bind its port without root. The [OpenShift target](/Deployify/targets/openshift/)
turns both on for you, and checks that the cluster serves Routes. It also reads both from this
section, so an environment moved over to it keeps them.

## Namespaces

Each service gets a namespace of its own, `{namespacePrefix}-{service}`, labeled
`app.kubernetes.io/managed-by=deployify` and `deployify/service={service}`. A namespace belongs to
an environment only when it carries both labels and its name is exactly the environment's prefix,
`-`, and that service. So `plan`, `prune` and `destroy` never take another environment's namespaces
for their own, even when the prefixes overlap (`shop` and `shop-staging`).

Two environments on one cluster still need different prefixes. When a prefix and a service name run
together into a namespace another environment's service already has (`shop` + `staging-api` and
`shop-staging` + `api` both make `shop-staging-api`), `apply` stops and says so rather than take it
over.

`destroy` never deletes a namespace that also holds Deployify's state or generated parameter values.
With the `KubernetesSecret` secret backend, `{namespacePrefix}-system` holds those values, so a
service can't be named `system`.

### One namespace for every service

To deploy into a namespace you're given rather than ones Deployify creates, set `namespace`:

```json
"kubernetes": { "namespace": "shop-staging" }
```

Every service then goes into that namespace, and Deployify never creates, labels, lists or deletes a
namespace. The account only needs rights inside that one namespace (the `admin` role on it, say),
not cluster-wide rights to namespaces. The namespace must exist before the first `apply`.

- One environment per namespace. The first `apply` claims the namespace for the environment with a
  ConfigMap, `deployify-environment`. Another environment's `apply` there stops and says whose it is,
  and its `plan` and `destroy` see none of the services there as its own. PR environments need a
  namespace each.
- Every object Deployify generates gets a `deployify/environment` label with the environment's name,
  and a service's objects are told apart by their `app` label. `prune`, removing a service and
  `destroy` only ever touch the environment's objects with that service's `app`, and the Secret
  Deployify writes beside them. Anything else in the namespace stays.
- A Deployment or Service of the same name as a service that isn't the environment's (another
  team's `api`, say) stops `apply` for that service rather than being taken over.
- Generated parameter values (the `KubernetesSecret` backend) are kept in the same namespace.
- `destroy` deletes the services' objects, not the namespace. Once nothing of the environment is left,
  it also deletes the claim, so another environment can use the namespace. A service removed without
  `--volumes` keeps its PersistentVolumeClaims, and the claim stays with them.
- With a canary or blue-green rollout, a service's candidate is named `{service}-canary` or
  `{service}-preview`, so no other service may have that name.
- `namespacePrefix` is still used for Vault roles and paths and Key Vault secret names.

The Helm, Argo CD and Flux targets support `namespace` too: see [Helm](/Deployify/targets/helm/) and
[GitOps](/Deployify/targets/gitops/).

## PR environments

An environment added with `env add --extends`, as the [GitHub Action](/Deployify/guides/github-action/#pr-environments)
does for each pull request, gets a namespace prefix of its own: `{environment}-{basePrefix}`. So
`pr-42` extending a `preview` with prefix `shop` deploys to `pr-42-shop-{service}`, and destroying it,
or letting its `ttl` expire, can't touch another pull request's namespaces or the base's. Change the
prefix with `deployify env set <name> --kubernetes-namespace-prefix`.

What follows the prefix is the environment's own too: the Vault paths
(`{pathPrefix}/{namespacePrefix}/{service}`) and roles, the default Key Vault secret prefix
(`deployify-{namespacePrefix}`), and `{namespacePrefix}-system`. Two more settings are made its own
when it's added:

- **Ingress and Route hosts** get `ingressHostSuffix: "-{environment}"`, so `pr-42`'s `api` is
  `api-pr-42.example.com` rather than the base's `api.example.com`. One level under the domain, it
  is covered by the base's `*.example.com` wildcard DNS record, and by a wildcard certificate if
  you use one (with `clusterIssuer`, cert-manager gets each host its own). A suffix the base
  already has follows (`-pr-42-eu`). Change it with
  `deployify env set <name> --kubernetes-ingress-host-suffix` (an empty value removes it). The
  [hosts a service has of its own](#hosts-and-paths-of-your-own) get it too.
- **An explicit Key Vault `secretPrefix`** (or GCP Secret Manager's) becomes `{environment}-{prefix}`,
  so the environment doesn't write the base's secrets. The defaults already follow the environment.

These are set once, by `env add --extends`. An environment added before keeps what it has: set
its host suffix with `env set`, or remove it and add it again.

Keep in mind:

- **Name length.** The longer prefix leaves less room: `{namespacePrefix}-{service}` must fit in 63
  characters, and `pr-1234-shop-` already takes 13; so must `{service}{ingressHostSuffix}` when
  there's a host. `plan` and `apply` stop on a name that doesn't fit, with every such name listed.
- **One cluster.** The environment keeps the base's `context`, so its namespaces count against the
  same cluster's capacity and quotas.

## Ingress and HTTPS

An Ingress sends every path of `{service}{ingressHostSuffix}.{ingressBaseDomain}` to the service
unchanged, on its external plain-HTTP endpoint (`ingressHostSuffix` is empty unless set, as it is
for PR environments). Set `ingressClassName` to your controller's class (`nginx` by default;
`traefik`, for one). For HTTPS, give `ingressTls`:

```json
"kubernetes": {
  "ingressBaseDomain": "example.com",
  "ingressTls": { "clusterIssuer": "letsencrypt-prod" },
  "ingressAnnotations": { "nginx.ingress.kubernetes.io/proxy-body-size": "10m" }
}
```

- `clusterIssuer`: a cert-manager ClusterIssuer. cert-manager gets each host a certificate and keeps
  it in the Secret `{service}-tls` in the service's namespace (or `secretName`, if set). It must be a
  ClusterIssuer, not an Issuer, since every service has a namespace of its own.
- `secretName` alone: a `kubernetes.io/tls` Secret you provide, such as a wildcard certificate. An
  Ingress can only use a Secret in its own namespace, so it must exist in every service namespace.

`ingressAnnotations` are added to every Ingress, for whatever your controller reads there.

### Hosts and paths of your own

A service with an external HTTP endpoint is served at `{service}{ingressHostSuffix}.{ingressBaseDomain}`. Give it hosts of
its own instead in the AppHost, with the [Deployify.Hosting](/Deployify/guides/aspire-deploy/) package:

```csharp
builder.AddDotnetProject("web", "../Web/Web.csproj")
    .WithExternalHttpEndpoints()
    .WithDeployifyKubernetes(k8s => k8s
        .AddHost("example.com")
        .AddHost("www.example.com"));

builder.AddDotnetProject("api", "../Api/Api.csproj")
    .WithExternalHttpEndpoints()
    .WithDeployifyKubernetes(k8s => k8s.AddHost("example.com", "/api"));
```

or in an environment, whose list replaces the AppHost's. An empty list goes back to the host made up from the name:

```json
"kubernetes": {
  "services": {
    "web": { "hosts": [ { "host": "staging.example.com" } ] },
    "api": { "hosts": [ { "host": "staging.example.com", "path": "/api" } ] }
  }
}
```

- **Every environment gets the AppHost's hosts**, so give each its own in `services`, or take the host from a parameter:
  `k8s.AddHost(host)` for `var host = builder.AddParameter("host")`.
- **Paths.** Services can share a host, each on its own path; the longest path that fits a request wins. The service gets
  the path unchanged, so `api` above is asked for `/api/orders`: in ASP.NET Core, `app.UsePathBase("/api")` takes care of
  it. Two services with the same host and path stop `plan`.
- **PR environments** and any other environment with an `ingressHostSuffix` get their own version of every host, under
  `ingressBaseDomain`. With `example.com` as the domain, `pr-42` serves `www.example.com` at `www-pr-42.example.com`,
  `example.com` itself at `pr-42.example.com`, and `www.shop.com` at `www-shop-com-pr-42.example.com`. Services that share
  a host still do. Without an `ingressBaseDomain` these hosts are left out, with a warning.
- **HTTPS.** `ingressTls` covers these hosts too. With a `clusterIssuer`, cert-manager gets each service one certificate for
  all its hosts, so every host's DNS must already lead to the cluster. Services on one host in different namespaces each have
  an Ingress and a certificate for it; controllers such as ingress-nginx merge those Ingresses, and serve one of the
  certificates. With `secretName`, the Secret must cover the host.
- `k8s.IngressAnnotations` (`ingressAnnotations` in `services`) adds annotations to one service's Ingress, over those of
  `kubernetes.ingressAnnotations`.
- `generateIngress` must not be `false`, which `init` and `env add` write when you give them no domain; a warning says so.

### Gateway API

Deployify can attach the services to a Gateway you already have, with an `HTTPRoute` for each instead of an `Ingress`:

```json
"kubernetes": {
  "ingressBaseDomain": "example.com",
  "gateway": { "name": "public", "namespace": "gateways", "sectionName": "https" }
}
```

- `name` and `namespace`: the Gateway. Without a namespace it is looked for in each service's own. Its listeners must allow
  routes from the services' namespaces (`allowedRoutes.namespaces`, such as `from: All`).
- `sectionName`: one listener of it. Without it, a route attaches to every listener that takes its host, a plain-HTTP one
  included.
- `https`: `true` by default. Only changes the addresses `explain` and the dashboard show, since the route doesn't say.
- Hosts and paths are the same as with an Ingress. A service with several paths gets a route for each (`api`, `api.2`).
- TLS, redirects and the Gateway itself are yours: `ingressTls`, `ingressAnnotations`, `ingressClassName` and
  `generateIngress` aren't used.
- After an apply, Deployify waits up to 30 seconds for the Gateway to accept the routes. A refused one fails the service, with
  the Gateway's reason. On Argo CD and Flux, the controller's own health check has to tell.
- The cluster needs the Gateway API's CRDs (`gateway.networking.k8s.io/v1`), and the account Deployify uses the right to
  manage HTTPRoutes, which the `admin` and `edit` roles don't always include.
- Switching between an Ingress and a Gateway removes the other's objects on the next apply, after the new ones are there.

## Health probes

Without any settings, each pod gets a TCP readiness and liveness probe, which check that its port is open.
`healthCheckType` and its paths (above) change that for every service. To give one service its own HTTP probes,
use Aspire's `WithHttpProbe` in the AppHost:

```csharp
#pragma warning disable ASPIREPROBES001 // experimental in Aspire
builder.AddDotnetProject("api", "../Api/Api.csproj")
    .WithHttpProbe(ProbeType.Readiness, "/health")
    .WithHttpProbe(ProbeType.Liveness, "/alive")
    .WithHttpProbe(ProbeType.Startup, "/started", failureThreshold: 60);
#pragma warning restore ASPIREPROBES001

builder.AddDeployify();
```

Aspire's manifest leaves probes out, so this needs `AddDeployify()`, which writes them into it. Helm, OpenShift,
OVHcloud, Argo CD and Flux deployments get them too. For other targets, see
[health probes](/Deployify/guides/health-probes/).

- A probe from the AppHost replaces the environment's probe of its type, with its own timing. The other types
  keep the environment's. `"healthCheckType": "none"` turns all of them off.
- **The path has to work in production.** Aspire's ServiceDefaults map `/health` and `/alive` only in the
  Development environment. A pod that answers them with a 404 never becomes ready, or is restarted over and over.
- **Aspire's default timing is short**: a call every 5 seconds, 1 second to answer, and 3 failures. A startup
  probe with those gives an app about 20 seconds to start before it is restarted. Raise `failureThreshold` for
  an app that needs longer.
- A probe on a project's `https` endpoint calls the `http` one, since its pod serves plain HTTP. On a container it
  calls HTTPS; Kubernetes doesn't check the certificate.
- Only a readiness probe can have a `successThreshold` above 1. `plan` stops on any other.
- Aspire turns down two probes with the same path on one service.
- Run-once jobs get no probes. `deployify explain` shows each service's.

## Entrypoint, args and volumes

A container's entrypoint and args from the AppHost (`WithEntrypoint`, `WithArgs`) become the
container's `command` and `args`, replacing the image's `ENTRYPOINT` and `CMD` as Docker does. Every
`$` is written as `$$`, so a shell argument such as `redis-server --requirepass $REDIS_PASSWORD`
reaches the shell as written. An argument that holds a secret parameter goes into an environment
variable of its own, kept by the secret backend like the other secrets, and the argument becomes
`$(DEPLOYIFY_ARG_n)`, so no secret is written into the Deployment. (The Vault backend renders a
project's secrets into a file, so a project's secret argument is refused there.)

Each volume (`WithVolume`, `WithDataVolume`) becomes a `ReadWriteOnce` PersistentVolumeClaim in the
service's namespace, named after the volume and mounted where the AppHost says; an unnamed volume
is named `{service}-volume-{n}`. Claims request 1Gi from the cluster's default storage class unless
you say otherwise:

```json
"kubernetes": {
  "defaultVolumeSize": "5Gi",
  "storageClassName": "fast-ssd",
  "volumes": { "pg-data": { "size": "50Gi" } }
}
```

`volumes` is keyed by the volume's name in the AppHost, which `deployify explain` shows. A claim can
grow later if its storage class allows it, but never shrink.

A service with a writable volume runs one pod, and a new version replaces it (`Recreate`) rather than
running next to it: the claim is mounted on one node, and two copies of a database must not share
its files. It gets one replica even when `defaultReplicas` is higher, a `count` above one in
`serviceOverrides` is refused, and canary and blue-green rollouts are refused for it. Read-only
volumes change none of this. Bind mounts name files on the machine that ran the AppHost, which the
cluster's nodes don't have, so they are left out with a warning.

Volumes hold data, so `destroy` and `prune` keep them unless you pass `--volumes`: the service's
workloads go, and its namespace stays with only the claims, labeled `deployify/data-only`. Plans
don't list such a namespace as a deployed service. Deploying the service again reattaches its data,
and `destroy --volumes` deletes the claims and the namespace, including those left by earlier
prunes. This holds for the Kubernetes, Helm, OpenShift and OVHcloud targets; on Argo CD and Flux
the controller's own pruning decides what happens to a claim.

## Settings per service

`cpuRequest`, `cpuLimit`, `memoryRequest` and `memoryLimit` apply to every service. A service gets its own in the AppHost,
with the [Deployify.Hosting](/Deployify/guides/aspire-deploy/) package, along with anything else of its pod:

```csharp
using System.Text.Json.Nodes;

builder.AddDotnetProject("api", "../Api/Api.csproj")
    .WithDeployifyKubernetes(k8s =>
    {
        k8s.CpuLimit = "2";
        k8s.MemoryLimit = "2Gi";

        // Any other property, by its name in the Kubernetes API.
        k8s.Pod["nodeSelector"] = new JsonObject { ["disk"] = "ssd" };
        k8s.PodAnnotations["prometheus.io/scrape"] = "true";
    });

builder.AddDeployify();
```

`AddDeployify()` writes the settings into the manifest, so they apply to `aspire deploy` and to Deployify's own CLI. Helm,
OpenShift, OVHcloud, Argo CD and Flux deployments use them too; other targets ignore them.

An environment changes them, or sets them without an AppHost callback, in `services`. It wins over the AppHost, so
production can be larger than staging:

```json
"kubernetes": {
  "services": {
    "api": {
      "memoryLimit": "4Gi",
      "pod": {
        "nodeSelector": { "disk": "nvme" },
        "tolerations": [ { "key": "dedicated", "operator": "Equal", "value": "api", "effect": "NoSchedule" } ]
      }
    }
  }
}
```

| In the AppHost | In `services` | |
|---|---|---|
| `CpuRequest`, `CpuLimit`, `MemoryRequest`, `MemoryLimit` | `cpuRequest`, `cpuLimit`, `memoryRequest`, `memoryLimit` | An empty string leaves the request or limit out |
| `Autoscaling` | `autoscaling` | [Autoscaling](#autoscaling) |
| `AddHost`, `Hosts`, `IngressAnnotations` | `hosts`, `ingressAnnotations` | [Hosts and paths](#hosts-and-paths-of-your-own) |
| `PodLabels`, `PodAnnotations` | `podLabels`, `podAnnotations` | |
| `Container` | `container` | The service's own container: `securityContext`, `lifecycle`, `volumeMounts`, other `resources` such as GPUs, … |
| `Pod` | `pod` | The pod's spec: `nodeSelector`, `tolerations`, `affinity`, `initContainers`, `volumes`, sidecars in `containers`, … |
| `Deployment` | `deployment` | The rest of the Deployment, from the top: `metadata`, `spec.strategy`, `spec.minReadySeconds`, … |

- Kubernetes refuses a request above its limit. When you set only one of the two and the other no longer fits, the other
  follows: a `memoryRequest` of `1Gi` raises the default limit of `512Mi` to `1Gi`.
- The names and shapes are those of the
  [Kubernetes API](https://kubernetes.io/docs/reference/kubernetes-api/workload-resources/deployment-v1/). Deployify
  doesn't know them all, so run `deployify validate` to have the cluster check what you set.
- The settings are laid over what Deployify generates. Objects merge, and containers, ports and volume mounts merge by
  their name or path, so a container added to `Pod["containers"]` is a sidecar. An environment variable or volume replaces
  the one of its name, and `envFrom` is added to. Other lists are replaced, and `null` removes a property.
- A string can hold a parameter: `pool.Resource.ValueExpression` for `var pool = builder.AddParameter("pool")`. A secret
  parameter is refused, since anyone who can read the Deployment can read the settings. Give it to the service as an
  environment variable.
- Deployify keeps control of the Deployment's name, namespace and selector, the container's name and image, its own labels
  and annotations, and the number of replicas, which has [settings of its own](/Deployify/reference/state-file/#replicas).
  Setting one of those stops `plan` and `generate`.
- A [run-once job](/Deployify/guides/jobs/) gets the settings of its pod and container, without probes.

## Autoscaling

A service can run more pods when it is busy and fewer when it isn't. Give it the most pods it may run, and the least:

```csharp
builder.AddDotnetProject("api", "../Api/Api.csproj")
    .WithDeployifyKubernetes(k8s => k8s.Autoscaling = new()
    {
        MinReplicas = 2,
        MaxReplicas = 10,
        CpuUtilization = 70
    });
```

An environment sets or changes it in `services`, property by property:

```json
"kubernetes": {
  "services": {
    "api": { "autoscaling": { "maxReplicas": 20 } },
    "worker": { "autoscaling": { "enabled": false } }
  }
}
```

| Setting | Default | |
|---|---|---|
| `maxReplicas` | none, required | The most pods |
| `minReplicas` | `WithReplicas`, or `defaultReplicas` | The least pods, at least 1 |
| `cpuUtilization` | 80, unless `memoryUtilization` is set | The average CPU to aim for, in percent of `cpuRequest`. 0 leaves CPU out |
| `memoryUtilization` | none | The average memory to aim for, in percent of `memoryRequest`. 0 leaves memory out |
| `enabled` | `true` | `false` turns off what the AppHost asks for |

Deployify generates a HorizontalPodAutoscaler (`hpa.yaml`) and leaves `spec.replicas` out of the Deployment. So an
`apply` keeps the number of pods the autoscaler chose, and `plan`, `diff` and drift checks don't report it. The cluster
needs the [metrics server](https://github.com/kubernetes-sigs/metrics-server), which many managed clusters come with.

- A `count` in `serviceOverrides` is a fixed number, so it turns off autoscaling from the AppHost for that environment. An
  environment that sets both stops `plan` and `generate`.
- When an environment sets only one of the two limits and the AppHost's other one no longer fits, that one follows.
- A service with a writable volume can't be autoscaled, since only one pod can use the volume. Neither can one without the
  `cpuRequest` or `memoryRequest` its target is a share of.
- `apply` starts a service that was scaled to 0 again, with the least pods, as the autoscaler leaves such a service alone.
- Scaling during a rollout doesn't fail the health gate, and a rollback never takes pods away that the autoscaler added. A
  canary or preview is sized after the pods that run when it starts, and blue-green gives the service at least as many pods
  as the preview before traffic goes back to it.
- When the pod has more containers, from a sidecar, Dapr or the Vault agent, only the service's own container counts. That
  needs Kubernetes 1.27 or later.
- Turning it on keeps the pods that run with `kubectl`. Helm, Argo CD and Flux take the old number away on that first
  deploy, which leaves one pod for a moment: Deployify puts the pods back right after `helm upgrade`, and with Argo CD and
  Flux the autoscaler goes back to the least, usually within a minute. Do it at a quiet time there.
- With [Argo Rollouts](/Deployify/guides/rollout-strategies/) the autoscaler scales the `Rollout`, and Flagger uses this
  autoscaler instead of one with a fixed number.
- An account that deploys with narrower rights than `edit` needs to manage `horizontalpodautoscalers` in the `autoscaling`
  API group.

## Customizations for Aspire's own publisher

`PublishAsKubernetesService` in the AppHost (from `Aspire.Hosting.Kubernetes`) changes the objects that Aspire's own
Kubernetes deployment generates. Deployify generates its own, so it can't apply those changes: it leaves them out and
warns for each service that has them. Set what you need with
[`WithDeployifyKubernetes`](#settings-per-service) instead. The warning needs `AddDeployify()` in the
AppHost, since Aspire's manifest doesn't mention these customizations. Helm, OpenShift, OVHcloud, Argo CD and Flux
deployments give it too.

## Private registries

To pull images from a private registry, either list pull Secrets you manage yourself, or give
Deployify the registry login and let it keep the Secret up to date:

```json
"kubernetes": {
  "imagePullSecrets": ["my-existing-secret"],
  "registryCredentials": {
    "server": "registry.example.com",
    "username": "env:REGISTRY_USERNAME",
    "password": "env:REGISTRY_PASSWORD",
    "secretName": "deployify-registry"
  }
}
```

- `imagePullSecrets`: names added to every pod's `imagePullSecrets`. Each Secret must already exist
  in every service namespace (`{namespacePrefix}-{service}`).
- `registryCredentials`: on `apply`, Deployify creates or updates a `kubernetes.io/dockerconfigjson`
  Secret named `secretName` (default `deployify-registry`) in each service namespace, and adds it to
  the pods. `server` defaults to the host of `containerRegistry`. Use `env:` references for the
  username and password: the Secret is applied from memory and never written to the output folder,
  and a literal password in the state file gets a warning. Destroy removes it with the namespace.

The Helm, Argo CD / Flux and OVHcloud targets read the same settings. On the GitOps targets the
registry Secret is applied with `kubectl` before the commit, like the other secrets, so it never
reaches the repository.

To get the same deployment as Helm charts instead (to install them yourself, or hand them to
another team), run `deployify generate --target helm` on a Kubernetes environment: see below.

Canary and blue-green work without a service mesh: a canary is a second Deployment weighted by its number of pods, and blue-green switches the Service's selector to a full-size preview. See [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).
