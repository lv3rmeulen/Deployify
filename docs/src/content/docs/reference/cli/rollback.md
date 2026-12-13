---
title: deployify rollback
description: "Undo a rollout: restore the revisions that ran before it."
sidebar:
  label: rollback
  order: 20
---

:::note
Generated from the command definitions by `tools/Deployify.DocGen`; don't edit by hand. Run `dotnet run --project tools/Deployify.DocGen` after changing a command.
:::

Undo a rollout: restore the revisions that ran before it.

```
deployify rollback [options]
```

**Options**

| Option | Description | Default |
|---|---|---|
| `--project-path`, `-p` | Path to the Aspire AppHost .csproj or its directory. | current directory |
| `--env`, `-e` | Environment to use, overriding the active environment (e.g. local, prod). |  |
| `--target`, `-t` | Deployment target: nomad \| kubernetes \| helm \| argocd \| flux \| ovhcloud \| compose \| awsecs \| azurecontainerapps \| nomadconsul \| iis \| cloudrun \| host \| openshift, or the ID of a plugin target. |  |
| `--allow-unverified` | Start target plugins that deployify-plugins.lock.json has no hash for, with a warning each time (a plugin whose files don't match its locked hash is still refused). Run 'deployify plugin lock' instead to verify them. | `false` |
| `--require-signature` | Fail unless every image the environment builds is pinned by digest and has a cosign signature that the environment's signing settings trust (signing.publicKey, or signing.identity and signing.issuer). Needs cosign. | `false` |
| `--expect-fingerprint` | Refuse to start unless what this run would do has the fingerprint given: the 'fingerprint' that 'plan --output json' (for apply), 'promote --dry-run --output json' (for promote) or 'rollback --dry-run --output json' (for rollback) reported. Holds an approved run to what was previewed. |  |
| `--dry-run` | Simulate the operation without making changes. | `false` |
| `--output`, `-o` | Output format: text \| json. With json, stdout gets one JSON document (see the JSON output reference) and the human-readable output goes to stderr. | `Text` |
| `--rollout` | Id of the rollout to undo (see 'deployify status'). Defaults to the latest one. |  |
| `--auto-approve` | Roll back without asking for confirmation. Required when there is no interactive terminal. | `false` |
| `--health-timeout` | Seconds each service may take to become healthy before the rollout fails (default: 600). | `600` |
| `--rollback-timeout` | Seconds the whole rollback may take (default: 900). | `900` |

