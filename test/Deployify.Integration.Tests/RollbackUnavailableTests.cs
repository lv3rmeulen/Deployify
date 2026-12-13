using System;
using System.CommandLine;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Rollouts;
using Shouldly;
using Spectre.Console;
using Xunit;

namespace Deployify.Integration.Tests;

/// <summary>
/// rollback restores each service and then waits for it to be healthy, so where a rollout can't
/// run it refuses before restoring anything, a dry run included.
/// </summary>
[Collection(nameof(ConsoleOutput))]
public sealed class RollbackUnavailableTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IAnsiConsole _original = AnsiConsole.Console;
    private readonly StringWriter _out = new();
    private readonly TempDir _dir = new();

    public RollbackUnavailableTests() => AnsiConsole.Console = PlainConsole.Create(_out, width: 300);

    public void Dispose()
    {
        AnsiConsole.Console = _original;
        _dir.Dispose();
    }

    private static JsonElement Json(object value) => JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(value));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhereARolloutCantRun_RollbackIsRefused_BeforeAnythingIsRestored(bool dryRun)
    {
        // Argo CD with autoSync off: a restored commit would never be synced, so waiting for it would time out.
        await Harness.WriteStateAsync(_dir.Path, new DeployifyStateFile
        {
            ActiveEnvironment = "local",
            Environments =
            {
                ["local"] = new EnvironmentConfig
                {
                    Target = DeploymentTargetType.ArgoCd,
                    ContainerRegistry = "reg.example.com/app",
                    ImageTag = "v1.0.0",
                    OutputPath = "deployify-output",
                    TargetConfig =
                    {
                        ["kubernetes"] = Json(new { namespacePrefix = "test" }),
                        ["gitops"] = Json(new { repoUrl = "https://git.example.com/config.git", checkoutDirectory = Path.Combine(_dir.Path, "checkout") }),
                        ["argocd"] = Json(new { autoSync = false })
                    }
                }
            }
        }, Ct);
        await using (var journal = await RolloutJournal.BeginAsync(_dir.Path, "local", "Argo CD (GitOps)", [["api"]], ct: Ct))
        {
            var api = journal.Record.Service("api");
            api.Snapshot = new ServiceSnapshot { ServiceName = "api", Existed = true, Revision = "0123456789abcdef0123456789abcdef01234567" };
            api.State = ServiceRolloutState.Healthy;
            journal.Record.State = RolloutState.Succeeded;
            await journal.SaveAsync(Ct);
        }

        string[] args = ["rollback", "--project-path", _dir.Path, "--auto-approve", .. dryRun ? ["--dry-run"] : Array.Empty<string>()];
        var exit = await CommandRunner.BuildFull().InvokeAsync(args, Ct);

        exit.ShouldBe(1);
        _out.ToString().ShouldContain("autoSync is off");
        _out.ToString().ShouldContain("Nothing was changed");
        Directory.Exists(Path.Combine(_dir.Path, "checkout")).ShouldBeFalse(); // git never ran
        var record = (await RolloutJournal.ListAsync(_dir.Path, "local", Ct))[0].Record;
        record.State.ShouldBe(RolloutState.Succeeded); // the journal wasn't touched
    }
}
