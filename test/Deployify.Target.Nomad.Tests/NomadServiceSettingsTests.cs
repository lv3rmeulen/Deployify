using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

public sealed class NomadServiceSettingsTests
{
    private static Dictionary<string, NomadServiceSettings> Services(NomadServiceSettings api)
        => new(StringComparer.Ordinal) { ["api"] = api };

    [Fact]
    public void AServiceWithoutSettings_GetsTheDefaults()
    {
        var resources = NomadServiceSettings.Resources("web", Services(new() { Cpu = 1000 }), 256, 128);

        (resources.Cpu, resources.MemoryMB, resources.MemoryMaxMB).ShouldBe((256, 128, (int?)null));
    }

    [Fact]
    public void AServiceSettings_ReplaceTheDefaults_OneByOne()
    {
        var resources = NomadServiceSettings.Resources("api", Services(new() { Memory = 1024, MemoryMax = 2048 }), 256, 128);

        (resources.Cpu, resources.MemoryMB, resources.MemoryMaxMB).ShouldBe((256, 1024, (int?)2048));
    }

    [Theory]
    [InlineData(0, null, null, "services.api.cpu")]
    [InlineData(null, 5, null, "services.api.memory")]
    [InlineData(null, 512, 256, "services.api.memoryMax")]
    public void Values_NomadWouldTurnDown_NameTheSetting(int? cpu, int? memory, int? memoryMax, string setting)
        => Should.Throw<FormatException>(() =>
                NomadServiceSettings.Resources("api", Services(new() { Cpu = cpu, Memory = memory, MemoryMax = memoryMax }), 256, 256))
            .Message.ShouldStartWith(setting);

    [Fact]
    public void ADaprSidecar_Defaults_To50MHzAnd64MB()
    {
        var resources = NomadServiceSettings.DaprResources("api", Services(new() { Cpu = 1000 }), null, null);

        (resources.Cpu, resources.MemoryMB, resources.MemoryMaxMB).ShouldBe((50, 64, (int?)null));
    }

    [Theory]
    [InlineData(0, null, "services.api.dapr.cpu")]
    [InlineData(null, 5, "services.api.dapr.memory")]
    public void ADaprSidecarsValues_NomadWouldTurnDown_NameTheSetting(int? cpu, int? memory, string setting)
        => Should.Throw<FormatException>(() =>
                NomadServiceSettings.DaprResources("api", Services(new() { Dapr = new() { Cpu = cpu, Memory = memory } }), null, null))
            .Message.ShouldStartWith(setting);

    [Fact]
    public void ABadDaprDefault_NamesTheDefault()
        => Should.Throw<FormatException>(() => NomadServiceSettings.DaprResources("api", null, null, 0))
            .Message.ShouldStartWith("defaultDaprMemory");

    [Fact]
    public void ABadDefault_NamesTheDefault()
        => Should.Throw<FormatException>(() => NomadServiceSettings.Resources("web", null, 0, 256))
            .Message.ShouldStartWith("defaultCpu");

    [Fact]
    public void SettingsForAServiceThatIsntThere_AreAWarning_OnceEach()
    {
        var logger = new ListLogger();
        var warned = new HashSet<string>(StringComparer.Ordinal);
        var services = new Dictionary<string, NomadServiceSettings>(StringComparer.Ordinal) { ["api"] = new(), ["apj"] = new() };

        NomadServiceSettings.WarnUnknown(services, ["api", "web"], warned, logger);
        NomadServiceSettings.WarnUnknown(services, ["api", "web"], warned, logger);

        logger.Warnings.ShouldHaveSingleItem().ShouldContain("services.apj");
    }

    private sealed class ListLogger : ILogger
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
}
