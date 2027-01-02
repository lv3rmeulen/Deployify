---
title: "OpenShift"
description: "Deploying an Aspire app to Red Hat OpenShift (OCP, OKD, ROSA, ARO) with Deployify."
---

Target ID: `OpenShift`

Deploys to a [Red Hat OpenShift](https://www.redhat.com/en/technologies/cloud-computing/openshift)
cluster: OpenShift Container Platform, OKD, Red Hat OpenShift Service on AWS (ROSA), Azure Red Hat
OpenShift (ARO) or OpenShift Dedicated. The services are deployed as on the
[Kubernetes target](/Deployify/targets/kubernetes/) (same namespaces, ConfigMaps, secret backends,
health-gated rollouts, canary and blue-green, destroy and prune), with three differences:

- **Routes instead of Ingresses.** A service with an external HTTP endpoint gets a `Route`, with
  TLS terminated at the OpenShift router by default. You don't need a domain: without one,
  OpenShift gives each Route a host under the cluster's apps domain,
  `{service}-{namespace}.apps.<cluster>`.
- **Pods the default SCC admits.** Every pod gets the security context of the restricted Pod
  Security Standard (`runAsNonRoot`, no privilege escalation, every capability dropped,
  `RuntimeDefault` seccomp) and no fixed user ID, so OpenShift's `restricted-v2` SCC accepts it
  as it is and assigns a user ID from the namespace's range.
- **Token login.** Deployify can log in with a server URL and a token itself, which suits CI.
  Without them it uses the kubeconfig `oc login` wrote.

Before deploying any Route, Deployify checks that the cluster serves the Route API
(`route.openshift.io/v1`), so pointing the target at a plain Kubernetes cluster fails up front
with a clear message instead of on every `route.yaml`. Needs `kubectl` on `PATH`. The OpenShift
client download includes it next to `oc`. Inside a pod without kubectl, Deployify can still deploy to
the cluster the pod runs in, with the pod's service account, as on the
[Kubernetes target](/Deployify/targets/kubernetes/). The Route check then asks that cluster's API.
It can't log in with `server` and a token there, since only kubectl uses those, so it stops rather
than deploy as the pod.

```json
"target": "OpenShift",
"targetConfig": {
  "kubernetes": { "namespacePrefix": "shop" },
  "openshift": {
    "server": "https://api.ocp.example.com:6443",
    "token": "env:OPENSHIFT_TOKEN",
    "routes": {
      "baseDomain": "apps.example.com",
      "termination": "edge",
      "insecureEdgeTerminationPolicy": "Redirect"
    },
    "restrictedPodSecurity": true
  }
}
```

- `server`: the API server URL, as `oc whoami --show-server` prints it. Without it, Deployify uses
  `OPENSHIFT_SERVER`, but only for an environment that sets neither `kubernetes.kubeConfigPath` nor
  `kubernetes.context`. An environment that sets either uses that kubeconfig and context, as
  `oc login` left them, even when `OPENSHIFT_SERVER` is set, and Deployify warns that it ignored the
  variable. That way a variable set for one environment can't send another to the wrong cluster.
  To log in with the variable anyway, set `"server": "env:OPENSHIFT_SERVER"`. Otherwise
  Deployify uses `kubernetes.kubeConfigPath` and `kubernetes.context`, or your default kubeconfig
  and its current context.
- `token`: the bearer token for `server`. Prefer `"env:NAME"`; falls back to `OPENSHIFT_TOKEN`.
  Deployify writes it, with the server, to a kubeconfig of its own, owner-only on Linux and
  macOS, at `{LocalApplicationData}/deployify/openshift/{server}-{fingerprint}-{process}.kubeconfig`.
  The fingerprint comes from the server, token and TLS settings, so environments that log in to
  the same cluster with different tokens (staging and production, say) never share a file. Each
  run gets a file of its own and deletes it when it ends, so the token doesn't stay on disk. If a
  run is killed before it can, the next run deletes the file. Your `~/.kube/config` is left alone.
- `kubeconfigPath`: write that kubeconfig somewhere else. Deployify doesn't delete it, because it's
  yours, so it keeps the token after the run. The path must be the environment's own: if two
  environments with different tokens share it, Deployify stops rather than run one as the other.
- `certificateAuthority`: a PEM file with the CA that signed the API server's certificate, for
  clusters with a private CA. `insecureSkipTlsVerify: true` skips the check (test clusters only).
- `routes.enabled`: `true` by default. Set it to `false` to generate Ingresses from the
  `kubernetes` settings instead (OpenShift turns each one into a Route; use
  `"ingressClassName": "openshift-default"`). The Route API check is skipped then.
- `routes.baseDomain`: hosts become `{service}.{baseDomain}`. The domain's DNS must point at the
  router (a wildcard record for `*.apps.example.com`). Two environments on one cluster with the
  same base domain would ask for the same hosts: give each its own `kubernetes.ingressHostSuffix`
  (`-staging` gives `api-staging.apps.example.com`). Without a base domain,
  `kubernetes.ingressBaseDomain` is used if set, and otherwise OpenShift makes the host up as
  `{service}-{namespace}.apps.<cluster>`. DNS allows at most 63 characters before the first dot,
  and the namespace is `{namespacePrefix}-{service}`, so a long service name and prefix can go
  over. OpenShift would then refuse the Route, so `plan` and `generate` stop first and say what to
  shorten.
- A service's [own host and path](/Deployify/targets/kubernetes/#hosts-and-paths-of-your-own) go in its Route. A Route has one
  host, so more than one stops `plan`: give the environment one in `kubernetes.services`, or turn Routes off. By default the
  router refuses a host that a Route in another namespace has, even for another path; services that share a host need
  `kubernetes.namespace`, or a router that allows it (`namespaceOwnership: InterNamespaceAllowed`). With `edge`, the router
  serves its default certificate, which must cover the host.
- `routes.termination`: where TLS ends.
  - `edge` (default): at the router, with its default certificate. The Route goes to the service's
    plain-HTTP endpoint.
  - `reencrypt`: at the router, which then opens a new TLS connection to the pod, so traffic is
    encrypted all the way. The Route goes to the service's `https` endpoint. Deployify has
    OpenShift's service CA issue the Service a certificate (Secret `{service}-tls`, which the router
    trusts without being told) and mounts it in the pod at `/var/run/secrets/deployify/tls`
    (`tls.crt`, `tls.key`). A project is set up to serve HTTPS with it on its `https` port
    (`HTTPS_PORTS` and Kestrel's default certificate). A container has to be pointed at those files
    through its own settings, for example with
    [`serviceOverrides` env](/Deployify/reference/state-file/#service-overrides). The service CA renews
    the certificate before it expires; Kestrel reads it at startup, so the pods pick up a renewed one
    when they restart, as on the next deploy.
  - `passthrough`: in the pod, which needs a certificate valid for the Route's host. The Route goes
    to the service's `https` endpoint. Only a container can bring such a certificate, so a project
    is refused; use `reencrypt` for it.
  - `none`: plain HTTP.

  With `reencrypt` or `passthrough`, every service with an external endpoint needs an `https`
  endpoint (`WithHttpsEndpoint`), or `plan` and `generate` stop and name it. Give a service that
  can't have one its own termination in `routes.services`.
- `routes.insecureEdgeTerminationPolicy`: what the router does with plain HTTP when TLS is on:
  `Redirect` (default), `Allow` or `None`. A `passthrough` Route can't use `Allow`.
- `routes.services`: settings for one service's Route, keyed by service name. Each can set
  `termination` and `insecureEdgeTerminationPolicy`. Whatever it leaves out, and every service not
  listed, takes the settings above. For example, encrypt all the way to the pod, except for a
  container that terminates TLS itself and a frontend that only serves plain HTTP:

  ```json
  "routes": {
    "termination": "reencrypt",
    "services": {
      "gateway": { "termination": "passthrough", "insecureEdgeTerminationPolicy": "None" },
      "frontend": { "termination": "edge" }
    }
  }
  ```

  `explain` shows the termination each service ends up with. Deployify warns about a name that
  gets no Route (not in the AppHost, or with no external HTTP endpoint), since it's likely a typo.
- `routes.canaryWeights`: `false` by default. Set it to `true` to give a canary exactly each step's
  weight of the traffic that comes through the service's Route. See
  [Canary weights through the Route](#canary-weights-through-the-route).
- `restrictedPodSecurity`: `true` by default. Turn it off only if the service account may use a
  less restrictive SCC, such as `anyuid`.

After applying a Route, Deployify waits for OpenShift's router to admit it before it calls the
service deployed, the same way in `apply`, health-gated rollouts and canary or blue-green
promotion. A Route the router refuses serves nothing, even though the apply succeeded and the pods
are healthy. Most often that's `HostAlreadyClaimed`: an older Route in another namespace already
has the host. Deployify then fails the service and says why. If no router answers within 30
seconds, as with router sharding where none is meant to serve the Route, Deployify warns and
carries on. Without kubectl, inside a pod, the check is skipped.

Namespaces, resources, probes and registry settings are the Kubernetes target's
(`targetConfig.kubernetes`). `routes` and `restrictedPodSecurity` can be there too, as on the
Kubernetes target, so an environment moved over from it keeps them; set under `openshift` as well,
they must be the same, or `plan` stops and asks you to keep one.

`generate`, `explain` and `graph` don't contact the cluster, so they work without a token.
`validate` does: it dry-runs every generated object on the cluster, and fails, saying why, when
it can't log in or reach the cluster or the cluster isn't OpenShift. Without kubectl it only
generates the files, as on the Kubernetes target.

Init flags: `--openshift-server`, `--openshift-token`, `--openshift-route-domain`, plus
`--kubernetes-context` and `--kubernetes-namespace-prefix`.

## Permissions

### One project

The simplest setup needs no cluster-wide rights: deploy every service into one project you're
admin of, with `kubernetes.namespace`:

```json
"kubernetes": { "namespace": "shop-staging" }
```

Deployify then never creates, labels, lists or deletes a namespace; see
[one namespace for every service](/Deployify/targets/kubernetes/#one-namespace-for-every-service).
The project must exist (`oc new-project shop-staging`, or one an admin gives you), and each
environment needs one of its own. For CI, a service account with `admin` on that project works:

```sh
oc create serviceaccount deployify -n shop-staging
oc adm policy add-role-to-user admin -z deployify -n shop-staging
oc create token deployify -n shop-staging --duration=8760h   # store as OPENSHIFT_TOKEN
```

### A project per service

Without `kubernetes.namespace`, Deployify puts every service in a namespace of its own
(`{namespacePrefix}-{service}`) and keeps generated parameters in `{namespacePrefix}-system`, as on
the Kubernetes target. Then the account it deploys with must be able to create, label, list and
delete namespaces, and manage workloads in them. A developer account that can only request projects
isn't enough.

For CI, a service account with a long-lived token works:

```sh
oc new-project deployify-ci
oc create serviceaccount deployify -n deployify-ci
oc create clusterrole deployify-namespaces \
  --verb=get,list,watch,create,patch,update,delete --resource=namespaces
oc adm policy add-cluster-role-to-user deployify-namespaces -z deployify -n deployify-ci
oc adm policy add-cluster-role-to-user admin -z deployify -n deployify-ci
oc create token deployify -n deployify-ci --duration=8760h   # store as OPENSHIFT_TOKEN
```

Binding `admin` cluster-wide is broad: it applies in every namespace, not just Deployify's. Pick a
narrower role if your cluster's policy needs one; it must cover Deployments, ReplicaSets, Pods and
their logs, Services, ConfigMaps, Secrets, ServiceAccounts, PersistentVolumeClaims and Routes, and
HorizontalPodAutoscalers when a service is autoscaled.

## Images

Set `containerRegistry` to a registry the cluster can pull from, such as Quay or your own. For a
private one, set `kubernetes.registryCredentials` and Deployify keeps a pull Secret in every
service namespace; see [private registries](/Deployify/targets/kubernetes/#private-registries).

The cluster's internal registry works too. With one project for every service, push the images to
that project and they pull without anything more. With a project per service, the service accounts
there need the `system:image-puller` role on the namespace the images are in.

Projects that Aspire publishes as .NET container images run as a non-root user on port 8080, so
they run under `restricted-v2` unchanged. **Container resources are another matter.** Many images
from Docker Hub expect to start as root or as a fixed user (the official `postgres` and `redis`
images do, for example) and fail with an arbitrary user ID. Use images built for OpenShift, such as
the Red Hat ones in `registry.redhat.io` or Bitnami's, or run those resources outside the cluster.

**Ports below 1024.** A process that isn't root can't bind a port below 1024, and under
`restricted-v2` adding the `NET_BIND_SERVICE` capability doesn't help. So for a container that
listens on one (nginx on 80, say), Deployify sets the pod's `net.ipv4.ip_unprivileged_port_start`
sysctl to its lowest port, and the container binds it as the user OpenShift gives it. `explain`
shows it under *pod security*. The sysctl is on OpenShift's list of safe sysctls, which pods may
set without an admin's help. A cluster whose list doesn't have it (an old release) refuses the pod
with `SysctlForbidden`: there, move the container to a port of 1024 or more (its `targetPort` in
the AppHost, with the image configured to listen there), or use an image built for it, such as
`nginxinc/nginx-unprivileged`.

**Injected sidecars** run under `restricted-v2` too, in the same pod. The pod-level settings
Deployify writes (non-root, the `RuntimeDefault` seccomp profile) cover them, and OpenShift gives
each one a UID from the project's range, but only if it doesn't ask for a UID of its own:

- The **Dapr** sidecar asks for none, so it runs as is. The Dapr control plane needs its own setup
  on OpenShift, which is the cluster admin's job.
- The **Vault agent** (the `Vault` secret backend) asks for UID 100 by default, which
  `restricted-v2` refuses, so the pod would never start. So with `restrictedPodSecurity` on,
  Deployify sets `vault.hashicorp.com/agent-set-security-context: "false"` on the pods, and
  OpenShift gives the agent the project's UID. An injector installed with the Vault Helm chart's
  `global.openshift: true` already behaves this way; the annotation makes every injector do it. If
  `secrets.vault.agentAnnotations` chooses the agent's user itself (`agent-run-as-user`,
  `agent-run-as-group`, `agent-run-as-same-user` or `agent-set-security-context`), Deployify leaves
  that to it. The Helm, Argo CD and Flux targets don't know they deploy to OpenShift, so with them set
  the annotation in `agentAnnotations` yourself.

**Destroy** and `apply --prune` remove the service namespaces, as on Kubernetes. Canary and
blue-green work as on the Kubernetes target, and the Route follows them because it points at the
service's Service; see [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).
That makes a canary's share depend on its number of pods: one canary pod next to four running
pods gets 20% of the requests, even for a 10% step.
`deployify dashboard` shows each Route's host as the service's URL. If it can't log in or reach the
cluster yet, it serves anyway and keeps trying, and the resources appear once it can.

## Canary weights through the Route

With `routes.canaryWeights` on, a canary of a service with a Route gets exactly each step's weight
of the Route's traffic instead. The canary's pods get a Service of their own, `<service>-canary`,
and the Route splits its requests between the two Services (`alternateBackends`): at a 10% step,
90 to the service's Service and 10 to the canary's. The canary runs about as many pods as its share
of the load needs, at least one. Before the canary is deleted, at the end of the rollout or when it
is rolled back, the Route sends everything to the service's own Service again.

The trade-off: the canary's pods are no longer in the service's Service, so requests from other
services inside the cluster reach only the running version until promotion. Only the Route's
traffic tests the canary. Keep the setting off when that traffic should test it too.

By default the router keeps a client on one backend with a cookie (on `passthrough` Routes, which
it can't read, by the client's address), so a user stays on the same version from one request to
the next. A service without a Route, and one whose Route is `reencrypt`, keeps the pod-count
split: a `reencrypt` Route checks each Service's certificate against that Service's name, and the
canary's pods only have the service's certificate. Deployify warns when it falls back for that reason.