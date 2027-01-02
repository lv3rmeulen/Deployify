---
title: "OVHcloud Managed Kubernetes"
description: "Deploying an Aspire app to OVHcloud Managed Kubernetes Service with Deployify."
---

Target ID: `OvhCloud`

Deploys to an [OVHcloud Managed Kubernetes](https://www.ovhcloud.com/en/public-cloud/kubernetes/)
cluster. The services are deployed exactly as on the [Kubernetes target](/Deployify/targets/kubernetes/)
(same manifests, secret backends, health-gated rollouts, destroy and prune); what this target adds
is the OVHcloud side. Before it touches the cluster it checks the cluster's status through the
OVHcloud API (waiting while it is still being installed), and it fetches the cluster's
kubeconfig from the API, so you don't download one from the Control Panel or keep one in CI.
Needs `kubectl` on `PATH`.

```json
"target": "OvhCloud",
"targetConfig": {
  "kubernetes": { "namespacePrefix": "myapp", "ingressBaseDomain": "example.com" },
  "ovhcloud": {
    "endpoint": "ovh-eu",
    "projectId": "0123456789abcdef0123456789abcdef",
    "clusterId": "a1b2c3d4-e5f6-7890-abcd-ef1234567890",
    "waitForReady": true,
    "readyTimeoutSeconds": 600
  }
}
```

- `endpoint`: `ovh-eu` (default), `ovh-ca` or `ovh-us`, or a full API URL. Falls back to `OVH_ENDPOINT`.
- `tokenUrl`: the OAuth2 token endpoint a service account gets its tokens from. Only needed when
  `endpoint` is a URL on another host than OVHcloud's own API hosts (`eu.api.ovh.com`,
  `ca.api.ovh.com`, `api.us.ovhcloud.com`), such as a proxy. Deployify doesn't guess it from the host
  name: without it, a service account on such an endpoint stops the run, and an API application
  (which signs its requests) works as before.
- `projectId`: the Public Cloud project ID (the API's `serviceName`). Falls back to
  `OVH_CLOUD_PROJECT_SERVICE`.
- `clusterId`: the Managed Kubernetes cluster ID, shown on the cluster's page in the Control Panel
  or by `GET /cloud/project/{serviceName}/kube`.
- `kubeconfigPath`: where the fetched kubeconfig, which gives full admin access to the cluster, is
  written. A file there is yours and is kept. By default each run writes its own file and deletes it
  when it ends (files a killed run left are deleted by the next run):
  `{LocalApplicationData}/deployify/ovhcloud/{projectId}-{clusterId}-{fingerprint}-{process id}.kubeconfig`, owner-only on
  Linux and macOS. It is fetched again on every run, so it never goes stale.
- `waitForReady` / `readyTimeoutSeconds`: wait (up to 10 minutes by default) for a cluster that is
  `INSTALLING`, `RESETTING` or `REOPENING`. A cluster that is `UPDATING` or `REDEPLOYING` (OVHcloud
  applies patch updates by itself) is used as soon as its API server answers, with a warning that
  pods may move while the nodes are updated; until then it is waited for too. A cluster in `ERROR`,
  `SUSPENDED` or another state it won't leave on its own stops the run before anything is applied.
  When the cluster can't be reached, the run says so once: later steps report the same reason
  without waiting again.

Namespaces, ingress, resources and probes are the Kubernetes target's settings
(`targetConfig.kubernetes`). `kubernetes.context` is optional: the API's kubeconfig has a single
context, which is its current one.

Init flags: `--ovh-endpoint`, `--ovh-project`, `--ovh-cluster`, plus `--kubernetes-namespace-prefix`
and `--kubernetes-ingress-domain`. `deployify init` and `deployify env` save `endpoint` only when you
choose one, so `OVH_ENDPOINT` decides at run time otherwise (and `ovh-eu` when it's unset too).

## Credentials

The OVHcloud API accepts either an **API application** or a **service account**. Leave the values
out of `deployify-state.json`: each setting falls back to the environment variable the OVHcloud
SDKs and Terraform provider read, or can be an `"env:NAME"` reference.

| Setting | Environment variable | |
|---|---|---|
| `applicationKey` | `OVH_APPLICATION_KEY` | API application, created at `https://eu.api.ovh.com/createToken/` (`ca.api.ovh.com`, `api.us.ovhcloud.com` for the other regions) |
| `applicationSecret` | `OVH_APPLICATION_SECRET` | |
| `consumerKey` | `OVH_CONSUMER_KEY` | |
| `clientId` | `OVH_CLIENT_ID` | Service account (OAuth2 client credentials); used when both are set |
| `clientSecret` | `OVH_CLIENT_SECRET` | |

The application or service account needs these rights:

- `GET /cloud/project/{serviceName}/kube/{kubeId}`
- `POST /cloud/project/{serviceName}/kube/{kubeId}/kubeconfig`

The kubeconfig the second one returns has **full admin access to the cluster**, so whoever holds
these credentials can do anything in it. Give them to CI only, and for a service account use an IAM
policy that allows just these two calls on that one cluster rather than the whole account.

`generate`, `explain` and `graph` don't call the API, so they work without credentials.
`validate` fails when the settings can never work (no credentials, no `projectId` and `clusterId`
without a `kubeConfigPath`, an unknown `endpoint`, or credentials the API refuses), and only warns
when the cluster can't be reached or isn't ready.

**Without API access**, leave out `projectId` and `clusterId` and set
`kubernetes.kubeConfigPath` to a kubeconfig downloaded from the Control Panel. The target then
behaves like the Kubernetes target.

A call to the OVHcloud API that gets a 429, or a 502, 503 or 504 where it is safe to send again, is
tried up to three times, waiting what `Retry-After` says or 1 and then 2 seconds.

## Images and ingress

Set `containerRegistry` to your registry, for example a Managed Private Registry (Harbor) project:
`abc123.gra7.container-registry.ovh.net/myapp`. For a private project, give the cluster a login to
pull with, ideally a Harbor robot account with pull rights only:

```json
"kubernetes": {
  "namespacePrefix": "myapp",
  "registryCredentials": {
    "username": "env:OVH_REGISTRY_USERNAME",
    "password": "env:OVH_REGISTRY_PASSWORD"
  }
}
```

Deployify then keeps a `deployify-registry` pull Secret in every service namespace; the server is
taken from `containerRegistry`. See
[private registries](/Deployify/targets/kubernetes/#private-registries) for the details.

Managed Kubernetes has no ingress controller installed by default. Install a maintained one before
setting `ingressBaseDomain`, for example Traefik (with `kubernetes.ingressClassName` set to
`traefik`), and point the domain's DNS at the OVHcloud Load Balancer its `LoadBalancer` Service
gets. Or attach the services to a Gateway you run, with the
[Gateway API](/Deployify/targets/kubernetes/#gateway-api). Don't start with ingress-nginx: the
Kubernetes project retired it in March 2026, and it gets no more releases or security fixes.

**Destroy** and `apply --prune` remove the service namespaces, as on Kubernetes. The cluster and its
node pools are never touched.

Canary and blue-green work as on the Kubernetes target; see [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).
