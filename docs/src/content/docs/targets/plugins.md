---
title: "Plugin targets"
description: "Using a target that ships as a plugin."
---

Any other platform can be added as an out-of-process plugin: an executable named
`deployify-target-<id>` that Deployify finds in the project's `.deployify/plugins` folder,
`~/.deployify/plugins` or on `PATH`, and talks to over JSON-RPC. Set `"Target": "<id>"` and
use it like a built-in target. Third-party plugins are listed in a signed plugin index:
`deployify plugin search` finds them and `deployify plugin install <id>` installs one after
checking its publisher's signature. See [docs/plugins.md](/Deployify/extending/plugins/) for using, locking,
writing (with `Deployify.Plugin.Sdk`) and testing plugins.

Plugin targets maintained in this repository:

- [DigitalOcean App Platform](/Deployify/targets/digitalocean/) (`digitalocean`)
- [Fly.io](/Deployify/targets/fly/) (`fly`)
- [Radius](/Deployify/targets/radius/) (`radius`)
- [Railway](/Deployify/targets/railway/) (`railway`)
- [Render](/Deployify/targets/render/) (`render`)
