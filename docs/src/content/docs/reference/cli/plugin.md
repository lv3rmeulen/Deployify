---
title: deployify plugin
description: "Find, install, update, show and lock the target plugins this project can use."
sidebar:
  label: plugin
  order: 23
---

:::note
Generated from the command definitions by `tools/Deployify.DocGen`; don't edit by hand. Run `dotnet run --project tools/Deployify.DocGen` after changing a command.
:::

Find, install, update, show and lock the target plugins this project can use.

```
deployify plugin <command>
```

## `plugin list`

List the target plugins Deployify can find, and where it found them.

```
deployify plugin list [options]
```

**Options**

| Option | Description | Default |
|---|---|---|
| `--project-path`, `-p` | Path to the Aspire AppHost .csproj or its directory. | current directory |
| `--check` | Start each plugin and show what it reports (name, version, capabilities). | `false` |

## `plugin lock`

Record the plugin version and the SHA-256 of its files each target uses in deployify-plugins.lock.json. Deployify refuses to start a plugin target without one. A platform-specific plugin gets a hash per platform: run this on each platform that deploys.

```
deployify plugin lock <targets> [options]
```

**Arguments**

| Argument | Description |
|---|---|
| `<targets>` | Plugin target IDs to lock. Default: every plugin target the project's environments use. |

**Options**

| Option | Description | Default |
|---|---|---|
| `--project-path`, `-p` | Path to the Aspire AppHost .csproj or its directory. | current directory |

## `plugin search`

Search the signed plugin index for target plugins. Deployify checks the index's signature before reading it, so this needs cosign.

```
deployify plugin search <term> [options]
```

**Arguments**

| Argument | Description |
|---|---|
| `<term>` | Text to look for in plugin IDs, names, publishers and descriptions. Default: list every plugin. |

**Options**

| Option | Description | Default |
|---|---|---|
| `--prerelease` | Consider pre-release versions when picking the newest one. | `false` |
| `--index` | The plugin index to use instead of the public one (https://lv3rmeulen.github.io/Deployify/plugins/index.json): an https:// URL or a local path. Default: DEPLOYIFY_PLUGIN_INDEX. Another index needs --index-identity or --index-key. |  |
| `--index-identity` | Who must have signed the index given with --index (keyless): the exact certificate identity, such as the workflow that signs it. Default: DEPLOYIFY_PLUGIN_INDEX_IDENTITY. |  |
| `--index-issuer` | The OIDC issuer of --index-identity. Default: DEPLOYIFY_PLUGIN_INDEX_ISSUER, else GitHub Actions (https://token.actions.githubusercontent.com). |  |
| `--index-key` | The public key file the index given with --index is signed with, instead of a keyless identity. Default: DEPLOYIFY_PLUGIN_INDEX_KEY. |  |

## `plugin install`

Install target plugins from the signed plugin index. Each package must match the SHA-256 the index lists and be signed by the publisher the index names; nothing of it runs before both checks pass. In a project, the plugin is then locked in deployify-plugins.lock.json. Needs cosign.

```
deployify plugin install <targets> [options]
```

**Arguments**

| Argument | Description |
|---|---|
| `<targets>` | Plugin target IDs to install, optionally with a version: digitalocean or digitalocean@1.2.0. Default: every plugin deployify-plugins.lock.json records as installed from an index, at its locked version. |

**Options**

| Option | Description | Default |
|---|---|---|
| `--project-path`, `-p` | Path to the Aspire AppHost .csproj or its directory. | current directory |
| `--local` | Install into the project's .deployify/plugins folder instead of ~/.deployify/plugins. | `false` |
| `--prerelease` | Consider pre-release versions when picking the newest one. | `false` |
| `--accept-new-signer` | Install a plugin even though the plugin index now names another signer than the one deployify-plugins.lock.json recorded, and lock the new one. Check with the publisher that they changed it first: a new signer is also what a takeover of their index entry looks like. | `false` |
| `--index` | The plugin index to use instead of the public one (https://lv3rmeulen.github.io/Deployify/plugins/index.json): an https:// URL or a local path. Default: DEPLOYIFY_PLUGIN_INDEX. Another index needs --index-identity or --index-key. |  |
| `--index-identity` | Who must have signed the index given with --index (keyless): the exact certificate identity, such as the workflow that signs it. Default: DEPLOYIFY_PLUGIN_INDEX_IDENTITY. |  |
| `--index-issuer` | The OIDC issuer of --index-identity. Default: DEPLOYIFY_PLUGIN_INDEX_ISSUER, else GitHub Actions (https://token.actions.githubusercontent.com). |  |
| `--index-key` | The public key file the index given with --index is signed with, instead of a keyless identity. Default: DEPLOYIFY_PLUGIN_INDEX_KEY. |  |

## `plugin update`

Update the plugins deployify-plugins.lock.json records as installed from a plugin index to their newest version without breaking changes, and lock the new versions. Each package is checked like 'plugin install' checks it: the index's hash, its publisher's signature, and what the plugin reports. Needs cosign.

```
deployify plugin update <targets> [options]
```

**Arguments**

| Argument | Description |
|---|---|
| `<targets>` | Plugin target IDs to update. Default: every plugin deployify-plugins.lock.json records as installed from an index. |

**Options**

| Option | Description | Default |
|---|---|---|
| `--project-path`, `-p` | Path to the Aspire AppHost .csproj or its directory. | current directory |
| `--major` | Also move to a new major version (for 0.x: a new minor version), which may have breaking changes. Default: stay on versions without breaking changes. | `false` |
| `--prerelease` | Consider pre-release versions when picking the newest one. | `false` |
| `--check` | Only report what would be updated. Exits 2 when something can be updated, 0 when nothing can, 1 when a check failed. | `false` |
| `--dry-run` | Simulate the operation without making changes. | `false` |
| `--accept-new-signer` | Install a plugin even though the plugin index now names another signer than the one deployify-plugins.lock.json recorded, and lock the new one. Check with the publisher that they changed it first: a new signer is also what a takeover of their index entry looks like. | `false` |
| `--index` | The plugin index to use instead of the public one (https://lv3rmeulen.github.io/Deployify/plugins/index.json): an https:// URL or a local path. Default: DEPLOYIFY_PLUGIN_INDEX. Another index needs --index-identity or --index-key. |  |
| `--index-identity` | Who must have signed the index given with --index (keyless): the exact certificate identity, such as the workflow that signs it. Default: DEPLOYIFY_PLUGIN_INDEX_IDENTITY. |  |
| `--index-issuer` | The OIDC issuer of --index-identity. Default: DEPLOYIFY_PLUGIN_INDEX_ISSUER, else GitHub Actions (https://token.actions.githubusercontent.com). |  |
| `--index-key` | The public key file the index given with --index is signed with, instead of a keyless identity. Default: DEPLOYIFY_PLUGIN_INDEX_KEY. |  |

