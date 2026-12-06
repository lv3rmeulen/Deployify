using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Deployify.Core.Models;

namespace Deployify.Target.Fly.Tests;

internal static class FlyFixtures
{
    public const string PgPassword = "pg-S3cret-value";
    public const string CachePassword = "cache-S3cret-value";
    public const string ApiKey = "api-key-S3cret";

    /// <summary>
    /// A shop as Aspire 13 writes it: a public API project, a worker project, an internal
    /// container on GHCR, a search container with a volume, Postgres with a database, and Redis.
    /// </summary>
    public static AspireManifest ShopManifest() => JsonSerializer.Deserialize<AspireManifest>(
        """
        {
          "resources": {
            "pg-password": {
              "type": "parameter.v0", "value": "{pg-password.inputs.value}",
              "inputs": { "value": { "type": "string", "secret": true } }
            },
            "pg": {
              "type": "container.v1",
              "connectionString": "Host={pg.bindings.tcp.host};Port={pg.bindings.tcp.port};Username=postgres;Password={pg-password.value}",
              "image": "docker.io/library/postgres:17.6",
              "env": { "POSTGRES_USER": "postgres", "POSTGRES_PASSWORD": "{pg-password.value}" },
              "bindings": { "tcp": { "scheme": "tcp", "protocol": "tcp", "transport": "tcp", "targetPort": 5432 } }
            },
            "appdb": { "type": "value.v0", "connectionString": "{pg.connectionString};Database=appdb" },
            "cache-password": {
              "type": "parameter.v0", "value": "{cache-password.inputs.value}",
              "inputs": { "value": { "type": "string", "secret": true } }
            },
            "cache": {
              "type": "container.v1",
              "connectionString": "{cache.bindings.tcp.host}:{cache.bindings.tcp.port},password={cache-password.value}",
              "image": "docker.io/library/redis:8.2",
              "entrypoint": "/bin/sh",
              "args": [ "-c", "redis-server --requirepass $REDIS_PASSWORD" ],
              "env": { "REDIS_PASSWORD": "{cache-password.value}" },
              "bindings": { "tcp": { "scheme": "tcp", "protocol": "tcp", "transport": "tcp", "targetPort": 6379 } }
            },
            "api-key": {
              "type": "parameter.v0", "value": "{api-key.inputs.value}",
              "inputs": { "value": { "type": "string", "secret": true } }
            },
            "catalog": {
              "type": "container.v1",
              "image": "ghcr.io/acme/catalog:2.1",
              "env": { "PORT": "{catalog.bindings.http.targetPort}" },
              "bindings": { "http": { "scheme": "http", "protocol": "tcp", "transport": "http", "targetPort": 9000 } }
            },
            "search": {
              "type": "container.v1",
              "image": "getmeili/meilisearch:v1.10",
              "volumes": [ { "name": "search-data", "target": "/meili_data", "readOnly": false } ],
              "bindings": { "http": { "scheme": "http", "protocol": "tcp", "transport": "http", "targetPort": 7700 } }
            },
            "api": {
              "type": "project.v1",
              "path": "../Shop.Api/Shop.Api.csproj",
              "env": {
                "HTTP_PORTS": "{api.bindings.http.targetPort}",
                "ConnectionStrings__appdb": "{appdb.connectionString}",
                "ConnectionStrings__cache": "{cache.connectionString}",
                "CATALOG_HTTP": "{catalog.bindings.http.url}",
                "SEARCH_HTTP": "{search.bindings.http.url}",
                "APPDB_URI": "postgresql://postgres:{pg-password.value}@{pg.bindings.tcp.host}:{pg.bindings.tcp.port}/appdb",
                "API_KEY": "{api-key.value}"
              },
              "bindings": {
                "http": { "scheme": "http", "protocol": "tcp", "transport": "http", "external": true },
                "https": { "scheme": "https", "protocol": "tcp", "transport": "http", "external": true }
              }
            },
            "orders": {
              "type": "project.v1",
              "path": "../Shop.Orders/Shop.Orders.csproj",
              "env": { "ConnectionStrings__appdb": "{appdb.connectionString}", "ConnectionStrings__cache": "{cache.connectionString}" }
            }
          }
        }
        """)!;

    public static EnvironmentConfig Config(Action<FlyTargetConfig>? configure = null, Action<EnvironmentConfig>? environment = null)
    {
        var cfg = new FlyTargetConfig { Project = "shop", Org = "acme", PrimaryRegion = "ams" };
        configure?.Invoke(cfg);
        var config = new EnvironmentConfig
        {
            Name = "prod",
            Target = DeploymentTargetType.Parse(FlyDeploymentTarget.Id),
            ContainerRegistry = "ghcr.io/acme",
            ImageTag = "v1.2.0",
            Parameters = { ["pg-password"] = PgPassword, ["cache-password"] = CachePassword, ["api-key"] = ApiKey }
        };
        environment?.Invoke(config);
        config.TargetConfig[FlyTargetConfig.Key] = JsonSerializer.SerializeToElement(cfg, TargetConfigJsonOptions.Default);
        return config;
    }

    /// <summary>One public container, for tests about Machines rather than the whole shop.</summary>
    public static AspireManifest Single(string name = "web", string image = "ghcr.io/acme/web:1.0", bool external = true, int port = 8080,
        string? volumeTarget = null)
    {
        var resource = new AspireResource
        {
            Type = "container.v1",
            Image = image,
            Bindings = new Dictionary<string, AspireBinding>
            {
                ["http"] = new() { Scheme = "http", Protocol = "tcp", ContainerPort = port, IsExternal = external }
            }
        };
        if (volumeTarget is not null)
        {
            resource.ExtensionData = new Dictionary<string, JsonElement>
            {
                ["volumes"] = JsonSerializer.SerializeToElement(new[] { new { name = "data", target = volumeTarget, readOnly = false } })
            };
        }

        return new AspireManifest { Resources = new Dictionary<string, AspireResource> { [name] = resource } };
    }

    public sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("deployify-fly-tests-").FullName;

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
