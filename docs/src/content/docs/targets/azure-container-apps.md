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

- When `subscriptionId` is empty, the Azure CLI's current subscription (`az account show`) is used.
- `apply` creates what's missing before it deploys the first app: the resource group, the Log Analytics
  workspace `logAnalyticsWorkspaceName` (default `deployify-logs`) in that resource group, and the Container
  Apps environment, which sends its logs to that workspace. All are created in `location` and tagged
  `deployify-managed-by=deployify`; `plan` says when the environment doesn't exist yet. The signed-in
  account needs the rights to create them (Contributor on the resource group, or on the subscription
  when the resource group doesn't exist). `destroy` leaves all three in place.
- An environment Deployify creates is a Consumption environment without a custom virtual network. For a
  virtual network, workload profiles or logs sent elsewhere, create the environment yourself; Deployify
  then uses it as it is and doesn't need `logAnalyticsWorkspaceName`.
- `tenantId` isn't used: the tenant comes from `az login`.
- Only endpoints marked external in the AppHost get external ingress; everything else gets
  internal ingress.
- With `acrLoginServer` set, apps pull from ACR using a managed identity: the user-assigned
  identity in `acrIdentityResourceId` when given, otherwise the app's system-assigned identity
  (which needs the `AcrPull` role).

Init flags: `--aca-subscription`, `--aca-resource-group`, `--aca-location`, `--aca-environment`, `--aca-acr`

Requires the [Azure CLI](https://learn.microsoft.com/en-us/cli/azure/) on `PATH`.

Canary and blue-green run the app in multiple-revision mode and split traffic between revisions by exact percentages; the candidate is reachable at its `candidate` label. See [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).
