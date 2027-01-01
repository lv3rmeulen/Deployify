---
title: "Nomad + Consul Connect"
description: "Deploying an Aspire app to Nomad + Consul Connect with Deployify."
---

:::tip
Using Consul only for service discovery? Use [`Nomad`](/Deployify/targets/nomad/) with
`serviceProvider: consul`. `NomadConsul` deploys a full Consul Connect service mesh, with an Envoy
sidecar for every service.
:::

Target ID: `NomadConsul`

Generates Nomad job files (`<service>.nomad.json`, the JSON that Nomad's job API takes) with Consul Connect service mesh. Every service uses a bridge network and a Connect sidecar service. Inter-service dependencies become upstreams bound to loopback ports (starting at `upstreamBasePort`), with `NOMAD_UPSTREAM_ADDR_<SERVICE>` env vars injected automatically so applications discover peers at `localhost:<port>` without hardcoded addresses.

```json
"targetConfig": {
  "nomadconsul": {
    "nomad": {
      "address": "http://localhost:4646",
      "token": "env:NOMAD_TOKEN",
      "namespace": "default"
    },
    "consul": {
      "address": "http://localhost:8500",
      "token": "env:CONSUL_HTTP_TOKEN",
      "namespace": null,
      "datacenter": null
    },
    "datacenters": ["dc1"],
    "upstreamBasePort": 15000,
    "enableIngressGateway": false,
    "ingressGatewayName": "ingress-gateway",
    "defaultCpu": 256,
    "defaultMemory": 256,
    "services": { "api": { "memory": 512 } }
  }
}
```

Init flags: `--nc-nomad-address`, `--nc-nomad-token`, `--nc-nomad-namespace`, `--nc-datacenter`, `--nc-consul-address`, `--nc-consul-token`, `--nc-ingress-gateway`

A service registers one Connect service per binding: its HTTP binding (or its first) under the
service's own name, and each other binding as `<service>-<binding>` (such as `api-grpc`), with a
sidecar of its own. A dependent gets an upstream for each of them, on consecutive loopback ports,
so a reference to any binding, such as `{api.bindings.grpc.url}`, reaches that binding.

The upstream ports start at `upstreamBasePort` (15000 by default) and skip the ports the service
and its Dapr sidecar use. Keep them out of Nomad's dynamic port range (20000–32000 unless the
clients set `min_dynamic_port` and `max_dynamic_port`): a Connect sidecar listens on a port from
that range in the same network namespace, so an upstream on the same port fails to start.
Deployify warns when an upstream port is in the default range.

No service port is mapped to the host: the Connect sidecar is the only way into a service, so
Consul's mTLS and intentions apply to every connection. From outside the mesh, services are
reached only through the ingress gateway. A `tcp` health check connects to the allocation's own
address (`address_mode = "alloc"`), which only its node can reach, and an `http` check goes through
the sidecar (`expose`). The probes of the AppHost (`WithHttpProbe`, see [`Nomad`](/Deployify/targets/nomad/)) go
through the sidecar of their own endpoint, except one on HTTPS, which connects as a `tcp` check does. When Consul denies by default, add the intentions in
[Intentions with deny-by-default](#intentions-with-deny-by-default).

In a health-gated rollout, a version Nomad calls healthy must also pass the service's Consul check
on every one of its own running allocations; the instances of the version it replaces don't
count. `consul.namespace` and `consul.datacenter` say where Deployify reads that health, and the
Consul token needs `service:read` and `node:read` there. When Consul turns the token down, the
rollout fails with the reason instead of waiting out its timeout.

With `enableIngressGateway`, one extra job (named `ingressGatewayName`) runs a Consul ingress
gateway with a TCP listener for every HTTP endpoint marked external in the AppHost. An endpoint's
container port is its listener's port on the node. When two endpoints have the same one, the later in
the AppHost gets the next free port, and Deployify warns which. A project is exposed on its `http`
endpoint, also when only its `https` one is external, because its container serves no HTTPS.
`autoRevert` and the `update` timings apply to the gateway's job as well, but it is always a rolling
update: a canary couldn't run next to it on the same host ports.
The gateway takes `cpu`, `memory` and `memoryMax` too, under its own name, such as
`"services": { "ingress-gateway": { "memory": 256 } }`. Without them it gets Nomad's defaults for a
gateway (250 MHz and 128 MB), not `defaultCpu` and `defaultMemory`. Changing them replaces the gateway.
`healthCheckType` (`tcp` by default), `healthCheckGrace`, the `update` timings and per-service `services` settings
(`cpu`, `memory`, `memoryMax` and the sidecar's `dapr` block) work as for the
[`Nomad` target](/Deployify/targets/nomad/). Secrets work as on the
`Nomad` target too: one revision of them per job version, in the job's Nomad Variable. A
container's entrypoint and args become the task's, as on the `Nomad` target. Volumes
work as on the `Nomad` target as well: host volumes, created by `apply` unless `createVolumes` is
`false` (see [Volumes](/Deployify/targets/nomad/#volumes)).

Consul Connect only carries TCP, so other services can't reach a UDP endpoint through the mesh, and
Deployify warns when a service has one.

Canary and blue-green use Nomad's own canaries, as on the Nomad target; see [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).
Canaries need room next to the running allocations, including an Envoy sidecar for each Connect
service; see [canary and blue-green capacity](/Deployify/targets/nomad/#canary-and-blue-green-capacity).

`jobPrefix` keeps environments that share a Nomad namespace, or a Consul catalog, apart, and
`env add --extends` gives each new environment its own; see
[Sharing a namespace](/Deployify/targets/nomad/#sharing-a-namespace). Every Nomad namespace registers in
the same Consul catalog, so here two environments need different prefixes even in different Nomad
namespaces. The Connect services, upstreams and the ingress gateway carry the prefix, while the
`NOMAD_UPSTREAM_ADDR_<SERVICE>` variables Deployify adds don't. Each environment's gateway takes the same host
ports, so two of them can't share a node. Intentions name Connect services, so with deny-by-default
each environment needs its own (`pr-42-web` → `pr-42-api`).

`deployify dashboard` shows the jobs and their allocations as on the Nomad target, read from the Nomad
in the `nomad` block; see [the resource server](/Deployify/guides/resource-server/).

## Intentions with deny-by-default

When Consul denies by default (ACLs with `default_policy = "deny"`, or a `*` → `*` deny intention),
services reach each other only where an intention allows it. Deployify writes no intentions, so add
one for each connection the app makes:

- **From each service to what it references.** A service connects as its own Connect service,
  named after it, to one Connect service per binding of each resource it references: the HTTP (or
  first) binding under the resource's name, and every other binding as `<resource>-<binding>`.
  `web` referencing `api`, which has an `http` and a `grpc` binding, needs `web` → `api` and
  `web` → `api-grpc`.
- **From the ingress gateway to what it exposes.** With `enableIngressGateway`, the gateway connects
  as `ingressGatewayName` (`ingress-gateway` by default) to the Connect service of each
  external HTTP endpoint: the service's own name for its first HTTP binding, `<service>-<binding>` for another.

`deployify explain` lists each service's upstreams (the Connect services it connects to) and
whether it is behind the ingress gateway. For the example above, as config entries:

```hcl
# consul config write api-intentions.hcl
Kind = "service-intentions"
Name = "api"
Sources = [
  { Name = "web", Action = "allow" }
]
```

```hcl
# consul config write api-grpc-intentions.hcl
Kind = "service-intentions"
Name = "api-grpc"
Sources = [
  { Name = "web", Action = "allow" }
]
```

```hcl
# consul config write web-intentions.hcl, with enableIngressGateway
Kind = "service-intentions"
Name = "web"
Sources = [
  { Name = "ingress-gateway", Action = "allow" }
]
```

The ingress gateway's listeners are TCP, so these intentions can't match on HTTP paths or headers.
With Consul namespaces, write each config entry in the namespace its service registers in.

A missing intention doesn't fail the health checks: a `tcp` check connects to the allocation's own
address and an `http` check goes through the sidecar's `expose` path, neither of which passes an
intention. So a rollout can be healthy while a caller is denied; the caller sees the connection to
its `localhost` upstream port closed as soon as it opens. Add the intentions before the first deploy,
and again when a reference or a binding is added to the AppHost.

## Connecting to Nomad and Consul

The `nomad` block takes the same settings as the [Nomad target](/Deployify/targets/nomad/#connecting-to-nomad):
`address`, `token`, `namespace`, `region`, `caCert`, `caPath`, `clientCert`, `clientKey`,
`tlsServerName` and `tlsSkipVerify`, each falling back to the same `NOMAD_*` variable.

The `consul` block finds Consul the way the `consul` CLI does: `address` (else `CONSUL_HTTP_ADDR`,
which may leave out the scheme: then `CONSUL_HTTP_SSL=true` means https; else
`http://localhost:8500`), `token` (`CONSUL_HTTP_TOKEN`), `namespace`, `datacenter`, and for TLS
`caCert` (`CONSUL_CACERT`), `caPath` (`CONSUL_CAPATH`), `clientCert` (`CONSUL_CLIENT_CERT`),
`clientKey` (`CONSUL_CLIENT_KEY`), `tlsServerName` (`CONSUL_TLS_SERVER_NAME`) and `tlsSkipVerify`
(`CONSUL_HTTP_SSL_VERIFY=false`). Paths in the file are relative to the folder of
`deployify-state.json`.

```json
"nomadconsul": {
  "nomad": { "address": "https://nomad.internal:4646", "region": "eu", "caCert": "certs/nomad-ca.pem",
             "tlsServerName": "server.eu.nomad" },
  "consul": { "address": "https://consul.internal:8501", "caCert": "certs/consul-ca.pem" }
}
```

The Nomad token needs what it does for the [Nomad target](/Deployify/targets/nomad/#connecting-to-nomad),
and the Consul token `service:read` and `node:read`. Neither needs `agent:read`.

State files written by earlier versions set these as flat keys (`nomadAddress`, `consulToken`,
`nomadCaCert` and so on). Those are still read, with a warning naming the block setting that
replaces each; a setting in the block wins over its flat key.
