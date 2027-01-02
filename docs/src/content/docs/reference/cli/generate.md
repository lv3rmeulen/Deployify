---
title: deployify generate
description: "Generate deployment artifacts (Nomad jobs, manifests, compose files) without contacting the cluster."
sidebar:
  label: generate
  order: 3
---

:::note
Generated from the command definitions by `tools/Deployify.DocGen`; don't edit by hand. Run `dotnet run --project tools/Deployify.DocGen` after changing a command.
:::

Generate deployment artifacts (Nomad jobs, manifests, compose files) without contacting the cluster.

```
deployify generate [options]
```

**Options**

| Option | Description | Default |
|---|---|---|
| `--project-path`, `-p` | Path to the Aspire AppHost .csproj or its directory. | current directory |
| `--env`, `-e` | Environment to use, overriding the active environment (e.g. local, prod). |  |
| `--target`, `-t` | Deployment target: nomad \| kubernetes \| helm \| argocd \| flux \| ovhcloud \| compose \| awsecs \| azurecontainerapps \| nomadconsul \| iis \| cloudrun \| host \| openshift, or the ID of a plugin target. |  |
| `--allow-unverified` | Start target plugins that deployify-plugins.lock.json has no hash for, with a warning each time (a plugin whose files don't match its locked hash is still refused). Run 'deployify plugin lock' instead to verify them. | `false` |
| `--portable` | Write files that run without Deployify, to a folder of their own (&lt;outputPath&gt;-portable). Secrets are left out, for whoever runs them to fill in, so they don't need a value here. Docker Compose only. | `false` |

