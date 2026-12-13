---
title: deployify apply
description: "Deploy to the target."
sidebar:
  label: apply
  order: 6
---

:::note
Generated from the command definitions by `tools/Deployify.DocGen`; don't edit by hand. Run `dotnet run --project tools/Deployify.DocGen` after changing a command.
:::

Deploy to the target.

```
deployify apply [options]
```

**Options**

| Option | Description | Default |
|---|---|---|
| `--project-path`, `-p` | Path to the Aspire AppHost .csproj or its directory. | current directory |
| `--env`, `-e` | Environment to use, overriding the active environment (e.g. local, prod). |  |
| `--target`, `-t` | Deployment target: nomad \| kubernetes \| helm \| argocd \| flux \| ovhcloud \| compose \| awsecs \| azurecontainerapps \| nomadconsul \| iis \| cloudrun \| host \| openshift, or the ID of a plugin target. |  |
| `--allow-unverified` | Start target plugins that deployify-plugins.lock.json has no hash for, with a warning each time (a plugin whose files don't match its locked hash is still refused). Run 'deployify plugin lock' instead to verify them. | `false` |
| `--dry-run` | Simulate the operation without making changes. | `false` |
| `--strict` | Fail when the manifest has resources Deployify won't deploy, even if nothing depends on them (list the ones you expect under ignoreResources). | `false` |
| `--auto-approve` | Skip confirmation prompt. | `false` |
| `--image-tag`, `-i` | Deploy this image tag instead of the environment's configured tag, for example one promoted from another environment. |  |
| `--require-digest` | Fail instead of deploying a built image by tag when no published digest is recorded for it (for example after 'deployify promote'). | `false` |
| `--require-signature` | Fail unless every image the environment builds is pinned by digest and has a cosign signature that the environment's signing settings trust (signing.publicKey, or signing.identity and signing.issuer). Needs cosign. | `false` |
| `--expect-fingerprint` | Refuse to start unless what this run would do has the fingerprint given: the 'fingerprint' that 'plan --output json' (for apply), 'promote --dry-run --output json' (for promote) or 'rollback --dry-run --output json' (for rollback) reported. Holds an approved run to what was previewed. |  |
| `--no-health-gate` | Deploy without waiting for services to become healthy and without automatic rollback. | `false` |
| `--no-rollback` | Wait for health, but leave a failed deployment in place instead of rolling it back. | `false` |
| `--health-timeout` | Seconds each service may take to become healthy before the rollout fails (default: 600). | `600` |
| `--rollback-timeout` | Seconds the whole rollback may take (default: 900). | `900` |
| `--prune` | After a successful deploy, remove services that are no longer in the manifest (only ones Deployify deployed and still marks as its own). | `false` |
| `--force-prune` | Prune even when it would remove more than half of the services, or all of them. | `false` |

