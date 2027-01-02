using System;
using System.Collections.Generic;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging;

namespace Deployify.Tests.Shared;

/// <summary>Gives a resource the number of replicas <c>AddDeployify()</c> writes into the manifest for <c>WithReplicas</c>.</summary>
internal static class Replicas
{
    public static AspireManifest WithReplicas(this AspireManifest manifest, string resource, int? replicas)
    {
        if (replicas is { } count)
        {
            (manifest.Resources[resource].Annotations ??= [])[TargetSettings.Annotation(ResourceReplicas.ManifestKey)] =
                count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return manifest;
    }

    /// <summary>Sets the environment's <c>serviceOverrides.{service}.count</c>, which goes before the AppHost's replicas.</summary>
    public static EnvironmentConfig WithCount(this EnvironmentConfig config, string service, int? count)
    {
        if (count is not null)
        {
            config.ServiceOverrides[service] = new ServiceOverride { Count = count };
        }

        return config;
    }
}

/// <summary>A logger that keeps the warnings.</summary>
internal sealed class WarningLog<T> : ILogger<T>
{
    public List<string> Warnings { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (logLevel == LogLevel.Warning)
        {
            Warnings.Add(formatter(state, exception));
        }
    }
}
