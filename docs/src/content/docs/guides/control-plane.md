---
title: "Control plane"
description: "A web app that shows every environment at a glance and runs promotions and rollbacks after approval."
---

The control plane is a small web app (Blazor, with SignalR for live updates) that sits on top of
Deployify's deployment state. It gives you:

- **An overview** of every environment: the version it runs, who deployed it and when, whether its
  state lock is held, open drift alerts, failed releases, and requests waiting for approval.
- **Requests with approval.** Someone asks to promote staging to prod or to roll an environment
  back. The control plane previews the request with the CLI. Once enough approvers agree, it runs
  the CLI with credentials that only the control plane holds.
- **History**: the release records of each environment, each with the request and the people who
  approved it.

It keeps no database. Everything it shows comes from the state backend your environments already
use (`deployify-state.json`'s `state` settings). The only thing it adds there is one small object
per request. Everything that touches a target goes through the Deployify CLI, so a promotion from
the control plane takes the same lock, runs the same checks and writes the same release records
as one run by hand or by CI.

:::caution
The control plane only knows what is in the state backend. With the default **local** state,
it sees only deploys made on the machine it runs on. Use [remote state](/Deployify/concepts/state/)
for every environment you want to manage from it.
:::

## What a request does

| Request | Preview (when it is made) | Run (once approved) |
|---|---|---|
| Promote `staging` → `prod` | `promote --from staging --to prod --dry-run` and `plan --env prod` | `promote --from staging --to prod`, then `apply --env prod --auto-approve --require-digest` |
| Roll back `prod` | `status --env prod --limit 1` (the rollout to undo) | `rollback --env prod --auto-approve --rollout <id>` |

Both get `--require-signature` when the environment's `RequireSignature` is set. A request whose
preview finds a problem, such as an image with no recorded digest or a plan that `apply` would
refuse, is not stored. A run stops at the first command that fails.

The CLI runs with `DEPLOYIFY_ACTOR` set to the person who made the request, and
`DEPLOYIFY_RUN_URL` set to the request's page. The release records therefore say who asked and
link back to the request and its approvals.

Requests are stored at `{prefix}/{env}/control-plane/requests/{id}.json` in the target
environment's state, next to its release history. Every change is a compare-and-swap write, so two
approvers clicking at the same moment can't overwrite each other.

## Running it

The control plane runs from a checkout of your repository. `ControlPlane:WorkingDirectory` is
the AppHost directory that holds `deployify-state.json`, the same folder the CLI runs in. Keep it
checked out at the commit you deploy from: `apply` deploys that checkout's manifest, with the
promoted images pinned by digest.

It needs:

- the Deployify CLI on its `PATH` (or `ControlPlane:Cli` pointing at it), plus whatever the CLI
  needs for your targets (`kubectl`, `docker`, cloud CLIs) and the tools it copies and verifies
  images with (`crane`, `cosign`);
- credentials for your state backend, your registries and your targets, as environment variables
  or a workload identity: the same ones a deploy job in CI would have;
- an OpenID Connect app registration for sign-in.

```bash
dotnet run --project src/Deployify.ControlPlane
```

Run **one instance** per set of environments. Runs are queued per environment in memory, and a
request that was running when the control plane stopped is marked failed rather than started again.
The environment's state lock still keeps two runs from clashing, wherever they come from.

## Configuration

Settings come from `appsettings.json`, environment variables (`ControlPlane__WorkingDirectory`) or
any other ASP.NET Core configuration source.

```json
{
  "ControlPlane": {
    "WorkingDirectory": "/srv/shop/src/Shop.AppHost",
    "PublicUrl": "https://deploy.acme.internal",
    "PollInterval": "00:00:15",
    "DriftCheckInterval": "00:15:00",
    "Auth": {
      "Authority": "https://login.microsoftonline.com/<tenant>/v2.0",
      "ClientId": "<client id>",
      "ClientSecret": "<from a secret store>",
      "NameClaimType": "preferred_username",
      "RoleClaimType": "roles"
    },
    "Environments": {
      "staging": { "PromoteFrom": "dev" },
      "prod": {
        "PromoteFrom": "staging",
        "RequiredApprovals": 1,
        "Deployers": [ "role:developers" ],
        "Approvers": [ "role:release-managers", "marie@acme.com" ],
        "RequireSignature": true
      }
    }
  }
}
```

| Setting | Default | |
|---|---|---|
| `WorkingDirectory` | (required) | The AppHost directory with `deployify-state.json`. |
| `Cli`, `CliArgs` | `deployify`, none | The program that runs the CLI, and arguments put before every command (for example `Cli: dotnet`, `CliArgs: ["tool", "run", "deployify"]`). |
| `PublicUrl` | the address the request was made from | The control plane's address, for the links in release records. |
| `HubUrl` | the page's address | Where the pages, which run on the server, connect to the SignalR hub. Set it when that address differs inside the host, for example behind a reverse proxy that terminates TLS. |
| `PollInterval` | 15 seconds | How often deployment state is read. |
| `DriftCheckInterval` | off | How often to run `deployify drift --all --no-notify` for the details of what drifted. Without it, the status your own scheduled drift checks record is shown, without the details. `--no-notify` sends no alerts and leaves that recorded status alone, so your [drift alerts](/Deployify/guides/drift-alerts/) keep working as before. |
| `CommandTimeout` | 1 hour | How long one CLI command of a run may take. |
| `HistoryLimit` | 50 | How many release records per environment the pages read. |

Per environment, under `Environments:<name>`:

| Setting | Default | |
|---|---|---|
| `PromoteFrom` | none | The environment it is promoted from. Sets the order on the overview and the default source of a promotion. |
| `RequiredApprovals` | `0` | Approvals a request needs before it runs. With `0` a request runs as soon as it is made. |
| `Deployers` | everyone | Who may make requests: user names, or `role:<name>` for everyone with a role or group claim. Approvers may always make requests. |
| `Approvers` | nobody | Who may approve requests and release a lock that a run left behind, in the same form. Nobody can approve their own request. |
| `RequireSignature` | `false` | Pass `--require-signature` to promote and apply. |

### Sign-in

`ControlPlane:Auth` configures OpenID Connect: Entra ID, Okta, Keycloak, Auth0, Google, or GitHub
through Dex. The app signs in with the authorization code flow and PKCE. Register
`https://<host>/signin-oidc` as the redirect URI and `https://<host>/signout-callback-oidc` as the
sign-out URI. `NameClaimType` is the claim that `Approvers` and `Deployers` match user names
against, and `RoleClaimType` is the claim for `role:` entries. With Entra ID, use app roles (the
`roles` claim) or groups (the `groups` claim with group IDs).

For local development only, `Auth:Mode: Development` signs everyone in as `DevelopmentUser` with
`DevelopmentRoles`, without a password. The app refuses to start in this mode unless
`ASPNETCORE_ENVIRONMENT` is `Development`.

## Live updates

The pages connect to the SignalR hub at `/hubs/control-plane`. The hub sends:

- `SnapshotUpdated`: the whole overview, whenever a poll finds that something changed. A change
  can come from a deploy, a lock, a drift result or a request, and from anywhere, including CI
  jobs and people running the CLI.
- `RequestUpdated`: a request was made, decided on, started or finished.
- `RunOutput`: each line a run prints, to the pages watching that request.

Pages that lose the connection say so and reconnect on their own. The hub only reports. Requests
and approvals go through the pages, which check who is signed in.

## Versions

The overview shows each environment's application version. It comes from the release records
(see [release history](/Deployify/concepts/state/#release-history)): `DEPLOYIFY_APP_VERSION`, or
the git tag the images were built from. Promotions and deploys carry it along. An environment
whose deploy has no known version shows its image tag instead.
