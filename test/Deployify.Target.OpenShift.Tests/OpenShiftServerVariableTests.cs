using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Target.Kubernetes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.OpenShift.Tests;

/// <summary>These set OPENSHIFT_SERVER and OPENSHIFT_TOKEN, which every OpenShift test reads, so they run alone.</summary>
[CollectionDefinition(nameof(ServerVariable), DisableParallelization = true)]
public sealed class ServerVariable;

/// <summary>
/// OPENSHIFT_SERVER logs in with a token only where the environment names no kubeconfig or context
/// of its own, so a variable set for one environment can't send another to its cluster.
/// </summary>
[Collection(nameof(ServerVariable))]
public sealed class OpenShiftServerVariableTests : IDisposable
{
    private const string VariableServer = "https://api.staging.example.com:6443";

    private readonly string? _server = Environment.GetEnvironmentVariable(OpenShiftDeploymentTarget.ServerVariable);
    private readonly string? _token = Environment.GetEnvironmentVariable(OpenShiftDeploymentTarget.TokenVariable);
    private readonly CapturingLoggers _loggers = new();
    private readonly OpenShiftDeploymentTarget _target;

    public OpenShiftServerVariableTests()
    {
        Environment.SetEnvironmentVariable(OpenShiftDeploymentTarget.ServerVariable, VariableServer);
        Environment.SetEnvironmentVariable(OpenShiftDeploymentTarget.TokenVariable, "staging-token");
        _target = new OpenShiftDeploymentTarget(Substitute.For<IPublisher>(), _loggers, new FakeProcessRunner());
    }

    public void Dispose()
    {
        _target.Dispose();
        Environment.SetEnvironmentVariable(OpenShiftDeploymentTarget.ServerVariable, _server);
        Environment.SetEnvironmentVariable(OpenShiftDeploymentTarget.TokenVariable, _token);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<KubernetesTargetConfig> ConnectAsync(EnvironmentConfig config)
        => KubernetesDeploymentTarget.GetConfig(await _target.ConnectAsync(config, Ct));

    [Fact]
    public async Task TheVariable_LogsIn_WhenTheEnvironmentNamesNoKubeconfigOrContext()
    {
        var kubernetes = await ConnectAsync(Fixtures.Config());

        kubernetes.Context.ShouldBe(OpenShiftKubeconfig.ContextName);
        File.ReadAllText(kubernetes.KubeConfigPath!).ShouldContain($"server: \"{VariableServer}\"");
        _loggers.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheVariable_IsIgnored_WhenTheEnvironmentNamesAContext()
    {
        var prod = Fixtures.Config(kubernetes: new { namespacePrefix = "prod", context = "prod-cluster" });

        var kubernetes = await ConnectAsync(prod);
        await ConnectAsync(prod);

        kubernetes.Context.ShouldBe("prod-cluster");
        kubernetes.KubeConfigPath.ShouldBeNull();
        var warning = _loggers.Warnings.ShouldHaveSingleItem();
        warning.ShouldContain("OPENSHIFT_SERVER");
        warning.ShouldContain("\"env:OPENSHIFT_SERVER\"");
        warning.ShouldNotContain("staging-token");
    }

    [Fact]
    public async Task TheVariable_IsIgnored_WhenTheEnvironmentNamesAKubeconfig()
    {
        using var dir = new TempDir();
        var prod = Fixtures.Config(kubernetes: new { namespacePrefix = "prod", kubeConfigPath = dir.File("prod.kubeconfig") });

        var kubernetes = await ConnectAsync(prod);

        kubernetes.KubeConfigPath.ShouldBe(dir.File("prod.kubeconfig"));
        kubernetes.Context.ShouldBeNull();
        File.Exists(dir.File("prod.kubeconfig")).ShouldBeFalse();
        _loggers.Warnings.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AServerSetInTheEnvironment_StillWins_AndSaysTheContextIsIgnored()
    {
        var config = Fixtures.Config(
            new { server = "env:OPENSHIFT_SERVER" },
            new { namespacePrefix = "staging", context = "old-context" });

        var kubernetes = await ConnectAsync(config);

        kubernetes.Context.ShouldBe(OpenShiftKubeconfig.ContextName);
        File.ReadAllText(kubernetes.KubeConfigPath!).ShouldContain($"server: \"{VariableServer}\"");
        _loggers.Warnings.ShouldHaveSingleItem().ShouldContain("kubernetes.context");
    }

    private sealed class CapturingLoggers : ILoggerFactory
    {
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_warnings)
                {
                    return [.. _warnings];
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new Logger(_warnings);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class Logger(List<string> warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                {
                    lock (warnings)
                    {
                        warnings.Add(formatter(state, exception));
                    }
                }
            }
        }
    }
}
