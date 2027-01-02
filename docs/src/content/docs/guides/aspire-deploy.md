---
title: "Running from aspire deploy"
description: "Use Deployify as a step in Aspire's own deployment pipeline."
---

:::tip
The [`aspire-deploy` sample](https://github.com/lv3rmeulen/Deployify/tree/main/samples/aspire-deploy) is a runnable AppHost wired up this way.
:::

`Deployify.Hosting` plugs Deployify into Aspire's deployment pipeline, so `aspire deploy` runs it
like any other deployment integration. Reference it from the AppHost and add one line:

```csharp
builder.AddDeployify();
```

`aspire deploy` then runs a `deployify-deploy` step after Aspire's `publish-manifest` step. It uses
the manifest Aspire just wrote and does what `deployify apply` does for the active environment:
plan, ask for approval, publish project images, record state, and apply (health-gated where the
target supports it). In CI, set `Deployify__AutoApprove=true`; other settings (`Environment`,
`ImageTag`, `Publish`, …) work the same way; see [Details](#details) below.

```
aspire deploy --list-steps   # publish-manifest → deployify-deploy → deploy
```

To remove services that left the manifest after a deploy, as `deployify apply --prune` does,
set `Deployify__Prune=true`; see [Pruning](#pruning).

## Details

Run `deployify init` once first, so the AppHost has a `deployify-state.json`.

```
aspire deploy --list-steps                         # publish-manifest → deployify-deploy → deploy
aspire deploy                                      # asks before deploying
Deployify__AutoApprove=true aspire deploy --non-interactive   # CI
aspire do deployify-deploy                         # just this step
```

## Settings

Set in code, or per run through configuration under `Deployify:` (environment variables
`Deployify__…`), which wins:

| Option | Key | Default |
|---|---|---|
| `Environment` | `Deployify:Environment` | the state file's active environment |
| `ProjectPath` | `Deployify:ProjectPath` | AppHost directory (state file searched upward) |
| `Target` | `Deployify:Target` | the environment's target |
| `Publish` | `Deployify:Publish` | `true` — Deployify builds and pushes project images |
| `ImageTag` | `Deployify:ImageTag` | the environment's `ImageTag`; when that is `latest` (or empty) and the run publishes, the commit SHA, as with `deployify ci` |
| `AllowMutableTag` | `Deployify:AllowMutableTag` | `false`; when `true`, a run that publishes may use `latest` when no commit SHA is available, or when `ImageTag` asks for it, instead of stopping |
| `RequireDigest` | `Deployify:RequireDigest` | `false`; when `true` and the run doesn't publish, a built image with no published digest for its tag stops the run instead of being deployed by tag |
| `RequireSignature` | `Deployify:RequireSignature` | `false`; when `true`, every built image must be pinned by digest and have a cosign signature the environment's [`signing` settings](/Deployify/guides/publishing-images/#requiring-signatures) trust, or the run stops before deploying. Needs cosign |
| `HealthGate` | `Deployify:HealthGate` | `true` |
| `AutoRollback` | `Deployify:AutoRollback` | `true` |
| `HealthTimeout` | `Deployify:HealthTimeoutSeconds` | 10 minutes |
| `AutoApprove` | `Deployify:AutoApprove` | `false`; without it, a run that can't ask fails |
| `Prune` | `Deployify:Prune` | the environment's `"Prune"` setting in deployify-state.json (`false` unless set); when `true`, services that left the manifest are removed after a successful deploy, as with `deployify apply --prune` (see [Pruning](#pruning)) |
| `ForcePrune` | `Deployify:ForcePrune` | `false`; when `true`, a prune that would remove every service, or more than half of them, runs instead of being refused |
| `Strict` | `Deployify:Strict` | `false`; when `true`, a manifest resource Deployify can't deploy stops the run even if nothing depends on it (see [ignored resources](/Deployify/reference/state-file/#ignored-resources)) |
| `AllowUnverifiedPlugins` | `Deployify:AllowUnverifiedPlugins` | `false`; when `true`, a plugin target that [deployify-plugins.lock.json](/Deployify/extending/plugins/#lock-plugins) has no hash for starts with a warning instead of stopping the run |

```csharp
builder.AddDeployify(configure: o =>
{
    o.Environment = "prod";
    o.Publish = false;      // images are built elsewhere
    o.RequireDigest = true; // and must be pinned by digest
});
```

### Image tags

A run that publishes tags its images the way `deployify ci` does: `ImageTag` wins, and a tag of
`latest` (or no tag) is replaced with the commit SHA, from the CI system's commit variable
(`GITHUB_SHA` and the like) or from `git` when the working tree is clean. Every build then pushes
a new image, so a rollback can return to the previous one. With no SHA available the run stops;
set `ImageTag`, or `AllowMutableTag` to publish `latest` anyway.

A run that doesn't publish deploys the tag it's given. With `RequireDigest`, each built image must
have a digest recorded for that tag in this environment, by `deployify publish` or
`deployify promote`, and is deployed by that digest:

```bash
deployify publish --image-tag "$GITHUB_SHA"
Deployify__Publish=false Deployify__ImageTag="$GITHUB_SHA" Deployify__RequireDigest=true \
  Deployify__AutoApprove=true aspire deploy --non-interactive
```

With `RequireSignature`, each built image must also carry a signature the environment trusts, as
with `deployify apply --require-signature`. A run that doesn't publish checks the signatures before
planning; one that publishes (and signs, with `signing.enabled`) checks the images it pushed right
after publishing, before anything is recorded or deployed. It implies `RequireDigest`.

### Pruning

With `Prune` on, or `"Prune": true` on the environment in deployify-state.json, a successful deploy
is followed by a prune, as with `deployify apply --prune`: services that left the manifest are
removed, if they are in this environment's state and the target still marks them as Deployify's.

```bash
Deployify__Prune=true Deployify__AutoApprove=true aspire deploy --non-interactive
```

The prune runs only after the deploy succeeded, and never from a guess: when the plan couldn't
check a service, or the target can't list what it manages, nothing is removed. A prune that would
remove every service, or more than half of them, is refused unless `ForcePrune` is set. A refused
prune, or one that stops at a service it can't remove, fails the `deployify-deploy` step; what
was deployed stays deployed, and the next run continues the prune. `Deployify:Prune=false` turns
it off for one run on an environment that prunes.

## Notes

- Parameter values come from Deployify (state, `Parameters__*` environment variables, secret
  backends), as with the CLI — not from Aspire's parameter prompts, so generated passwords stay the
  ones Deployify already stored.
- When no `--output-path` is given, the integration pins Aspire's output folder to the default
  (`<AppHost>/aspire-output`) so the manifest is written where the step reads it.
- `AddDeployify()` adds a `deployify.v0` entry to the manifest listing the AppHost's `WaitFor` and
  `WaitForCompletion` calls, which Aspire's manifest leaves out. Deployify runs every resource
  another one waits for with `WaitForCompletion` as a [run-once job](/Deployify/guides/jobs/), from
  `aspire deploy` and from its own CLI alike. Tools other than Deployify that read the manifest
  see an extra resource of a type they don't know.
- `WithDeployifyContainerApp()` gives a resource its own [settings on Azure Container
  Apps](/Deployify/targets/azure-container-apps/#settings-per-service). `AddDeployify()` writes them into the same
  manifest entry; without it, publishing stops with an error.
- `WithDeployifyKubernetes()` does the same for the targets that deploy to Kubernetes: a service's own
  [CPU, memory and pod settings](/Deployify/targets/kubernetes/#settings-per-service).
- `WithDeployifyCompose()` does the same for Docker Compose: a service's own
  [labels, limits and other fields](/Deployify/targets/compose/#settings-per-service).
- Built on Aspire's experimental pipeline APIs (`ASPIREPIPELINES001`); pinned to Aspire.Hosting 17.0.2. Use
  the same Aspire version in your AppHost (`Aspire.Hosting.AppHost`).
