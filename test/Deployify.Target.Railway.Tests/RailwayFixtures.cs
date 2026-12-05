using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Deployify.Core.Models;

namespace Deployify.Target.Railway.Tests;

internal static class RailwayFixtures
{
    public const string PgPassword = "pg-S3cret-value";
    public const string CachePassword = "cache-S3cret-value";
    public const string ApiKey = "api-key-S3cret";
    public const string Token = "railway-test-token";
    public const string ProjectId = "proj-1";

    /// <summary>
    /// A shop as Aspire 13 writes it: a public API project, a worker project, an internal
    /// container on GHCR, Postgres with a database, and Redis.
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
            "api": {
              "type": "project.v1",
              "path": "../Shop.Api/Shop.Api.csproj",
              "env": {
                "HTTP_PORTS": "{api.bindings.http.targetPort}",
                "ConnectionStrings__appdb": "{appdb.connectionString}",
                "ConnectionStrings__cache": "{cache.connectionString}",
                "CATALOG_HTTP": "{catalog.bindings.http.url}",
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

    /// <summary>
    /// An app with the other data stores: MySQL and MongoDB with a database each, and an MQTT
    /// broker with a volume, a bind mount and an external TCP endpoint, used by a web project.
    /// </summary>
    public static AspireManifest DataManifest() => JsonSerializer.Deserialize<AspireManifest>(
        """
        {
          "resources": {
            "mysql-password": {
              "type": "parameter.v0", "value": "{mysql-password.inputs.value}",
              "inputs": { "value": { "type": "string", "secret": true } }
            },
            "mysql": {
              "type": "container.v1",
              "connectionString": "Server={mysql.bindings.tcp.host};Port={mysql.bindings.tcp.port};User ID=root;Password={mysql-password.value}",
              "image": "docker.io/library/mysql:9.4",
              "env": { "MYSQL_ROOT_PASSWORD": "{mysql-password.value}" },
              "bindings": { "tcp": { "scheme": "tcp", "protocol": "tcp", "transport": "tcp", "targetPort": 3306 } }
            },
            "shopdb": { "type": "value.v0", "connectionString": "{mysql.connectionString};Database=shopdb" },
            "mongo-password": {
              "type": "parameter.v0", "value": "{mongo-password.inputs.value}",
              "inputs": { "value": { "type": "string", "secret": true } }
            },
            "mongo": {
              "type": "container.v1",
              "connectionString": "mongodb://admin:{mongo-password.value}@{mongo.bindings.tcp.host}:{mongo.bindings.tcp.port}?authSource=admin&authMechanism=SCRAM-SHA-256",
              "image": "docker.io/library/mongo:8.0",
              "env": { "MONGO_INITDB_ROOT_USERNAME": "admin", "MONGO_INITDB_ROOT_PASSWORD": "{mongo-password.value}" },
              "bindings": { "tcp": { "scheme": "tcp", "protocol": "tcp", "transport": "tcp", "targetPort": 27017 } }
            },
            "events": { "type": "value.v0", "connectionString": "mongodb://admin:{mongo-password.value}@{mongo.bindings.tcp.host}:{mongo.bindings.tcp.port}/events?authSource=admin&authMechanism=SCRAM-SHA-256" },
            "mqtt": {
              "type": "container.v1",
              "image": "docker.io/library/eclipse-mosquitto:2.0",
              "volumes": [
                { "name": "data-app-mqtt-data", "target": "/mosquitto/data", "readOnly": false },
                { "name": "data-app-mqtt-log", "target": "/mosquitto/log", "readOnly": false }
              ],
              "bindMounts": [ { "source": "./mosquitto.conf", "target": "/mosquitto/config/mosquitto.conf", "readOnly": true } ],
              "bindings": { "mqtt": { "scheme": "tcp", "protocol": "tcp", "transport": "tcp", "targetPort": 1883, "external": true } }
            },
            "web": {
              "type": "project.v1",
              "path": "../Data.Web/Data.Web.csproj",
              "env": {
                "ConnectionStrings__shopdb": "{shopdb.connectionString}",
                "ConnectionStrings__events": "{events.connectionString}",
                "MQTT_HOST": "{mqtt.bindings.mqtt.host}",
                "HTTP_PORTS": "{web.bindings.http.targetPort}"
              },
              "bindings": { "http": { "scheme": "http", "protocol": "tcp", "transport": "http", "external": true } }
            }
          }
        }
        """)!;

    public static EnvironmentConfig Config(Action<RailwayTargetConfig>? configure = null)
    {
        var cfg = new RailwayTargetConfig { ProjectId = ProjectId };
        configure?.Invoke(cfg);
        var config = new EnvironmentConfig
        {
            Name = "prod",
            Target = DeploymentTargetType.Parse(RailwayDeploymentTarget.Id),
            ContainerRegistry = "ghcr.io/acme",
            ImageTag = "v1.2.0",
            Parameters = { ["pg-password"] = PgPassword, ["cache-password"] = CachePassword, ["api-key"] = ApiKey, ["mysql-password"] = "mysql-S3cret", ["mongo-password"] = "mongo-S3cret" }
        };
        config.TargetConfig[RailwayTargetConfig.Key] = JsonSerializer.SerializeToElement(cfg);
        return config;
    }

    public sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("deployify-railway-tests-").FullName;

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
