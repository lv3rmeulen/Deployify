---
title: "Nomad + Consul Connect"
description: "Deploying an Aspire app to Nomad + Consul Connect with Deployify."
---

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
the sidecar (`expose`). With Consul's default-deny intentions, allow each service to reach its
upstreams (each `<service>-<binding>` name included), and the ingress gateway to reach the services it exposes.

In a health-gated rollout, a version Nomad calls healthy must also pass the service's Consul check
on every one of its own running allocations; the instances of the version it replaces don't
count. `consul.namespace` and `consul.datacenter` say where Deployify reads that health, and the
Consul token needs `service:read` and `node:read` there. When Consul turns the token down, the
rollout fails with the reason instead of waiting out its timeout.

With `enableIngressGateway`, one extra job (named `ingressGatewayName`) runs a Consul ingress
gateway with a TCP listener for every HTTP endpoint marked external in the AppHost.
`healthCheckType` (`tcp` by default), the `update` timings and per-service `services` settings
(`cpu`, `memory`, `memoryMax` and the sidecar's `dapr` block) work as for the
[`Nomad` target](/Deployify/targets/nomad/). Secrets work as on the
`Nomad` target too: one revision of them per job version, in the job's Nomad Variable. Volumes
work as on the `Nomad` target as well: host volumes, created by `apply` unless `createVolumes` is
`false`.

Canary and blue-green use Nomad's own canaries, as on the Nomad target; see [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).

`deployify dashboard` shows the jobs and their allocations as on the Nomad target, read from the Nomad
in the `nomad` block; see [the resource server](/Deployify/guides/resource-server/).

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

State files written by earlier versions set these as flat keys (`nomadAddress`, `consulToken`,
`nomadCaCert` and so on). Those are still read, with a warning naming the block setting that
replaces each; a setting in the block wins over its flat key.
