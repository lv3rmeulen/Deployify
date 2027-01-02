---
title: "Azure Container Apps"
description: "Deploying an Aspire app to Azure Container Apps with Deployify."
---

Target ID: `AzureContainerApps`

Generates Container App spec JSON files and deploys via the Azure CLI.

```json
"targetConfig": {
  "aca": {
    "subscriptionId": "00000000-0000-0000-0000-000000000000",
    "resourceGroup": "my-rg",
    "location": "eastus",
    "environmentName": "my-env",
    "logAnalyticsWorkspaceName": "my-logs",
    "minReplicas": 0,
    "maxReplicas": 3,
    "defaultCpu": 0.25,
    "defaultMemory": "0.5Gi",
    "acrLoginServer": "myregistry.azurecr.io",
    "acrIdentityResourceId": "/subscriptions/.../userAssignedIdentities/my-acr-pull"
  }
}
```

- When `subscriptionId` is empty, the Azure CLI's current subscription (`az account show`) is used, by
  `generate` and `validate` too. Without either (no Azure CLI, or not signed in), `generate` and
  `validate` warn and write specs without `properties.environmentId`.
- `apply` creates what's missing before it deploys the first app: the resource group, the Log Analytics
  workspace `logAnalyticsWorkspaceName` (default `deployify-logs`) in that resource group, and the Container
  Apps environment, which sends its logs to that workspace. All are created in `location` and tagged
  `deployify-managed-by=deployify`; `plan` says when the environment doesn't exist yet. The signed-in
  account needs the rights to create them (Contributor on the resource group, or on the subscription
  when the resource group doesn't exist). `destroy` leaves all three in place.
- **The container registry**: when `containerRegistry` is in the registry that `acrLoginServer` names, `publish` (and a
  deploy that publishes) creates that registry before it pushes the first image: tier Basic, in `resourceGroup`, without
  an admin user. It signs Docker or Podman in to it each time. Names are shared by all of Azure, so choose one nobody has;
  `deployify init` suggests one. A registry Deployify didn't create is used as it is, also when the signed-in account may
  push to it but not look at it, and you sign in to it yourself (`az acr login`).
- An environment Deployify creates only has the Consumption workload profile. It is in a virtual network when you give it
  one (see [virtual networks](#virtual-networks)). For dedicated workload profiles or logs sent elsewhere, create the environment yourself; Deployify
  then uses it as it is and doesn't need `logAnalyticsWorkspaceName`.
  [Container Apps Express](https://learn.microsoft.com/azure/container-apps/express-overview) isn't supported: an AppHost with
  `AsExpress()` gets a warning, and a regular environment.
- `tenantId` isn't used: the tenant comes from `az login`.
- **One environment**: all apps of a Deployify environment run in `environmentName`. An AppHost that places its services in
  several with `WithComputeEnvironment` stops `plan` and `apply`, since services it keeps apart would reach each other. If one is fine,
  list the AppHost's others in `ignoreResources`.
- `appPrefix` puts a prefix before the Container App names: with `"appPrefix": "pr-42"`, the service `api`
  runs as the app `pr-42-api`, and other apps reach it at `http://pr-42-api`. A name longer than Container
  Apps' 32 characters is shortened, with a hash to keep it unique. Environments that share a resource group
  and Container Apps environment need different prefixes (or none for one of them): the apps of each are
  their own, and `plan`, `destroy` and `prune` never see the others'. An environment created with
  `env add --extends` gets `{environment}` (or `{environment}-{basePrefix}`) as its prefix, so a PR
  environment runs next to its base instead of over it. Change it with `env set <name> --aca-app-prefix`;
  changing it on an environment that is deployed leaves its old apps running under the old names, so
  `destroy` the environment first. Dapr app IDs take the prefix too, since they are unique per Container
  Apps environment: code that calls another service by a fixed app ID reaches the base's.
- `diff`, `plan` and drift checks compare two hashes that each deploy keeps as tags on the app.
  `deployify-spec` is the spec Deployify deployed: a different one now (a new image tag, a changed
  setting) shows the app as changed. `deployify-live` is what Azure reported the app runs right after
  that deploy (image, env, command, args, resources, scale, ingress, secret references, registries, Dapr and revision
  mode): when Azure reports something else now, the app was changed outside Deployify, in the portal
  or with `az`, and shows as changed with that reason. Traffic splits and revision status don't count.
  Secret values are in neither hash, so a changed secret value alone doesn't show. An app deployed
  before these tags existed shows as changed once; the next `apply` records them. After a rollback the
  app shows as changed, since it no longer runs the current spec, but not as changed outside Deployify.
  When Azure can't be asked, every app shows as unknown: never as new, and nothing as removed.
- With the Key Vault secret backend, secret names start with `deployify-{environment}` (the Deployify
  environment), or `secrets.keyVault.secretPrefix` when set. See
  [parameters and secrets](/Deployify/guides/parameters-and-secrets/).
- Each revision reads the Key Vault versions it was deployed with. `apply` pins every secret of the app
  to the version it just wrote, under a name of its own (`connectionstrings--db-1a2b3c4d`), so a
  changed secret makes a new revision: a canary or blue-green candidate runs the new value while the
  running revision keeps the old one, and a rollback brings back the old value with the old revision.
  The Key Vault versions themselves stay. The spec files `plan` writes are version-less; only the
  copy `apply` deploys is pinned. With the inline backend, secret values are part of the app, so a
  changed value reaches every revision.
- With either backend, the app keeps the secrets that its active revisions and five newest revisions use, so a
  rollback works, and `apply` drops older ones. A secret that a service stopped using thus stays until five
  newer revisions exist; to remove it at once, deploy and then run `az containerapp secret remove`. Secrets that
  no revision's environment uses, such as a registry password set up by hand, are left alone.
- Only endpoints marked external in the AppHost get external ingress; everything else gets
  internal ingress.
- A service without an endpoint, or any service with `ingressType` `None`, has no ingress. When its app still has
  one, `apply` turns it off before it deploys the new version, and fails if it can't; `plan` and `diff` show the
  app as changed. A rollback doesn't turn ingress on again: run `apply` with the earlier AppHost for that.
- An app's HTTP ingress serves one of its HTTP endpoints: a plain `http` endpoint before `https`
  (ingress terminates TLS, and Aspire gives a project both), and, with `ingressType` `External`, an
  endpoint marked external before an internal one. Other apps reach that endpoint at `http://<app>`,
  or a public one at its full address, `https://<app>.<default domain>`, as its ingress only takes HTTPS. Those calls stay inside the environment.
  The ingress transport is `auto`, which serves both HTTP/1.1 and HTTP/2. An endpoint with transport
  `http2` (gRPC) gets `http2`. Other HTTP endpoints on their own port,
  such as a management or health endpoint, become additional ports of the app, reached at
  `http://<app>:<port>`. They are always internal.
- A service with no HTTP endpoint but a TCP one, such as Redis or Postgres, gets internal TCP ingress
  on the port it listens on, so other apps reach it at `<app>:<port>` (`redis:6379`), as their
  connection strings say. TCP endpoints next to an HTTP one become additional TCP ports of the same
  app. TCP ingress is always internal. UDP endpoints aren't exposed; Container Apps carries
  only TCP.
- The default domain is Azure's, and only known once the Container Apps environment exists. So when a service calls a public one,
  `apply` creates the environment first, and until then `plan` and `generate` leave the address open (`{api.bindings.http.url}`).
  They also do that, with a warning, when they can't ask Azure. With `allowInsecure` set to `true` in the public app's
  [ingress settings](#settings-per-service) it takes HTTP from anyone, and is called at `http://<app>`.
- Only HTTP requests wake an app that has scaled to zero, so an app without HTTP ingress (a worker,
  a TCP service, or any app with `ingressType` `None`) keeps at least one replica even when
  `minReplicas` is `0`. A service whose `count` override is `0` stays at zero.
- A revision that scaled to zero may never have run, so the rollout's health gate waits for a replica
  of the new revision to run. An app with `minReplicas` `0` is deployed with one replica for that, and
  deployed again with its own spec once the rollout succeeded. That makes one more revision, which
  differs only in its scale. If that second deploy fails, `apply` warns, and the app keeps one replica
  until the next `apply`.
- With `acrLoginServer` set, apps pull from ACR using a managed identity: the user-assigned
  identity in `acrIdentityResourceId` when given, otherwise the app's system-assigned identity.
- A system-assigned identity only exists once its app does, and the app's first revision already
  pulls its image and reads its Key Vault secrets with it. So `apply` creates a new app (or run-once
  job) running the public placeholder image `mcr.microsoft.com/k8se/quickstart:latest`, with no
  ingress, secrets or registry. It gives the app's identity `AcrPull` on the registry and read access
  to the vault's secrets, then deploys the app. When it has just granted access, it tries the deploy
  again for a few minutes, since the role takes time to take effect. An existing app without a
  system-assigned identity is given one. On later applies, `apply` only checks that the access is
  still there. This needs the right to assign roles (Owner or User Access Administrator on the
  registry and the vault). When `apply` can't check or grant the access, it warns and deploys anyway.
  Then grant the access yourself, or use user-assigned identities that already have it.

Init flags: `--aca-subscription`, `--aca-resource-group`, `--aca-location`, `--aca-environment`, `--aca-acr`

Requires the [Azure CLI](https://learn.microsoft.com/en-us/cli/azure/) on `PATH`.

Canary and blue-green run the app in multiple-revision mode and split traffic between revisions by exact percentages; the candidate is reachable at its `candidate` label. See [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).

## Health probes

Container Apps checks each app with probes, and the [health gate](/Deployify/guides/rollouts/) of a rollout waits
for them. Without any of your own, an app with ingress only has Container Apps' TCP probes, which check that its
port is open. Give a service HTTP probes in the AppHost, with Aspire's own `WithHttpProbe`:

```csharp
#pragma warning disable ASPIREPROBES001 // experimental in Aspire
builder.AddDotnetProject("api", "../Api/Api.csproj")
    .WithHttpProbe(ProbeType.Readiness, "/health")
    .WithHttpProbe(ProbeType.Liveness, "/alive")
    .WithHttpProbe(ProbeType.Startup, "/started", failureThreshold: 60);
#pragma warning restore ASPIREPROBES001

builder.AddDeployify();
```

Aspire's manifest leaves probes out, so this needs `AddDeployify()`, which writes them into it. Without it, or for
every service at once, set the paths for the environment:

```json
"aca": { "healthCheckPath": "/health", "healthCheckLivenessPath": "/alive" }
```

`healthCheckPath` is the readiness probe's. Both are unset by default. They apply to services with an HTTP
endpoint, except gRPC ones (transport `http2`), and only for the types of probe the AppHost doesn't give the service.

- **The path has to work in production.** Aspire's ServiceDefaults map `/health` and `/alive` only in the
  Development environment. An app that answers them with a 404 never becomes ready, or is restarted over and over.
- **Liveness** restarts the app when it fails. Use a path that doesn't check a database or another service:
  restarting doesn't bring those back.
- For the types that are left, Container Apps adds its TCP probes.
- A probe on a project's `https` endpoint calls the `http` one, since the container serves no TLS. On a container
  it calls HTTPS.
- A probe can't wait more than 60 seconds before its first call; for a slow start, raise the startup probe's
  `failureThreshold`.
- To change a probe in one environment, or for a TCP probe or HTTP headers, use `container.probes` in the service's
  [settings](#settings-per-service). A probe there replaces the one of its type.
- **Aspire's default timing is short**: a call every 5 seconds, 1 second to answer, and 3 failures. A startup probe
  with those gives an app about 20 seconds to start before it is restarted, where Container Apps' own gives it 4
  minutes. Set `failureThreshold`, or leave the startup probe out.
- Aspire turns down two probes with the same path on one service.
- Jobs get no probes. `deployify explain` shows each service's.

## Data protection

ASP.NET Core protects sign-in cookies, antiforgery tokens and Blazor Server connections with keys that it keeps on the
container's own disk by default. Two replicas then can't read each other's, and neither can a new revision. So Deployify has
Container Apps keep the keys of every project for all its replicas and revisions (`autoConfigureDataProtection`), as Aspire does.

- It needs .NET 8.0.4 or later. On older versions it does nothing.
- **An app that stores its keys itself** (`PersistKeysTo...`) keeps doing that.
- Containers don't get it, as Deployify can't tell what is in them. To turn it on for one that runs ASP.NET Core, or off for a
  project, use the service's [settings](#settings-per-service):

```json
"aca": {
  "services": {
    "web": { "resource": { "properties": { "configuration": { "runtime": { "dotnet": { "autoConfigureDataProtection": false } } } } } }
  }
}
```

The Azure CLI's `containerapp` commands don't know this setting and leave it out. So `apply` sets it after the deploy, through the
preview version of Azure's API that Aspire uses, and restarts the newest revision when it changed. When that fails, `apply` warns and
goes on. `diff` doesn't see a change made in the portal, but the next `apply` corrects it.

## Azure resources from the AppHost

Azure resources in the AppHost are created by `apply`, before the jobs and services that use them: a storage account,
a database, a Service Bus, a Key Vault, or a Bicep template of your own (`AddBicepTemplate`).

```csharp
var blobs = builder.AddAzureStorage("storage").AddBlobs("blobs");
var orders = builder.AddAzurePostgresFlexibleServer("pg").AddDatabase("orders");

builder.AddDotnetProject("api", "../Api/Api.csproj")
    .WithReference(blobs)
    .WithReference(orders);
```

Aspire writes each one as a Bicep module next to the manifest, with a module for its role assignments. Deployify
deploys those as they are, so a resource gets the settings that Aspire and your code give it, and then puts their
addresses into the apps.

- **`plan` and `diff`** list each module (`storage`, `storage-roles`) as created, changed or unchanged. `apply` only
  deploys the ones whose module or parameters changed since their last deployment. A change made in the portal doesn't
  show, and stays until the module changes.
- **When one fails**, `apply` stops before it deploys a service. The next `apply` goes on from there. A rollback of the
  services doesn't undo a change to a resource.
- **Access without passwords.** The apps that use these resources share one managed identity, `deployify-{environment}-apps`,
  that has the roles Aspire gives them. For an identity per app with only the roles that app needs, add
  `builder.AddAzureContainerAppEnvironment("aca")` to the AppHost. Deployify uses the identities Aspire then makes, but
  doesn't create that environment, its registry or anything else only it uses: the apps still run in `environmentName`.
  Each app finds its identity by `AZURE_CLIENT_ID`, which Azure's client libraries read.
- **Secrets that a module puts in a Key Vault**, such as the connection string of a database `WithPasswordAuthentication()`,
  stay there. Container Apps reads them with the app's identity.
- **The resource group** is `azureResourceGroup`, by default `resourceGroup`, created when it's missing. The names of the
  resources follow from it, so environments that share the group share the resources. With an `appPrefix` the default is
  `{resourceGroup}-{appPrefix}`, so a PR environment gets a database of its own and never its base's. That also means each
  one costs money until it is destroyed.
- **Destroying.** Deployify never deletes these resources because they left the AppHost; delete them yourself. `destroy`
  keeps them too. With `--volumes` it deletes the resource group **with everything in it**, when Deployify created that
  group for this environment and it isn't the one the apps are in.
- **Existing resources** (`PublishAsExisting`) are looked up, and get the role assignments.
- To leave a resource out, list it in `ignoreResources`. Its role assignments are left out with it.
- **Rights.** Whoever runs `apply` needs to create the resources and assign roles: Owner, or Contributor with User Access
  Administrator. The Azure CLI installs Bicep by itself the first time.
- **Virtual networks and private endpoints** in the AppHost are resources like the others. See [virtual networks](#virtual-networks)
  for how the apps get into one.
- **Aspire's Container Apps jobs** (`PublishAsScheduledAzureContainerAppJob`) become [scheduled jobs](/Deployify/guides/jobs/#scheduled-jobs).
- **With `aspire deploy`** and [`AddDeployify()`](/Deployify/guides/aspire-deploy/), Aspire's own steps for these resources
  don't run on this target, so that nothing is created twice.

## Virtual networks

Apps reach a resource that only has a private endpoint when their Container Apps environment is in the same virtual
network. Give the environment a subnet in the AppHost (package `Aspire.Hosting.Azure.Network`):

```csharp
var vnet = builder.AddAzureVirtualNetwork("vnet");
builder.AddAzureContainerAppEnvironment("aca")
    .WithDelegatedSubnet(vnet.AddSubnet("apps", "10.0.0.0/23"));

var blobs = builder.AddAzureStorage("storage").AddBlobs("blobs");
vnet.AddSubnet("private-endpoints", "10.0.2.0/27").AddPrivateEndpoint(blobs);
```

`apply` creates the network and the private endpoints, then the environment `environmentName` in that subnet, and then
the apps. Only the subnet and `WithInternalLoadBalancer` are taken from `aca` in the AppHost; the name, the logs and the rest
come from the environment's config.

For a network that exists already, name its subnet instead. It must be delegated to `Microsoft.App/environments`, and be
in the same region. This wins over the AppHost's:

```json
"aca": { "subnetId": "/subscriptions/.../resourceGroups/net/providers/Microsoft.Network/virtualNetworks/main/subnets/apps" }
```

- **An existing environment can't be moved into a network.** `plan` and `apply` stop when `environmentName` exists and
  isn't in the subnet, before anything changes. To move, `destroy` the apps, set a new `environmentName` and apply again; the
  apps get new addresses. To stay in the environment you have, list the AppHost's (`aca`) in `ignoreResources`.
- **Without public access**: `WithInternalLoadBalancer(vnet)` in the AppHost, or `"internalEnvironment": true`. Then only the
  network reaches the apps, external ones too. The AppHost's version also creates the private DNS zone that makes
  their addresses work in the network; with `subnetId` you create that zone yourself. Azure's free certificates for
  custom domains need a public address, so use your own certificate.
- **PR environments** get a network of their own along with their other Azure resources, so they need an `environmentName`
  of their own too. `destroy --volumes` removes both, when Deployify created that environment and nothing else runs in it.
- **The region**: Aspire puts the network in the region of its resource group, which has to be `location`.
- **Publishing** to a registry, and the storage account for volumes, still go over the public network.

## Settings per service

`defaultCpu`, `defaultMemory`, `minReplicas` and `maxReplicas` apply to every service. `WithReplicas` in the AppHost
is a service's own `minReplicas` (see [replicas](/Deployify/reference/state-file/#replicas)). A service gets its own
in the AppHost, with the [Deployify.Hosting](/Deployify/guides/aspire-deploy/) package:

```csharp
using System.Text.Json.Nodes;

builder.AddDotnetProject("api", "../Api/Api.csproj")
    .WithExternalHttpEndpoints()
    .WithDeployifyContainerApp(app =>
    {
        app.Cpu = 1;            // and 2Gi of memory
        app.MaxReplicas = 10;

        // Any other property, by its name in Azure's template reference.
        app.Ingress["stickySessions"] = new JsonObject { ["affinity"] = "sticky" };
        app.Scale["rules"] = new JsonArray(new JsonObject
        {
            ["name"] = "busy",
            ["http"] = new JsonObject { ["metadata"] = new JsonObject { ["concurrentRequests"] = "50" } }
        });
    });

builder.AddDeployify();
```

`AddDeployify()` writes the settings into the manifest, so they apply to `aspire deploy` and to Deployify's own
CLI. Other targets ignore them.

An environment changes them, or sets them without an AppHost callback, in `services`. It wins over the AppHost,
so production can be larger than staging:

```json
"aca": {
  "services": {
    "api": {
      "cpu": 2,
      "minReplicas": 2,
      "container": { "env": [ { "name": "MODE", "value": "prod" } ] },
      "resource": { "properties": { "workloadProfileName": "D4" } }
    }
  }
}
```

| In the AppHost | In `services` | |
|---|---|---|
| `Cpu`, `Memory` | `cpu`, `memory` | With only one of them set, the other follows at 2Gi per core, which Consumption apps need |
| `MinReplicas`, `MaxReplicas` | `minReplicas`, `maxReplicas` | A service override's `count` wins over the AppHost's maximum |
| `CustomDomains`, `AddCustomDomain` | `customDomains` | The service's own [domains](#custom-domains) |
| `Container` | `container` | The service's own container: `volumeMounts`, [`probes`](#health-probes), … |
| `Resource` | `resource` | The whole Container App: `identity`, `tags`, `properties` |
| `Properties`, `Configuration`, `Ingress`, `Template`, `Scale` | | Places in `Resource`: `Scale` is `properties.template.scale` |

- The names and shapes are those of the
  [Container Apps template](https://learn.microsoft.com/en-us/azure/templates/microsoft.app/containerapps), in the
  version the Azure CLI's `--yaml` option knows. Neither Deployify nor the Azure CLI complains about every
  misspelled property, so look at what `deployify generate` writes, and at the app after its first deploy.
- The settings are laid over the spec that Deployify generates. Objects merge, and lists whose items have a name
  (env vars, secrets, containers, volumes) merge by it, so a container added to `Template["containers"]` is a
  sidecar. A probe replaces the one of its type. Other lists are replaced, and `null` removes a property.
- A string can hold a parameter: `domain.Resource.ValueExpression` for `var domain = builder.AddParameter("domain")`.
  A secret parameter is refused, since the settings can be read by anyone who can read the app. Give it to the
  service as an environment variable.
- Deployify keeps control of the app's name, location and environment, the container's image, the revision mode,
  the revision suffix and the traffic split. Setting one of those stops `plan` and `generate`, and so does ingress
  for a service without an endpoint.
- With a scale rule of its own, a service without HTTP ingress may scale to zero.
- **Taking a setting away** later doesn't always undo it: an update keeps what the spec leaves out, except in the
  container. To undo a setting in `Configuration`, `Scale` or another place, set it to what you want, such as an
  empty list of `rules`.
- A [job](/Deployify/guides/jobs/), run-once or [scheduled](/Deployify/guides/jobs/#scheduled-jobs), gets the settings a job can have: its container, CPU and memory, other
  containers, volumes, secrets, registries, identity, tags and workload profile.

### Settings from Aspire's own callback

An AppHost with a Container Apps environment may already customize its apps with Aspire's `PublishAsAzureContainerApp`:

```csharp
builder.AddAzureContainerAppEnvironment("aca");
builder.AddDotnetProject("api", "../Api/Api.csproj")
    .PublishAsAzureContainerApp((infrastructure, app) =>
    {
        app.Template.Scale.MaxReplicas = 20;
        app.Template.Containers[0].Value!.Resources.Cpu = 1;
    });
```

Deployify reads the outcome from the Bicep file that Aspire writes for the service, next to the manifest, and lays it over the
app. This needs no `AddDeployify()`. `WithDeployifyContainerApp` and the environment's `services` go before it.

- **What can't be taken over** gets a warning with the names of the properties. That goes for values that only Azure can work
  out, such as those of `ConfigureCustomDomain` (use [`AddCustomDomain`](#custom-domains)), for probes of Aspire's `WithHttpProbe`
  without `AddDeployify()`, and for what Deployify decides itself, such as the revision mode.
- **A minimum of 1 replica** is what Aspire writes for every app, so it counts as not set, and `minReplicas` applies. Any other
  minimum is used, `WithReplicas` included.
- Changes to the secrets, registries, identities, target port and transport that Aspire generates are not seen, and get no warning.

## Custom domains

A public service can have domains of your own, with a free certificate that Azure renews:

```csharp
var domain = builder.AddParameter("domain");

builder.AddDotnetProject("web", "../Web/Web.csproj")
    .WithExternalHttpEndpoints()
    .WithDeployifyContainerApp(app => app.AddCustomDomain(domain)); // or "www.example.com"

builder.AddDeployify();
```

Or for one environment, where the list replaces the AppHost's, and `[]` means no domains:

```json
"aca": {
  "services": {
    "web": { "customDomains": [ "www.example.com", { "name": "shop.example.com", "certificate": "my-cert" } ] }
  }
}
```

The DNS records name the app, so a first deploy comes before them:

1. Run `apply`. It deploys the app, and warns with the records the domain needs: a `CNAME` to the app (an `A` record
   for the root of a domain, such as `example.com`) and a `TXT` record that proves the domain is yours.
2. Create them where you manage the domain.
3. Run `apply` again. It finds the records, asks Azure for the certificate and binds it. Azure takes a few minutes for
   that, and can take 20. Until then, `plan` and `diff` show the service as changed, with the field `customDomains`.

Later deploys leave the domain as it is.

- **A problem with a domain never fails a deploy**, since the app works without it. `apply` warns, and tries again the
  next time.
- **The free certificate** needs a record that leads straight to the app, also for its renewals. A proxy in between,
  such as Cloudflare's, doesn't work. If the domain has `CAA` records, one must allow `digicert.com`. See
  [Azure's requirements](https://learn.microsoft.com/en-us/azure/container-apps/custom-domains-managed-certificates).
- **A certificate of your own**, for a wildcard (`*.example.com`) or a domain behind a proxy: upload it to the
  Container Apps environment, and give its name or resource ID as `certificate`, or as the second argument of
  `AddCustomDomain`. Another name later replaces the bound certificate. Deployify doesn't upload or renew it.
- A domain without a `certificate` keeps whatever certificate it already has, so one you bound by hand stays.
- Deployify picks Azure's check, `CNAME` or `HTTP`, by the record it finds. To choose it yourself, and skip the look at
  the record, set `validation` on the domain.
- **Other environments**: a domain leads to one app, so give a staging or PR environment its own, or `[]`. Deployify
  doesn't take a domain from another app in the same Container Apps environment.
- **Taking a domain away** from the settings doesn't remove it from the app: use `az containerapp hostname delete`.
- Domains belong to the app, not to a revision, so a rollback doesn't touch them.

## Entrypoint and args

A resource's entrypoint and args from the AppHost (`WithEntrypoint`, `WithArgs`) become the container's
`command` and `args`, replacing the image's `ENTRYPOINT` and `CMD` as Docker does. Run-once jobs get
them too. Shell syntax such as `redis-server --requirepass $REDIS_PASSWORD` reaches the shell as
written: Container Apps fills in `$(NAME)` itself, so Deployify writes that as `$$(NAME)`. An argument
that holds a secret parameter goes into an environment variable of its own, kept by the secret backend
like the other secrets, and the argument becomes `$(DEPLOYIFY_ARG_n)`, so no secret is written into the
args.

Plain environment variable values are escaped the same way, so a value such as `$(HOSTNAME)` arrives as
that text, not as the value of another variable.

## Dapr

A service with a Dapr sidecar gets Container Apps' own Dapr integration
(`properties.configuration.dapr`), with its app ID, port and protocol. Run-once jobs get no sidecar.

- The sidecar calls the endpoint that the AppHost's Dapr `AppPort` names, or else the first HTTP endpoint
  that fits its `AppProtocol` (`http` or `grpc`). Without an `AppProtocol`, an endpoint with transport
  `http2` is called over gRPC and any other over HTTP. Container Apps has no other protocols (`https`,
  `grpcs`, `h2c`), so those stop `plan` and `generate`.
- Dapr settings belong to the app, not to a revision: a change to them makes no new revision but
  restarts the running ones, so it doesn't go through a canary or blue-green rollout.
- A service that no longer has a sidecar gets Dapr turned off by the next `apply`. In a canary or blue-green
  rollout that waits until the new revision is promoted, since the running one may still use its sidecar.
  A rollback doesn't turn Dapr on again: run `apply` with the earlier AppHost for that.
- Container Apps runs its own Dapr version: `dapr.configPath`, `dapr.daprVersion`, the Dapr ports and
  `dapr.logLevel` have no effect here.

### Components

`dapr.componentsPath` names a folder next to `deployify-state.json` with ordinary Dapr component files
(`kind: Component`, `.yaml` or `.yml`). `apply` converts them to Container Apps' format and creates them
in the Container Apps environment before the first Dapr app, secret stores first. `generate` writes the
converted files (`{component}.daprcomponent.json`), and `plan` and `generate` stop on a component that
Container Apps can't have. `plan` and `diff` don't list components that will change.

- **Secrets.** A `secretKeyRef` needs a secret store component that Container Apps supports, such as
  `secretstores.azure.keyvault`, named in `auth.secretStore`. Container Apps refers to a secret by its
  name only, so `name` and `key` must be the same. The Kubernetes, local file and local environment
  secret stores and `envRef` aren't supported.
- **Scopes** are Dapr app IDs as the AppHost has them; Deployify adds the `appPrefix`. A component
  without scopes is scoped to all Dapr apps of this Deployify environment. In Container Apps, it would
  otherwise load in every Dapr app of the Container Apps environment.
- **Sharing.** A component's name is unique in a Container Apps environment. When environments share
  one, such as a PR environment and its base, an environment with an `appPrefix` gets access to a
  component that has the same settings, and so uses the same broker or store. It never changes one that
  apps outside it use: `apply` then fails its Dapr services. Give such an environment its own
  `environmentName` if it needs other settings. An environment without an `appPrefix` can change a shared
  component: the other apps keep their access, and `apply` warns.
- **Changes.** When a component changes, apps whose deploy makes no new revision are restarted, so their
  sidecars read it. Every revision uses the same components: a change doesn't go through a canary or
  blue-green rollout, and a rollback doesn't undo it.
- **Removal.** Deployify never deletes a component, also when its file is gone or on `destroy`. Use
  `az containerapp env dapr-component remove`.
- Other Dapr files, such as a `Subscription`, are left out with a warning. Subscribe in the app's code instead.

## Volumes

A Container App keeps nothing on its own disk: what a container writes is gone with the next revision
or restart. So a container with volumes in the AppHost (a database's data, an upload folder) stops
`plan`, `generate` and `apply` until `aca.volumes` says what to do with them:

- `"AzureFiles"`: each volume becomes an Azure Files share in the storage account `aca.storageAccount`, in
  `resourceGroup` or `aca.storageAccountResourceGroup`. Leave it out and Deployify uses one of its own. `apply` creates
  the account (standard performance, locally redundant) and the share when they're missing, registers it on the Container Apps environment and mounts it. Shares are
  named `{environment}-{volume}`, after the Deployify environment, so a PR environment never uses its
  base's data. Whoever runs `apply` needs to read the account's keys. `destroy` leaves the
  account and the shares, with their data.
- `"Ephemeral"`: each volume is an `EmptyDir`, kept while a replica runs and lost with it. For caches
  and scratch space.

Azure Files is an SMB share: it suits files, but not the data directory of PostgreSQL or MySQL, which
need ownership and permissions that SMB doesn't keep. Use Azure Database for PostgreSQL or MySQL for
those, and connection strings that point there.

Bind mounts name files on the machine that runs Deployify, which a Container App can't reach. They
are left out with a warning: build such files into the image, or use a volume.
