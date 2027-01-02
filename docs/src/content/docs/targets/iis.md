---
title: "IIS (Windows Server)"
description: "Deploying an Aspire app's projects to IIS on Windows Server with Deployify."
---

Target ID: `Iis`

Deploys each Aspire **project** as an IIS site with its own application pool, on a Windows Server
you reach through PowerShell remoting (WinRM or SSH), or on the machine Deployify runs on. Projects
are published to a folder for Windows (`dotnet publish -r win-x64`) instead of being built as
images, and the ASP.NET Core Module hosts them. No container runtime is involved.

```json
"target": "Iis",
"targetConfig": {
  "iis": {
    "host": "web01.corp.example.com",
    "transport": "WinRm",
    "userName": "CORP\\deployer",
    "sitesRoot": "C:\\inetpub\\deployify",
    "hostNames": { "web": "shop.example.com" },
    "certificateThumbprint": "3A1F...",
    "externalHosts": { "cache": "redis.corp.example.com" }
  }
}
```

- `host`: the server. Leave it out to deploy to this machine, for example from a build agent that
  runs on the web server itself (Windows only).
- `transport`: `WinRm` (default) or `Ssh`. `port` overrides the default port (5985, 5986 with
  `useSsl`, or 22).
- `userName` / `password`: WinRM credentials. Without `userName`, the current Windows identity is
  used (Kerberos, on a domain). The password falls back to `IIS_PASSWORD`; use an `"env:NAME"`
  reference rather than storing it. SSH uses key authentication: `keyFilePath`, or the SSH client's
  own key lookup.
- `sitesRoot`: the folder on the server for the sites and their releases. Default
  `C:\inetpub\deployify`.
- `siteNamePrefix`: prefix for site and pool names. Default: the environment name and a dash
  (`prod-api`), so several environments can share a server, as long as each has its own `basePort`.
- `runtime` / `selfContained`: the `dotnet publish` runtime identifier (default `win-x64`) and
  whether to bundle the .NET runtime (default no: the Hosting Bundle supplies it).
- `appPoolIdentity`: `ApplicationPoolIdentity` (default), `NetworkService`, `LocalService` or
  `LocalSystem`.
- `alwaysRunning`: start pools with IIS and never stop them for being idle (default on), so hosted
  services and consumers keep running. Turn it off to let IIS start an app on its first request.
- `keepReleases`: release folders kept per site, the current one included (default 3, at least 2).
  Rollback can only go back to a release that is still kept.
- `healthPath`: what the health check requests on each site (default `/`).
- `basePort`: first port given to bindings without one in the manifest (default 8080). Environments
  that share a server each need their own, such as 8080 for staging and 9080 for production.
- `powerShell`: the local PowerShell to run. Default `pwsh`, then Windows PowerShell on Windows.
- `captureStdout`: have the ASP.NET Core Module write each app's console output to files on the
  server, so [`deployify logs`](#logs) can show it (default off).
- `files`: upload packages with SFTP, FTPS or a file share instead of over the remoting session.
  See [copying packages another way](#copying-packages-another-way).

Init flags: `--iis-host`, `--iis-transport`, `--iis-user` and `--iis-sites-root`.

## The server

The server needs:

- IIS with its management API: the `Web-Server` and `Web-Scripting-Tools` features.
- The [ASP.NET Core Hosting Bundle](https://learn.microsoft.com/aspnet/core/host-and-deploy/iis/hosting-bundle)
  for the .NET version your projects target.
- An administrator account for Deployify, which changing IIS requires.
- For WinRM: remoting enabled (`Enable-PSRemoting`). For SSH: the OpenSSH server with PowerShell 7
  registered as a subsystem, and the server's host key in your `known_hosts` (the connection is
  non-interactive).

When the management API or the Hosting Bundle is missing, `plan` or `apply` stops with a message
saying which to install.

Where Deployify runs, you need PowerShell 7 (`pwsh`), or Windows PowerShell on Windows. From a Linux
runner, use the SSH transport: WinRM from Linux needs extra modules.

## Copying packages another way

By default the package travels over the PowerShell remoting session. Set `files` to upload it some
other way, for example when copies over WinRM are slow, or when a firewall lets file transfers
through but not remoting copies. IIS is still changed over remoting; only the copy changes.

```json
"iis": {
  "host": "web01",
  "files": {
    "method": "Ftps",
    "root": "deployify",
    "userName": "deployer",
    "password": "env:IIS_FTP_PASSWORD"
  }
}
```

- `method`: `Session` (default), `Sftp`, `Ftps`, `Ftp` or `Share`.
  - `Sftp` uses the OpenSSH `sftp` client with key authentication.
  - `Ftps` and `Ftp` use `curl`, which ships with Windows 10 and later. `Ftps` is FTP over explicit
    TLS, which the IIS FTP server supports. `Ftp` sends the password and the package unencrypted,
    so it only works with `"allowInsecure": true`, and every deploy that uses it prints a warning.
  - `Share` copies to a network share, such as `\\web01\deployify$`, with the access this
    machine already has to it.
- `host`: the server to upload to. Default: `iis.host`, which `{host}` also stands for.
- `root`: where `sitesRoot` is, as the upload sees it. For `Ftps` and `Ftp`, a path from the login
  folder, or from the top of the server with a leading `/`. For `Share`, a UNC path. Required for
  both. `Sftp` defaults to `sitesRoot` itself, written `/C:/inetpub/deployify`.
- `userName` / `keyFilePath` / `port`: the upload's own login. For `Sftp`, they default to the IIS
  target's `userName` and `keyFilePath`. FTP without `userName` logs in anonymously.
- `password`: `Ftps` and `Ftp` only. Falls back to `IIS_FILES_PASSWORD`; use an `"env:NAME"`
  reference rather than storing it. curl gets it on standard input, never on its command line.
- `caCertificateFile`: `Ftps` only, a PEM file with the certificate authority to trust, for a server
  with a private or self-signed certificate.

With `files` set, `apply` asks the server to prepare the release, uploads the package as a `.zip`
to `{sitesRoot}\{site}\incoming\{release}.zip`, and then has the server unpack it into the release
folder. The file is uploaded under a `.part` name and renamed once it's complete, so a broken upload
is never unpacked. The upload account (the FTP user, or the account with access to the share) needs
write access to the `incoming` folders; uploads left there for more than an hour are removed on the
next deploy. `files` only applies with `iis.host` set. `deployify ping` also checks that the upload
can reach its `root`.

## Publish, plan, apply

```bash
deployify publish        # dotnet publish each project into deployify-output/{service}/package
deployify plan
deployify apply --auto-approve
```

`apply` copies each package into a new release folder on the server
(`{sitesRoot}\{site}\releases\{tag}-{fingerprint}`), points the site at it, and recycles its pool.
The previous releases stay on disk. A service whose settings, secrets and package all match what the
server runs is left alone.

`plan` compares a fingerprint of each site (bindings, environment variables, secret values and the
published package) with the one recorded on the server. It uses the package that was last published
here, so run `deployify publish` before `plan` when the plan should show code changes.

## Health checks and rollback

`apply` and `ci` deploy one wave of sites at a time and wait for each to become healthy, as on the
other targets (see [health-gated rollouts](/Deployify/guides/rollouts/)). A site is healthy when
its pool and site are started and a request from the server to `healthPath` gets a response below
500. A site with a [health probe](/Deployify/guides/health-probes/) in the AppHost is asked for that path instead.
Set `healthPath` to an endpoint that checks your dependencies, such as `/health`. Note that
Aspire's service defaults only map `/health` in Development unless you change that.

If a site fails, the rollout switches every site it touched back to the release it ran before, with
the settings that release ran with, and removes sites it created. `deployify rollback` does the same
for an earlier rollout:

```bash
deployify rollback --auto-approve
```

The previous release's files and settings stay on the server: each apply keeps them in
`{sitesRoot}\{site}\settings\{release}.json`, readable by Administrators and SYSTEM only, so the
rollout journal on your machine only holds release names. Rollback can only go back as far as
`keepReleases` (default 3, at least 2).

## Bindings and service-to-service calls

Every service gets an http binding on its port with no host name, and the other services call it at
`http://localhost:{port}`, since they run on the same server. Before it changes a site, `apply` checks that no other
site on the server has one of its bindings (the same port and host name, or the same port for the
other protocol), and stops without changing anything when one does: IIS would save the binding and
then fail to start the site. Port settings Aspire adds to projects
(`HTTP_PORTS`, `ASPNETCORE_URLS` and the like) are dropped: IIS decides where the app listens.

- `hostNames`: a host name per service adds a binding on port 80 for that name, so the service can
  be reached from outside on its own domain.
- `certificateThumbprint`: a certificate in the server's `LocalMachine\My` store (or
  `certificateStore`). With it, Aspire's https bindings are added, and every host name also gets a
  binding on 443 using SNI. Without it, services use http only.

## Environment variables and secrets

Environment variables are set on each site through the ASP.NET Core Module, in
`applicationHost.config`, which only administrators can read. They are not written to the app's
folder or to `web.config`, and secret values never appear in `site.json` or the rollout journal.
Deployify sends the values to the server through the remoting session. For rollback, the server
also keeps each release's values in its `settings` folder, which is locked to Administrators and
SYSTEM like `applicationHost.config`.

Don't also set the same variable in your project's `web.config`: IIS rejects the duplicate entry.

Each site's `releases` and `logs` folders don't take their permissions from `sitesRoot`, where
`Users` and `IIS_IUSRS` can usually read (and every application pool is in `IIS_IUSRS`). Only
Administrators, SYSTEM and the site's own application pool have access: it can read its releases
and write its logs, and no other site's app can read either. The `incoming` folder still takes its
permissions from `sitesRoot`, so an upload account you gave access there keeps it.

## Logs

[`deployify logs <service>`](/Deployify/guides/logs/) shows two things from the server:

- **The app's console output**, with `captureStdout` on. The ASP.NET Core Module then writes it to
  `{sitesRoot}\{site}\logs\stdout_<time>_<pid>.log`, a file per process start, which
  `deployify logs` reads (shown as `[pid-1234]`). Deployify points the release's `web.config` at
  that folder and lets the application pool's identity write to it. The module never rotates
  these files, which is why Microsoft advises against leaving the option on for long and why it's
  off by default: Deployify keeps the newest 20 files per site each time it deploys, but a process
  that runs for weeks writes one ever-growing file. These lines carry no timestamps, so `--since`
  only picks files written to since then.
- **The ASP.NET Core Module's entries in the Application event log** for the site (shown as
  `[event-log]`): why an app failed to start or crashed. These are shown with or without
  `captureStdout`.

Turning `captureStdout` on or off counts as a change, so the next `apply` deploys each site again.
Following (`--follow`) asks the server for new lines every few seconds, over a new remoting
session each time.

## What IIS can't host

IIS hosts web apps. Validation fails for:

- **Projects without an http endpoint**, such as worker services. Deploy them with another target or
  give them an endpoint.
- **Containers and executables** (Redis, PostgreSQL and so on). Run them elsewhere and list where
  in `externalHosts`; references to them, such as connection strings, then use that host. They are
  left out of the deployment and shown as "not deployed" in `explain`.

## Destroy and prune

Each site's folder holds a `deployify.json` marker naming its service and environment. `destroy`
and `apply --prune` only remove sites with that marker: the site, its application pool, its
settings in `applicationHost.config`, and its folder with every release and its saved settings. Sites you created by hand,
IIS itself and the Hosting Bundle are never touched.

The marker is written before a new site is created, so a site whose first start fails (its port is
in use, for example) is still Deployify's: the next `apply` deploys it again, and `destroy` or a
rollback removes it.

Only the `Rolling` strategy is available: there's no traffic splitting on one host. See [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).
