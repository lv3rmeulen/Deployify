---
title: "Nomad raw_exec and artifact stores"
description: "Deploying published binaries instead of images on Nomad."
---

## `package`

Publishes each project service for Linux, zips the output and uploads it to the configured artifact store. Only applicable for Nomad `RawExec` deployments.

```bash
# Publish, zip and upload each project (self-contained, for linux-x64)
deployify package

# Publish for another runtime
deployify package --runtime linux-arm64

# Preview what would be published and uploaded
deployify package --dry-run

# Use output you published yourself (one subfolder per service when there are several projects)
deployify package --publish-dir ./out

# Name the uploaded artifacts after a version (defaults to the environment's imageTag)
deployify package --image-tag v1.0.0
```

`package` runs `dotnet publish -c Release -r <runtime> --self-contained true` for each project, so the nodes need no .NET runtime. Each zip holds the publish output and a `deployify-start.sh` launcher, which starts the app: its executable for a publish for a runtime, otherwise `dotnet <app>.dll`, which needs the .NET runtime on the node. The job runs the launcher with `/bin/sh`, so the app's name doesn't matter, nor whether the zip kept its executable bit (a zip made on Windows doesn't). Nomad's nodes must be Linux (or another system with `/bin/sh`).

A zip is named `{name}-{version}-{hash}.zip`, after the first 12 characters of its SHA-256, so a build never replaces the zip of another one: the job changes whenever the app does, and a rollback finds the zip it ran before. The URL and the checksum are written back to `deployify-state.json` under `serviceOverrides[name].artifactUrl` and `artifactChecksum`. The next `generate`/`plan`/`apply` picks them up and adds an artifact that downloads the zip to the job; Nomad refuses a download that doesn't match the checksum.

Only projects run under `raw_exec`. A container resource (a database, a cache) can't: Deployify warns, and its job won't start. Run those with `deploymentMode` `Docker`, or outside Nomad.

**Typical raw_exec workflow:**

```bash
deployify package --image-tag v1.0.0
deployify plan
deployify apply --auto-approve
```

## Artifact stores

When `deploymentMode` is `RawExec`, Deployify can zip your published binaries and upload them to an artifact store. Nomad then downloads and unzips the artifact before running the binary via `raw_exec`.

The task in the generated job file (`api.nomad.json`) looks like:

```json
{
  "Name": "api",
  "Driver": "raw_exec",
  "Artifacts": [
    {
      "GetterSource": "https://artifacts.example.com/api-v1.0.0-3f2a9c41d0be.zip",
      "GetterOptions": { "archive": "zip", "checksum": "sha256:3f2a9c41d0be…" },
      "RelativeDest": "local/"
    }
  ],
  "Config": { "command": "/bin/sh", "args": ["local/deployify-start.sh"] }
}
```

### How Nomad downloads the artifact

Deployify uploads with the store's credentials in `artifactStore`, but Nomad's clients download
with go-getter and never see those. Each client needs read access of its own:

- **S3, GCS:** the client's own cloud credentials: an instance role or service account, or
  `AWS_*`/`GOOGLE_APPLICATION_CREDENTIALS` in the Nomad client's environment.
- **Azure Blob:** the URL carries a read-only SAS for that one blob (see below), so no credentials
  are needed.
- **HTTP, Nexus, Artifactory:** anonymous read access to the repository, or an entry for the
  repository's host in the `.netrc` of the user the Nomad client runs as (usually
  `/root/.netrc`), which go-getter reads. After uploading, `package` tries an anonymous download
  and warns when the store turns it down.

### Supported stores

Tokens and passwords (`httpToken`, `nexusPassword`, `artifactoryToken`, `azureConnectionString`)
take `env:NAME`, as below: `deployify package` then reads them from that environment variable, so
they stay out of `deployify-state.json`. A plain value works too, but `init` and `env` warn about
it, and `deployify state migrate-secrets` replaces it with such a reference.

#### HTTP

```json
"artifactStore": {
  "type": "Http",
  "httpBaseUrl": "https://artifacts.example.com",
  "httpToken": "env:ARTIFACTS_TOKEN"
}
```

Artifacts are PUT to `{httpBaseUrl}/{name}-{version}-{hash}.zip`.

#### S3

```json
"artifactStore": {
  "type": "S3",
  "s3Bucket": "my-artifacts",
  "s3Region": "us-east-1",
  "s3Prefix": "deployify",
  "s3AwsProfile": "default"
}
```

Uses the AWS CLI. Credentials from the default chain (`~/.aws/credentials`, env vars, instance role). Nomad downloads via `s3::https://s3.{region}.amazonaws.com/{bucket}/{key}`.

#### Azure Blob

```json
"artifactStore": {
  "type": "AzureBlob",
  "azureStorageAccount": "myaccount",
  "azureContainer": "artifacts",
  "azureConnectionString": "env:AZURE_STORAGE_CONNECTION_STRING",
  "azureSasExpiryDays": 365
}
```

Uses the Azure CLI. If `azureConnectionString` is omitted, uses `az login` / managed identity.

The URL Nomad downloads carries a read-only SAS for that blob, valid for `azureSasExpiryDays` (365
by default). Nomad downloads the artifact again whenever it places an allocation, so once the SAS
expires, a rescheduled allocation or a rollback to that build can't start until it is packaged
again. Signed with an `az login` (no connection string), the SAS is a user delegation SAS, which
Azure limits to 7 days; set `azureConnectionString` to sign with the account key for longer. The
SAS is written into `deployify-state.json` and the job, like the rest of the URL: anyone who can
read either can download that zip. Set `azureSasExpiryDays` to `0` for the plain URL, for a
container that allows anonymous reads.

#### Nexus

```json
"artifactStore": {
  "type": "Nexus",
  "nexusUrl": "https://nexus.example.com",
  "nexusRepository": "raw-hosted",
  "nexusUsername": "deployer",
  "nexusPassword": "env:NEXUS_PASSWORD"
}
```

Uploads to `{nexusUrl}/repository/{nexusRepository}/{name}/{name}-{version}-{hash}.zip` via HTTP PUT.

#### Artifactory

```json
"artifactStore": {
  "type": "Artifactory",
  "artifactoryUrl": "https://mycompany.jfrog.io/artifactory",
  "artifactoryRepository": "releases",
  "artifactoryToken": "env:ARTIFACTORY_TOKEN"
}
```

Uploads to `{artifactoryUrl}/{repository}/{name}/{name}-{version}-{hash}.zip` via HTTP PUT.

#### GCS

```json
"artifactStore": {
  "type": "Gcs",
  "gcsBucket": "my-artifacts",
  "gcsPrefix": "deployify",
  "gcsCredentialsFile": "/path/to/service-account.json"
}
```

Uses the `gcloud storage cp` CLI. With `gcsCredentialsFile` (relative to the folder of `deployify-state.json`), the upload runs as that service account, in a gcloud configuration of its own, so your own `gcloud` login is left as it is. Without it, the upload runs as the account `gcloud` is logged in as. Nomad downloads via `gcs::https://storage.googleapis.com/{bucket}/{key}`, with the client's own Google credentials.
