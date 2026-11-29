---
title: deployify ci
description: "Run the full generate → validate → plan → publish → apply pipeline for CI/CD."
sidebar:
  label: ci
  order: 10
---

:::note
Generated from the command definitions by `tools/Deployify.DocGen`; don't edit by hand. Run `dotnet run --project tools/Deployify.DocGen` after changing a command.
:::

Run the full generate → validate → plan → publish → apply pipeline for CI/CD.

```
deployify ci [options]
```

**Options**

| Option | Description | Default |
|---|---|---|
| `--project-path`, `-p` | Path to the Aspire AppHost .csproj or its directory. | current directory |
| `--env`, `-e` | Environment to use, overriding the active environment (e.g. local, prod). |  |
| `--target`, `-t` | Deployment target: nomad \| kubernetes \| helm \| argocd \| flux \| ovhcloud \| compose \| awsecs \| azurecontainerapps \| nomadconsul \| iis \| cloudrun \| host \| openshift, or the ID of a plugin target. |  |
| `--allow-unverified` | Start target plugins that deployify-plugins.lock.json has no hash for, with a warning each time (a plugin whose files don't match its locked hash is still refused). Run 'deployify plugin lock' instead to verify them. | `false` |
| `--skip-validate` | Skip the validate step (useful when the cluster is not reachable during CI). | `false` |
| `--skip-apply` | Stop after plan — generate and validate but do not publish or deploy. | `false` |
| `--no-publish` | Don't build and push project images; deploy images that were published elsewhere. | `false` |
| `--image-tag`, `-i` | Tag for this run's images. Defaults to the configured tag, or the commit SHA when that is 'latest'. |  |
| `--allow-mutable-tag` | Publish and deploy with 'latest' when no commit SHA is available. Rollbacks then can't restore the previous image. | `false` |
| `--fail-on-changes` | Exit non-zero if the plan detects any create/update/delete changes (drift gating). | `false` |
| `--auto-approve` | Deploy without asking for confirmation. Required when there is no interactive terminal. | `false` |
| `--strict` | Fail when the manifest has resources Deployify won't deploy, even if nothing depends on them (list the ones you expect under ignoreResources). | `false` |
| `--require-digest` | Fail instead of deploying a built image by tag when no published digest is recorded for it (for example after 'deployify promote'). | `false` |
| `--require-signature` | Fail unless every image the environment builds is pinned by digest and has a cosign signature that the environment's signing settings trust (signing.publicKey, or signing.identity and signing.issuer). Needs cosign. | `false` |
| `--no-health-gate` | Deploy without waiting for services to become healthy and without automatic rollback. | `false` |
| `--no-rollback` | Wait for health, but leave a failed deployment in place instead of rolling it back. | `false` |
| `--health-timeout` | Seconds each service may take to become healthy before the rollout fails (default: 600). | `600` |
| `--rollback-timeout` | Seconds the whole rollback may take (default: 900). | `900` |
| `--prune` | After a successful deploy, remove services that are no longer in the manifest (only ones Deployify deployed and still marks as its own). | `false` |
| `--force-prune` | Prune even when it would remove more than half of the services, or all of them. | `false` |

