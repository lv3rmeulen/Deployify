---
title: CLI reference
description: Every deployify command and option.
sidebar:
  order: 0
---

:::note
Generated from the command definitions by `tools/Deployify.DocGen`; don't edit by hand. Run `dotnet run --project tools/Deployify.DocGen` after changing a command.
:::

| Command | Description |
|---|---|
| [`init`](./init/) | Initialize deployify in an Aspire AppHost project. |
| [`env`](./env/) | Manage deployment environments. |
| [`generate`](./generate/) | Generate deployment artifacts (Nomad jobs, manifests, compose files) without contacting the cluster. |
| [`validate`](./validate/) | Validate generated artifacts against the target. |
| [`plan`](./plan/) | Preview changes that would be applied to the target. |
| [`apply`](./apply/) | Deploy to the target. |
| [`publish`](./publish/) | Build and push service images or artifacts. |
| [`package`](./package/) | Publish each project for Linux, zip it and upload it to the artifact store (raw_exec Nomad deployments only). |
| [`promote`](./promote/) | Make another environment deploy the images an environment already published, by digest, without rebuilding them. |
| [`ci`](./ci/) | Run the full generate → validate → plan → publish → apply pipeline for CI/CD. |
| [`watch`](./watch/) | Watch for source changes and automatically re-run generate + plan. |
| [`explain`](./explain/) | Display a human-readable summary of all services. |
| [`graph`](./graph/) | Display a dependency graph of all services. |
| [`diff`](./diff/) | Show differences between local manifest and the running target. |
| [`drift`](./drift/) | Check whether environments still match what was last deployed, and send alerts (drift.notify) when they don't. |
| [`status`](./status/) | Show recent rollouts and how they ended. |
| [`history`](./history/) | Show who published, promoted and deployed which images, and when. |
| [`logs`](./logs/) | Show a deployed service's console output (stdout and stderr), on any target. |
| [`dashboard`](./dashboard/) | Serve the environment's deployed resources to the Aspire dashboard (a standalone resource service). |
| [`rollback`](./rollback/) | Undo a rollout: restore the revisions that ran before it. |
| [`destroy`](./destroy/) | Remove everything Deployify deployed in an environment. |
| [`state`](./state/) | Inspect and manage deployment state (inventory, lock, remote backend). |
| [`plugin`](./plugin/) | Find, install, update, show and lock the target plugins this project can use. |
| [`ping`](./ping/) | Check that the environment's target can be reached with its settings and credentials. Changes nothing, and exits with 1 when it can't. |
| [`update`](./update/) | Update the project's plugins to their newest version without breaking changes (like 'deployify plugin update') and check that the AppHost's Deployify.Hosting package matches this Deployify. With --self, update Deployify itself. |
