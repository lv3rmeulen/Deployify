---
title: deployify init
description: "Initialize deployify in an Aspire AppHost project."
sidebar:
  label: init
  order: 1
---

:::note
Generated from the command definitions by `tools/Deployify.DocGen`; don't edit by hand. Run `dotnet run --project tools/Deployify.DocGen` after changing a command.
:::

Initialize deployify in an Aspire AppHost project.

```
deployify init [options]
```

**Options**

| Option | Description | Default |
|---|---|---|
| `--project-path`, `-p` | Path to the Aspire AppHost .csproj or its directory. | current directory |
| `--non-interactive` | Disable interactive prompts; fail on missing required values. | `false` |
| `--env-name` | Environment name. | `local` |
| `--target` | Deployment target: nomad \| kubernetes \| helm \| argocd \| flux \| ovhcloud \| compose \| awsecs \| azurecontainerapps \| nomadconsul \| iis \| cloudrun \| host \| openshift, or the ID of a plugin target. |  |
| `--container-registry` | Container registry URL. |  |
| `--image-tag` | Default image tag. | `latest` |
| `--output-path` | Output folder for artifacts. | `deployify-output` |
| `--container-runtime` | Container runtime for publishing: docker (default) \| podman. | `Docker` |
| `--container-os` | Target OS for container images (default: linux). | `linux` |
| `--container-arch` | Target CPU architecture for container images: x64 (default) \| arm64 \| arm. | `x64` |
| `--deploy-dapr` | Inject a Dapr sidecar into every service. | `false` |
| `--dapr-version` | Dapr sidecar image tag. | `latest` |
| `--dapr-http-port` | Base Dapr HTTP port. | `3500` |
| `--dapr-grpc-port` | Base Dapr gRPC port. | `50001` |
| `--dapr-components-path` | Path to Dapr components directory. |  |
| `--dapr-config-path` | Path to Dapr config file. |  |
| `--dapr-log-level` | Dapr sidecar log level. | `info` |
| `--deploy-dashboard` | Inject the Aspire Dashboard container into every deployment. | `false` |
| `--dashboard-tag` | Image tag for mcr.microsoft.com/dotnet/aspire-dashboard. | `latest` |
| `--dashboard-port` | Host port for the dashboard UI. | `18888` |
| `--dashboard-otlp-port` | Host port for the OTLP gRPC endpoint. | `18889` |
| `--dashboard-token` | Browser auth token as env:NAME (omit for unauthenticated). |  |
| `--nomad-address` | Nomad cluster address. Default: NOMAD_ADDR at run time, else http://localhost:4646. |  |
| `--nomad-token` | Nomad ACL token as env:NAME. Default: NOMAD_TOKEN at run time. |  |
| `--nomad-namespace` | Nomad namespace. | `default` |
| `--nomad-datacenter` | Nomad datacenter. | `dc1` |
| `--nomad-mode` | Nomad deployment mode: Docker (default) \| RawExec. | `Docker` |
| `--nomad-registry-username` | Docker registry username for private image pulls. |  |
| `--nomad-registry-password` | Docker registry password or access token as env:NAME. Default: DEPLOYIFY_REGISTRY_PASSWORD at run time. |  |
| `--nomad-register-services` | Register services in Nomad/Consul service catalog. | `true` |
| `--nomad-service-provider` | Service registration provider: nomad (default) \| consul. | `nomad` |
| `--nomad-health-check-path` | HTTP path for service health checks. | `/health` |
| `--kubernetes-context` | kubectl context name. |  |
| `--kubernetes-namespace-prefix` | Kubernetes namespace prefix. | `deployify` |
| `--kubernetes-ingress-domain` | Ingress base domain. |  |
| `--gitops-repo` | Config repository the GitOps controller watches (https or ssh URL). |  |
| `--gitops-branch` | Branch Deployify commits to. | `main` |
| `--gitops-path` | Folder in the repository for this environment. Default: deployify/{env}. |  |
| `--ovh-endpoint` | OVHcloud API endpoint: ovh-eu \| ovh-ca \| ovh-us. Default: OVH_ENDPOINT at run time, else ovh-eu. |  |
| `--ovh-project` | OVHcloud Public Cloud project ID. Default: OVH_CLOUD_PROJECT_SERVICE at run time. |  |
| `--ovh-cluster` | OVHcloud Managed Kubernetes cluster ID. |  |
| `--openshift-server` | OpenShift API server URL, to log in with a token. Default: the kubeconfig 'oc login' wrote. |  |
| `--openshift-token` | OpenShift token for --openshift-server, as env:NAME. Default: OPENSHIFT_TOKEN at run time. |  |
| `--openshift-route-domain` | Base domain for Route hosts. Default: hosts assigned by OpenShift. |  |
| `--iis-host` | Windows server running IIS. Default: this machine. |  |
| `--iis-transport` | How to reach --iis-host: WinRm \| Ssh. | `WinRm` |
| `--iis-user` | User to connect as. WinRM reads the password from IIS_PASSWORD. |  |
| `--iis-sites-root` | Folder on the server for the sites and their releases. | `C:\inetpub\deployify` |
| `--host-hosts` | Comma-separated machines to deploy to (host names or SSH aliases). Default: this machine. |  |
| `--host-os` | Operating system of the hosts: Linux \| Windows. Default: Linux, or this machine's OS without --host-hosts. |  |
| `--host-transport` | Windows hosts: how to reach them, WinRm \| Ssh. | `WinRm` |
| `--host-user` | User to connect as; on Linux the services run as this user too. WinRM reads the password from HOST_PASSWORD. |  |
| `--host-root` | Folder on the hosts for the services and their releases. Default: /opt/deployify or C:\deployify. |  |
| `--compose-project` | Docker Compose project name. | `deployify` |
| `--compose-restart` | Restart policy. | `unless-stopped` |
| `--ecs-region` | AWS region. | `us-east-1` |
| `--ecs-cluster` | ECS cluster name. | `deployify` |
| `--ecs-profile` | AWS CLI profile name. |  |
| `--ecs-subnets` | Comma-separated subnet IDs for Fargate tasks. |  |
| `--ecs-security-groups` | Comma-separated security group IDs. |  |
| `--ecs-execution-role` | ECS task execution role ARN. Default: the account's ecsTaskExecutionRole. |  |
| `--ecs-assign-public-ip` | Give tasks a public IP. Needed in public subnets without a NAT gateway; off by default. | `false` |
| `--aca-subscription` | Azure subscription ID. |  |
| `--aca-resource-group` | Azure resource group. | `deployify-rg` |
| `--aca-location` | Azure region. | `eastus` |
| `--aca-environment` | Container Apps environment name. | `deployify-env` |
| `--aca-acr` | Azure Container Registry login server, such as myregistry.azurecr.io. Publish creates the registry when it doesn't exist. |  |
| `--cloudrun-project` | Google Cloud project ID. |  |
| `--cloudrun-region` | Cloud Run region. | `us-central1` |
| `--cloudrun-service-account` | Service account the services run as (blank: the default compute service account). |  |
| `--nc-nomad-address` | Nomad address (Consul mesh target). Default: NOMAD_ADDR at run time, else http://localhost:4646. |  |
| `--nc-nomad-token` | Nomad ACL token as env:NAME (Consul mesh target). Default: NOMAD_TOKEN at run time. |  |
| `--nc-nomad-namespace` | Nomad namespace (Consul mesh target). | `default` |
| `--nc-datacenter` | Nomad/Consul datacenter. | `dc1` |
| `--nc-consul-address` | Consul address. Default: CONSUL_HTTP_ADDR at run time, else http://localhost:8500. |  |
| `--nc-consul-token` | Consul ACL token as env:NAME. Default: CONSUL_HTTP_TOKEN at run time. |  |
| `--nc-ingress-gateway` | Enable Consul Ingress Gateway for HTTP services. | `false` |
| `--allow-plaintext-secrets` | Allow secret flags (tokens, passwords) to take literal values, which are saved as plain text in deployify-state.json. By default they must be env:NAME references. | `false` |

