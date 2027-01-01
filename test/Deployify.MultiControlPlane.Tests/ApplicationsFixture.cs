using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Deployify.ControlPlane.Cli;
using Deployify.ControlPlane.Options;
using Deployify.ControlPlane.Tests;
using Deployify.MultiControlPlane.Applications;
using Deployify.MultiControlPlane.Hubs;
using Deployify.MultiControlPlane.Options;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Deployify.MultiControlPlane.Tests;

/// <summary>
/// Two applications, shop and billing, each with its own AppHost directory (local state), rules and
/// fake CLI. Developers deploy shop and its release managers approve; only ann approves billing.
/// </summary>
internal sealed class ApplicationsFixture : IDisposable
{
    public ApplicationsFixture()
    {
        Options = new MultiControlPlaneOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(50),
            Administrators = ["role:admins"],
            ApplicationsFile = Path.Combine(Path.GetTempPath(), "deployify-mcp-" + Guid.NewGuid().ToString("N")[..8] + ".json"),
            Applications =
            {
                ["shop"] = new ApplicationOptions
                {
                    Name = "Shop",
                    WorkingDirectory = NewDirectory(ControlPlaneFixture.StateFile),
                    Viewers = ["role:support"],
                    Environments =
                    {
                        ["prod"] = new EnvironmentPolicy
                        {
                            PromoteFrom = "staging", Deployers = ["role:developers"], Approvers = ["role:release-managers"]
                        }
                    }
                },
                ["billing"] = new ApplicationOptions
                {
                    WorkingDirectory = NewDirectory(ControlPlaneFixture.StateFile),
                    Viewers = ["user:bob"],
                    Environments = { ["prod"] = new EnvironmentPolicy { PromoteFrom = "staging", Approvers = ["user:ann"] } }
                }
            }
        };
        Audience = new ApplicationAudience(Hub);
        Registry = Create();
    }

    public MultiControlPlaneOptions Options { get; }

    public ManualTime Time { get; } = ManualTime.At2026();

    public IHubContext<MultiControlPlaneHub, IMultiControlPlaneClient> Hub { get; } = Substitute.For<IHubContext<MultiControlPlaneHub, IMultiControlPlaneClient>>();

    public ApplicationAudience Audience { get; }

    public Dictionary<string, FakeCli> Cli { get; } = [];

    public ApplicationRegistry Registry { get; }

    public ApplicationRuntime App(string id) => Registry.All.Single(a => a.Id == id);

    public void WriteState(string id, string json)
        => File.WriteAllText(Path.Combine(Options.Applications[id].WorkingDirectory, "deployify-state.json"), json);

    public static string NewDirectory(string state)
    {
        var directory = Path.Combine(Path.GetTempPath(), "deployify-mcp-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "deployify-state.json"), state);
        return directory;
    }

    /// <summary>A prod in an S3 bucket, with the default prefix unless given one.</summary>
    public static string S3State(string? prefix = null) => $$"""
        { "Environments": { "prod": { "Target": "Compose", "State": { "Backend": "S3", "S3": { "Bucket": "acme-state" }{{(prefix is null ? "" : $", \"Prefix\": \"{prefix}\"")}} } } } }
        """;

    /// <summary>A registry over the same settings and file, as after a restart.</summary>
    public ApplicationRegistry Create()
        => new(Options, Audience, (id, application, managed) => new ApplicationRuntime(id, application, Options, Hub, Time, NullLoggerFactory.Instance,
            Cli[id] = new FakeCli()
                .When("promote", new CliResult(0, Json.PromotePreview(), ""), dryRun: true)
                .When("plan", new CliResult(0, Json.Plan, ""))
                .When("promote", new CliResult(0, "Recorded 1 digest for prod.\n", ""))
                .When("apply", new CliResult(0, "Done.\n", ""))) { IsManaged = managed }, NullLogger<ApplicationRegistry>.Instance);

    public void Dispose()
    {
        File.Delete(Options.ApplicationsFile);
        foreach (var app in Options.Applications.Values)
        {
            try
            {
                Directory.Delete(app.WorkingDirectory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
