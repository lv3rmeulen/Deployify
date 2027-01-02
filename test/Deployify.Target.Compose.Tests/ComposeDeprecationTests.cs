using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace Deployify.Target.Compose.Tests;

/// <summary>Settings the Compose target no longer uses warn, once, before they go away (#16, #22).</summary>
public sealed class ComposeDeprecationTests
{
    private sealed class RecordingLogger : ILogger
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

    private static async Task<List<string>> WarningsAsync(ComposeTargetConfig cfg, int runs = 1)
    {
        var logger = new RecordingLogger();
        var generator = new ComposeFileGenerator(logger);
        for (var i = 0; i < runs; i++)
        {
            await generator.GenerateAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), cfg, TestContext.Current.CancellationToken);
        }

        return logger.Warnings;
    }

    [Fact]
    public async Task ACustomOutputPath_Warns_Once()
        => (await WarningsAsync(new ComposeTargetConfig { ProjectName = "p", OutputPath = "out", GenerateHealthChecks = false }, runs: 2))
            .ShouldHaveSingleItem().ShouldContain("compose.outputPath is deprecated and not used");

    /// <summary>Every state file written by init has the default, so it mustn't warn.</summary>
    [Fact]
    public async Task TheDefaultOutputPath_DoesntWarn()
        => (await WarningsAsync(new ComposeTargetConfig { ProjectName = "p" })).ShouldNotContain(w => w.Contains("outputPath"));

    [Fact]
    public async Task GenerateMergedFileFalse_Warns()
        => (await WarningsAsync(new ComposeTargetConfig { ProjectName = "p", GenerateMergedFile = false }))
            .ShouldContain(w => w.Contains("compose.generateMergedFile is deprecated and ignored"));
}
