# Changelog

All notable changes to Deployify are listed here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and Deployify follows
[Semantic Versioning](https://semver.org/) as described in the
[stability policy](https://lv3rmeulen.github.io/Deployify/reference/stability/).

Each release can have these sections: **Added**, **Changed**, **Deprecated**, **Removed**,
**Fixed** and **Security**. A release that raises a state file's format version says so under
**Changed**, because older releases can't read the file afterward.

## [Unreleased]

### Added

- Docker Compose: `deployify generate --portable` writes a `compose.yml` that runs with `docker compose up` on a server without Deployify
  ([#155](https://github.com/lv3rmeulen/Deployify/issues/155)). It has no secrets in it: an `.env.example` lists what to fill in, and the
  secrets don't need a value to generate it. See
  [run without Deployify](https://lv3rmeulen.github.io/Deployify/targets/compose/#run-without-deployify).
- `deployify ping` checks that an environment's target can be reached with its settings and credentials, and says why when it can't
  ([#78](https://github.com/lv3rmeulen/Deployify/issues/78)). The docs already mentioned it, but the command didn't exist. See
  [ping](https://lv3rmeulen.github.io/Deployify/guides/deploying/#ping).
- Docker Compose: a service gets labels, CPU and memory limits, a user, a pull policy, and any other Compose field Deployify doesn't manage
  itself ([#54](https://github.com/lv3rmeulen/Deployify/issues/54)), with `WithDeployifyCompose` in the AppHost or `compose.services` in an
  environment. It can join the network of a reverse proxy such as Traefik. A service with Aspire's own
  `PublishAsDockerComposeService` gets a warning that Deployify leaves the customization out. See
  [settings per service](https://lv3rmeulen.github.io/Deployify/targets/compose/#settings-per-service).
- A control plane for several applications (`src/Deployify.MultiControlPlane`, Blazor with SignalR). Its main screen lists what
  needs attention in any application and the version each one runs in every environment, and each application has a page with
  its environments, requests, services and releases. Requests and approvals work as in the control plane. Viewers,
  deployers and approvers are set per application, and so are the credentials its CLI runs get. Administrators can add, change
  and remove applications in a dialog, without a restart. **It refuses to start when two
  applications keep an environment's state in the same place**, which the default `State.Prefix` makes easy to do by accident. See
  [control plane for several applications](https://lv3rmeulen.github.io/Deployify/guides/multi-control-plane/).
- Virtual networks on Azure Container Apps. Apply creates the Container Apps environment in the subnet that the AppHost gives it
  (`WithDelegatedSubnet`), after the network and its private endpoints, or in an existing one (`aca.subnetId`). It can be
  internal, without a public address (`WithInternalLoadBalancer` or `aca.internalEnvironment`). **An environment that exists
  outside that network stops plan and apply**, since Azure can't move one. See
  [virtual networks](https://lv3rmeulen.github.io/Deployify/targets/azure-container-apps/#virtual-networks).
- Azure Container Apps: a first deploy no longer needs a registry or storage account made by hand. Publish creates the
  registry in `aca.acrLoginServer` when it doesn't exist and signs Docker in to it, and apply creates the storage account
  for volumes on Azure Files. `aca.storageAccount` is optional now. `deployify init` offers to set up a registry, and uses
  it for the images. Existing registries and accounts are left as they are.
- Azure resources from the AppHost on Azure Container Apps: `AddAzureStorage`, `AddAzurePostgresFlexibleServer`, `AddBicepTemplate`
  and the others. Apply deploys the Bicep modules that Aspire writes for them, in the order they need each other and only
  the changed ones, and gives the apps their addresses and a managed identity with access. Plan and diff show them. **An
  AppHost that already has Azure resources gets them on the next apply**, where they stopped the deploy or were skipped
  with a warning before; list a resource in `ignoreResources` to leave it out. A PR environment gets its own, in a
  resource group of its own. With `aspire deploy`, Aspire no longer creates them too on this target. See
  [Azure resources](https://lv3rmeulen.github.io/Deployify/targets/azure-container-apps/#azure-resources-from-the-apphost).
- Custom domains on Azure Container Apps, with Azure's free certificate or one of your own. `app.AddCustomDomain("www.example.com")`
  in `WithDeployifyContainerApp`, or `customDomains` in `aca.services`. Once the app is healthy, apply checks the domain's
  DNS records: it says which to create when they aren't there, and otherwise asks Azure for the certificate and binds
  it. See [custom domains](https://lv3rmeulen.github.io/Deployify/targets/azure-container-apps/#custom-domains).
- Scheduled jobs on Azure Container Apps. `WithDeployifySchedule("0 3 * * *")` in the AppHost (Deployify.Hosting), or
  `schedule` in an environment's service overrides, deploys a project or container as a job that Azure starts at those
  times (UTC) instead of as a service. Apply deploys it last, once every service is healthy. Other targets can't run one
  yet, and stop before anything changes. See [scheduled jobs](https://lv3rmeulen.github.io/Deployify/guides/jobs/#scheduled-jobs).
- HTTP health probes on Azure Container Apps. Aspire's `WithHttpProbe` (startup, readiness, liveness) now reaches
  the container: `AddDeployify()` writes the probes into the manifest, which Aspire leaves them out of.
  `aca.healthCheckPath` and `aca.healthCheckLivenessPath` set them for every service of an environment. A rollout's
  health gate then waits for the app to report itself ready, not just for an open port. **An AppHost that already
  uses `WithHttpProbe` gets its probes on the next deploy**: check that their paths work in Production.
- Aspire's `WithHttpProbe` on Kubernetes, Helm, OpenShift, OVHcloud, Argo CD and Flux: with `AddDeployify()` in the
  AppHost, its startup, readiness and liveness probes reach the pod with their own timing. Each replaces the
  environment's probe of the same type; `healthCheckType: "none"` turns all of them off. **An AppHost that already
  uses `WithHttpProbe` gets its probes on the next deploy** here too.
- Aspire's `WithHttpProbe` on Nomad and Nomad + Consul. A readiness probe becomes a check that never restarts the task,
  a liveness probe one that does, and a startup probe the least time a task gets before a restart. Each replaces
  that half of the `healthCheckType` check. **An AppHost that already uses `WithHttpProbe` gets these checks on the
  next deploy.**
- Aspire's `WithHttpProbe` on every other target: startup, readiness and liveness probes on Cloud Run; the health and
  liveness checks of DigitalOcean and Radius; the one health check of Fly, Render and Railway; and what the health gate
  requests on the host target and IIS. On Compose and ECS, `generateHealthChecks` writes a check that runs inside the
  container, for images with a shell. See the new health probes guide. **An AppHost that already uses `WithHttpProbe`
  gets these checks on the next deploy** (not on Compose and ECS, where it's off by default).
- Hosts and paths of your own on Kubernetes, Helm, OVHcloud, Argo CD and Flux, and one host and path on OpenShift
  ([#39](https://github.com/lv3rmeulen/Deployify/issues/39)): `k8s.AddHost("example.com")` and
  `k8s.AddHost("example.com", "/api")` in `WithDeployifyKubernetes`, or `hosts` in `kubernetes.services.{service}`.
  Services can share a host, each on its own path. Environments with an `ingressHostSuffix`, PR environments among them,
  get their own version of each host, so they never claim the base's. `IngressAnnotations` sets annotations for one
  service's Ingress. Until now the host was always made up from the service's name, and the path was `/`. See
  [hosts and paths](https://lv3rmeulen.github.io/Deployify/targets/kubernetes/#hosts-and-paths-of-your-own).
- The Gateway API on the same targets, OpenShift with Routes off included: `kubernetes.gateway` attaches an HTTPRoute for each
  service to a Gateway you already have, instead of an Ingress. A route the Gateway refuses fails the service, with the
  Gateway's reason. See [Gateway API](https://lv3rmeulen.github.io/Deployify/targets/kubernetes/#gateway-api).
- CPU, memory and any other pod setting of a single service on Kubernetes, Helm, OpenShift, OVHcloud, Argo CD and Flux
  ([#37](https://github.com/lv3rmeulen/Deployify/issues/37)). In the AppHost,
  `WithDeployifyKubernetes(k8s => { k8s.MemoryLimit = "2Gi"; k8s.Pod["nodeSelector"] = …; })` (Deployify.Hosting) lays
  settings over the generated Deployment: node selectors, tolerations, affinity, init containers, sidecars, pod labels
  and annotations, security contexts, GPUs. `kubernetes.services.{service}` in deployify-state.json sets the same per
  environment and wins. An empty CPU or memory limit, for one service or in `kubernetes.cpuLimit` for all, now leaves
  it out. Until now all services had one size. See
  [settings per service](https://lv3rmeulen.github.io/Deployify/targets/kubernetes/#settings-per-service).
- Autoscaling on Kubernetes, Helm, OpenShift, OVHcloud, Argo CD and Flux ([#40](https://github.com/lv3rmeulen/Deployify/issues/40)).
  `k8s.Autoscaling = new() { MinReplicas = 2, MaxReplicas = 10, CpuUtilization = 70 }` in `WithDeployifyKubernetes`, or
  `autoscaling` in `kubernetes.services.{service}`, generates a HorizontalPodAutoscaler that goes by CPU, memory or both.
  The Deployment then has no replica count, so an apply keeps the pods the autoscaler chose and plan, diff and drift checks
  don't report them. Rollouts, rollbacks, Argo Rollouts and Flagger work with the live number. Until now every service ran a
  fixed number of pods, and each apply put it back. See
  [autoscaling](https://lv3rmeulen.github.io/Deployify/targets/kubernetes/#autoscaling).
- CPU, memory, replicas and any other property of a single Azure Container App. In the AppHost,
  `WithDeployifyContainerApp(app => { app.Cpu = 1; app.Ingress["stickySessions"] = …; })` (Deployify.Hosting)
  lays settings over the generated app: health probes, custom domains, scale rules, sidecars, workload
  profiles. They travel in the manifest, so Deployify's own CLI applies them as well as `aspire deploy`.
  `aca.services.{service}` in deployify-state.json sets the same per environment and wins. Until now all apps
  had one size.
- `routes.canaryWeights` (OpenShift, off by default) gives a canary exactly each step's weight of the
  traffic through the service's Route, rather than a share that follows its number of pods (one canary
  pod next to four got 20% for a 10% step). The canary gets a `<service>-canary` Service, and the
  Route splits its requests between the two with `alternateBackends`; the Route goes back to the
  service's own Service before the canary is deleted, at the end of the rollout or on a rollback.
  The canary's pods are then out of the service's Service, so requests from inside the cluster
  reach only the running version until promotion. A `reencrypt` Route keeps the pod-count split.
- `kubernetes.namespace` deploys every service into one existing namespace, such as the OpenShift
  project a team is given, instead of a namespace per service. Deployify then never creates,
  labels, lists or deletes a namespace, so the account only needs rights inside that one (OpenShift's
  `admin` role on the project), not cluster-wide rights to namespaces. The first `apply` claims the
  namespace for its environment with a ConfigMap (`deployify-environment`); another environment's
  `apply` there is refused, and its `plan` and `destroy` see nothing there as their own. Every
  generated object carries a `deployify/environment` label and the service's `app` label, so prune,
  removing a service and `destroy` touch only that service's objects, and a Deployment, Service or
  Helm release of the same name that isn't the environment's stops `apply` rather than being taken
  over. Generated parameter values are kept in the same namespace, and `destroy` gives the namespace
  up once nothing of the environment is left in it. Works on the Kubernetes, OpenShift, Helm, Argo CD
  and Flux targets. On Argo CD and Flux, each service keeps an Application or Kustomization named
  `{namespacePrefix}-{service}`.

- OpenShift Routes can be set per service: `routes.services.{service}` takes `termination` and
  `insecureEdgeTerminationPolicy`, over the environment's `routes` settings. One environment can
  then re-encrypt to its projects, pass TLS through to a container that terminates it itself, and
  keep `edge` for a service with no `https` endpoint. `explain` shows each service's termination,
  and Deployify warns about a listed service that gets no Route. A `passthrough` Route with
  `insecureEdgeTerminationPolicy: Allow`, which OpenShift refuses, now stops `plan` instead.
- `helm.chartVersionFromContent` adds a hash of each chart's files to its version as build metadata
  (`0.1.0+3f2a9c1d04be`), so a chart's version changes exactly when the chart does. Off by default;
  the Secret isn't part of the hash.
- Nomad and Nomad + Consul take a `jobPrefix`, which goes before the name of every job (`pr-42` runs
  `api` as `pr-42-api`), and `env set --nomad-job-prefix` changes it.
- HTTPS for Ingresses on the Kubernetes targets: `ingressTls.clusterIssuer` has cert-manager get each
  host a certificate, and `ingressTls.secretName` uses a certificate Secret you provide.
  `ingressAnnotations` adds annotations to every Ingress, for what the ingress controller reads there.
- The Kubernetes targets take volume settings: `defaultVolumeSize` (1Gi by default),
  `storageClassName`, and `volumes`, keyed by the volume's name in the AppHost, for one volume's
  `size` and `storageClassName`.
- `env set --kubernetes-namespace-prefix` changes the namespace prefix of an environment on a
  Kubernetes target, including one that extends another.
- Nomad and Nomad + Consul take per-service CPU and memory in a `services` setting, keyed by the
  service's name in the AppHost: `cpu` and `memory` replace `defaultCpu` and `defaultMemory` for that
  service, and `memoryMax` sets Nomad's `memory_max`. A service's `dapr` block does the same for its
  Dapr sidecar, and `defaultDaprCpu` and `defaultDaprMemory` replace the sidecars' fixed 50 MHz and
  64 MB. A name the AppHost doesn't have is a warning.
- Nomad and Nomad + Consul take the timings of the jobs' update block in an `update` setting:
  `minHealthyTime` (default `30s`), `healthyDeadline` (`10m`) and `progressDeadline` (`15m`, `0` for
  none), as Go durations, such as `"update": { "healthyDeadline": "20m", "progressDeadline": "30m" }`.
  They used to be fixed, so a service that starts slowly could never deploy. Deployify turns down
  timings Nomad would, naming the setting.
- `deployify dashboard` works on Nomad + Consul: it shows the jobs and their allocations, read from
  the Nomad in the `nomad` block, as on the Nomad target.
- Nomad and Nomad + Consul reach clusters that use TLS, mTLS and several regions. The Nomad target
  takes `region`, `caCert`, `caPath`, `clientCert`, `clientKey`, `tlsServerName` and
  `tlsSkipVerify` (on Nomad + Consul, the same names in its `nomad` and `consul` blocks). Each
  setting that isn't in the state file comes from the variable the `nomad` or `consul` CLI reads (`NOMAD_ADDR`, `NOMAD_REGION`, `NOMAD_CACERT`, `NOMAD_CLIENT_CERT`,
  `CONSUL_HTTP_ADDR`, `CONSUL_CACERT` and so on), so a shell set up for the CLIs works as it is.
  With a region, every request goes to that region and jobs that name none are registered in it.
  Paths are relative to the folder of `deployify-state.json`.
- The control plane's `ControlPlane:Viewers` lists who may open it (`user:<id>`, `role:<name>` or
  `*`), besides the deployers and approvers of its environments. Anyone else who signs in gets a
  page that says they have no access, with a button to sign out. Without `Viewers`, everyone who
  can sign in may still open it, as before.
- `--expect-fingerprint` on `apply`, `promote` and `rollback`: the run refuses to start, before
  changing anything, unless what it would do matches the `fingerprint` that `plan --output json`,
  `promote --dry-run --output json` or `rollback --dry-run --output json` reported. The control
  plane passes the fingerprints of a request's preview to its run, so an approved request does
  what its approvers saw: a change to the AppHost, the environment's settings, Deployify or its
  plugins, a newly published source image, or a newer rollout since the preview stops the run.
- Environments can expire: `ttl` (such as `"ttl": "3d"`) gives an environment a time to live after
  its last deploy, and environments that extend it inherit it. An environment that
  `deployify-state.json` lists only expires by a `ttl` it sets itself, so a `ttl` on a base
  shared with PR environments never expires a long-lived environment that extends it too.
  Every deploy, promotion and
  rollback records when it ran in the environment's state, and `deployify env expire` destroys the
  environments whose time is up (`--dry-run` lists them, `--volumes` takes their data too). It
  finds PR environments that only existed in a CI run through the state backend and rebuilds them
  from the environment they extended; a protected environment, or one whose `ttl` is now longer or
  `never`, is kept. The GitHub Action's new `preview-expire` mode runs it on a schedule, so a PR
  that went quiet, or whose cleanup never ran, doesn't keep its environment running. `env list`
  shows each environment's `ttl`, and `destroy` removes the record.
- Health-gated rollouts and `rollback` on Argo CD and Flux, and on the DigitalOcean, Render,
  Fly.io and Radius plugins: `apply`, `ci` and `aspire deploy` deploy one service at a time and
  wait for it to be healthy, and a failure puts back the services the rollout touched. Argo CD and
  Flux make a commit per service and watch the controller take it up; a rollback is a new commit
  restoring the service's folder, and puts back the service's Secret, which lives in the cluster
  rather than the repository, and restarts its pods when that changed it. With Argo CD's
  `autoSync` off, nothing syncs the commits, so apply deploys without a rollout and says why.
  DigitalOcean deploys one component per deployment on the spec
  that serves; Render uses its own rollback to the previous deploy; Fly.io puts each Machine back
  on its previous config; Radius deploys one container per `rad deploy` and puts a container back as
  `rad resource show` printed it. A deployment that DigitalOcean or Render keep from going live
  counts as reverted by the platform. `--no-health-gate` deploys everything at once as before.
- `aspire deploy` prunes: with `Prune` (`Deployify:Prune`) on, or the environment's `"Prune"`
  setting, a successful deploy removes the services that left the manifest, as
  `deployify apply --prune` does, and `ForcePrune` (`Deployify:ForcePrune`) lets a prune remove
  every service or more than half of them. A refused or unfinished prune fails the
  `deployify-deploy` step, and the deploy stands. Before, an environment with `"Prune": true` only
  got a warning from `aspire deploy`.
- Dockerfile builds with build secrets (`WithBuildSecret`) and with build arguments that come
  from parameters (`WithBuildArg("VERSION", version)`) are built by `publish`, `ci` and
  `aspire deploy`, instead of stopping the publish. Their parameters are resolved like a deploy's,
  and a missing value stops the publish before anything is built. A secret reaches `docker build`
  or `podman build` as `--secret id=NAME,env=…`, with its value in the build's environment and
  never on the command line; `file` secrets are passed by path. Docker builds with secrets turn
  BuildKit on. A build argument or secret that refers to an endpoint or connection string stops
  the publish, and a build argument that gets a secret parameter's value is warned about.
- Run-once jobs: a project or container that does one thing and exits, such as a database
  migration, runs on every `apply`, `ci` and `aspire deploy` after the services it uses are
  deployed and healthy, and before the other services. A failed job stops the apply (and a
  health-gated rollout rolls back what it deployed before it), showing the end of the job's
  output. `AddDeployify()` now writes the AppHost's `WaitFor` and `WaitForCompletion` calls into
  the manifest (a `deployify.v0` entry), so every resource another one waits for with
  `WaitForCompletion` is a job, for the CLI as for `aspire deploy`; `serviceOverrides.{name}.runOnce`
  makes a resource a job without Deployify.Hosting (or, set to `false`, a service), and
  `jobTimeoutSeconds` limits how long it runs (default 600). A job's image is built, pinned,
  signed and promoted like a service's. Kubernetes, Helm and OpenShift run a Job, Compose
  `compose run`, ECS a standalone task, Azure Container Apps a Container Apps job, Cloud Run a
  Cloud Run job, Nomad and Nomad + Consul a batch job, and the host and IIS targets the published
  app, once. `plan` lists the jobs in the order they run, also under `jobs` in `--output json`.
  Other targets stop a deploy with jobs before anything changes; a project that ran as a service
  before is removed the first time it runs as a job.
- The `Gcs` state backend keeps an environment's state, lock and release history in a Google
  Cloud Storage bucket (`"State": { "Backend": "Gcs", "Gcs": { "Bucket": "..." } }`), so teams
  on Google Cloud no longer need a bucket elsewhere. Writes and deletes are conditional on the
  object's generation. It signs in with `State.Gcs.AccessToken` (or `DEPLOYIFY_STATE_GCS_TOKEN`),
  or else with the gcloud CLI's account, getting a fresh gcloud token when GCS rejects one as
  expired; `Project` bills a Requester Pays bucket and `Endpoint`
  points at a private endpoint or an emulator. A write that GCS refuses because the object
  changes too often is sent again after a short wait. A literal access token in
  `deployify-state.json` is reported and moved to `env:DEPLOYIFY_STATE_GCS_TOKEN` like the other
  secret settings.
- The Fly.io target (`fly`, a plugin: `dotnet tool install -g Deployify.Target.Fly`) deploys an
  Aspire app to a Fly organization over the Machines API, without flyctl. Projects and containers
  become Fly apps running Machines: public on `<app>.fly.dev` with HTTPS and custom domains, or
  private at `<app>.flycast`, where apps reach each other through Fly Proxy. Machines can be spread
  over regions and sized per app, get a volume each, and can stop when idle. Postgres becomes
  Managed Postgres, with the databases the AppHost adds; secrets become app secrets. `apply` copies
  the images Deployify built into registry.fly.io by digest, runs an app's release command first,
  and replaces Machines `Rolling` (putting them back on failure), `Canary`, `BlueGreen` or
  `Immediate`, waiting for health checks. `plan` compares Machines, secrets, addresses, certificates
  and volumes; `generate` also writes a `fly.toml` per app. `logs`, `destroy` and `apply --prune`
  work; clusters are only deleted with `--volumes`. Deployify only touches apps it created for the
  environment (marked with a `DEPLOYIFY_OWNER` secret) or that are listed in `Adopt`.
- The Render target (`render`, a plugin: `dotnet tool install -g Deployify.Target.Render`) deploys
  an Aspire app into one environment of a Render project, which `apply` creates when it's missing.
  Projects and containers become image-backed web services, private services or background
  workers; a volume becomes a persistent disk, and web services can have health checks and custom
  domains. Postgres becomes Render Postgres and Redis becomes Render Key Value, and references to
  them resolve to their real internal connection details, kept as secrets. Services are created
  after the services they use, so references get Render's private hostnames. `plan` compares each
  service's settings and variables (secrets included, shown masked); `apply` only deploys what
  changed; `logs`, `destroy` and `apply --prune` work, and databases are only deleted with
  `--volumes`. Deployify only touches what is in its environment; a service or database of the same
  name elsewhere is taken over only when listed in `Adopt`.
- The Railway target (`railway`, a plugin: `dotnet tool install -g Deployify.Target.Railway`)
  deploys an Aspire app into one Railway environment. Projects and containers become services
  that run images, with a volume, public TCP proxies, a generated domain and custom domains where
  the AppHost and config ask for them. Postgres, MySQL, MongoDB and Redis become Railway databases,
  and `Buckets` adds S3-compatible buckets whose credentials go to the services that use them. It
  uses Railway's change-set API as an IaC partial (`deployify`), so Railway's preview checks every
  plan, compares secrets Deployify can't read, and rejects an apply when the environment changed
  since it was read. `apply` rolls out one service at a time with a health gate and rolls back with
  Railway's own rollback; `logs`, `destroy` and `apply --prune` work, and databases, buckets and
  volumes are only deleted with `--volumes`. Deployify only changes or deletes what its partial
  owns; existing services are taken over only when listed in `Adopt`, and `apply` refuses while
  changes are staged in Railway's dashboard. `CreateEnvironment` lets it create (and on
  `destroy --volumes` delete) an ephemeral Railway environment, for PR environments.
- The GitHub Action has PR environments: `mode: preview` adds `pr-<number>` extending
  `preview-base` and deploys the pull request there, commenting where it runs; `mode:
  preview-cleanup` destroys it with `--volumes` when the pull request closes.

- The Radius target (`radius`, a plugin: `dotnet tool install -g Deployify.Target.Radius`) deploys
  an Aspire app as one Radius application with the `rad` CLI. Projects and containers become
  `Applications.Core/containers`, secret values go in secret stores (passed to `rad deploy` from a
  private temporary file, never written to the Bicep), and external HTTP services are routed by a
  gateway. `plan` and `diff` compare the Bicep with each container's live state; `destroy`,
  `apply --prune` and `logs` work. Experimental: no recipes, rollouts or `dashboard` yet.
  
- The control plane (`src/Deployify.ControlPlane`) is a Blazor web app over Deployify's deployment
  state, with live updates over SignalR. Its overview shows every environment's version, last deploy,
  state lock, drift alerts, failed releases and open requests. People request a promotion or a
  rollback, and the control plane previews it with the CLI (`promote --dry-run`, `plan`, `status`).
  Once an environment's approvers agree (`RequiredApprovals`), it runs the CLI with its own
  credentials and streams the output to the page. Requests and approvals are stored in the target
  environment's state backend, at `{prefix}/{env}/control-plane/requests/`, so it needs no
  database. Release records link back to the request (`DEPLOYIFY_ACTOR`, `DEPLOYIFY_RUN_URL`), and
  the history page shows who approved each release. Approvers can release a lock that a run left
  behind. Sign-in is OpenID Connect; `Auth:Mode: Development` works in development only. Access is
  closed by default: an environment without rules under `Environments` is view-only, a request needs
  one approval unless `RequiredApprovals` is set to 0, only approvers may make requests unless
  `Deployers` names others (`*` for everyone), and users are named by their ID (`user:<id>`, from
  `Auth:UserIdClaimType`, default `sub`) or role (`role:<name>`), never by a user name. The app
  refuses to start with rules that name users by name or that no request could ever pass.

- Release records and the deployed baseline have the application's version (`version`), next to
  the image tag and commit. `DEPLOYIFY_APP_VERSION` names it in any run. Otherwise a run that builds
  its images takes the git tag of the commit being built (`GITHUB_REF_NAME` on a tag push,
  `CI_COMMIT_TAG`, a `refs/tags/` `BUILD_SOURCEBRANCH`, or `git describe --tags --exact-match` on a
  clean working tree), without a leading `v`. `promote`, and deploys of images built elsewhere,
  carry over the version of the tag's publish or promote record. `deployify history` has a Version
  column. `history --output json` and the `deployed` object of `drift --output json` have
  `version`. It is an added optional property, so the state formats stay at their versions.

- The OpenShift target (`OpenShift`) deploys to Red Hat OpenShift (OCP, OKD, ROSA, ARO) the way
  the Kubernetes target deploys to Kubernetes, with three differences. A service with an external
  HTTP endpoint gets a `Route` instead of an `Ingress`, with TLS at the router by default and a
  host OpenShift assigns unless `openshift.routes.baseDomain` is set. Pods get the restricted
  security context with no fixed user ID, so the default `restricted-v2` SCC admits them. And
  Deployify can log in with `openshift.server` and a token (`OPENSHIFT_SERVER`,
  `OPENSHIFT_TOKEN`), writing a kubeconfig of its own, instead of using the one `oc login` wrote.
  Before deploying Routes it checks that the cluster serves the Route API. Rollouts, canary and
  blue-green, `logs`, `dashboard` (which shows Route hosts), drift checks and `destroy` work as on
  Kubernetes. `deployify init` has `--openshift-server`, `--openshift-token` and
  `--openshift-route-domain`.

- The Kubernetes target has two settings, off by default, that the OpenShift target turns on:
  `kubernetes.routes` (Routes instead of Ingresses) and `kubernetes.restrictedPodSecurity`.

- The host and IIS targets can upload packages with SFTP, FTPS or a file share instead of over
  their own connection, with `host.files` and `iis.files`. Commands still go over SSH or PowerShell
  remoting; the package goes as one archive to `{root}/{service}/incoming` and is unpacked there.
  `Sftp` uses the OpenSSH client, `Ftps` and `Ftp` use `curl` (the password goes on its standard
  input), and `Share` copies to a UNC path or a mounted folder, with `{host}` standing for the
  machine being deployed to. Plain `Ftp` needs `allowInsecure` and warns on every deploy.
  `validate` checks the settings, and `ping` checks that the upload reaches its root.

- The host target (`Host`) deploys each project to plain machines as an operating-system service:
  a systemd unit on Linux, reached over SSH, or a Windows service on Windows, reached over
  PowerShell remoting, on one or more hosts or on this machine. Projects are published
  self-contained to a folder; every release gets its own folder on the hosts, and a deploy switches
  the service to it and restarts it, host by host, waiting for each host to be healthy before
  the next. Rollback, `logs` (the systemd journal or the event log), drift checks and `destroy`
  work as on the other targets. On Linux the services run as the deploy user, which needs
  passwordless sudo for `systemctl` and `journalctl`; on Windows, `publish` refuses a project
  without `Microsoft.Extensions.Hosting.WindowsServices`. Init flags: `--host-hosts`, `--host-os`,
  `--host-transport`, `--host-user` and `--host-root`.

- `deployify update --self` updates Deployify itself with `dotnet tool update`, for a global,
  `--tool-path` or local tool. It moves to the newest version without breaking changes (`--major`
  to cross a major version, `--prerelease` for pre-releases), `--check` only reports and exits `2`
  when there is a newer version, and `--source` (or `DEPLOYIFY_UPDATE_SOURCE`) reads another feed
  than nuget.org. Unlisted versions are never installed: unlisting is how a broken release is
  pulled, and the feed's registrations say which versions are listed (a feed without registrations,
  or a folder of packages, offers all its versions). On Windows a global or `--tool-path` Deployify is updated in the background once
  the command has exited, with its output in `%TEMP%\deployify-update.log`.
- `deployify plugin update` moves the plugins `deployify-plugins.lock.json` records from an index
  to their newest compatible version, with the same checks as `plugin install`, and locks them.
  Yanked versions and versions that speak another plugin protocol are skipped; `--check`,
  `--dry-run`, `--major` and `--prerelease` work as for `update --self`.
- `deployify update` updates the project's plugins like `plugin update` and warns when the
  AppHost's `Deployify.Hosting` package isn't on the same version as the CLI.
- Drift alerts: `deployify drift` checks whether environments still match what was last
  deployed to them and alerts when they don't. Every successful deploy (`apply`, `ci`,
  `aspire deploy`) now records what it deployed (`{prefix}/{env}/deployed.json`: the manifest,
  the environment's settings and the image digests), and the check regenerates the artifacts
  from that and asks the target for the differences, so changes made by hand are reported and
  undeployed changes in the AppHost or `deployify-state.json` are not. Services are reported
  missing, extra, changed or not checked; exit code `2` means something drifted, `1` that a check
  or alert failed. `--all` checks every environment, `--every 30m` keeps checking, `--no-notify`
  only reports, and `--output json` (schema version 1 gains a `drift` document) gives the result
  to scripts. A deploy that holds the lock is never reported as drift, and `destroy` clears the
  baseline.
- The `drift` section of an environment: alert channels (`Slack`, `Teams` Adaptive Cards, or a
  `Webhook` that receives the whole alert as JSON), with URLs and headers read from environment
  variables via `env:`; `remindAfterHours`, `notifyOnResolve`, `notifyOnError`; `ignore` for
  expected differences (`worker`, `worker:desired_count`, `*:desired_count`); and `enabled: false`
  to leave an environment out of `--all`. Alerts are sent when drift appears, changes or is
  resolved, not on every check: the last result is kept in `{prefix}/{env}/drift.json`, and an
  alert no channel accepted is tried again on the next check.
- GitHub Action: `mode: drift` (what `auto` picks on a `schedule`) runs `deployify drift` on every
  environment, writes the result to the job summary, opens an issue labeled `deployify-drift` per
  drifted environment, updates it when what drifted changes and closes it when the environment
  matches its deploy again. New inputs `notify`, `issue`, `fail-on-drift` and `drift-args`; new
  outputs `drift-json`, `drifted` and `drifted-environments`.
  See [drift alerts](https://lv3rmeulen.github.io/Deployify/guides/drift-alerts/).

- Canary and blue-green rollout strategies (`rollout` in an environment or a service override):
  the new version runs next to the old one, gets a growing share of the traffic step by step
  (canary) or all of it at once after a preview (blue-green), and any failure sends all traffic
  back. Deployify runs the steps on Kubernetes and OVHcloud (weighted by pods, no mesh needed),
  Helm (canary), Nomad and Nomad + Consul (Nomad canaries), Azure Container Apps and Cloud Run
  (exact revision traffic splits, with a preview address). On AWS ECS they map to ECS's own
  `CANARY`, `LINEAR` and `BLUE_GREEN` deployments; on Argo CD and Flux, Deployify commits an
  Argo Rollouts `Rollout` or a Flagger `Canary`; on Flux the health gate follows the Canary's
  analysis, which the Kustomization's health doesn't include, so a canary Flagger rolls back fails
  the rollout. `plan`, `apply`, `ci` and `aspire deploy` refuse
  a strategy the target can't run, before anything changes. `status --output json` adds
  `strategy`, `candidate`, `trafficPercent` and `previewUrl` to rollout services.
- Google Cloud Run target (`CloudRun`): each HTTP service becomes a Cloud Run service from a
  generated Knative spec, applied with `gcloud run services replace`, with health-gated rollouts,
  rollback by revision traffic, canary and blue-green, plan and diff, prune and destroy, and logs
  from Cloud Logging. Init flags `--cloudrun-project`, `--cloudrun-region` and
  `--cloudrun-service-account`.
- `GcpSecretManager` secret backend (Cloud Run): secret env vars live in Google Secret Manager,
  and each revision is pinned to the secret versions it was deployed with.

- GitHub Action (`uses: lv3rmeulen/Deployify@v1`): installs Deployify, posts the plan as a pull
  request comment (updated in place, with each service's diff), and deploys with `deployify ci`
  on a push to the default branch. The action's tag picks the Deployify version.
- Release history: every `publish`, `promote`, deploy (`apply`, `ci`, `aspire deploy`) and
  `rollback` adds a record to the environment's deployment state, with the images and digests,
  the image tag, the commit they were built from, who ran it, the CI run link, the rollout and,
  for a release that didn't succeed, why. Deploys are recorded whether they succeed, fail or are
  rolled back by their health gate. Records are written once, each under its own key
  (`{prefix}/{env}/releases/`), so concurrent CI jobs never conflict, and failing to write one is
  a warning, never a failed release. `State.History.Keep` (default 200) sets how many are kept
  per environment; `0` keeps them all and `-1` records nothing. A deploy or promote of images built elsewhere takes the commit from the tag
  (when it is a full commit SHA) or from that tag's publish record, never from the working tree.
  See [release history](https://lv3rmeulen.github.io/Deployify/concepts/state/#release-history).
- `deployify history`: lists the environment's releases, newest first, with `--limit` and
  `--output json` (schema version 1 gains a `history` document).
- `DEPLOYIFY_ACTOR` names who ran a release in a CI system Deployify doesn't recognize. The lock's
  run link now also comes from `BUILD_URL` (Jenkins).

- Layered environments: an environment in `deployify-state.json` can set `extends` to build on
  another and hold only what differs. Objects (`targetConfig`, `parameters`, `serviceOverrides`
  and the rest) merge key by key, anything else (lists included) replaces the base's value, and
  `null` removes it. Chains are allowed. Saving keeps the layers: an extending environment is
  written as what it set plus what the command changed, so later changes to the base still
  reach it. `abstract: true` marks an environment that only holds settings to extend; it can't be
  deployed or made active. `env add --extends <base>` (with `--target`, `--container-registry`,
  `--image-tag`, `--container-os` and `--container-arch` as overrides) and `env add --abstract`;
  `env list` shows each environment's base, and `env remove` refuses a base others extend.
  `--target` on `env add` is now required only without `--extends`.
  See [layered environments](https://lv3rmeulen.github.io/Deployify/reference/state-file/#layered-environments).

- `deployify logs <service>`: one command to read a deployed service's console output on every
  target. It finds the service's instances in the environment and reads them where the platform
  keeps them: `kubectl logs` of the service's pods (Kubernetes, Helm, Argo CD, Flux, OVHcloud),
  `docker logs` of its containers (Compose), Nomad's client filesystem API (Nomad, Nomad + Consul),
  CloudWatch Logs (ECS), the console log stream of each replica (Container Apps), App Platform's
  run logs (DigitalOcean plugin), and the ASP.NET Core Module's stdout files and event log
  entries (IIS). `--follow`, `--tail` (per instance, or `all`), `--since` (`10m`, `2h`, a time),
  `--timestamps`, `--no-prefix` and `--output json` (JSON Lines). stdout carries only the log lines;
  messages go to stderr. A service that isn't deployed is an error; one with no output isn't.
  See the [logs guide](https://lv3rmeulen.github.io/Deployify/guides/logs/) for what each target
  can and can't do (Nomad keeps no times, so no `--since`; Container Apps keeps 300 lines per replica).
- `IServiceLogSource` in `Deployify.Core`: the optional capability behind `deployify logs`.
- Plugin protocol 1.1: the `logs` capability with `logs/open`, `logs/next` and `logs/close`, so a
  plugin target can serve `deployify logs`. `Deployify.Plugin.Sdk` declares and serves it for a
  target that implements `IServiceLogSource`, and `Deployify.Plugin.Testing` checks that a read
  without following ends. Plugins that speak 1.0 keep working; they just don't offer logs.
- IIS: `iis.captureStdout` (off by default) has the ASP.NET Core Module write each app's console
  output to `{sitesRoot}\{site}\logs`, where `deployify logs` reads it, keeping the newest 20
  files per site on each deploy. Turning it on deploys each site again; leaving it off changes nothing.
- AWS Secrets Manager secret backend for the ECS target: `"secrets": { "backend": "SecretsManager" }`.
  Each service's secret env vars are one JSON secret, `<secretsPrefix>/<service>` (default
  `deployify/<cluster>/<service>`), and the task definition reads each key by ARN. `apply` writes a
  new version only when a value changed, creates the secret tagged as Deployify's (with
  `targetConfig.ecs.secretsKmsKeyId` if set), and registers the task definition pinned to the
  version it wrote, so rolling back a revision also rolls back its secrets. Generated parameter
  values live in the secret `<secretsPrefix>/_parameters`; values the `Ssm` backend generated are
  read from SSM until the first `apply` copies them across. `destroy` schedules the service's
  secret for deletion with a 7-day recovery window (not with `--keep-secrets`), and deploying the
  service again within that window restores it.
- Guide: [signing in to AWS and Azure from CI](https://lv3rmeulen.github.io/Deployify/guides/ci-cloud-sign-in/)
  with OIDC instead of stored access keys or client secrets, for GitHub Actions, GitLab CI and
  Azure Pipelines, with the IAM policy and Azure roles Deployify needs.
- Plugin index: `deployify plugin search` and `deployify plugin install <id>[@version]` find and
  install third-party target plugins from a signed index, published with the docs at
  `https://lv3rmeulen.github.io/Deployify/plugins/index.json` and built from
  `plugin-index/plugins/*.json`. The index is signed keyless by `plugin-index.yml` on main and
  expires after 30 days (it is re-signed weekly); each entry names the identity that signs that
  plugin's packages, and each package is pinned by SHA-256 and must carry a Sigstore bundle
  signed by that identity. Deployify checks all three with `cosign verify-blob` before
  anything of the plugin runs, installs it into `~/.deployify/plugins/<id>/` (or the project's
  with `--local`), and locks it with its `source`. `deployify plugin install` without arguments
  installs every plugin the lock file records from an index, refusing files that don't match the
  lock. The lock also pins the signer (`signerFingerprint`): when the index later names another
  signer for a plugin, `plugin install`, `plugin update` and `update` refuse it before anything
  of it runs, unless `--accept-new-signer` is passed after checking with the publisher. Another index can be used with `--index` and `--index-identity`/`--index-key` (or
  `DEPLOYIFY_PLUGIN_INDEX*`); unsigned indexes are never read. `tools/Deployify.PluginIndex`
  builds an index, verifying every package. Releases attach a signed package for each target
  plugin kept in this repository (`deployify-target-<name>-<version>-any.zip`: DigitalOcean,
  Fly.io, Radius, Railway and Render) for the index.
- Image signing: with `signing.enabled` in the environment, `publish`, `ci` and `aspire deploy`
  sign every image they push with `cosign sign`, by digest, keyless through Sigstore or with
  `signing.key`. SBOM attestations use `signing.key` unless `sbom.key` is set.
  `--require-signature` on `apply`, `ci` and `promote`, and `RequireSignature` in `AddDeployify()`
  (`Deployify:RequireSignature`) for `aspire deploy`, stop unless every built image is pinned
  by digest and has a signature the environment trusts. `rollback --require-signature` checks the
  images it would bring back, as the release history records the deploy before the rollout it
  undoes, and refuses when the history can't tell which images those are. `rollback --dry-run`
  says which rollout it would undo and what it would restore, changing nothing and taking no lock,
  and `rollback --output json` reports it (see the JSON output reference). The control plane
  previews rollback requests with `rollback --dry-run` instead of `status`, passing
  `--require-signature` for environments with `RequireSignature`, so a rollback that would bring
  back unsigned images is refused when it is requested, before anyone approves it. A signature trusted by the environment is
  one made with `signing.publicKey` (or a
  KMS `signing.key`), or a keyless one from `signing.identity` and `signing.issuer` (or their
  `Regexp` forms). `promote` copies signatures along with images it moves to another registry,
  and with `--require-signature` verifies each image in the source registry before copying and
  in the target registry before recording. `promote --output json` reports `signaturesCopied`
  and `signatureVerified` per image.
- SBOMs at publish: with `sbom.enabled` in the environment, `publish`, `ci` and `aspire deploy`
  generate an SBOM (SPDX or CycloneDX JSON) for every image they build with syft, scanned from
  the registry by the pushed digest, write it to `{outputPath}/sbom/`, and attach it to the image
  as a signed attestation with `cosign attest`, keyless through Sigstore or with `sbom.key`.
  `promote` copies those attestations along with images it moves to another registry: both
  OCI-referrer bundles (cosign 3) and `.att` tags, skipping ones the target has, then checks
  they all arrived. `promote --output json` reports `attestationsCopied` per image.
- `--output json` (`-o json`) on `plan`, `diff`, `status`, `explain` and `promote`: stdout gets
  one JSON document (schema version 1, published as `schemas/deployify-output-v1.json` and
  described under [JSON output](https://lv3rmeulen.github.io/Deployify/reference/json-output/)),
  and the human-readable output and logs go to stderr. The document is written on failure too,
  with the error. The schema is covered by the stability policy.
- `diff` prints what changed below its table: the old and new value, or for Kubernetes and
  Helm the `kubectl diff` / `helm diff` output. Secret values resolved during the run are
  masked as `****`, there and in `--output json`. `diff --summary` prints only the table.
- Deployment targets: Nomad, Kubernetes, Helm, GitOps through Argo CD or Flux, OVHcloud Managed
  Kubernetes, Docker Compose, AWS ECS, Azure Container Apps, Nomad + Consul Connect, and IIS on
  Windows Server.
- Health-gated rollouts with automatic rollback, and the `rollback` command.
- `destroy` and `apply --prune`, working from the environment's inventory.
- Secret backends for parameters (Vault, Azure Key Vault, AWS SSM).
- Running Deployify from `aspire deploy` with `builder.AddDeployify()`. It tags published images
  with the commit SHA when the tag is `latest`, as `ci` does (`AllowMutableTag` keeps `latest`),
  and `RequireDigest` stops a run that would deploy an image by tag, like `--require-digest`.
- Out-of-process target plugins: plugin protocol 1.0, `Deployify.Plugin.Sdk`,
  `Deployify.Plugin.Testing`, and `deployify plugin list` / `plugin lock`. A plugin target only
  starts when `deployify-plugins.lock.json` has the SHA-256 of its files for the platform; use
  `--allow-unverified` (`AllowUnverifiedPlugins` for `aspire deploy`) to start one anyway, with a
  warning each time. `dotnet tool` installs are hashed by the tool behind the launcher, and
  self-contained plugins get a hash per platform.
- DigitalOcean App Platform target, shipped as the `Deployify.Target.DigitalOcean` plugin (target
  ID `digitalocean`). It deploys the app as one App Platform app, maps Postgres and Redis
  containers to Managed Databases (dev databases or clusters it can create), and prices the
  plan with App Platform's propose endpoint.
- `promote`: deploy the images another environment already published, by digest, copying them
  between registries when needed.
- `dashboard`: serve an environment's deployed resources to the Aspire dashboard.
- A manifest check that reports Aspire resources Deployify can't deploy, with
  `ignoreResources` and `--strict`.
- The documentation site and runnable samples.
- `CHANGELOG.md`, `SECURITY.md`, `CONTRIBUTING.md` and the stability policy.

### Changed

- Docker Compose: an environment with `containerRuntime` set to `Podman` is deployed with `podman compose`
  ([#56](https://github.com/lv3rmeulen/Deployify/issues/56)). Before, its images were built with Podman and then deployed with Docker. It
  needs Podman 5.4.0 or later and Docker Compose. **An environment with that setting that runs on Docker today moves to Podman on the next
  apply**: destroy it first, or set `containerRuntime` to `Docker`. See
  [Podman](https://lv3rmeulen.github.io/Deployify/targets/compose/#podman).
- Azure Container Apps: publishing images without a `containerRegistry` stops with an error that says what to set. Before,
  the images stayed on the machine that built them, and Azure failed to pull them.
- `init` and the docs say which target to pick when Consul is there only for service discovery: `Nomad`
  with `serviceProvider: consul`. `NomadConsul`, whose name suggested it, deploys a full Consul Connect
  service mesh. The target IDs and settings stay the same.
- The Helm target needs the helm-diff plugin, 3.3.0 or later, as it needs helm and kubectl. Without
  it no installed service could be compared, so plan listed every one under *Could not be checked*,
  drift checks never reported anything, and prune always refused, saying only that plan couldn't
  check them. Now ping, plan, diff and apply (with or without the health gate) stop at the start,
  before anything changes, with the command that installs the plugin, or updates an older one.
  Rollback, destroy and prune's removals don't need it, so a failed deploy can always be undone.
  Install the plugin where Deployify runs: `helm plugin install https://github.com/databus23/helm-diff`.
- Nomad, Nomad + Consul and Kubernetes (with Argo CD and Flux, which use its manifests) turn down a
  `healthCheckType` other than `tcp`, `http` or `none` (in any case) with an error, where they used to
  give such a service a TCP probe or check without a word, so a typo such as `htpp` quietly lost the
  HTTP one.
- Nomad + Consul's `upstreamBasePort` defaults to 15000 instead of 20000, and upstreams skip the
  ports the service and its Dapr sidecar listen on. 20000 is the start of Nomad's dynamic port
  range, from which each Connect sidecar takes the port it listens on inside the same network
  namespace, so an upstream could clash with it and fail to start at random. Deployify warns when
  an upstream port is in that range. `init` wrote `upstreamBasePort: 20000` into the state file, so
  existing environments keep it, with the warning, until you change it; every service with an
  upstream then rolls out once, because the addresses in its environment change.
- Nomad + Consul's connection settings are now two blocks, `nomad` and `consul`, that use the
  Nomad target's names: `"nomad": { "address", "token", "namespace", "region", "caCert", … }` and
  `"consul": { "address", "token", "datacenter", "namespace", "caCert", … }`, where they used to
  be flat keys with a prefix (`nomadAddress`, `consulToken`, …). `init` and `env add` write the
  blocks. The flat keys are still read, with a warning that names the block setting replacing
  each; a block's own setting wins.
- `deployify init` and `env add` only write a Nomad or Consul address you give them. Without
  one, Deployify uses `NOMAD_ADDR` (or `CONSUL_HTTP_ADDR`) at run time, else localhost, as it
  always did when the address was missing. Files written by earlier versions set
  `http://localhost:4646` explicitly, which wins over `NOMAD_ADDR`; remove it to use the variable.
- `rollback` refuses, before restoring anything, where a health-gated rollout can't run: the
  target's CLI or API token is missing, the remote can't be reached, or on Argo CD and Flux the
  commits aren't pushed or Argo CD's `autoSync` is off. It used to restore the first service and
  then fail or wait out its health timeout. `rollback --dry-run` says so too, so the control plane
  never offers a rollback that can't run.
- With `AddDeployify()` in the AppHost, a resource another one waits for with `WaitForCompletion`
  is no longer deployed as a long-running service (which restarted it each time it exited): it
  runs once per apply as a [run-once job](https://lv3rmeulen.github.io/Deployify/guides/jobs/). On
  a target that can't run jobs (plugin targets, Argo CD and Flux) the deploy now stops with an
  error naming the job; set `serviceOverrides.{name}.runOnce` to `false` to keep deploying it as a
  service.
- `Deployify.Hosting` is built on Aspire 17.0.2 (was 13.6.5), so an AppHost that uses it must be on
  Aspire 17.0.2 too. Deployify deploys projects added with Aspire 17's `AddDotnetProject` as it
  does those added with the now obsolete `AddProject`. The resource server speaks the Aspire
  17.0.2 dashboard contract, and the samples use `AddDotnetProject` on the plain .NET SDK
  instead of the obsolete `Aspire.AppHost.Sdk`. Microsoft.Extensions and ASP.NET Core packages
  move to 10.0.15 with it.
- `deployify-state.json` format version 2, written only when an environment extends another.
  Earlier releases refuse such a file instead of deploying an environment without its base's
  settings; a file without layers is still written as version 1.
- `Deployify.Plugin.Sdk`: a plugin that doesn't pass a version to `Named` reports its package
  version (the informational version without `+build` metadata) instead of its assembly
  version, which MinVer keeps at `Major.0.0`. Relock a plugin built with this SDK:
  `deployify plugin lock`.
- `deployify-state.json`, `inventory.json`, `images.json` and `parameters.json` record a format
  version (1). Files from the alphas are read and upgraded the next time they're saved. A file
  from a newer Deployify is refused instead of being overwritten.

- Nomad and Nomad + Consul jobs are written as JSON (`<service>.nomad.json`, the body Nomad's
  job API takes) instead of HCL (`<service>.job.hcl`), and sent to Nomad without its HCL parser.
  `plan` removes a service's old `.job.hcl` file. To run a job by hand, use
  `nomad job run -json <service>.nomad.json`.
- Kubernetes manifests and Compose files are written from typed models. The objects are
  unchanged; a few values are quoted differently.

### Deprecated

- `compose.outputPath`, which was never used: the compose files go to the environment's `outputPath`. A value other than
  the default logs a warning ([#22](https://github.com/lv3rmeulen/Deployify/issues/22)).
- Docker Compose v1 (the standalone, Python `docker-compose`, end of life since 2023) on the Compose target. It still runs,
  with a warning, and support for it goes away in a later release: it has no `up --dry-run` and no `!override`, so plan
  can't tell what changes and a rollback fails. Install the Docker Compose plugin, 2.24.4 or later
  ([#20](https://github.com/lv3rmeulen/Deployify/issues/20)). A standalone Compose v2 binary is fine.
- `compose.generateMergedFile`. It is ignored now: apply, health-gated rollouts and run-once jobs all need the merged
  `compose.yml`, so it is always written, and setting the option to `false` logs a warning. It goes away in a later release.

### Fixed

- Host: a project no longer gets the variables that point at another project's https endpoint, such as `services__api__https__0`
  and `API_HTTPS` ([#89](https://github.com/lv3rmeulen/Deployify/issues/89)). The host target leaves https endpoints out, so nothing
  listened there, and a client calling `https+http://api`, as Aspire's templates do, picked the https address and failed.
<<<<<<< HEAD
- IIS: `apply` and rollback stop before changing anything when another site on the server has one of a site's bindings
  ([#92](https://github.com/lv3rmeulen/Deployify/issues/92)). Every environment takes ports from `basePort` 8080, so two environments
  on one server got the same bindings; IIS saved them and then couldn't start the second site. Environments that share a server
  each need their own `basePort`.
- IIS: a new site that fails to start (its port in use, for example) can be deployed again, destroyed and rolled back
  ([#90](https://github.com/lv3rmeulen/Deployify/issues/90)). Its `deployify.json` marker was only written after a successful start,
  so every later `apply`, `destroy` and rollback refused the site as not deployed by Deployify.
- Google Cloud Run: two env vars that would share a Secret Manager secret stop `plan`, and `validate` reports them
  ([#147](https://github.com/lv3rmeulen/Deployify/issues/147)). Secret names turn characters they can't hold into `-`, so service
  `a-b`'s `C` and service `a`'s `b-C` were both `{prefix}-a-b-C`, and each deploy overwrote the other's value.
- Google Cloud Run: `init` and `env add` give a Cloud Run environment the `GcpSecretManager` secrets backend
  ([#145](https://github.com/lv3rmeulen/Deployify/issues/145)). They left it at `Inline`, which Cloud Run can't use, so the first secret
  parameter stopped `plan`. An environment that `env add --extends` switches to Cloud Run gets it too, unless it has another backend.
- Google Cloud Run: a project number that couldn't be looked up is tried again next time
  ([#143](https://github.com/lv3rmeulen/Deployify/issues/143)). Before, a long-running process such as the control plane kept the
  failure, and every later plan or apply in that project stopped until it restarted.
- Google Cloud Run: a run-once job canceled with Ctrl+C, a canceled CI job or a lost state lock cancels its execution
  ([#138](https://github.com/lv3rmeulen/Deployify/issues/138)). Before, the migration went on running with nobody watching it.
- Google Cloud Run: `deployify logs --follow` no longer drops lines that Cloud Logging takes in late, or that share a time with the
  last line shown ([#140](https://github.com/lv3rmeulen/Deployify/issues/140)). Each look now starts a little before the newest line
  shown, and lines already shown are left out by their `insertId`.
- Google Cloud Run: `validate` and `ci` catch settings Cloud Run turns down, which failed only at apply
  ([#142](https://github.com/lv3rmeulen/Deployify/issues/142)): a service name that doesn't start with a letter or ends with `-`, a CPU
  limit under one CPU without `concurrency: 1`, an unknown `internalIngress` or `vpcEgress`, and a minimum number of instances above
  the maximum, or a maximum of 0.
- Google Cloud Run: after a rollback, `plan`, `diff` and drift checks show the service as changed
  ([#136](https://github.com/lv3rmeulen/Deployify/issues/136)). A rollback only moves the traffic, so the spec label still matched,
  and the environment looked up to date while it ran the old revision. Settings changed in the console or with `gcloud` now show
  up too, as drift.
- Google Cloud Run: a canary or blue-green rollout resumed by another process (the control plane after a restart, for example)
  moves the traffic at each step ([#135](https://github.com/lv3rmeulen/Deployify/issues/135)). The revision the candidate shares
  the traffic with was only kept in memory, so each step reported its share without changing the split, and the candidate went
  from 0% to 100% at the promotion. It now comes from the live split when it isn't known, and a step that can't tell fails.
- Google Cloud Run: `destroy` and `prune` work in environments whose names have capitals or characters a label can't hold, such as
  `Production` or `prod.eu` ([#133](https://github.com/lv3rmeulen/Deployify/issues/133)). The label holds `production`, which was
  compared with `Production`, so every service looked like another environment's and nothing was deleted.
- Google Cloud Run: secrets kept in another project (`secrets.gcpSecretManager.projectId`) work
  ([#131](https://github.com/lv3rmeulen/Deployify/issues/131)). The spec named them by their bare name, which Cloud Run looks up in the
  service's own project, so the deploy failed. A revision now reads them through an alias that its `run.googleapis.com/secrets`
  annotation maps to the secret's full name, with the project's number looked up or taken from the new
  `secrets.gcpSecretManager.projectNumber`. Run-once jobs do the same. See
  [secrets](https://lv3rmeulen.github.io/Deployify/targets/cloud-run/#secrets).
- Google Cloud Run: `allowUnauthenticated: false` takes the Cloud Run Invoker role from `allUsers` again, so services that were open
  close ([#130](https://github.com/lv3rmeulen/Deployify/issues/130)). Before, the role was only ever granted. A grant or removal
  that fails now fails the service's deploy instead of logging a warning, since the service would turn every call away, or stay open.
- Google Cloud Run: `validate` and `ci` stop when a service calls one with internal ingress and has no way to reach it, and `plan` and
  `generate` warn ([#128](https://github.com/lv3rmeulen/Deployify/issues/128)). With the default settings (`internalIngress: internal`
  and no VPC egress), the usual front end calling an API was deployed, and every call was turned away. See
  [Google Cloud Run](https://lv3rmeulen.github.io/Deployify/targets/cloud-run/).
- Google Cloud Run: `apply` no longer writes a new version of every secret, and so a new revision of every service, each time it
  runs ([#126](https://github.com/lv3rmeulen/Deployify/issues/126)). The value read back for the comparison had a line break added,
  so it never matched. Values are now read exactly as stored, line breaks included, and the version comes with the value, which
  saves a call per secret.
- Google Cloud Run: a PR environment no longer deploys over its base, and destroying it no longer deletes the base's services
  ([#125](https://github.com/lv3rmeulen/Deployify/issues/125)). Services and jobs are named `{servicePrefix}-{service}` with the new
  `cloudrun.servicePrefix`, which an environment added with `env add --extends` gets for itself, and `env set --cloudrun-service-prefix`
  changes. `apply` stops before changing anything when a service of the same name belongs to another environment or isn't
  Deployify's. Services get a `deployify-service` label, so the first `plan` with this version shows each one as changed. See
  [sharing a project](https://lv3rmeulen.github.io/Deployify/targets/cloud-run/#sharing-a-project).
- Docker Compose: a rollback restores a service's arguments, mounts, ports, files, health check and labels too
  ([#77](https://github.com/lv3rmeulen/Deployify/issues/77)). Before, only its image and environment came back, and the rest came from
  the new version, so a rollback failed when that was what broke the service. Each deploy now saves the service for this, so it works
  from the second deploy with this version. See [rollouts](https://lv3rmeulen.github.io/Deployify/guides/rollouts/).
- Docker Compose: files from `WithContainerFiles` reach the container, as Compose `configs`
  ([#55](https://github.com/lv3rmeulen/Deployify/issues/55)). Before, they were left out without a warning. Secret parameters in them
  are references, filled from an `.env` file. It needs `AddDeployify()`. Other targets now warn that they leave these files out. See
  [files](https://lv3rmeulen.github.io/Deployify/targets/compose/#container-files).
- Docker Compose: a service starts after the ones it waits for with `WaitFor`, also when it doesn't refer to them
  ([#55](https://github.com/lv3rmeulen/Deployify/issues/55)). It needs `AddDeployify()`.
- Docker Compose: an app in which two services refer to each other can be deployed
  ([#73](https://github.com/lv3rmeulen/Deployify/issues/73)). Before, both got a `depends_on` for the other, and Compose stopped with
  "dependency cycle detected".
- Docker Compose and the Kubernetes targets: an environment value or file of several lines keeps the spaces at the end of a line and
  Windows line endings. Before, they got lost in the YAML.
- OVHcloud: two environments on one cluster with different `ovhcloud.kubeconfigPath` values, run in one process (`drift`
  across environments, `env expire`), each get the kubeconfig they ask for ([#82](https://github.com/lv3rmeulen/Deployify/issues/82)).
  Before, the second was handed a file that wasn't written in that run: missing, or left over from an earlier one.
- Azure Container Apps: a job from Aspire's own `PublishAsScheduledAzureContainerAppJob` was deployed as a service, which started
  over each time it ended ([#42](https://github.com/lv3rmeulen/Deployify/issues/42)). It is now a scheduled job with that schedule. **One that is
  started by hand (`PublishAsAzureContainerAppJob`) stops plan and apply** until the environment says when it runs, unless a
  service waits for it. The first deploy removes the service it ran as.
- Aspire Dashboard: with `deployDashboard`, your services now send their telemetry to it
  ([#53](https://github.com/lv3rmeulen/Deployify/issues/53)) on Docker Compose, the Kubernetes targets, Nomad + Consul and Azure
  Container Apps. Before, nothing told them where it was, and it stayed empty. Projects get the variables, and with
  `AddDeployify()` so does any resource with `WithOtlpExporter()`. **The next apply changes the environment of those services, so
  they restart.** A service with its own `OTEL_EXPORTER_OTLP_ENDPOINT` keeps it. See
  [telemetry](https://lv3rmeulen.github.io/Deployify/guides/dashboard/#telemetry-from-your-services).
- Aspire Dashboard: on Azure Container Apps it always runs one replica ([#57](https://github.com/lv3rmeulen/Deployify/issues/57)).
  Before, it followed `minReplicas` and could scale to zero, which lost the telemetry it had, and more than one replica each
  got a part of it. `aca.services` still changes it.
- Aspire Dashboard: `dashboard.port` and `dashboard.otlpPort` work with other values than the defaults
  ([#53](https://github.com/lv3rmeulen/Deployify/issues/53)). Before, the dashboard kept listening on 18888 and 18889.
- Azure Container Apps: settings from Aspire's own `PublishAsAzureContainerApp`, such as CPU, replicas, scale rules and sticky
  sessions, reach the app ([#43](https://github.com/lv3rmeulen/Deployify/issues/43)). Before, they were ignored without a
  warning. Deployify names the ones it can't take over, such as custom domains. **An AppHost that already uses it gets those
  settings on its next apply.** `WithDeployifyContainerApp` and `aca.services` go before them. It works without `AddDeployify()`. See
  [settings per service](https://lv3rmeulen.github.io/Deployify/targets/azure-container-apps/#settings-from-aspires-own-callback).
- `WithReplicas` in the AppHost counts on every target ([#36](https://github.com/lv3rmeulen/Deployify/issues/36)). Before, it was
  ignored without a warning, and each service got the target's default. **An AppHost that already calls `WithReplicas` runs
  that many on its next apply**; set `count` under `serviceOverrides` to keep an environment at fewer. On Azure Container Apps and
  Cloud Run it is the least that runs, so such a service no longer scales to zero. Where a service can't run more than one
  (a published port or Dapr sidecar on Compose, a writable volume on Kubernetes, the host target and IIS), Deployify warns
  and runs one. It needs `AddDeployify()`. See [replicas](https://lv3rmeulen.github.io/Deployify/reference/state-file/#replicas).
- Azure Container Apps: services call a public service at its full address, `https://<app>.<domain>`, as with Aspire
  ([#44](https://github.com/lv3rmeulen/Deployify/issues/44)). Before, they got `http://<app>`, while a public app only takes HTTPS: a
  redirect would lead to `https://<app>`, which its certificate isn't for. **The next apply changes the environment of services that
  call a public one, so they restart.** Plan and generate leave the address open until the Container Apps environment exists.
- Azure Container Apps: the replicas of a .NET project share their data protection keys, as with Aspire
  ([#71](https://github.com/lv3rmeulen/Deployify/issues/71)). Before, each replica and each new revision had its own, so sign-in
  cookies, antiforgery tokens and Blazor Server connections of one failed on another. An app that stores its keys itself isn't
  affected. **The next apply updates every project and restarts it once**, after which users may have to sign in again. See
  [data protection](https://lv3rmeulen.github.io/Deployify/targets/azure-container-apps/#data-protection).
- Docker Compose: a container's arguments (`WithArgs`) and entrypoint (`WithEntrypoint`) from the AppHost are its
  `command` and `entrypoint` ([#23](https://github.com/lv3rmeulen/Deployify/issues/23)). Before, they were dropped, and the
  container started with the image's defaults. An argument with a secret parameter is a `${...}` reference, filled from
  the `.env` file next to the compose file.
- Azure Container Apps: an AppHost that spreads its services over several Container Apps environments (`WithComputeEnvironment`)
  **stops plan and apply** ([#58](https://github.com/lv3rmeulen/Deployify/issues/58)). Before, they all went into the one environment
  Deployify uses, without a warning, where services meant to be kept apart can reach each other. To accept that, list the
  AppHost's other environments in `ignoreResources`.
- Docker Compose: a Compose too old for what Deployify needs now says so, once per run and in `deployify ping`
  ([#20](https://github.com/lv3rmeulen/Deployify/issues/20)): before 2.18, plan can't tell what changes; before 2.24.4, a
  rollback that restores a service's environment fails. Before, those failed with errors that didn't point at the cause.
- Docker Compose: a `compose.projectName` Compose refuses (capitals, dots, spaces) stops the run before Compose runs, with
  a valid name to use instead ([#18](https://github.com/lv3rmeulen/Deployify/issues/18)). `deployify init` suggests a valid
  name made from the environment's (`Staging` becomes `staging`), and fixes up one typed with other characters.
- OVHcloud: a cluster that OVHcloud is updating (`UPDATING`, `REDEPLOYING`) no longer holds up a deploy
  ([#79](https://github.com/lv3rmeulen/Deployify/issues/79)). Deployify goes ahead as soon as its API server answers, with a
  warning, where it waited up to `readyTimeoutSeconds` before. A cluster that can't be reached is reported once per run: later
  steps give the same reason at once, where each waited the full timeout again.
- Kubernetes, Helm, OpenShift, OVHcloud, Argo CD and Flux: a service the AppHost customizes with Aspire's
  `PublishAsKubernetesService` gets a warning that Deployify leaves the customization out
  ([#38](https://github.com/lv3rmeulen/Deployify/issues/38)). Before, it was ignored silently. It needs `AddDeployify()`.
- Azure Container Apps: `AsExpress()` in the AppHost gets a warning that Deployify deploys to a regular environment
  ([#59](https://github.com/lv3rmeulen/Deployify/issues/59)). Before, it was ignored silently.
- Helm, Argo CD and Flux show the warnings about the Kubernetes objects they generate, such as bind mounts that are left
  out. Before, only the Kubernetes target did.
- Docker Compose: plan and diff see every container of the project, not only running ones
  ([#17](https://github.com/lv3rmeulen/Deployify/issues/17)). A stopped or crashed service showed as new; it now shows as
  changed ("not running"), since apply starts it. A stopped service no longer in the AppHost now shows as removed. When
  `docker compose up --dry-run` fails, plan shows Compose's error; before, any failure read "needs Compose 2.18+".
- Docker Compose: `generateMergedFile: false` no longer makes apply fail with "compose.yml not found"
  ([#16](https://github.com/lv3rmeulen/Deployify/issues/16)). The merged file is always written; see **Deprecated**.
- Docker Compose: `deployify validate` no longer fails for every service that has a dependency
  ([#15](https://github.com/lv3rmeulen/Deployify/issues/15)). A per-service compose file named the services it depends on,
  which are in other files, and Compose refuses a file that names a service it doesn't define. Per-service files now leave
  `depends_on` out; the merged file, which apply uses, keeps it.
- Docker Compose: a service's `count` runs that many containers (`deploy.replicas`)
  ([#14](https://github.com/lv3rmeulen/Deployify/issues/14)). Before, Compose always ran one, while `explain` showed the
  count. A count above 1 stops plan for a service that publishes a port on the Docker host, or has a Dapr sidecar: only one
  container can have a host port, and a sidecar shares one container's network. A count of 0 stops the service.
- Docker Compose: a Dapr sidecar is recreated with its app during a health-gated rollout and its rollback
  ([#13](https://github.com/lv3rmeulen/Deployify/issues/13)). The sidecar shares the network of the container it started
  with, so once the app was replaced on its own, the sidecar and the app couldn't reach each other. A sidecar is now also
  in its app's Compose profiles: with the `dev` profile, a container started without its sidecar.
- Docker Compose: a health-gated rollout that changed only a service's config or secrets, and failed, now rolls back its
  environment ([#12](https://github.com/lv3rmeulen/Deployify/issues/12)). The image stays the same in such a rollout, and
  the rollback stopped there, leaving the new environment live.
- Docker Compose: volumes and bind mounts from the AppHost (`WithDataVolume`, `WithVolume`, `WithBindMount`) are mounted
  where it says ([#11](https://github.com/lv3rmeulen/Deployify/issues/11)). Before, they were left out, so a database kept
  its data in the image's unnamed volume, and every volume in `compose.volumes` was mounted into every service at
  `/data/<name>`. **`compose.volumes` now only declares volumes**: mount one with `compose.bindMounts`
  (`"uploads:/app/uploads"`). Apply no longer creates unprefixed volumes, and `destroy --volumes` removes only the
  volumes Compose made for the project; before, it also removed any volume named in `compose.volumes`, host-wide.
  **Plan stops the first deploy after upgrading** when a service's data would be left behind in its old volume, and says
  how to copy it into the new one.
- Docker Compose: two published endpoints on the same container port, such as two databases on 5432, no longer both
  claim that port on the Docker host, which made `docker compose up` fail. The second one takes the next free host port,
  with a warning, and `deployify explain` shows it. A host port set in the AppHost (`port` on the endpoint) is now the one
  published; before, the container port was. Two endpoints that ask for the same host port stop plan and apply.
- Docker Compose: run-once jobs (database migrations) run on the same network as the services, so they reach them by name.
  Before, the merged `compose.yml` let Compose create its own network, `{project}_{project}`, while jobs ran on the
  `{project}` network Deployify created, where no service was. Every compose file now declares `{project}` as an external
  network. **The first apply after upgrading moves running containers to it**: they are connected to `{project}` under
  their service names, and after `docker compose up` the old network is removed. A container Compose doesn't recreate
  loses its connections on the old network then, and opens new ones. `deployify destroy` removes the old network too, and
  a network Deployify can't create stops the run instead of failing later in Compose.
- OVHcloud: Ctrl+C stops a run that waits for the cluster on behalf of the `KubernetesSecret` backend
  ([#80](https://github.com/lv3rmeulen/Deployify/issues/80)). The secret store now connects when it's first used, with the run's
  cancellation token. Before, it blocked on the connection without one, for up to `readyTimeoutSeconds`.
- AWS ECS: task definition families are named after the cluster and the Deployify environment, `{cluster}-{environment}-{service}`
  ([#119](https://github.com/lv3rmeulen/Deployify/issues/119)). Families belong to the whole AWS account and region, and were the
  bare service name, so **`destroy` or `prune` of one environment deregistered the task definitions of every other environment in the
  account**, and their rollbacks then failed. `ecs.taskDefinitionFamilyPrefix` sets the prefix. A service moves to its new family on its
  next deploy; revisions of the old shared family are left alone, since other environments may still use them. Task definitions are
  tagged like their service.
- `deployify publish` shows what is wrong in one line, such as Docker not running, instead of a stack trace.
- A user name or password in a connection URI is percent-encoded, as Aspire asks for (`annotated.string` with the filter
  `uri`), on every target. Before, a password with a character such as `@`, `/` or `+` broke variables like `DB_URI`;
  the passwords Aspire generates can have them. Connection strings without a URI weren't affected. The next apply
  corrects such a variable. On DigitalOcean and Railway, a password the platform fills in itself isn't encoded.
- AWS ECS: `apply` no longer reports a deploy as a success after ECS rolled it back
  ([#120](https://github.com/lv3rmeulen/Deployify/issues/120)). When the new tasks kept failing, the deployment circuit breaker went
  back to the previous task definition, the service settled on it, and `waitForStable` passed. `apply`, `ci` and `aspire deploy` now
  check which revision the service settled on, and fail with ECS's reason when it isn't the new one.
- Railway: a `HealthCheckPath` now reaches the app. Railway sends the check to the port in `PORT`, which nothing set, so
  an app that listened on another port never passed it. Deployify sets `PORT` to the service's HTTP port when it has a
  health check, unless the AppHost already sets it.
- AWS ECS: `ecs.assignPublicIp` decides whether tasks get a public IP
  ([#121](https://github.com/lv3rmeulen/Deployify/issues/121)). Every task got one, databases and caches included, with only the
  security group in front of it, and the `Ec2` launch type couldn't deploy at all, because ECS only gives Fargate tasks a public IP.
  `deployify init` now writes `false` (`--ecs-assign-public-ip` or the prompt turns it on). An environment without the setting keeps
  public IPs on Fargate, with a warning; with `Ec2` tasks get none, and `true` there stops the run.
- Azure Container Apps: secrets a service no longer uses are removed from its app. When it stopped using
  secrets altogether, the old values stayed on the app for good. They now go once the active and the five
  newest revisions no longer use them. Until then they are kept with inline secrets too, as they already
  were with Key Vault: dropping one of several at once broke a rollback to the revision that used it.
- Azure Container Apps: **an app that lost its last endpoint stays reachable no longer.** `apply` left its
  ingress on, public if it was public, and reported success, also with `ingressType` set to `None`: an
  update keeps every setting the new spec leaves out. Ingress is now turned off before the update, and
  the deploy fails when that fails. Additional ports that are gone and a canary's multiple-revision mode
  are turned off too. **Check apps that lost their endpoints**: `plan` shows them as changed, and the next
  `apply` closes them, including ingress turned on by hand.
- Azure Container Apps: taking Dapr away from a service turns it off. An update of a Container App keeps
  every setting the new spec leaves out, so the sidecar would have kept running.
- Kubernetes, Helm, OpenShift, Argo CD, Flux, Nomad, Nomad + Consul, Docker Compose and AWS ECS: Dapr
  calls reach gRPC services. The sidecar was never told that an app speaks gRPC and called it over HTTP.
  It now gets the AppHost's Dapr `AppProtocol`, or `grpc` for an endpoint with transport `http2`, and
  calls the endpoint that fits it or that `AppPort` names, not always the first HTTP endpoint. The next
  `apply` rolls out services for which this changes the sidecar's settings.
- Azure Container Apps: Dapr calls reach gRPC services. Container Apps was never told that an app speaks
  gRPC, so its sidecar called it over HTTP. The AppHost's Dapr `AppProtocol` is used, or `grpc` for an
  endpoint with transport `http2`, and the sidecar calls the endpoint that fits it or that `AppPort` names,
  not always the first HTTP endpoint. `https`, `grpcs` and `h2c`, which Container Apps doesn't have, stop
  `plan` and `generate`.
- Azure Container Apps: `dapr.componentsPath` is no longer ignored. `apply` converts the folder's Dapr
  components to Container Apps' format and creates them in the Container Apps environment, scoped to this
  environment's Dapr apps. Environments that share a Container Apps environment can share a component, but
  a PR environment never changes one its base uses. A folder that doesn't exist, or a component Container
  Apps can't have, now stops `plan`, `generate` and `apply`.
- Azure Container Apps: services with Dapr get their sidecar. Its settings were written to
  `properties.dapr` instead of `properties.configuration.dapr`, where Container Apps reads them.
  Services with Dapr show as changed once. Enabling Dapr on the next `apply` restarts an app's
  running revisions.
- AWS ECS: the canary error and the rollout strategies guide name the setting `ecs.serviceConnectNamespace`
  ([#149](https://github.com/lv3rmeulen/Deployify/issues/149)). They said `aws.serviceConnectNamespace`, which doesn't exist.
- Azure Container Apps: a plain environment variable value with `$(NAME)` or `$$` in it reaches the app as
  written. Container Apps replaced `$(NAME)` with the value of that variable and `$$` with `$`. Secret
  values were never affected. A value that relied on this, in the AppHost or a service override, now
  arrives as the literal text; reference the other resource or parameter in the AppHost instead.
- Azure Container Apps: a container's entrypoint and args from the AppHost (`WithEntrypoint`, `WithArgs`)
  reach the Container App or run-once job. They were dropped without a word, so the image's own command
  ran: Aspire's Redis, which sets its password in them, ran without one. An argument that holds a secret
  is kept as an app secret (or in Key Vault), not written into the args. Existing apps with an entrypoint
  or args show as changed once, and the next `apply` gives them their command.
- OVHcloud: a call to the OVHcloud API that gets a 429, 502, 503 or 504 is tried again, up to three times in all
  ([#84](https://github.com/lv3rmeulen/Deployify/issues/84)). Before, one such answer while connecting failed every service in
  the apply. A request that changes something is only tried again after a 429.
- Azure Container Apps: a run-once job that ends just as its time runs out is reported as it ended.
  The run's state was read, then the deadline checked, so an execution that finished in between
  was stopped and reported as "still running … it was stopped". Its state is now read again before
  it is stopped, and once more after the stop, so a run that ended first is reported as it ended.
- Cloud Run, AWS ECS and the Kubernetes targets (Kubernetes, Helm, OpenShift): likewise, a run-once job
  that ends just as its time runs out is reported as it ended, not cancelled, stopped or deleted as
  "still running". Its state is read again before that. On Cloud Run and ECS it is also read after the
  cancel or `stop-task`, so a run that ended on its own first is reported as it ended. On Kubernetes,
  deleting the Job takes its outcome with it, so only the look before applies.

- Azure Container Apps: `generate` and `validate` take the Azure CLI's current subscription when
  `subscriptionId` is empty, as `plan` and `apply` do. Their specs had no `properties.environmentId`,
  so they differed from what `apply` deploys, and `validate` reported every spec as missing a required
  field. When no subscription is known (no Azure CLI, or not signed in), both warn, and `validate` no
  longer counts the missing environment ID as an error.

- Azure Container Apps: gRPC and other HTTP/2 services work. HTTP ingress always used transport
  `http`, so an endpoint with transport `http2` couldn't be reached over HTTP/2. It now gets `http2`.
  Other HTTP endpoints get `auto`, Container Apps' default, which serves both HTTP/1.1 and HTTP/2.
  `diff` therefore shows every app with HTTP ingress as changed once.
- Azure Container Apps: an app's other HTTP endpoints are reachable. Ingress served the first HTTP
  endpoint, and the others (a management or health endpoint on its own port) were left out of the app,
  while references to them resolved to the ingress endpoint. They are now additional ports of the
  app, and references resolve to `http://<app>:<port>`. Ingress now serves a plain `http` endpoint
  before `https`, and with external ingress, an endpoint marked external before an internal one. Before,
  an internal endpoint listed first kept an app private even when another endpoint was marked external.
  An `https` endpoint next to a plain one is still served by the ingress, which terminates TLS.

- Azure Container Apps: the Container Apps job of a run-once project is no longer left behind for good.
  `destroy` and `prune` only looked at Container Apps, so a job stayed in the resource group after
  `destroy`, after the project left the manifest, and after it became a service again, with its own
  identity and secret references. Jobs now count as the environment's services for `destroy` and
  `prune` (`prune` keeps the jobs the manifest still runs). The job of a project that became a service
  is deleted on its first `apply` as a service. The job still stays between runs, so its execution history
  stays, and its system-assigned identity keeps its access.
- Cloud Run: likewise, the Cloud Run job of a run-once project is no longer left behind for good.
  `destroy` and `prune` only looked at services. Labelled jobs now count as the environment's services
  for both (`prune` keeps the jobs the manifest still runs), deleting a service also deletes this
  environment's job of its name, and the job of a project that became a service is deleted on its first
  `apply` as a service.
- Cloud Run: a run-once job no longer deletes a Cloud Run service of its name that isn't its
  environment's, and no longer replaces such a job. Now it only does so when the service or job carries
  this environment's labels. Otherwise the run fails before anything changes, including its secrets, and
  the error says who owns the service or job.

- Azure Container Apps: a run-once job no longer deletes a Container App of its name that isn't its
  environment's. The job's run removed any app of that name, so it could delete an app that Deployify
  never deployed, or another environment's app in the same resource group. Now it only removes the app
  when it is this environment's service that became a job. An existing job of that name is likewise
  only updated when it is this environment's. Otherwise the run fails before anything changes, and the
  error names the app or job and says who owns it.

- Azure Container Apps: a new app that pulls from ACR or reads Key Vault secrets with its
  system-assigned identity (the default, without `acrIdentityResourceId` or
  `secrets.keyVault.identityResourceId`) no longer fails on its first deploy. The identity only exists
  once the app does, and nothing gave it access, so the first revision couldn't pull its image or read
  its secrets. `apply` now creates a new app (or run-once job) with a placeholder image first. It
  gives the app's identity `AcrPull` on the registry and `Key Vault Secrets User` on the vault (or a
  `get` access policy), then deploys the app, trying again for a few minutes while the role takes
  effect. An existing app without a system-assigned identity is given one. When it can't grant the
  access, `apply` warns and names the setting for a user-assigned identity instead.
- Azure Container Apps: an app that may scale to zero no longer passes the rollout's health gate without
  a replica ever having run. A revision that had scaled to zero counted as healthy, and a new revision
  that gets no requests may never start one, so a crashing image could roll out as healthy. A revision
  `apply` just deployed now counts as healthy only once a replica runs. To get one running, an app with
  `minReplicas` `0` is deployed with one replica (a canary or blue-green candidate too). Once the
  rollout succeeds, it is deployed again with its own spec, so it can scale to zero; that makes one
  more revision, which differs only in its scale. A revision that a rollback restored may still be
  scaled to zero.
- Azure Container Apps: changing a Key Vault secret no longer skips canary and blue-green rollouts.
  Apps referenced the latest version of each secret, so a changed value reached the running revision
  too, and a change to secrets alone made no new revision: it restarted the revision serving all the
  traffic. `apply` now pins each secret to the Key Vault version it wrote, under a name of its own, so
  a changed secret makes a new revision that rolls out like any other, the running revision keeps its
  values, and a rollback brings the old values back. Secrets that active and recent revisions use are
  kept on the app.
- OVHcloud: a service account with `ovhcloud.endpoint` set to a URL on another host than OVHcloud's own API hosts no longer
  sends its secret to a token endpoint guessed from the host name ([#86](https://github.com/lv3rmeulen/Deployify/issues/86)).
  Set the new `ovhcloud.tokenUrl`; without it, such a run stops and says so. URLs on `eu.api.ovh.com`, `ca.api.ovh.com` and
  `api.us.ovhcloud.com` get their region's token endpoint as before, and API applications are unchanged.
- Azure Container Apps: volumes are no longer dropped without a word. A Container App keeps nothing on
  its own disk, so a container's volume data (a database's, for one) was lost with every new revision
  or restart. `plan`, `generate` and `apply` now stop when a container has volumes, until the new
  `aca.volumes` setting says what to do: `"AzureFiles"` keeps each volume on an Azure Files share in
  `aca.storageAccount`, named after the Deployify environment, and `"Ephemeral"` mounts an `EmptyDir`.
  Bind mounts are left out with a warning.
- Azure Container Apps: services with only TCP endpoints, such as Redis and Postgres, get internal TCP
  ingress on their port. They had no ingress, so no other app could reach them, although connection
  strings pointed at `<app>:<port>`. TCP endpoints next to an HTTP endpoint become additional ports.
- Azure Container Apps: apps without HTTP ingress (workers, TCP services, and every app with
  `ingressType` `None`) keep at least one replica. With the default `minReplicas` of `0` they scaled to
  zero and never started again, since only HTTP requests wake an app.
- Azure Container Apps: `diff`, `plan` and drift checks see changes. `diff` only checked that each app
  had a revision, so every deployed app was "unchanged" whatever changed, and drift alerts never fired.
  Each deploy now tags the app with a hash of the spec it deployed and one of what Azure reported it
  runs right after, so a changed manifest or setting and a change made in the portal or with `az` both
  show (the second with "changed outside Deployify"). Plan is built from the diff, so the two agree.
  Apps deployed by an earlier version show as changed once, until the next `apply` tags them.
- Azure Container Apps: a failed `az containerapp list` no longer counts as "no apps". `plan` showed
  every app as new and drift alerts reported every service missing when Azure couldn't be asked; they
  now show as unknown. `apply` ran `containerapp create` for apps that existed; it now fails with the
  error instead.
- Azure Container Apps: a PR environment (`env add --extends`) deployed over its base. It inherited the
  base's resource group and Container Apps environment, where apps are named after their service, so
  `pr-42` replaced the base's `api`, and destroying it deleted the base's apps. A new `aca.appPrefix`
  names apps `{prefix}-{service}` (shortened with a hash past Container Apps' 32 characters), and an
  extending environment now gets its own, like Nomad's `jobPrefix`; references between apps, Dapr app
  IDs and preview addresses follow it. Apps are also tagged `deployify-service`, and an environment only
  lists, plans, prunes and destroys its own prefix's apps. Change it with `env set <name> --aca-app-prefix`.
  PR environments created before this release don't have one: give them one with `env set`, or remove
  and add them again.
- Azure Container Apps: Key Vault secrets are named after the Deployify environment
  (`deployify-{environment}-…`), not the Container Apps environment. Environments that shared a vault
  and a Container Apps environment name (`deployify-env` is the default) wrote the same secrets, so
  deploying staging changed production's values, and PR environments from `env add --extends` wrote
  their base's. Generated values stored under the old names, such as database passwords, are carried
  over and copied to the new names on the next `apply`; app secrets are written again under the new
  names. The old secrets are left in the vault for any environment that hasn't been applied yet. If
  environments shared a vault, check that each one's stored values are its own after upgrading:
  shared values were carried over as they were. Rolling back to a deploy made before the upgrade
  leaves the old shared secrets untouched. An explicit `secretPrefix` is unchanged.
- Azure Container Apps: `apply` (and run-once jobs) create the Container Apps environment when it doesn't
  exist, together with its resource group and Log Analytics workspace (`logAnalyticsWorkspaceName`), in
  `location`. The settings already said so, but nothing created them, so the first deploy to a new
  environment failed. A failed sign-in or other error while looking the environment up now stops the
  deploy instead of being taken for a missing environment, and `ping` no longer reports success for
  any error that merely contains "not found".
- Azure Container Apps and the Key Vault secret backend no longer fail on every Azure CLI call when
  a subscription is set (`aca.subscriptionId`, or the one `plan` and run-once jobs fill in from
  `az account show`). `--subscription` came before the command, and `az` read the subscription ID
  as the command name; it now comes last. Plan no longer shows every app as new because of this,
  and run-once jobs on Container Apps no longer always fail.
- AWS ECS: an environment without `ecs.executionRoleArn` can deploy
  ([#122](https://github.com/lv3rmeulen/Deployify/issues/122)). `deployify init` said a blank role was auto-detected, but the task
  definition just had none, which Fargate refuses with the `awslogs` log driver. Apply now uses the account's `ecsTaskExecutionRole`,
  and stops with what to do when there is none. Apply also creates the cluster when it doesn't exist, tagged as Deployify's, as its
  setting promised; `deployify ping` says so.
- `deployify dashboard` nests pods and Nomad allocations under their service. The Aspire dashboard goes by
  the `resource.parentName` property, which Deployify didn't send, so each was a row of its own.
- AWS ECS: with the `Ssm` secret backend, a task definition revision reads the secrets it was registered with
  ([#150](https://github.com/lv3rmeulen/Deployify/issues/150)). Parameters were overwritten in place, and ECS can't pin a version, so
  tasks ECS started later ran with the newest values: **when the circuit breaker rolled a deploy back, the old code started with the
  new secrets**, and the rollback failed too if a secret was what broke it. Each set of values now gets a path of its own,
  `{secretsPrefix}/{service}/r{n}/{VAR}`; the newest five are kept, plus any a running deployment reads. Parameters from earlier
  versions are left as they are.
- The page `deployify dashboard --launch` opens no longer now and then stays on a loading spinner. The
  resource server refused the dashboard's interactions call, which the dashboard could take for a lost
  connection, depending on timing; it now keeps that call open.
- AWS ECS: `diff`, `plan` and drift checks see changes ([#123](https://github.com/lv3rmeulen/Deployify/issues/123)). `diff` only
  compared a running service's task definition family with its name, which was always the same, so a new image, changed environment
  variables or other CPU and memory never showed, and `plan` listed every running service as an update. Apply now tags each service
  with a hash of the task definition file it deployed (`deployify-spec`), and diff compares that with the file it would deploy now; a
  rollback takes the tag off. A service deployed by an earlier version shows as changed until its next deploy.
- `deployify dashboard` shows a Deployment's logs while one of its pods can't give any yet, such as one whose
  container is still being created: kubectl stopped at the first error, so the logs of the healthy pods
  went too. The same goes for a pod with a sidecar that is still waiting. Following a Deployment now
  works up to 50 containers rather than 20, as `deployify logs` does.
- AWS ECS: a deploy no longer resets the task count of a service that autoscaling or somebody scaled
  ([#124](https://github.com/lv3rmeulen/Deployify/issues/124)). `defaultDesiredCount` is now only the count a new service starts
  with; a service's own `count` and the AppHost's `WithReplicas` are still set on every deploy.
- OVHcloud: `deployify init` and `deployify env` no longer save `"endpoint": "ovh-eu"` when no endpoint was chosen
  ([#83](https://github.com/lv3rmeulen/Deployify/issues/83)), so `OVH_ENDPOINT` decides at run time as the docs say. Before, a
  Canadian or US account that only set `OVH_ENDPOINT` called the EU API and got an authentication error. `init` asks with
  "OVH_ENDPOINT at run time" as the first choice. An environment that already has the setting keeps it.
- AWS ECS: Service Connect covers every service and port ([#127](https://github.com/lv3rmeulen/Deployify/issues/127)). Only a
  service's first port was published, so its other endpoints (a gRPC port, a second HTTP endpoint) couldn't be reached, and a
  service without ports got no Service Connect at all, so it couldn't reach the others by name. Every TCP port is now published at
  `{service}:{port}`, where its placeholders point, and a service without ports joins as a client. The temporary file the
  configuration went through is gone.
- In `deployify dashboard`, a pod Kubernetes keeps after evicting it no longer makes a Deployment with every
  replica ready look unhealthy, or a stopped one look as if it's still stopping. The pod itself is still
  shown.
- AWS ECS: `ecs.targetGroupArn` and the new `ecs.targetGroups` put services behind an existing load balancer
  ([#129](https://github.com/lv3rmeulen/Deployify/issues/129)). Both settings, and `createLoadBalancer`, were ignored without a word,
  so a service with an external HTTP endpoint could only be reached at its tasks' changing public IPs. `targetGroups` maps each
  service to its target group; `targetGroupArn` goes to the app's one service with an external HTTP endpoint. ECS registers the tasks
  on that endpoint's port. `createLoadBalancer` now warns that Deployify doesn't create load balancers, and a service with an
  external HTTP endpoint but no target group gets a warning too.
- In `deployify dashboard`, a canary's pods are shown under the canary (`<service>-canary`) rather than under
  the service, so a crashing canary no longer makes the service look unhealthy. The logs of each cover its
  own pods only; the canary's used to be empty.
- AWS ECS: canary, linear and blue-green deployments get the deployment circuit breaker too
  ([#132](https://github.com/lv3rmeulen/Deployify/issues/132)). It was only sent with rolling updates, while Deployify's health gate
  still left the rollback to ECS, so **a failing canary could end up with nobody rolling it back**. With
  `deploymentCircuitBreaker: false`, the health gate now rolls back itself, whatever the strategy.
- With `kubernetes.namespace`, `deployify dashboard` listed the cluster-internal URLs of every service in the
  namespace on each one. A Deployment now has only those of the Services that lead to its pods, which also
  keeps a blue-green preview's URL off the running version.
- AWS ECS: prune, destroy and run-once jobs no longer remove services of another environment or services Deployify didn't make
  ([#134](https://github.com/lv3rmeulen/Deployify/issues/134)). A service tagged as Deployify's but without an environment tag (from
  before environments were tagged) could be pruned by any environment on the cluster; it's now left alone with a warning until its
  next deploy tags it. A run-once job deleted any active service of its name; it now only removes one Deployify made for this
  environment, and runs next to any other.
- Ctrl+C stops `deployify dashboard` right away while a dashboard is connected. It took 5 seconds: the
  resource server waited for the streams the dashboard keeps open, which don't end by themselves.
- AWS ECS: `apply` registers the task definition it generates itself, no longer the file an earlier `plan` left in the output folder
  ([#137](https://github.com/lv3rmeulen/Deployify/issues/137)). When the AppHost or the environment changed in between, it wrote the
  new secrets but registered a task definition that didn't refer to them, or referred to secrets it no longer wrote. Running `apply`
  without a `plan` first works now too.
- An Aspire dashboard you run yourself recovers when `deployify dashboard` is restarted. When the resource
  server was away for more than a moment, the dashboard could stay on a loading spinner until it was
  restarted too: it waits for a message on its interactions call, which now gets one.
- AWS ECS: `plan` and `diff` fail with the AWS CLI's error when it can't list the cluster's services
  ([#139](https://github.com/lv3rmeulen/Deployify/issues/139)). Expired credentials, a missing permission or a wrong region were taken
  for an empty cluster, so `plan` listed every service as new, and `apply` tried to create services that existed and failed with an
  error about that instead of the real one. Ctrl+C is no longer swallowed there either.
- The Aspire dashboard recognizes the timestamps in a Deployment's logs from `deployify dashboard`, so it can
  hide them and shows the lines of several pods in order. They came after the pod's name, where it takes them
  for text.
- AWS ECS: the temporary files that pass a secret value to the AWS CLI are created readable by their owner only
  ([#141](https://github.com/lv3rmeulen/Deployify/issues/141)). They were created with the default mode and restricted afterwards, so
  other users on the machine could read them in between.
- When **Restart** on a Deployment in `deployify dashboard` fails, the message gives kubectl's reason, such as
  missing rights, as **Start** and **Stop** already did.
- AWS ECS: `deployify validate` reports settings ECS would refuse on apply
  ([#144](https://github.com/lv3rmeulen/Deployify/issues/144)): no subnets, and a `defaultCpu` or `defaultMemory` Fargate doesn't
  offer, and `assignPublicIp: true` with the `Ec2` launch type. It only checked that the task definition files had a family, containers
  and a network mode.
- On the Kubernetes, OpenShift, Helm, Argo CD and Flux targets, the warning that pods could not be restarted
  after their secrets changed or were restored gives kubectl's reason.
- AWS ECS: Dapr component files reach the sidecar ([#146](https://github.com/lv3rmeulen/Deployify/issues/146)). `--resources-path`
  pointed at `dapr.componentsPath`, a folder on the machine running Deployify that the task can't see, so the sidecar started
  without its components. The folder's `.yaml` files now go into the task definition: a small container writes them to a task volume
  the sidecar reads them from. Keep secrets out of them (use `secretKeyRef`). A sidecar on the `latest` Dapr image gets a warning to
  pin `dapr.daprVersion`.
- On Azure Container Apps, the warning that a revision could not be restarted after its secrets changed or were
  restored gives the Azure CLI's reason.
- AWS ECS: canceling a run (Ctrl+C, a canceled CI job) stops the run-once job's task
  ([#148](https://github.com/lv3rmeulen/Deployify/issues/148)). It went on in the cluster with nobody watching it, and the next
  `apply` could start a second one next to it.
- The resource server always gives the Aspire dashboard a creation time. A resource without one made the
  dashboard stop showing resources. The built-in targets always have one; a source that doesn't know it can now
  leave it out.
- The resource server starts watching again when a resource source fails, and dashboards see the last known
  state until then. It used to give up, so a dashboard that connected later got old data and no updates. The
  built-in targets already kept trying themselves.
- With `restrictedPodSecurity` (on by default on OpenShift), a container that listens below port 1024,
  such as nginx on 80, crashed: a process that isn't root can't bind such a port, and the
  `NET_BIND_SERVICE` capability doesn't help under `restricted-v2`. Its pod now gets the
  `net.ipv4.ip_unprivileged_port_start` sysctl, set to its lowest port, which is a safe sysctl on
  Kubernetes and OpenShift. `explain` shows it under *pod security*.
- OVHcloud: `deployify validate` (and the validate step of `deployify ci`) fails when the OVHcloud settings can never work
  ([#85](https://github.com/lv3rmeulen/Deployify/issues/85)): no credentials, no `projectId` and `clusterId` without a
  `kubeConfigPath`, an unknown `endpoint`, or credentials the API refuses (401, 403). Before, it skipped the server-side check
  with a warning and passed. **A pipeline that runs `validate` without OVHcloud credentials now fails there**; a cluster that
  can't be reached or isn't ready is still only a warning.
- On OpenShift, pods with the Vault agent (the `Vault` secret backend) never started under the
  default `restricted-v2` SCC: the agent injector asks for UID 100 unless told otherwise, outside the
  project's UID range. With `restrictedPodSecurity` on, Deployify now sets
  `vault.hashicorp.com/agent-set-security-context: "false"`, so OpenShift gives the agent the
  project's UID, unless `secrets.vault.agentAnnotations` chooses the agent's user itself. The OpenShift
  docs now say how injected sidecars (Vault agent, Dapr) fare under `restricted-v2`.
- `deployify dashboard` on OpenShift exited when it couldn't log in or reach the cluster, although
  it says it serves anyway: making the resource source logged in, and threw. The resource source
  and the Kubernetes Secret store now connect when they're first used, without blocking a thread
  on the login. The dashboard keeps trying at each poll and shows the resources once it can
  connect, and a command run before then fails with the reason.

- `validate` on OpenShift passed, with only a warning, when it couldn't use the cluster (a wrong or
  expired token, an unreachable API server, a cluster that isn't OpenShift), and called every
  generated file valid without having checked any. So did `ci`'s validate step, leaving the
  failure for the deploy. It now fails and says why, as on the Kubernetes target; the files are
  still written.

- On OpenShift, `routes` and `restrictedPodSecurity` set in `targetConfig.kubernetes`, as the
  Kubernetes target documents them, were silently replaced by the `openshift` section's values,
  which default to on. An environment moved over from the Kubernetes target lost its Route
  settings, and `restrictedPodSecurity: false` was turned back on. Either setting is now read from
  whichever section sets it. Set in both with different values, `plan` stops and asks you to keep
  the `openshift` one.

- On OpenShift without `routes.baseDomain`, a service whose host OpenShift makes up,
  `{service}-{namespacePrefix}-{service}.apps.<cluster>`, came to more than 63 characters before
  the first dot had its Route refused (`InvalidHost`). That's knowable from the names, so `plan`
  and `generate` now stop first, and say to set `routes.baseDomain` or how much shorter the prefix
  needs to be.

- On OpenShift, a Route the router refused counted as deployed. A Route whose host an older Route
  in another namespace already had (`HostAlreadyClaimed`, as with two environments on one cluster
  sharing `routes.baseDomain`) served nothing, while `apply` and the health gate reported success,
  so the old environment kept answering on that host. Deployify now waits for the router to admit
  each Route, and fails the service when it refuses one, with the reason and the setting to change.
  If no router answers within 30 seconds, it warns and carries on.

- On OpenShift, `routes.termination: passthrough` and `reencrypt` sent TLS to the service's
  plain-HTTP port, so every request failed. Their Route now goes to the service's `https`
  endpoint. With `reencrypt`, Deployify has OpenShift's service CA issue the Service a certificate,
  mounts it in the pod, and sets a project up to serve HTTPS with it, so traffic is encrypted all
  the way to the pod. `passthrough` is refused for a project, since nothing there has a
  certificate for the Route's host. Either one is refused for a service without an `https`
  endpoint.

- On OpenShift, the check that the cluster serves Routes was skipped inside a pod without
  kubectl, where Deployify deploys through the Kubernetes API. Pointed at a cluster that isn't
  OpenShift, every service then failed on its `route.yaml`, after its other objects were applied.
  The check now asks the API there, and stops before anything is applied.

- On OpenShift, `OPENSHIFT_SERVER` replaced the kubeconfig and context an environment named
  (`kubernetes.kubeConfigPath`, `kubernetes.context`), so with the variable set for one
  environment, as in a CI job, every other OpenShift environment deployed to that cluster with that
  token. The variable now only applies to an environment that names neither, and Deployify warns
  when it ignores it. To keep using it for an environment that does, set
  `"server": "env:OPENSHIFT_SERVER"`. Deployify also warns when `openshift.server` is set together
  with a kubeconfig or context, which it ignores.

- `validate` on Helm checks the rendered charts against the cluster (`helm template`, then
  `kubectl apply --dry-run`, on the server when the namespace exists), as on Kubernetes. It only ran
  `helm lint`, which passes objects the API server refuses, so those failed during the deploy.
- Helm: a release uninstalled between `helm list` and `helm diff` makes its service Unknown ("its
  release was removed while comparing"). `helm diff` ran with `--allow-unreleased`, so it compared
  with an empty release and called the service changed, every object added.
- A Helm chart's `appVersion` names the image pinned by digest: the tag with the digest's first 12
  hex digits (`v1.2@sha256:0123456789ab`), or the digest alone. It was `latest` for any digest
  reference, so `helm history` and `helm list` showed every revision of a pinned image the same.
- OVHcloud: the kubeconfig Deployify fetches, which gives full admin access to the cluster, no longer stays on disk after the run
  ([#87](https://github.com/lv3rmeulen/Deployify/issues/87)). Each run writes its own file in Deployify's folder and deletes it
  when it ends, like OpenShift's; files that killed runs left, and those of earlier versions once a day old, are deleted by the
  next run. A kubeconfig at `ovhcloud.kubeconfigPath` is kept. The docs now say what the API rights give, and where the CA and
  US regions create API applications.
- The Helm charts Deployify writes put every object in the release's namespace
  (`{{ .Release.Namespace }}`) instead of naming `{namespacePrefix}-{service}`, so `helm install -n`
  puts a chart where it's asked. Deployify installs into that same namespace, so its deploys don't
  change.
- `deployify dashboard` works on Helm, showing each release's Deployment with its pods, as on
  Kubernetes. The Helm target had no dashboard, and reusing the Kubernetes one wasn't enough: Helm
  labels what it installs `app.kubernetes.io/managed-by: Helm`, so a source selecting Deployify's label
  found the namespaces and pods but no Deployments.
- Helm stops generation when a service's name is longer than the 53 characters Helm allows in a
  release name, listing every such name. Such a name passed generate, validate and plan, and only
  `helm upgrade --install` refused it, at apply.
- Helm takes a release for missing only when helm says `release: not found`. Any error with "not found"
  in it counted, such as a kubeconfig whose login plugin isn't installed (`gke-gcloud-auth-plugin`,
  `kubelogin`: "executable file not found"), so a health-gated deploy could snapshot an existing
  release as new, and its rollback would then uninstall it. Such an error now fails the step instead.
  A rollback whose snapshot says the release existed but has no revision to go back to fails too,
  rather than uninstall the release.
- When a service becomes a run-once job, Helm uninstalls the service's release before the job runs
  (keeping its volumes). The job run deleted only the Deployment, so the Service, an Ingress (the
  service stayed public) and the release record stayed.
- Prune never removes a run-once job's name. After a service became a job its name stayed in the
  inventory, so prune took it for a service that left: on the Kubernetes targets it deleted the
  namespace the job runs in, after every deploy. Every target's job run already removes the service
  of that name itself.
- Plan on Kubernetes, Helm, OpenShift and OVHcloud no longer lists a run-once job's namespace for
  removal. It carries a service namespace's labels, so every job showed as a service that left, in
  plan, `--output json`, PR comments and drift checks.
- On the Kubernetes targets (Kubernetes, Helm, OpenShift, OVHcloud, Argo CD and Flux), a change to
  a service's plain configuration now reaches its pods. The pods read the ConfigMap through
  `envFrom`, and a new ConfigMap left the pod template as it was, so nothing rolled: the old values
  stayed in the running pods, and the health gate passed at once. The pod template now carries the
  ConfigMap's hash as `deployify/config-hash`, so new values roll the pods, and a rollback brings back
  pods with the earlier values. The first deploy after upgrading rolls every service that has a
  ConfigMap once.
- Helm's plan, diff and drift checks compare with the cluster. `helm diff` compared each chart with
  the manifest Helm stored for its release, so a `kubectl edit`, `kubectl scale` or an object deleted
  by hand never showed: plan called the service unchanged while `helm upgrade` put it back, and drift
  checks never fired. Deployify now runs `helm diff --three-way-merge`, which needs helm-diff 3.3.0
  or later; with an older plugin a service is listed under *Could not be checked*, with how to update it.
- Helm recovers a release that an interrupted run left `pending-install`, `pending-upgrade` or
  `pending-rollback`. Helm refused every later upgrade with *another operation is in progress* until
  someone ran `helm rollback` by hand. A deploy now goes back to the last revision that finished, or
  uninstalls a first install that never finished (keeping its volumes): at once when it stopped that
  helm itself, such as when a health-gated deploy is cancelled, otherwise once the release has been
  pending longer than one helm operation can take, so a helm that is still running is never cut short.
  A health-gated deploy's snapshot is now always a revision that finished.
- A Helm rollback restarts the pods when it changed the `Inline` Secret. `helm rollback` put the old
  values back, but when both revisions had the same pod template the pods kept running with the
  values that failed the health gate, since the apply's restart left an annotation the rollback
  doesn't remove. When a rollback that restores secrets also changes the pod template, the pods are
  no longer restarted after it: the rollback replaces them already, and a restart only replaced them
  a second time.
- Helm's plan, diff and drift checks no longer need the right to list Secrets across the whole
  cluster. They ran `helm list --all-namespaces`, which reads every namespace's release Secrets, so a
  deployer scoped to its own namespaces saw every service as *could not be checked*. Releases are now
  listed one Deployify namespace at a time, found as the Kubernetes target finds them; a namespace
  that can't be listed makes only its service *could not be checked*. Removals now follow Deployify's
  namespaces, as prune does, so plan also lists a namespace whose release was uninstalled by hand.
  Plan now needs kubectl, as apply already did.
- On Helm, Argo CD and Flux, a rollback in a later run (one resumed after a crash or a lost lock, or
  `deployify rollback`) restores an out-of-band Secret (the `KubernetesSecret` backend, and containers
  under Vault). Its values were kept in memory only, so such a rollback put the old release or commit
  back with the new secret values. As on Kubernetes, a health-gated deploy now keeps a copy,
  `{service}-secrets-rollback-g{generation}`, in the service's namespace (the last five are kept),
  and the journal records only its name. A copy that is gone fails the rollback rather than restore
  nothing; on Argo CD and Flux the repository is still put back, and the error says the Secret wasn't.
- Argo CD and Flux count only the folders they committed as services. Any folder with a
  `kustomization.yaml` under `gitops.path` was one, so with a path shared with folders of your own
  (`clusters/prod`, say), plan listed those for removal, the root `kustomization.yaml` listed them,
  and they counted toward the services prune's safety check compares with. A service folder now needs
  its registration in `_registration/`, which Deployify always writes with it, and apply refuses to
  replace a folder named like a service that doesn't have one.
- Argo CD and Flux deploys whose new pods crash or can't pull their image now fail with that reason,
  instead of running until the wait or the rollout's health gate gives up. Neither controller reports
  such a service failed before a deadline: Argo CD keeps an Application Progressing until the
  Deployment's `progressDeadlineSeconds` (10 minutes by default, past `gitops.wait`'s 300 seconds), and
  Flux until `flux.timeout`. Once the controller has applied the commit, the wait and the health gate
  now also read the Deployment and its current pods: a new pod in `CrashLoopBackOff`,
  `ImagePullBackOff` or with an invalid image name, or a passed progress deadline, fails the service.
  Old pods, transient reasons and services with a canary or blue-green strategy are left out.
- On Flux, `gitops.wait` reports a service that failed with Flux's reason rather than as a timeout.
  Flux reports a Kustomization whose objects never become ready (HealthCheckFailed) only once
  `flux.timeout` has passed, which by default (5m) was when the wait (`waitTimeoutSeconds`, 300) gave
  up too. The wait now lasts at least a minute longer than `flux.timeout`. A Kustomization that failed
  to prune (`PruneFailed`) also counts as failed now, rather than still progressing until the wait
  ran out.
- Argo CD and Flux start a new `gitops.branch` even when the repository has another branch whose name
  ends the same way. Deployify asked `git ls-remote` whether the branch existed, which matches the end
  of each branch's name: with only `release/deploy` in the repository, `deploy` counted as existing,
  and the first apply failed checking out `origin/deploy`.
- A rollback on Argo CD or Flux puts the service's manifests back even when its secrets can't be.
  Restoring the out-of-band Secret, or the Vault or Key Vault versions, came first, and when kubectl or
  the vault failed there, the rollback stopped before reverting the commit: the service kept the
  version being rolled back. Now the repository is restored either way, and the rollback still fails,
  saying the secrets weren't put back.
- On Argo CD, `gitops.wait` and the rollouts' health gate no longer count a service healthy while its
  sync operation is still running. Argo CD can report an Application Synced and Healthy before the
  operation is over (resources of a later sync wave, or the pruning `PruneLast` leaves to the end,
  aren't done yet), and a failure after that point went unseen. A `Running` or `Terminating`
  operation now counts as still progressing.
- With `gitops.push` off, Argo CD and Flux no longer throw away the commit apply made. It existed only
  in Deployify's clone, and the next plan, apply, drift check or destroy on that environment reset the
  clone to the remote, so a pipeline that hadn't pushed it yet lost it. Apply now logs where the clone
  is, and until the remote has the commit (on the branch, on a branch for a pull request, or merged
  with the same contents) Deployify stops rather than update the clone, and says how to push it or
  throw it away. Apply also warns that changed secrets are live in the cluster before the commit is.
- Argo CD and Flux no longer restart a service's pods from outside the controller when its secrets
  change. The restart ran right after the push, before the controller had applied the commit, so
  when the commit also changed the Deployment the old version restarted with the new values. With
  `gitops.wait` on, it ran after the wait had reported success, so nothing watched it. Now the commit
  carries the change: the pod template gets a `deployify/secrets-updated` annotation with the time
  the secrets changed, and the controller rolls the pods as part of applying the commit, where its
  health checks, `gitops.wait`, the rollout's health gate and a canary or blue-green strategy see it.
  A rollback that restores the secrets still restarts the pods when the restored commit leaves the
  annotation as it is.
- `gitops.wait` on Argo CD and Flux no longer fails a deploy when the branch moves on while it
  waits. It counted a service done only when the controller was at the exact commit the apply
  pushed, but both controllers follow the branch: a push in between (another environment in the same
  repository, a PR environment, a person) left them at a later commit, and the wait ran out of time
  and failed every service. A later commit that includes the apply's now counts, as it already did
  for health-gated rollouts.
- PR environments on Argo CD and Flux no longer write into their base's folder in the config
  repository. An environment added with `env add --extends`, the PR environments the GitHub Action
  adds included, inherited an explicit `gitops.path` (which the interactive `deployify init` saves),
  so a pull request's apply replaced the base's service folders: the base's Applications or
  Kustomizations then deployed the pull request's manifests and pruned the base's objects, and
  `preview-cleanup` or `env expire` removed the base's folders. A new extending environment now gets
  `{path}-{environment}` (`deployify/prod-pr-42`); without an explicit path it already got
  `deployify/{environment}`. Each environment folder now names its environment in
  `_registration/.deployify-environment`, and plan, apply, rollback, prune and destroy refuse a folder
  that names another environment, before anything in the repository or the cluster changes. A
  folder an earlier release wrote is claimed on the next apply when its Applications or
  Kustomizations have this environment's names, and refused when they don't. PR environments
  already in the state file keep the base's path: set `targetConfig.gitops.path` on each of them.
- Run-once jobs on the Kubernetes, Helm and OpenShift targets finish when the job does, even with a
  sidecar next to it. Dapr's sidecar, a service mesh's proxy or the Vault agent kept running after
  the job's container exited, so the pod and the Job ran on until the timeout and the run failed.
  Now the job container's exit code is the result: once it has exited, Deployify stops the Job, with
  its sidecars. On Vault, a job's pod has the agent render the secrets once, as an init container
  (`agent-pre-populate-only`), and a job's pod names its own container as the default for
  `kubectl logs`.
- Canary and blue-green rollouts on the Kubernetes, Helm, OpenShift and OVHcloud targets no longer
  give the running pods the new secrets at the start. The service's own Secret, or its Vault path,
  was written before the candidate started, so a stable pod that restarted during the rollout read
  the new values, and an aborted rollout left them in place. The candidate now reads its own copy
  (`<service>-secrets-candidate`, or `<path>/_candidate` on Vault), and promotion writes the
  service's secrets and restarts its pods when they changed, inline secrets included. The generated
  Vault policy also allows the candidate path; with `manageAuth` off, yours must too. Key Vault still
  writes the new values at the start, because the CSI driver keeps one Secret per service.
- PR environments (`env add --extends`) no longer share their base's Ingress and Route hosts or an
  explicit `secretPrefix`. On the Kubernetes family they claimed the same `{service}.{domain}` host
  as the base, and with `secrets.keyVault.secretPrefix` (or `gcpSecretManager.secretPrefix`) set,
  every PR environment wrote the base's secrets, on Container Apps and Cloud Run too. A new
  environment now gets `kubernetes.ingressHostSuffix: "-{environment}"` (hosts like
  `api-pr-42.example.com`, which the base's wildcard DNS covers) and `{environment}-{prefix}` as its
  secret prefix. Environments added earlier keep their settings; change the suffix with the new
  `env set --kubernetes-ingress-host-suffix`.
- On the Kubernetes family, a Secret or ConfigMap whose version can't be read now fails the step
  instead of counting as missing. A failed read before an apply looked like a first write, so pods
  that needed a restart to pick up new secrets weren't restarted.
- The resource server (`deployify dashboard`) no longer lists every pod in the cluster with an `app`
  label on each poll of a Kubernetes, Helm, OpenShift or OVHcloud environment. Pod templates now carry
  `app.kubernetes.io/managed-by=deployify`, and pods are listed by that label. Adding it changes every
  Deployment's pod template, so the next `apply` rolls each one once; until then, a Deployment applied
  by an earlier version shows no pods in the dashboard.
- `plan` and `diff` on the Kubernetes, Helm, OpenShift and OVHcloud targets report every service as
  Unknown (could not be checked) when the cluster can't be reached. They logged a warning and reported
  every service as Added, which looked like a first deploy in `--output json` and PR comments.
  Docker Compose does the same when Docker isn't reachable, the compose CLI is missing, or
  `generateMergedFile` is off; an unreachable daemon used to look like an empty project, without even
  a warning. When `apply` can't check afterwards which services started, it says so instead of
  reporting them as not started.
- `plan` and `diff` on the Kubernetes, Helm, OpenShift and OVHcloud targets show secret changes that
  aren't in the generated files. With the KubernetesSecret, Key Vault or Vault backends the values
  aren't on disk, so a service whose only change was a secret showed as Unchanged, and `apply` then
  wrote the secret and restarted its pods. They now read the out-of-band Secret, the Vault entry or
  the Key Vault secrets and list the keys that would be added, removed or changed, never the values.
- The Kubernetes, Helm, OpenShift and OVHcloud targets check service names and the namespace prefix
  before generating anything. A name kubectl rejects (uppercase, an underscore, a namespace over 63
  characters, or a candidate label too long for a canary or blue-green rollout) passed `generate`,
  `validate` and `plan`, and failed only at `apply`, sometimes in the middle of a rollout; every such
  name is now reported at once. Port names derived from endpoint names no longer come out with two
  hyphens in a row, without a letter, or the same as another port's after shortening. The
  `{prefix}-system` error no longer suggests `ignoreResources`, which doesn't leave out a resource
  Deployify can deploy.
- With `healthCheckType: "http"`, the Kubernetes, Helm, OpenShift and OVHcloud targets no longer use
  `healthCheckPath` for the liveness probe. Liveness and readiness both called `/health`, which in
  Aspire's ServiceDefaults runs every check, so a database outage failed liveness and Kubernetes
  restarted every replica. Liveness is now a TCP check on the same port, or an HTTP check on the new
  `healthCheckLivenessPath` (`/alive` for ServiceDefaults). A path that doesn't start with `/` is an error.
- Inline secrets on the Kubernetes, OpenShift and OVHcloud targets no longer end up in kubectl's
  `last-applied-configuration` annotation, and a key the service drops is removed from its Secret.
  `secret.yaml` was applied with client-side `kubectl apply`, which kept a copy of every value in
  that annotation (shown by `kubectl get secret -o yaml` and kept by tools that hide only `data`),
  and its `stringData` left removed keys in the live `data`. `apply`, promotion, run-once jobs and
  the API fallback now write the Secret server-side from memory, and remove the annotation and stale
  keys from an existing one. `secret.yaml` now holds its values base64 under `data`. `diff` and
  `plan` compare the Secret by key name instead of through `kubectl diff`, which showed the
  annotation with its values. The KubernetesSecret backend and Helm charts also remove stale keys.
- Rollbacks on the Kubernetes, Helm, OpenShift, OVHcloud, Argo CD and Flux targets put back secrets
  kept in Vault or Key Vault. They restored the ConfigMap and Kubernetes Secrets only, so a rolled-back
  service read the new secret values with the old version. The journal now records the versions of a
  service's Vault entry and Key Vault secrets (never their values), and a rollback, also a later
  `deployify rollback`, writes those versions' values back as the newest version and restarts the pods
  when nothing else replaces them. Helm also restarts the pods after restoring its out-of-band Secret,
  since `helm rollback` can leave them running with the new values.
- `apply` on the Kubernetes, Helm, OpenShift and OVHcloud targets restarts the pods when inline secrets
  changed. Changed values in `secret.yaml` (or in the chart's Secret, on Helm) reached the cluster, but
  running pods read Secret values only at start, so they kept the old ones until something else
  restarted them. `apply` now compares the Secret's version before and after and restarts the pods,
  as it already did for the other backends. Without kubectl, the API fallback prints the restart
  command instead.
- `validate` on the Kubernetes targets no longer passes manifests the cluster rejects. It kept only
  the lines of a failed `kubectl apply --dry-run` that contained "error", and the API server's own
  refusal reads `The Deployment "api" is invalid: …`, so the file passed with no errors. A failed
  dry run now always reports its message (or says it failed without one); warnings are left out
  when there is anything else.
- The Kubernetes target's API fallback no longer takes over when kubectl fails. It used to apply the
  service again through the API after any kubectl error (an invalid object, a webhook's refusal),
  replacing kubectl's error with its own. Running inside a cluster, it also ignored `context` and
  `kubeConfigPath` and applied to the cluster the pod runs in. Now the fallback is only used when
  kubectl isn't installed, and refuses when `context` or `kubeConfigPath` is set; a failed
  `kubectl apply` is the result, with kubectl's error. The fallback could also never create a
  service's namespace (it asked for a URL that doesn't exist) and sent files in no particular order;
  it now applies the Namespace first, at the right URL. The same refusal covers the OpenShift target's
  token login (`openshift.server`), which kubectl reaches through a kubeconfig and context of its
  own: without kubectl, it used to deploy with the pod's service account to the pod's cluster.
- Ingresses on the Kubernetes targets no longer send every request to `/`. They carried
  `nginx.ingress.kubernetes.io/rewrite-target: /` on the path `/`, which makes ingress-nginx rewrite
  every path to `/`, so only an app's root page worked; the annotation is gone. An Ingress or Route
  also points at the external plain-HTTP endpoint now, rather than whichever HTTP endpoint came first,
  which could be an internal one or a project's https endpoint with nothing listening on it.
- On the Kubernetes, OpenShift and OVHcloud targets, `apply` removes what a service no longer
  generates. `kubectl apply` only creates and updates, so turning off `generateIngress` or dropping
  `WithExternalHttpEndpoints()` left the Ingress in place and the service public, and moving secret
  values to Vault left the old Secret holding them. Now each apply, health-gated rollout, promotion
  and run-once job deletes the labelled objects in the service's namespace that its generated files
  no longer contain, and `plan` and `diff` list them. The Secret applied from memory, the registry
  Secret, rollback copies, canary and preview objects, Jobs and PersistentVolumeClaims are kept.
  Stale files in a service's output folder, such as an old `configmap.yaml` or `service.yaml`, are
  deleted rather than applied again. (Helm, Argo CD and Flux already pruned.)
- The Kubernetes targets (Kubernetes, Helm, Argo CD, Flux, OVHcloud and OpenShift) deploy a
  container's entrypoint, args and volumes from the AppHost. All three were silently dropped, so a
  database container started on an empty disk after every restart, and Aspire's Redis, which sets
  its password through its args, ran with no password. Now:
  - The entrypoint and args become the container's `command` and `args`, with every `$` written as
    `$$` so the container's shell sees it unchanged. An argument holding a secret parameter is
    passed through an environment variable kept by the secret backend, as `$(DEPLOYIFY_ARG_n)`.
  - Each volume is a ReadWriteOnce PersistentVolumeClaim, mounted where the AppHost says. A
    service with a writable volume runs one pod, replaced on each deploy (`Recreate`): it ignores
    a higher `defaultReplicas`, a `count` above one is refused, and so are canary and blue-green
    rollouts. Bind mounts are left out with a warning, since the cluster's nodes don't have the files.
  - `destroy` and `prune` keep a service's claims unless given `--volumes`: the namespace stays
    with only the data, labeled `deployify/data-only`, and deploying the service again reattaches
    it. `destroy --volumes` deletes them, along with the data that earlier prunes kept. On Helm,
    the claims carry `helm.sh/resource-policy: keep`, so `helm uninstall` leaves them too.
- Nomad and Nomad + Consul deploy a container's entrypoint from the AppHost (`WithEntrypoint`), as the
  task's `entrypoint`. It was silently dropped, so the image's own entrypoint got the arguments meant for
  the AppHost's: Aspire's Redis, which runs `/bin/sh -c "redis-server …"`, didn't start as intended.
  The jobs of containers with an entrypoint roll out once.
- On Nomad and Nomad + Consul, a service with `count` 0 deploys. Nomad creates no deployment for it, which
  `apply` waited for until the health timeout, so the rollout failed. `plan` also no longer shows such a
  service as new each time, and the dashboard no longer offers to start it. Scaling to or from 0 skips the
  pauses of a canary or blue-green strategy, and when scaling up from 0 fails, `autoRevert` goes back to 0
  instead of to the last version that ran.
- On Nomad and Nomad + Consul, tokens no longer need `agent:read`. Without it, drift checks and the dashboard
  said that Nomad or Consul couldn't be reached, and every deploy with a registry password in the default
  `registryAuth` mode failed. When a token is turned down, the message now says so.
- On Nomad and Nomad + Consul, a failed deployment that Nomad says it is "not rolling back" counts as failed
  right away. `apply` took it for a rollback in progress and waited for it until the health timeout.
- On Nomad and Nomad + Consul, a later `deployify rollback` finds the secrets of a job that was purged and
  created again. Its versions start at 0 again, so its copies of the secrets were taken for the oldest and
  deleted as soon as they were made.
- On Nomad, a service on fixed ports with two endpoints on the same container port deploys: `http` and
  `https` both on 8080, or DNS over TCP and UDP. Its job reserved the port twice, which Nomad refuses.
- On Nomad with `serviceProvider` `consul`, the callers of a service with several instances spread over them.
  They all called the last one Consul listed, and the others got no traffic.
- On Nomad and Nomad + Consul, a service that mounts a volume read-only gets placed. Nomad only places it
  where the volume allows readers, and `apply` created every host volume for writers alone, so the job
  stayed pending. New volumes allow both. A volume that already exists for writers alone is asked for as
  one, and the task still mounts it read-only, so nothing needs to be recreated.
- On Nomad and Nomad + Consul, shell syntax in a container's entrypoint or args no longer fails the task.
  Nomad reads them as templates, so `${PORT:-8080}`, a `${NAME}` the service doesn't set, or `%{http_code}`
  in a curl format was an error; Deployify now escapes those. A `${NAME}` the service sets and Nomad's own
  references, such as `${NOMAD_ALLOC_ID}` and `${node.datacenter}`, are still filled in by Nomad.
- On Nomad + Consul, the ingress gateway exposes the endpoints the AppHost marks external. It exposed each
  such service's first HTTP endpoint instead, so with an internal `admin` endpoint before an external
  `public` one, the gateway published `admin` and left `public` unreachable. Every external HTTP endpoint now
  gets a listener, on that endpoint's own Connect service. Two endpoints on the same container port made
  a job Nomad turned down; the second now gets the next free port, with a warning that names it. When
  Consul denies by default, an endpoint that isn't the service's first needs an intention from the gateway
  to `<service>-<binding>`.
- On Nomad + Consul, `autoRevert` and the `update` timings apply to the ingress gateway's job too. It had no
  update block, so Nomad used its own timings and didn't revert a gateway deployment that failed. Adding
  the block doesn't restart a running gateway.
- On Nomad and Nomad + Consul, a service is placed with a host volume you created with only the access mode
  `single-node-multi-writer` or `single-node-single-writer`; its job stayed pending. When a job can't be placed
  because of a volume Deployify doesn't know or can't use, `apply` now warns and names it.
- On Nomad, a service no longer restarts with an empty address for another service while that one is being
  replaced or, with `serviceProvider: consul`, fails its health check. It keeps the address it has until there
  is a new one. A service that starts while one it calls has no instance yet waits for it, unless that one's
  `count` is 0. Services that call others are replaced once, on the next deploy.
- On Nomad and Nomad + Consul, a service that takes longer than about 50 seconds to start, its image pull
  included, is no longer restarted by its own health check before it is up. Failed checks don't restart a
  task within the update block's `healthyDeadline` (10m by default) of its start, where that was 30 seconds.
  The new `healthCheckGrace` setting makes it shorter. Running services aren't restarted by this change.
- On Nomad and Nomad + Consul, `healthCheckType: "none"` turns off the health check of every service, as on
  Kubernetes. Services without an HTTP endpoint, such as Redis or Postgres, kept a TCP check. With `none`
  set, they lose it on the next deploy.
- On Nomad and Nomad + Consul, a service with only UDP ports no longer gets a TCP health check, which could
  never pass, so its deployment failed. One with TCP ports as well is checked on the first of those, also
  when a UDP port comes first. On Nomad + Consul, Deployify now warns that Connect doesn't carry UDP.
- On Nomad and Nomad + Consul, a rollback that Nomad starts itself (`autoRevert`) is promoted when the version
  it goes back to uses canaries. When a canary or blue-green rollout failed after its promotion, Deployify
  canceled that rollback, which left the service running partly on the failed version.
- On Nomad and Nomad + Consul, the first line of a short log is no longer missing from the dashboard, nor from
  the output shown when a run-once job fails, where a job that printed one line showed nothing.
- On Kubernetes, Helm, OpenShift, AWS ECS, Azure Container Apps and Cloud Run, a kubectl, aws, az or gcloud
  call that fails while a run-once job runs no longer fails the apply with the job still running. Deployify
  tries again until the job's timeout. ECS, Container Apps and Cloud Run also stopped a job the first time
  they didn't list it, which ECS documents can happen right after a start; that now takes ten looks in a row.
  When the timeout is reached, the error says whether the job could be stopped.
- On Nomad and Nomad + Consul, a request to Nomad that fails while a run-once job runs no longer fails the
  apply, with the job still running and its secrets left in Nomad. Deployify tries again until the job's
  timeout. When the timeout is reached and the job can't be stopped, the error now says so.
- On Nomad and Nomad + Consul, a run-once job can become a normal service again. Nomad doesn't change a job's
  type, so the apply failed until Nomad's garbage collector had removed the last run. Apply now removes that
  run first, and fails with the reason while it is still going. If the new service fails its health gate,
  it is stopped, as any new service is.
- On Nomad with `internalHostNetwork`, a service with both external and internal endpoints is reachable on
  all of them. Callers got the address of its first HTTP port for every port, and nothing listens there on
  the ports of the other network. Such a service now registers each port's address as a
  `deployify-addr-<label>` tag. The services that call it restart once, on the next deploy.
- On Nomad + Consul, `cpu`, `memory` and `memoryMax` under `services` work for the ingress gateway too, by
  its `ingressGatewayName`. They were ignored without a warning. A gateway that already has them set is
  replaced once, on the next deploy.
- PR environments on Nomad and Nomad + Consul no longer replace and destroy their base's jobs. An
  environment added with `env add --extends`, the PR environments the GitHub Action adds included,
  inherited its base's Nomad namespace, and jobs were named after their service alone, so a pull
  request deployed over the base and over every other pull request, and `preview-cleanup` or
  `env expire` purged the shared jobs, with their secrets and data volumes. On Nomad + Consul a
  namespace of its own didn't help, since all Nomad namespaces share Consul's catalog. A new extending
  environment now gets `jobPrefix: "{environment}"` (`{environment}-{basePrefix}` when the base has
  one), which its jobs, service registrations, Connect upstreams, Nomad Variables and host volumes
  carry. A prefixed job records its prefix in its meta (`deployify-job-prefix`), and plan, apply,
  prune, destroy and the dashboard only count jobs with exactly the environment's prefix as its own.
  Environments without a prefix, those already in the state file included, keep their job names, and
  their jobs don't change. After upgrading, a PR environment deploys to new jobs: deploy the base
  again if a pull request may have replaced its jobs, and purge the jobs of services that only a
  pull request had.
- PR environments on the Kubernetes targets (Kubernetes, Helm, Argo CD, Flux, OVHcloud and OpenShift)
  no longer share namespaces. An environment added with `env add --extends`, the PR environments
  the GitHub Action adds included, inherited its base's `namespacePrefix`, so every pull request
  deployed into the same `{prefix}-{service}` namespaces, over each other and over the base, and
  `preview-cleanup` or `env expire` on one pull request destroyed them all. A new extending
  environment now gets `{environment}-{basePrefix}` (`pr-42` extending `preview` gets `pr-42-preview`;
  `prod-eu` extending `prod` gets `eu-prod`, so the base never counts its namespaces as its own),
  and one that switches to a Kubernetes target with `--target` gets its own name rather than
  `deployify`. Environments already in the state file keep their prefix. After upgrading, a PR
  environment deploys to new namespaces: delete the namespaces earlier PR environments left under
  the base's prefix (`kubectl get namespaces -l app.kubernetes.io/managed-by=deployify`).
- The Kubernetes targets no longer take another environment's namespaces for their own. Every
  labelled namespace whose name started with `{namespacePrefix}-` counted as the environment's, so
  with prefixes `shop` and `shop-staging` on one cluster, `shop`'s plan listed `shop-staging-api` as a
  service `staging-api` to remove, and `prune` or `destroy` deleted it. A namespace now belongs to an
  environment only when its name is exactly the prefix, `-`, and its `deployify/service` label, which
  every namespace Deployify made already carries, so existing deployments need nothing. The dashboard
  uses the same rule. Also on the Kubernetes targets:
  - `apply`, rollouts and run-once jobs stop, naming the other environment, instead of taking over a
    namespace that is another environment's service (`shop` + `staging-api` and `shop-staging` + `api`
    both make `shop-staging-api`).
  - `destroy` and `prune` refuse to delete a namespace that also holds Deployify's state (the
    Kubernetes state backend) or the generated parameter values (the `KubernetesSecret` backend).
  - With the `KubernetesSecret` backend, a service named `system` is refused: its namespace would be
    `{namespacePrefix}-system`, where the generated parameter values are kept.
- Nomad and Nomad + Consul create host volumes with Nomad's built-in `mkdir` plugin and a
  single-node-writer capability. The request named neither, and Nomad needs both to create a host
  volume, so a service with a volume couldn't be deployed unless its host volume existed already.
- On Nomad + Consul, the health gate passed as soon as any instance of a service passed in
  Consul, and the instances of the version being replaced always did, so the gate didn't hold a
  new version back. It also ignored `consulNamespace` and `consulDatacenter`, turned every Consul
  error, a refused token included, into "waiting" until the rollout timed out, and only applied
  in the process that deployed, so a later `deployify rollback` skipped it. The gate now waits
  until every running allocation of the new version passes the service's Consul check (canaries
  included), reads it from the configured namespace and datacenter, fails at once with the
  reason when Consul refuses the token, and reads from the job itself whether there is a check.
- On Nomad + Consul, only a service's first binding was reachable through the mesh: each service
  registered one Connect service, for its HTTP (or first) port, and a dependent had one upstream
  per dependency. A reference to another binding, such as `{api.bindings.grpc.url}` or a
  management port, resolved to that upstream and so reached the first port instead. Each further
  binding now registers as a Connect service of its own (`<service>-<binding>`, with its own
  sidecar), and dependents get an upstream for each binding. Upstream loopback ports are handed
  out in order, so a dependent's ports move when a dependency gains bindings; with Consul's
  default-deny intentions, allow the new `<service>-<binding>` names too. A dependency with no
  bindings no longer gets an upstream to a service that was never registered.
- On Nomad in `raw_exec` mode, a deployed app didn't start, or didn't change. The job ran
  `local/<service>`, but a .NET app's executable is named after its assembly; a zip made on
  Windows carries no executable bit; and `deployify package` only found output published with no
  runtime (`bin/Release/net*/publish`). `package` uploaded `<service>-<tag>.zip`, so with the
  same tag (`latest` by default) it replaced the zip in place: the job didn't change, so Nomad
  didn't redeploy, and a rollback ran the new build. Nothing checked what the nodes downloaded,
  although `raw_exec` runs it unsandboxed. `package` now publishes each project itself
  (`--runtime`, default `linux-x64`, self-contained), adds a `deployify-start.sh` launcher that
  the job runs with `/bin/sh`, names each zip after its content's hash, and saves its SHA-256 as
  `serviceOverrides.<name>.artifactChecksum`, which the job's artifact checks. `--publish-dir`
  still takes your own output (one subfolder per service when there are several projects), and
  `--image-tag` no longer changes the environment's image tag. Container resources, which
  `raw_exec` can't run, now get a warning.
- On Nomad, every Docker task used host networking and a fixed host port. A canary needed the same
  port on another node, so on a cluster without a spare node a canary or blue-green rollout
  waited out Nomad's 15-minute progress deadline and failed. Two containers that listen on the
  same port (two Redis) never fit on one node, and every service, databases included, listened on
  every interface of its node. Docker and Podman tasks now get dynamic host ports mapped to their
  container ports. Each service registers its host ports as `deployify-port-<label>` tags, and the
  template that fills in another service's address now takes its port from the same registration.
  `internalHostNetwork` puts the ports of bindings that the AppHost doesn't mark external on a
  Nomad client host network of that name. A service with a Dapr sidecar, `"fixedPorts": true`,
  `"registerServices": false` or `raw_exec` keeps fixed ports, and Deployify now refuses canary
  and blue-green for it instead of letting the rollout time out. Anything that reached a service
  on its fixed port, such as a load balancer, needs `"fixedPorts": true` or the service catalog.
  The first `apply` after upgrading rolls out every Docker job once.
- On Nomad and Nomad + Consul, volumes were ignored: a resource's `WithVolume` or `WithDataVolume`
  never reached its job, so a database kept its data only until its allocation was replaced or
  moved. Each volume now becomes a Nomad host volume of the same name that the job mounts, which
  keeps the service on the node that holds its data. `apply` creates missing host volumes (Nomad
  1.10 or later) unless `createVolumes` is `false`, `destroy --volumes` deletes them, and a
  service with a writable volume refuses canary and blue-green. Bind mounts are left out with a
  warning. `init` now writes `createVolumes` into the target's settings.
- On Nomad and Nomad + Consul, registry credentials went to the wrong images. With
  `registryUsername` and `registryPassword` set, Aspire's container images
  (`docker.io/library/postgres:…`) got the credentials of the registry in `containerRegistry`,
  which Docker Hub turns down even for a public image, so they failed to pull. Images on
  `ghcr.io`, `gcr.io` and `quay.io` counted as public and got no credentials, so private images
  there failed to pull too. The credentials now go to every image on the registry they are for
  (`registryServer`, otherwise `containerRegistry`'s registry, otherwise Docker Hub) and to no
  other. Images on a private registry that `containerRegistry` doesn't name need `registryServer`.
- On Nomad and Nomad + Consul, changed secrets reached the running allocations at once: `apply`
  overwrote the job's Nomad Variable before submitting the job, so every running allocation
  restarted together with the new values and the old image, skipping the rolling update and any
  canaries, while `plan` reported the job as unchanged. When Nomad's `auto_revert` then reverted a
  failed deployment, the old version kept the new secrets. A job's secrets are now kept as
  revisions in its variable (`r<n>__<KEY>`), and each job version reads its own: new secrets are
  added next to the ones the running version reads, `plan` shows the job as changed, and a
  reverted version finds its old secrets. The newest 5 revisions are kept, plus any the running
  version still reads. The first `apply` after upgrading rolls out every job that has secrets
  once. A job file's template names its revision with a placeholder that `plan` and `apply` fill
  in, so a job file with secrets can no longer be run by hand with `nomad job run -json`.
- On Nomad, Dapr sidecars run on the host network, but their ports weren't reserved: every
  sidecar without ports from the AppHost listened on 3500, 50001 and metrics port 9090, so a
  second Dapr service on the same node, or a second allocation of one, failed to start, and Nomad
  could place anything else on those ports. Each sidecar now gets its own HTTP, gRPC and metrics
  ports (from `dapr.daprHttpPort`, `dapr.daprGrpcPort` and 9090 upward, keeping any the AppHost
  sets), the job reserves them, and the app gets `DAPR_HTTP_PORT` and `DAPR_GRPC_PORT` (unless it
  sets them itself) so the Dapr SDK finds its sidecar. Nomad + Consul sidecars get the same ports
  and variables, and both pass `--metrics-port`.
- On Nomad and Nomad + Consul, `dapr.componentsPath` and `dapr.configPath` were passed to daprd as
  paths inside its container, where nothing was mounted. A path that starts with `/` is now a path
  on the Nomad clients, bind-mounted read-only into the sidecar (with Docker, the clients' Docker
  plugin needs `volumes { enabled = true }`). Any other path is a folder (or, for the
  configuration, a file) next to `deployify-state.json`: its `.yaml` and `.yml` files are shipped
  in the job and written into the sidecar as they are. A folder or file that doesn't exist stops
  `generate`, `plan` and `apply`.
- On Nomad and Nomad + Consul, secrets and variables holding another service's address could
  reach the app changed, or stop the task from starting. Nomad reads them from an env file, where
  Deployify wrote the values as they were: a `#` cut the value short, quotes were removed, spaces
  at either end were dropped, and a newline failed the task. A secret that also held another
  service's address (a connection string with `{pg.bindings.tcp.host}`, say) failed the task
  every time, because the template passed the variable's item, not its text, to `replaceAll`.
  Each value is now written as a quoted string (`toJSON`), so it arrives exactly as set. A name
  that Nomad can't read from an env file (`my-var`, say) now stops `generate`, `plan` and `apply`
  with a message naming it, where it used to fail the task.
- On Nomad and Nomad + Consul, a run-once job's secrets stayed in Nomad after the run, in
  `nomad/jobs/<job>`, also once the job was removed from the AppHost: the batch job doesn't carry
  Deployify's managed marker, so neither prune nor destroy cleaned it up. Each run now deletes the
  variable once it has ended, whether it succeeded, failed or timed out. A run that's cancelled
  leaves it, since the job may still start; the next run deletes it. Variables left by earlier
  runs of a job that is no longer in the AppHost have to be deleted by hand.
- On Nomad and Nomad + Consul, a run-once job that ran twice within the same second with the same
  secrets didn't run the second time, and apply reported the earlier run's result. The run ID was
  the time to the second, so the job was registered unchanged and Nomad made no new version. Run
  IDs now end in a random part.
- Nomad's raw_exec artifact stores:
  - **GCS:** `gcsCredentialsFile` had no effect. It was passed as `GOOGLE_APPLICATION_CREDENTIALS`,
    which `gcloud` doesn't read, so `package` uploaded as whichever account `gcloud` was logged in
    as. The key's service account is now activated in a gcloud configuration of its own, which
    leaves your own login alone, and a relative path is relative to `deployify-state.json`'s folder.
  - **Azure Blob:** the job got the blob's plain URL, which Nomad can't download from a private
    container. It now gets a read-only SAS URL for that blob, valid for `azureSasExpiryDays` (365
    days by default; at most 7 when signed with an `az login`). `0` keeps the plain URL, for a
    container that allows anonymous reads.
  - **HTTP, Nexus, Artifactory:** the credentials only uploaded; Nomad's clients download without
    them. `package` now tries an anonymous download and warns, naming the host, when the store
    turns it down: allow anonymous reads, or give the Nomad clients a `.netrc` entry for it.
- On Nomad and Nomad + Consul, `plan` and `diff` reported every service as new when Nomad couldn't
  be reached (a wrong address, a network outage, a refused TLS connection), so the plan looked
  like a first deploy and `plan --output json` listed them all under `create`. They now report
  every service as unknown, with the reason (`could not reach Nomad at …`), and propose nothing
  for removal, as the other targets do.
- On Nomad and Nomad + Consul, `apply` replaced a job of the same name that Deployify didn't create
  (another team's job in the namespace), and marked it as Deployify's, so a later prune or destroy
  deleted it; a run-once job purged such a job first. Deployify now leaves a job without its
  `deployify-managed` (or run-once) meta alone: `plan` reports the service as unknown with the
  reason, `apply` refuses it, and the run-once job doesn't run. To hand such a job to Deployify,
  add `deployify-managed = "true"` to its meta.
- `validate` on Nomad + Consul reported every job as valid when Nomad couldn't be reached, so
  `ci` went on as if validation had passed; on Nomad, `validate` stopped with an unhandled error
  instead of its table. On both, each job now gets an error saying it couldn't be validated, and
  why, so `validate` and `ci` fail with a clear reason. A job Nomad turns down (a malformed job,
  say) fails on its own, and the other jobs are still checked.
- On Argo CD and Flux, an `apply` could leave out a change and report the service as already up
  to date. A file rewritten with an equal-length change (a new version tag) within the same second
  as the last write, on a disk location the filesystem reused, looked untouched to git, which
  judges files by size and times. Deployify now has git re-read the files of the environment's
  folder before committing.
- `argocd.namespace`, `flux.namespace`, `flux.sourceName` and `flux.secretRef` were written into
  the controller's objects as given, so a typo could change what the YAML said or reach kubectl as
  an option. Generate, apply, destroy and `ping` now refuse a value that isn't a Kubernetes name
  (a namespace: lowercase letters, digits and `-`; an object name may also have `.`) and name the
  setting.
- On Argo CD and Flux, environments with nested paths in the same repository (`deployify` and
  `deployify/staging`) got in each other's way: the outer one listed the inner one as a service
  (in its root `kustomization.yaml`, as removed in `plan`, and in the prune safety count), and a
  service named like the inner environment's folder replaced it. A folder holding another
  environment is no longer taken for a service, apply and destroy refuse to replace or delete one,
  and apply refuses a path inside another environment's service folder.
- On Argo CD and Flux, an `apply` that changed a service's Secret and then failed before pushing
  (someone else pushed first, say) left the new values in the cluster, where the old pods read them
  on their next restart. It now puts each changed Secret back as it was, also when the run is
  cancelled.
- On Flux, `destroy` and `apply --prune` reported a service removed while it kept running when its
  Kustomization had `prune` off (`flux.prune: false`): deleting such a Kustomization leaves what it
  applied in the cluster. They now refuse that service and change nothing, saying to set
  `flux.prune` to `true` and apply first.
- On Argo CD and Flux, a `plan`, `diff` or `drift` that ran while an `apply` was working in the same
  clone could reset the apply's changes before it committed them, so the apply reported success with
  nothing deployed (or failed on git's `index.lock`). The control plane's previews and drift checks
  made this likely. Every command now takes a lock on the clone (`{checkoutDirectory}.lock`, beside
  it) for as long as it uses it, and waits up to ten minutes while another run has it.
- A run that lost its state lock kept deploying. When the lock couldn't be renewed (the state
  backend was unreachable, say) another run could take it over once it expired, and both deployed
  to the same environment at once; only their state writes were kept apart. Now `apply`, `ci`,
  `destroy`, `rollback`, `promote`, `state adopt`, `state push` and `aspire deploy` stop as soon as
  another run takes the lock over, or when it gets within a sixth of `LockTtlSeconds` of expiring
  unrenewed, and say why.
- The DigitalOcean target's `deployify graph` drew its arrows backward: it reported each
  component as a dependency of the databases and services it uses. Its edges now point from
  what a component uses to the component, as on every other target.
- On Kubernetes and OVHcloud, `generate` and `plan` now delete an `ingress.yaml` left in the
  output folder by an earlier run when the service no longer gets an Ingress, for example after
  `ingressBaseDomain` was removed. `apply` used to apply the stale file.
- IIS: pruning old releases no longer deletes the release a rollback needs. After a rollback left an
  older release running, the next deploy kept the newest releases by date and could remove the one
  that had just been running; the release that ran before the current one is now always kept.
- `deployify init` ends with the commands to run next for the environment it set up (`publish`,
  `plan`, `apply`) instead of an outdated list of targets.
- The plugin index orders pre-release versions by SemVer: numeric parts compare as numbers, so
  `1.0.0-beta.10` is newer than `1.0.0-beta.2` and `plugin install` picks it.
- `env list` shows the address (or context, project, region) of every environment again. It
  looked the key up with its case, and found nothing in files written by `init` and `env`,
  which write `Address`.
- Keys in `deployify-state.json` are case-insensitive, as the stability policy says. A file
  written in camelCase, like the examples in the docs, used to load as if it had no
  environments, and `TargetConfig` sections were only found in lower case. A file that sets the
  same key twice in different case is now refused with a message naming it, instead of one of
  them winning.
- Console output when Deployify runs without a terminal.
- Escaping of parameter values and in console output.
- `init`, including how it handles secrets.
- `ci` publishing and image tag checks.
- Nomad services that referred to each other through `localhost`.
- A parameter without a value no longer deploys its placeholder (`{name.inputs.value}`) as the
  value. When a deployed service uses it, `plan` and `generate` exit 1 and `apply`, `ci` and
  `aspire deploy` stop, on every target.

### Security

- IIS and Host: a release's fingerprint holds a slow, salted digest of the secret values (PBKDF2-SHA256, 600,000 rounds, salted with
  the environment and service) instead of the values themselves ([#100](https://github.com/lv3rmeulen/Deployify/issues/100)). The
  fingerprint is readable by every user on the server and part of release names, and with a fast hash anyone could test guesses for
  a weak secret offline. Fingerprints change, so **every site and service is deployed again once**, as a new release.
- IIS and Host: the PowerShell script is written to a new folder that only the current user can open, for every run, and removed
  afterward ([#95](https://github.com/lv3rmeulen/Deployify/issues/95)). It used to go to a shared `deployify` folder in the temp folder
  under a name that was the same for everyone, and a file already there was run as is. On a shared Linux machine, another user could
  put their own script there, and it got the WinRM password and every secret. A second user on the same machine also couldn't deploy.
- Host: on Linux, units set `NoNewPrivileges=yes`, so code running in a service can no longer use the deploy user's `sudo` rights
  to start a unit as root ([#152](https://github.com/lv3rmeulen/Deployify/issues/152)). They also set `ProtectSystem=full` and
  `PrivateTmp=yes`. **An app that writes to `/usr`, `/boot` or `/etc`, or shares files with other programs through `/tmp`, stops
  working.** Every service restarts once at its next deploy, because its unit changes.
- Host: on Windows, the releases folder of each service is closed to everyone but Administrators and SYSTEM, and the service's account
  can only read and run it ([#151](https://github.com/lv3rmeulen/Deployify/issues/151)). It used to inherit the root's permissions, and
  `C:\` lets every signed-in user modify what is created below it, so anyone who could sign in could replace the executable a
  service runs. Services deployed before are fixed at their next deploy.
- Aspire Dashboard: the port that takes telemetry is no longer an external endpoint
  ([#53](https://github.com/lv3rmeulen/Deployify/issues/53)). It has no authentication, and Docker Compose published it on every
  address of the Docker host. **Anything outside the deployment that sends telemetry to it stops working**; on Compose,
  `compose.publishInternalPorts` publishes it on `127.0.0.1`. On Railway, remove the TCP proxy an earlier deploy made for
  it by hand.
- Docker Compose: the `.env` files that hold secrets are owner-only from the moment they exist
  ([#19](https://github.com/lv3rmeulen/Deployify/issues/19)); before, a file was written first and restricted afterward,
  so others could read it in between. The files of a service no longer in the AppHost, with its secrets, are now
  deleted, and so is an `.env` file nothing uses any more (after switching `generateEnvFile`, say). The same goes for
  the rollback files that hold a service's environment.
- Docker Compose publishes only the endpoints the AppHost marks external (`WithExternalHttpEndpoints()`, `isExternal: true`)
  on the Docker host. Before, it published every endpoint on every address, a database's too, and Docker's own firewall
  rules put them past a host firewall such as ufw. **The next apply takes the other ports off the host**: services still
  reach them by name over the project network, but a tool on the host or another machine that connected to one can't.
  To reach them from the host, set `compose.publishInternalPorts` to `true`: they are then published on `127.0.0.1`
  only. `deployify explain` shows which ports are published. See [ports](https://lv3rmeulen.github.io/Deployify/targets/compose/#ports).
- `deployify dashboard` only listens on the address and port it's given. Its resource server also read
  `Kestrel` endpoints from an `appsettings.json` in the current folder and from `Kestrel__*` environment
  variables, so it could listen on more (also where other machines can connect) without saying so. That went
  around the rule that `--unsecured` is for loopback addresses only.
- On OpenShift, environments that log in to the same server with different tokens shared one
  kubeconfig (`{server}.kubeconfig`), so one could deploy, read or destroy as the other: in one
  run that covers several environments (`drift`, `env expire`), only the first environment's token
  was written, and two runs at once on one machine overwrote each other's. The kubeconfig is now
  named after the server and a fingerprint of its token and TLS settings. Two environments with
  different tokens that set the same `openshift.kubeconfigPath` now stop with an error instead.
- On OpenShift, the kubeconfig Deployify writes to log in with `openshift.server` and a token
  stayed on disk after the run, token included. Each run now writes a file of its own,
  `{server}-{fingerprint}-{process}.kubeconfig`, and deletes it when it ends. The next run deletes
  files left by runs that were killed or crashed, and, once they're a day old, the
  `{server}.kubeconfig` files earlier versions wrote. A kubeconfig at `openshift.kubeconfigPath` is
  left alone.
- The Kubernetes target's API fallback no longer logs the API's error responses, which can echo
  the object sent, an inline Secret's values included. An error now carries the API's own message,
  and for a Secret only the HTTP status.
- On Nomad and Nomad + Consul, the registry password (`registryPassword`) was written into the
  job when it was sent to Nomad, so anyone who could read the job (`nomad job inspect`, the UI)
  could read it. The task now reads it when it pulls, with a `secret` block, from the Nomad
  Variable `nomad/jobs/<job>/<job>`, which `apply` writes; the job only says
  `${secret.registry.password}`. This needs Nomad 1.11 or later: on an older Nomad, `plan` and
  `apply` stop and say to set the new `registryAuth` setting to `JobSpec` (the old behavior) or
  `Client` (credentials in the Nomad clients' plugin configuration, with no `auth` block in the
  job). A password Nomad's secret block can't pass on as it is (with `#`, a quote, a control
  character or a space at either end) is refused in the same way. Jobs with registry
  credentials roll out once, and destroy deletes the new variable with the job's others.
- On Nomad + Consul, every service's ports were also published on its node, on a dynamic host
  port, so anyone who could reach the node could connect to the service directly and get around
  Consul Connect's mTLS and intentions. The jobs no longer map any port to the host: the Connect
  sidecar is the only way in, and from outside the mesh only the ingress gateway
  (`enableIngressGateway`) reaches a service. TCP health checks now connect to the allocation's
  own address (`address_mode = "alloc"`), which only its node can reach; HTTP checks still go
  through the sidecar.
- The Argo CD and Flux targets keep their default clone in the user's local application data
  (`~/.local/share/deployify/gitops` on Linux, `%LOCALAPPDATA%\deployify\gitops` on Windows),
  created readable by its owner only, instead of the temp folder, which every user of a Linux
  machine can write to: another user could create the clone's folder first, with git settings of
  their own. Existing clones in the temp folder are no longer used; the first run clones again.
- The Argo CD and Flux targets refuse a `gitops.repoUrl` or `gitops.branch` that git would read as
  an option (one starting with `-`, such as `--upload-pack=<command>`, which runs a program), and
  only pass commit ids to git from the rollout journal and the controller's status. `git clone` and
  `git ls-remote` take the URL after `--`.
- The Argo CD and Flux targets refuse a `gitops.repoUrl` that holds a password or token
  (`https://user:token@host/…`), which was committed to the repository in the Application or
  GitRepository, applied to the cluster and printed in messages. The error shows the URL with the
  password as `***`; `explain` and `destroy` do too.
- The host target and the `Sftp` file transport (`host.files`, `iis.files`) passed host names to
  `ssh`, `scp` and `sftp` in a place where a name starting with `-` was read as an option, so a
  host such as `-oProxyCommand=...` in the configuration ran a command on the machine running
  Deployify. `validate` and `plan` now reject a host name that starts with `-` or has a space or
  control character in it, and Deployify ends the options with `--` before the host.

## 1.0.0-alpha.16 and earlier

Pre-releases, not listed individually.

[Unreleased]: https://github.com/lv3rmeulen/Deployify/compare/v1.0.0-alpha.16...HEAD
