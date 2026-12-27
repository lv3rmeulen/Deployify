using System;
using System.Collections.Generic;
using System.Text.Json;
using Deployify.Core.Models;

namespace Deployify.Target.OpenShift.Tests;

internal static class Fixtures
{
    /// <summary>An external HTTP project and an internal container.</summary>
    public static AspireManifest Manifest() => new()
    {
        Resources = new Dictionary<string, AspireResource>
        {
            ["api"] = new()
            {
                Type = "project.v0",
                Path = "Api/Api.csproj",
                Bindings = new Dictionary<string, AspireBinding>
                {
                    ["http"] = new() { ContainerPort = 8080, Protocol = "http", IsExternal = true }
                }
            },
            ["redis"] = new()
            {
                Type = "container.v0",
                Image = "docker.io/library/redis:7",
                Bindings = new Dictionary<string, AspireBinding> { ["tcp"] = new() { ContainerPort = 6379, Protocol = "tcp" } }
            }
        }
    };

    /// <summary>
    /// As Aspire publishes them: a project with external http and https endpoints (which only
    /// listens on HTTP_PORTS), and a container that serves TLS itself on its https endpoint.
    /// </summary>
    public static AspireManifest WithHttps() => new()
    {
        Resources = new Dictionary<string, AspireResource>
        {
            ["api"] = new()
            {
                Type = "project.v1",
                Path = "Api/Api.csproj",
                Env = new Dictionary<string, string> { ["HTTP_PORTS"] = "{api.bindings.http.targetPort}" },
                Bindings = new Dictionary<string, AspireBinding>
                {
                    ["http"] = new() { Scheme = "http", Protocol = "tcp", Transport = "http", IsExternal = true },
                    ["https"] = new() { Scheme = "https", Protocol = "tcp", Transport = "http", IsExternal = true }
                }
            },
            ["web"] = new()
            {
                Type = "container.v0",
                Image = "quay.io/shop/web:1",
                Bindings = new Dictionary<string, AspireBinding>
                {
                    ["http"] = new() { Scheme = "http", Protocol = "tcp", Transport = "http", ContainerPort = 8080, IsExternal = true },
                    ["https"] = new() { Scheme = "https", Protocol = "tcp", Transport = "http", ContainerPort = 8443, IsExternal = true }
                }
            }
        }
    };

    /// <summary>An OpenShift environment. Without <paramref name="openshift"/>, the kubeconfig 'oc login' wrote is used.</summary>
    public static EnvironmentConfig Config(object? openshift = null, object? kubernetes = null)
    {
        var config = new EnvironmentConfig
        {
            Target = DeploymentTargetType.OpenShift,
            ContainerRegistry = "quay.io/shop",
            ImageTag = "v1"
        };
        config.TargetConfig["kubernetes"] = Element(kubernetes ?? new { namespacePrefix = "shop" });
        if (openshift is not null)
        {
            config.TargetConfig["openshift"] = Element(openshift);
        }

        return config;
    }

    /// <summary>Logs in to a server with a literal token (tests only).</summary>
    public static EnvironmentConfig TokenConfig(string kubeconfigPath, object? kubernetes = null)
        => Config(new { server = "https://api.ocp.example.com:6443", token = "sha256~secret", kubeconfigPath }, kubernetes);

    public static JsonElement Element(object value) => JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(value));
}

internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "deployify-openshift-tests-" + System.IO.Path.GetRandomFileName());

    public TempDir() => System.IO.Directory.CreateDirectory(Path);

    public string File(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Path, recursive: true);
        }
        catch (System.IO.IOException)
        {
        }
    }
}
