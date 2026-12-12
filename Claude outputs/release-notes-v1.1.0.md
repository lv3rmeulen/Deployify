### Added

- The Fly.io target (`fly`, a plugin: `dotnet tool install -g Deployify.Target.Fly`) deploys an
  Aspire app to a Fly organization over the Machines API, without flyctl. Projects and containers
  become Fly apps running Machines: public on `<app>.fly.dev` with HTTPS and custom domains, or
  private at `<app>.flycast`, where apps reach each other through Fly Proxy. Machines can be spread
  over regions and sized per app, get a volume each, and can stop when idle. Postgres becomes
  Managed Postgres, with the databases the AppHost adds; secrets become app secrets. `apply` copies
  the images Deployify built into registry.fly.io by digest, runs an app's release command first,
  and replaces Machines `Rolling` (putting them back on failure), `Canary`, `BlueGreen` or
  `Immediate`, waiting for health checks. `plan` compares Machines, secrets, addresses, certificates
  and volumes; `generate` also writes a `fly.toml` per app. `logs`, `destroy` and `apply --prune`
  work; clusters are only deleted with `--volumes`. Deployify only touches apps it created for the
  environment (marked with a `DEPLOYIFY_OWNER` secret) or that are listed in `Adopt`.
- The Render target (`render`, a plugin: `dotnet tool install -g Deployify.Target.Render`) deploys
  an Aspire app into one environment of a Render project, which `apply` creates when it's missing.
  Projects and containers become image-backed web services, private services or background
  workers; a volume becomes a persistent disk, and web services can have health checks and custom
  domains. Postgres becomes Render Postgres and Redis becomes Render Key Value, and references to
  them resolve to their real internal connection details, kept as secrets. Services are created
  after the services they use, so references get Render's private hostnames. `plan` compares each
  service's settings and variables (secrets included, shown masked); `apply` only deploys what
  changed; `logs`, `destroy` and `apply --prune` work, and databases are only deleted with
  `--volumes`. Deployify only touches what is in its environment; a service or database of the same
  name elsewhere is taken over only when listed in `Adopt`.
- The Railway target (`railway`, a plugin: `dotnet tool install -g Deployify.Target.Railway`)
  deploys an Aspire app into one Railway environment. Projects and containers become services
  that run images, with a volume, public TCP proxies, a generated domain and custom domains where
  the AppHost and config ask for them. Postgres, MySQL, MongoDB and Redis become Railway databases,
  and `Buckets` adds S3-compatible buckets whose credentials go to the services that use them. It
  uses Railway's change-set API as an IaC partial (`deployify`), so Railway's preview checks every
  plan, compares secrets Deployify can't read, and rejects an apply when the environment changed
  since it was read. `apply` rolls out one service at a time with a health gate and rolls back with
  Railway's own rollback; `logs`, `destroy` and `apply --prune` work, and databases, buckets and
  volumes are only deleted with `--volumes`. Deployify only changes or deletes what its partial
  owns; existing services are taken over only when listed in `Adopt`, and `apply` refuses while
  changes are staged in Railway's dashboard. `CreateEnvironment` lets it create (and on
  `destroy --volumes` delete) an ephemeral Railway environment, for PR environments.
- The GitHub Action has PR environments: `mode: preview` adds `pr-<number>` extending
  `preview-base` and deploys the pull request there, commenting where it runs; `mode:
  preview-cleanup` destroys it with `--volumes` when the pull request closes.
- The control plane (`src/Deployify.ControlPlane`) is a Blazor web app over Deployify's deployment
  state, with live updates over SignalR. Its overview shows every environment's version, last deploy,
  state lock, drift alerts, failed releases and open requests. People request a promotion or a
  rollback, and the control plane previews it with the CLI (`promote --dry-run`, `plan`, `status`).
  Once an environment's approvers agree (`RequiredApprovals`), it runs the CLI with its own
  credentials and streams the output to the page. Requests and approvals are stored in the target
  environment's state backend, at `{prefix}/{env}/control-plane/requests/`, so it needs no
  database. Release records link back to the request (`DEPLOYIFY_ACTOR`, `DEPLOYIFY_RUN_URL`), and
  the history page shows who approved each release. Approvers can release a lock that a run left
  behind. Sign-in is OpenID Connect; `Auth:Mode: Development` works in development only. Access is
  closed by default: an environment without rules under `Environments` is view-only, a request needs
  one approval unless `RequiredApprovals` is set to 0, only approvers may make requests unless
  `Deployers` names others (`*` for everyone), and users are named by their ID (`user:<id>`, from
  `Auth:UserIdClaimType`, default `sub`) or role (`role:<name>`), never by a user name. The app
  refuses to start with rules that name users by name or that no request could ever pass.
- Release records and the deployed baseline have the application's version (`version`), next to
  the image tag and commit. `DEPLOYIFY_APP_VERSION` names it in any run. Otherwise a run that builds
  its images takes the git tag of the commit being built (`GITHUB_REF_NAME` on a tag push,
  `CI_COMMIT_TAG`, a `refs/tags/` `BUILD_SOURCEBRANCH`, or `git describe --tags --exact-match` on a
  clean working tree), without a leading `v`. `promote`, and deploys of images built elsewhere,
  carry over the version of the tag's publish or promote record. `deployify history` has a Version
  column. `history --output json` and the `deployed` object of `drift --output json` have
  `version`. It is an added optional property, so the state formats stay at their versions.
- `deployify update --self` updates Deployify itself with `dotnet tool update`, for a global,
  `--tool-path` or local tool. It moves to the newest version without breaking changes (`--major`
  to cross a major version, `--prerelease` for pre-releases), `--check` only reports and exits `2`
  when there is a newer version, and `--source` (or `DEPLOYIFY_UPDATE_SOURCE`) reads another feed
  than nuget.org. Unlisted versions are never installed: unlisting is how a broken release is
  pulled, and the feed's registrations say which versions are listed (a feed without registrations,
  or a folder of packages, offers all its versions). On Windows a global or `--tool-path` Deployify is updated in the background once
  the command has exited, with its output in `%TEMP%\deployify-update.log`.
- Plugin index: `deployify plugin search` and `deployify plugin install <id>[@version]` find and
  install third-party target plugins from a signed index, published with the docs at
  `https://lv3rmeulen.github.io/Deployify/plugins/index.json` and built from
  `plugin-index/plugins/*.json`. The index is signed keyless by `plugin-index.yml` on main and
  expires after 30 days (it is re-signed weekly); each entry names the identity that signs that
  plugin's packages, and each package is pinned by SHA-256 and must carry a Sigstore bundle
  signed by that identity. Deployify checks all three with `cosign verify-blob` before
  anything of the plugin runs, installs it into `~/.deployify/plugins/<id>/` (or the project's
  with `--local`), and locks it with its `source`. `deployify plugin install` without arguments
  installs every plugin the lock file records from an index, refusing files that don't match the
  lock. The lock also pins the signer (`signerFingerprint`): when the index later names another
  signer for a plugin, `plugin install`, `plugin update` and `update` refuse it before anything
  of it runs, unless `--accept-new-signer` is passed after checking with the publisher. Another index can be used with `--index` and `--index-identity`/`--index-key` (or
  `DEPLOYIFY_PLUGIN_INDEX*`); unsigned indexes are never read. `tools/Deployify.PluginIndex`
  builds an index, verifying every package. Releases attach a signed
  `deployify-target-digitalocean-<version>-any.zip` package for the index.
- Image signing: with `signing.enabled` in the environment, `publish`, `ci` and `aspire deploy`
  sign every image they push with `cosign sign`, by digest, keyless through Sigstore or with
  `signing.key`. SBOM attestations use `signing.key` unless `sbom.key` is set.
  `--require-signature` on `apply`, `ci` and `promote`, and `RequireSignature` in `AddDeployify()`
  (`Deployify:RequireSignature`) for `aspire deploy`, stop unless every built image is pinned
  by digest and has a signature the environment trusts. `rollback --require-signature` checks the
  images it would bring back, as the release history records the deploy before the rollout it
  undoes, and refuses when the history can't tell which images those are. `rollback --dry-run`
  says which rollout it would undo and what it would restore, changing nothing and taking no lock,
  and `rollback --output json` reports it (see the JSON output reference). The control plane
  previews rollback requests with `rollback --dry-run` instead of `status`, passing
  `--require-signature` for environments with `RequireSignature`, so a rollback that would bring
  back unsigned images is refused when it is requested, before anyone approves it. A signature trusted by the environment is
  one made with `signing.publicKey` (or a
  KMS `signing.key`), or a keyless one from `signing.identity` and `signing.issuer` (or their
  `Regexp` forms). `promote` copies signatures along with images it moves to another registry,
  and with `--require-signature` verifies each image in the source registry before copying and
  in the target registry before recording. `promote --output json` reports `signaturesCopied`
  and `signatureVerified` per image.

### Changed

- `Deployify.Hosting` is built on Aspire 17.0.1 (was 13.6.5), so an AppHost that uses it must be on
  Aspire 17.0.1 too. Deployify deploys projects added with Aspire 17's `AddDotnetProject` as it
  does those added with the now obsolete `AddProject`. The resource server speaks the Aspire
  17.0.1 dashboard contract, and the samples use `AddDotnetProject` on the plain .NET SDK
  instead of the obsolete `Aspire.AppHost.Sdk`. Microsoft.Extensions and ASP.NET Core packages
  move to 10.0.15 with it.

### Fixed

- A run that lost its state lock kept deploying. When the lock couldn't be renewed (the state
  backend was unreachable, say) another run could take it over once it expired, and both deployed
  to the same environment at once; only their state writes were kept apart. Now `apply`, `ci`,
  `destroy`, `rollback`, `promote`, `state adopt`, `state push` and `aspire deploy` stop as soon as
  another run takes the lock over, or when it gets within a sixth of `LockTtlSeconds` of expiring
  unrenewed, and say why.
- The DigitalOcean target's `deployify graph` drew its arrows backward: it reported each
  component as a dependency of the databases and services it uses. Its edges now point from
  what a component uses to the component, as on every other target.

### Security

- The host target and the `Sftp` file transport (`host.files`, `iis.files`) passed host names to
  `ssh`, `scp` and `sftp` in a place where a name starting with `-` was read as an option, so a
  host such as `-oProxyCommand=...` in the configuration ran a command on the machine running
  Deployify. `validate` and `plan` now reject a host name that starts with `-` or has a space or
  control character in it, and Deployify ends the options with `--` before the host.

**Full changelog**: https://github.com/lv3rmeulen/Deployify/compare/v1.0.1...v1.1.0
