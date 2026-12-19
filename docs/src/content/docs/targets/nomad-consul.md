---
title: "Nomad + Consul Connect"
description: "Deploying an Aspire app to Nomad + Consul Connect with Deployify."
---

Target ID: `NomadConsul`

Generates Nomad job files (`<service>.nomad.json`, the JSON that Nomad's job API takes) with Consul Connect service mesh. Every service uses a bridge network and a Connect sidecar service. Inter-service dependencies become upstreams bound to loopback ports (starting at `upstreamBasePort`), with `NOMAD_UPSTREAM_ADDR_<SERVICE>` env vars injected automatically so applications discover peers at `localhost:<port>` without hardcoded addresses.

```json
"targetConfig": {
  "nomadconsul": {
    "nomadAddress": "http://localhost:4646",
    "nomadToken": "optional-acl-token",
    "nomadNamespace": "default",
    "datacenters": ["dc1"],
    "consulAddress": "http://localhost:8500",
    "consulToken": "optional-acl-token",
    "consulNamespace": null,
    "consulDatacenter": null,
    "upstreamBasePort": 20000,
    "enableIngressGateway": false,
    "ingressGatewayName": "ingress-gateway",
    "defaultCpu": 256,
    "defaultMemory": 256
  }
}
```

Init flags: `--nc-nomad-address`, `--nc-nomad-token`, `--nc-nomad-namespace`, `--nc-datacenter`, `--nc-consul-address`, `--nc-consul-token`, `--nc-ingress-gateway`

A service registers one Connect service per binding: its HTTP binding (or its first) under the
service's own name, and each other binding as `<service>-<binding>` (such as `api-grpc`), with a
sidecar of its own. A dependent gets an upstream for each of them, on consecutive loopback ports,
so a reference to any binding, such as `{api.bindings.grpc.url}`, reaches that binding.

No service port is mapped to the host: the Connect sidecar is the only way into a service, so
Consul's mTLS and intentions apply to every connection. From outside the mesh, services are
reached only through the ingress gateway. A `tcp` health check connects to the allocation's own
address (`address_mode = "alloc"`), which only its node can reach, and an `http` check goes through
the sidecar (`expose`). With Consul's default-deny intentions, allow each service to reach its
upstreams (each `<service>-<binding>` name included), and the ingress gateway to reach the services it exposes.

In a health-gated rollout, a version Nomad calls healthy must also pass the service's Consul check
on every one of its own running allocations; the instances of the version it replaces don't
count. `consulNamespace` and `consulDatacenter` say where Deployify reads that health, and the
Consul token needs `service:read` and `node:read` there. When Consul turns the token down, the
rollout fails with the reason instead of waiting out its timeout.

With `enableIngressGateway`, one extra job (named `ingressGatewayName`) runs a Consul ingress
gateway with a TCP listener for every HTTP endpoint marked external in the AppHost.
`healthCheckType` works as for the `Nomad` target (`tcp` by default). Secrets work as on the
`Nomad` target too: one revision of them per job version, in the job's Nomad Variable. Volumes
work as on the `Nomad` target as well: host volumes, created by `apply` unless `createVolumes` is
`false`.

Canary and blue-green use Nomad's own canaries, as on the Nomad target; see [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).

## Connecting to Nomad and Consul

The Nomad settings work as on the [Nomad target](/Deployify/targets/nomad/#connecting-to-nomad),
with a `nomad` prefix: `nomadAddress`, `nomadToken`, `nomadRegion`, `nomadCaCert`, `nomadCaPath`,
`nomadClientCert`, `nomadClientKey`, `nomadTlsServerName` and `nomadTlsSkipVerify`, each falling
back to the same `NOMAD_*` variable.

Consul is found the way the `consul` CLI finds it: `consulAddress` (else `CONSUL_HTTP_ADDR`, which
may leave out the scheme: then `CONSUL_HTTP_SSL=true` means https; else
`http://localhost:8500`), `consulToken` (`CONSUL_HTTP_TOKEN`), and for TLS `consulCaCert`
(`CONSUL_CACERT`), `consulCaPath` (`CONSUL_CAPATH`), `consulClientCert` (`CONSUL_CLIENT_CERT`),
`consulClientKey` (`CONSUL_CLIENT_KEY`), `consulTlsServerName` (`CONSUL_TLS_SERVER_NAME`) and
`consulTlsSkipVerify` (`CONSUL_HTTP_SSL_VERIFY=false`). Paths in the file are relative to the
folder of `deployify-state.json`.
