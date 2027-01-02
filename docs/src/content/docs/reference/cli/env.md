---
title: deployify env
description: "Manage deployment environments."
sidebar:
  label: env
  order: 2
---

:::note
Generated from the command definitions by `tools/Deployify.DocGen`; don't edit by hand. Run `dotnet run --project tools/Deployify.DocGen` after changing a command.
:::

Manage deployment environments.

```
deployify env <command>
```

## `env list`

List all configured environments.

```
deployify env list [options]
```

**Options**

| Option | Description | Default |
|---|---|---|
| `--project-path`, `-p` | Path to the Aspire AppHost .csproj or its directory. | current directory |

## `env use`

Switch the active environment.

```
deployify env use <name> [options]
```

**Arguments**

| Argument | Description |
|---|---|
| `<name>` | Environment name to switch to. |

**Options**

| Option | Description | Default |
|---|---|---|
| `--project-path`, `-p` | Path to the Aspire AppHost .csproj or its directory. | current directory |

## `env add`

Add a new environment.

```
deployify env add <name> [options]
```

**Arguments**

| Argument | Description |
|---|---|
| `<name>` | New environment name. |

**Options**

| Option | Description | Default |
|---|---|---|
| `--project-path`, `-p` | Path to the Aspire AppHost .csproj or its directory. | current directory |
| `--non-interactive` | Disable interactive prompts; fail on missing required values. | `false` |
| `--target` | Deployment target: nomad \| kubernetes \| helm \| argocd \| flux \| ovhcloud \| compose \| awsecs \| azurecontainerapps \| nomadconsul \| iis \| cloudrun \| host \| openshift, or the ID of a plugin target. Required unless --extends is given. |  |
| `--extends` | Build on another environment: start from its settings and keep only what differs. Takes the target and settings given here as overrides; no prompts. |  |
| `--abstract` | Only hold settings for other environments to extend; it can't be deployed or made active. | `false` |
| `--activate` | Set as active after adding. | `false` |
| `--container-registry` | Container registry. |  |
| `--image-tag` | Default image tag. |  |
| `--container-os` | Target OS for container images (e.g. linux). |  |
| `--container-arch` | Target CPU architecture: x64 \| arm64 \| arm. |  |
| `--nomad-address` | Nomad address. |  |
| `--nomad-namespace` | Nomad namespace. |  |
| `--nomad-datacenter` | Nomad datacenter. |  |
| `--nomad-token` | Nomad ACL token as env:NAME. Default: NOMAD_TOKEN at run time. |  |
| `--kubernetes-context` | kubectl context. |  |
| `--kubernetes-namespace-prefix` | Namespace prefix. |  |
| `--kubernetes-ingress-domain` | Ingress base domain. |  |
| `--compose-project` | Docker Compose project name. |  |
| `--compose-restart` | Restart policy. |  |
| `--allow-plaintext-secrets` | Allow secret flags (tokens, passwords) to take literal values, which are saved as plain text in deployify-state.json. By default they must be env:NAME references. | `false` |

## `env set`

Update settings on an existing environment.

```
deployify env set <name> [options]
```

**Arguments**

| Argument | Description |
|---|---|
| `<name>` | Environment to update. |

**Options**

| Option | Description | Default |
|---|---|---|
| `--project-path`, `-p` | Path to the Aspire AppHost .csproj or its directory. | current directory |
| `--container-registry` | Update container registry. |  |
| `--image-tag` | Update default image tag. |  |
| `--container-os` | Target OS for container images (e.g. linux). |  |
| `--container-arch` | Target CPU architecture: x64 \| arm64 \| arm. |  |
| `--nomad-address` | Update Nomad address. |  |
| `--nomad-token` | Update the Nomad token reference (env:NAME). |  |
| `--nomad-namespace` | Update Nomad namespace. |  |
| `--nomad-job-prefix` | Update what goes before the job names, on Nomad and Nomad + Consul: services run as {prefix}-{service}. Lowercase letters, digits and '-' (empty string to remove). |  |
| `--nomad-datacenter` | Update Nomad datacenter. |  |
| `--nomad-registry-username` | Docker registry username (empty string to remove). |  |
| `--nomad-registry-password` | Docker registry password or token as env:NAME (empty string to remove). |  |
| `--nomad-register-services` | Enable (true) or disable (false) service registration. |  |
| `--nomad-service-provider` | Service provider: nomad \| consul. |  |
| `--nomad-health-check-path` | HTTP path for service health checks. |  |
| `--aca-app-prefix` | Update what goes before the Container App names, on Azure Container Apps: services run as {prefix}-{service}. Lowercase letters, digits and '-' (empty string to remove). |  |
| `--cloudrun-service-prefix` | Update what goes before the Cloud Run service and job names: services run as {prefix}-{service}. Lowercase letters, digits and '-' (empty string to remove). |  |
| `--kubernetes-namespace-prefix` | Update the Kubernetes namespace prefix: services go in {prefix}-{service}. Lowercase letters, digits and '-'. |  |
| `--kubernetes-ingress-host-suffix` | Update what follows the service name in Ingress and Route hosts ({service}{suffix}.{domain}), such as -pr-42 (empty string to remove). |  |
| `--deploy-dashboard` | Enable (true) or disable (false) the Aspire Dashboard. |  |
| `--dashboard-tag` | Image tag for the Aspire Dashboard. |  |
| `--dashboard-port` | Host port for the dashboard UI. |  |
| `--dashboard-otlp-port` | Host port for the OTLP gRPC endpoint. |  |
| `--dashboard-token` | Browser auth token as env:NAME (empty string to remove). |  |
| `--deploy-dapr` | Enable (true) or disable (false) Dapr sidecar injection. |  |
| `--dapr-version` | Dapr sidecar image tag. |  |
| `--dapr-components-path` | Path to Dapr components directory. |  |
| `--dapr-config-path` | Path to Dapr config file. |  |
| `--dapr-log-level` | Dapr sidecar log level. |  |
| `--allow-plaintext-secrets` | Allow secret flags (tokens, passwords) to take literal values, which are saved as plain text in deployify-state.json. By default they must be env:NAME references. | `false` |

## `env remove`

Remove an environment.

```
deployify env remove <name> [options]
```

**Arguments**

| Argument | Description |
|---|---|
| `<name>` | Environment to remove. |

**Options**

| Option | Description | Default |
|---|---|---|
| `--project-path`, `-p` | Path to the Aspire AppHost .csproj or its directory. | current directory |
| `--force` | Skip confirmation prompt. | `false` |

## `env expire`

Destroy the environments whose Ttl has run out since their last deploy. --dry-run lists them.

```
deployify env expire [options]
```

**Options**

| Option | Description | Default |
|---|---|---|
| `--project-path`, `-p` | Path to the Aspire AppHost .csproj or its directory. | current directory |
| `--allow-unverified` | Start target plugins that deployify-plugins.lock.json has no hash for, with a warning each time (a plugin whose files don't match its locked hash is still refused). Run 'deployify plugin lock' instead to verify them. | `false` |
| `--dry-run` | Simulate the operation without making changes. | `false` |
| `--volumes` | Also remove the expired environments' data (volumes, databases), as destroy --volumes does. | `false` |
| `--keep-secrets` | Keep the services' platform-side secrets, as destroy --keep-secrets does. | `false` |
| `--auto-approve` | Destroy the expired environments without asking. Required when there is no interactive terminal. | `false` |

