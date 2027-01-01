---
title: "Control plane for several applications"
description: "One web app for every application you deploy: what needs attention across all of them, and each one's environments, requests and history."
---

The multi-application control plane (`src/Deployify.MultiControlPlane`) does what the
[control plane](/Deployify/guides/control-plane/) does, for several applications at once:

- **The main screen** starts with what needs attention in any application: requests that wait for
  approval, failed releases, drift, and state that can't be read. Below it, every application is a
  row with the version in each environment.
- **An application's page** shows its environments in promotion order, its open requests with what
  they would change, the image each service runs in each environment, recent releases, who can do
  what, and the commit it is checked out at.
- **Requests** and **History** cover every application, or the one you choose.

Requests, approvals, previews, runs and locks work exactly as the
[control plane guide](/Deployify/guides/control-plane/#what-a-request-does) describes. The two share
that code.

:::tip
Use this one when the same people deploy or approve several applications. For a single application,
or teams that shouldn't share a server that holds all their credentials, run a control plane for each.
:::

## Running it

It needs a checkout of each application's repository, and the CLI and tools the
[control plane needs](/Deployify/guides/control-plane/#running-it).

```bash
dotnet run --project src/Deployify.MultiControlPlane
```

Run **one instance**: runs are queued in memory. Register `https://<host>/signin-oidc` and
`https://<host>/signout-callback-oidc` with your identity provider.

## Configuration

```json
{
  "MultiControlPlane": {
    "PublicUrl": "https://deploy.acme.internal",
    "DriftCheckInterval": "00:15:00",
    "Columns": [ "dev", "staging", "prod" ],
    "Auth": {
      "Authority": "https://login.microsoftonline.com/<tenant>/v2.0",
      "ClientId": "<client id>",
      "ClientSecret": "<from a secret store>",
      "UserIdClaimType": "oid"
    },
    "Viewers": [ "role:engineering" ],
    "Applications": {
      "shop": {
        "Name": "Shop",
        "Repository": "acme/shop",
        "WorkingDirectory": "/srv/shop/src/Shop.AppHost",
        "EnvironmentVariables": { "KUBECONFIG": "/run/secrets/shop-kubeconfig" },
        "Environments": {
          "staging": { "PromoteFrom": "dev", "RequiredApprovals": 0, "Deployers": [ "role:shop-developers" ] },
          "prod": { "PromoteFrom": "staging", "Deployers": [ "role:shop-developers" ], "Approvers": [ "role:release-managers" ] }
        }
      },
      "billing": {
        "WorkingDirectory": "/srv/billing/src/Billing.AppHost",
        "Viewers": [ "role:finance" ],
        "Columns": { "production": "prod" },
        "Environments": {
          "production": { "PromoteFrom": "staging", "Approvers": [ "role:finance-leads" ] }
        }
      }
    }
  }
}
```

`Cli`, `CliArgs`, `PublicUrl`, `HubUrl`, `PollInterval`, `DriftCheckInterval`, `CommandTimeout`,
`HistoryLimit` and `Auth` mean the same as [for the control plane](/Deployify/guides/control-plane/#configuration)
and hold for every application. `Columns` are the environment columns of the main screen (default:
dev, staging, prod).

Per application, under `Applications:<id>`. The ID is part of its address, `/apps/<id>`.

| Setting | Default | |
|---|---|---|
| `WorkingDirectory` | (required) | The AppHost directory with `deployify-state.json`, checked out at the commit you deploy from. |
| `Name`, `Repository` | the ID, none | Shown on the pages. |
| `Environments` | none | The rules of each environment, [the same as the control plane's](/Deployify/guides/control-plane/#configuration). One that isn't listed is view-only. |
| `Viewers` | the shared `Viewers` | Who may see the application. Its deployers and approvers always may. |
| `EnvironmentVariables` | none | Given to this application's CLI runs only. |
| `Columns` | by name | The column of an environment that isn't named like one. Environments without a column, such as PR environments, are on the application's own page. |
| `Cli`, `CliArgs`, `DriftCheckInterval` | the shared ones | For an application that needs another CLI version or interval. |

## Adding applications on the pages

Administrators get a **Manage applications…** button on the main screen, which opens a dialog to add,
change and remove applications without a restart:

```json
{ "MultiControlPlane": { "Administrators": [ "role:platform" ], "ApplicationsFile": "/data/applications.json" } }
```

To add one, give the AppHost's folder on the computer the control plane runs on. The dialog reads the
environments from its `deployify-state.json` and asks who may see the application, and who may request
and approve deploys to each environment.

- **Added applications are kept in `ApplicationsFile`** (default: `applications.json` next to the
  app). In a container, put it on a volume, or they are gone after the next deployment. The file has the
  same settings as `Applications`, so what the dialog doesn't show, such as `EnvironmentVariables`
  and `Cli`, can be set there by hand. Restart the app afterward.
- **Applications in the settings** are listed in the dialog, but are changed in the settings.
- **Removing** only takes an application off the pages. What it deployed keeps running, and its state,
  history and waiting requests are there again when it's added back. One with a run that hasn't
  finished can't be changed or removed.

:::caution
`Administrators` is empty by default: nobody can add applications. An administrator sees every
application, decides who approves deploys, and picks the folder the CLI runs in with the control plane's
credentials. Give it only to people you would give those credentials.
:::

## Keeping applications apart

**State.** Every application needs its own [`State.Prefix`](/Deployify/concepts/state/) (or its own
bucket). The prefix is `deployify` by default, so two applications in one bucket that both have a
`prod` would share a lock, an inventory and a release history. The app refuses to start when it finds
that. If it comes up later, those applications can't be changed until it's fixed.

**People.** Someone sees only the applications they may. For anyone else, an application's pages look
like ones that don't exist, and the live updates leave it out. When neither the application nor the shared
settings list `Viewers`, everyone who can sign in sees it.

**Credentials.** An application's `EnvironmentVariables` reach only its own CLI runs. Put registry and
target credentials there, and give the app's own environment as few as you can: every run inherits
that. The app reads deployment state itself, with its own identity, so that identity needs access to
the state of all the applications.
