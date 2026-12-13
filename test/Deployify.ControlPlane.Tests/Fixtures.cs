using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.ControlPlane.Cli;
using Deployify.ControlPlane.Hubs;
using Deployify.ControlPlane.Options;
using Deployify.ControlPlane.State;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Deployify.ControlPlane.Tests;

/// <summary>A clock tests move by hand.</summary>
internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;

    public static ManualTime At2026() => new(new DateTimeOffset(2026, 12, 4, 17, 0, 0, TimeSpan.Zero));
}

/// <summary>
/// An AppHost directory with a deployify-state.json of dev, staging and prod (local state), and the
/// control plane's services over it.
/// </summary>
internal sealed class ControlPlaneFixture : IDisposable
{
    public const string StateFile = """
        {
          "ActiveEnvironment": "dev",
          "Environments": {
            "base": { "Abstract": true, "Target": "Compose" },
            "dev": { "Extends": "base" },
            "staging": { "Extends": "base", "Target": "Kubernetes" },
            "prod": { "Extends": "base", "Target": "Kubernetes" }
          }
        }
        """;

    public ControlPlaneFixture()
    {
        Directory = Path.Combine(Path.GetTempPath(), "deployify-cp-" + Guid.NewGuid().ToString("N")[..8]);
        System.IO.Directory.CreateDirectory(Directory);
        File.WriteAllText(Path.Combine(Directory, "deployify-state.json"), StateFile);

        Options = new ControlPlaneOptions
        {
            WorkingDirectory = Directory,
            PublicUrl = "https://deploy.acme.test",
            Environments =
            {
                ["staging"] = new EnvironmentPolicy { PromoteFrom = "dev", RequiredApprovals = 0, Deployers = ["*"] },
                ["prod"] = new EnvironmentPolicy
                {
                    PromoteFrom = "staging",
                    RequiredApprovals = 1,
                    Deployers = ["role:developers"],
                    Approvers = ["role:release-managers", "user:marie"],
                    RequireSignature = true
                }
            }
        };

        var options = Microsoft.Extensions.Options.Options.Create(Options);
        Catalog = new EnvironmentCatalog(options, NullLogger<EnvironmentCatalog>.Instance);
        Refresher = new StateRefresher();
        Hub = Substitute.For<IHubContext<ControlPlaneHub, IControlPlaneClient>>();
        Notifier = new HubNotifier(Hub);
        Cli = new FakeCli();
        Requests = new Requests.RequestService(Catalog, Cli, Notifier, Refresher, options, Time,
            NullLogger<Requests.RequestService>.Instance);
    }

    public string Directory { get; }

    public ControlPlaneOptions Options { get; }

    public ManualTime Time { get; } = ManualTime.At2026();

    public EnvironmentCatalog Catalog { get; }

    public StateRefresher Refresher { get; }

    public IHubContext<ControlPlaneHub, IControlPlaneClient> Hub { get; }

    public HubNotifier Notifier { get; }

    public FakeCli Cli { get; }

    public Requests.RequestService Requests { get; }

    public async Task<CatalogEnvironment> EnvironmentAsync(string name)
        => await Catalog.FindAsync(name) ?? throw new InvalidOperationException($"No {name}");

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>Answers CLI commands from canned results and records what it was asked to run.</summary>
internal sealed class FakeCli : IDeployifyCli
{
    private readonly List<(Func<IReadOnlyList<string>, bool> Match, Func<IReadOnlyList<string>, CliResult> Respond)> _rules = [];

    public List<(IReadOnlyList<string> Args, IReadOnlyDictionary<string, string>? Environment)> Calls { get; } = [];

    /// <summary>Completes when a run command (not a preview) is called this many times.</summary>
    public TaskCompletionSource RunFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FakeCli When(string command, CliResult result, bool dryRun = false)
    {
        _rules.Add((args => args[0] == command && args.Contains("--dry-run") == dryRun, _ => result));
        return this;
    }

    public string Describe(IReadOnlyList<string> args) => "deployify " + string.Join(' ', args);

    public Task<CliResult> RunAsync(IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? environment = null,
        Action<CliLine>? onLine = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        lock (Calls)
        {
            Calls.Add((args, environment));
        }

        for (var i = _rules.Count - 1; i >= 0; i--)
        {
            if (_rules[i].Match(args))
            {
                var result = _rules[i].Respond(args);
                foreach (var line in result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    onLine?.Invoke(new CliLine(line.TrimEnd('\r'), false));
                }

                return Task.FromResult(result);
            }
        }

        return Task.FromResult(new CliResult(0, "", ""));
    }

    public IReadOnlyList<IReadOnlyList<string>> RunCommands
    {
        get
        {
            lock (Calls)
            {
                return [.. Calls.Select(c => c.Args).Where(a => !a.Contains("--output"))];
            }
        }
    }
}

internal static class Json
{
    // What the CLI's previews report, and the run passes back as --expect-fingerprint.
    public const string PlanFingerprint = "1111111111111111111111111111111111111111111111111111111111111111";
    public const string PromoteFingerprint = "2222222222222222222222222222222222222222222222222222222222222222";
    public const string RollbackFingerprint = "3333333333333333333333333333333333333333333333333333333333333333";

    public static string PromotePreview(string tag = "5d07be1", string? problem = null, bool? signatureVerified = true) => $$"""
        {
          "schemaVersion": 1, "command": "promote", "success": {{(problem is null ? "true" : "false")}}, "exitCode": {{(problem is null ? 0 : 1)}},
          "error": {{(problem is null ? "null" : $"\"{problem}\"")}}, "environment": "prod", "target": { "id": "Kubernetes", "name": "Kubernetes" },
          "diagnostics": [ { "severity": "warning", "message": "worker has no health check" } ],
          "result": {
            "from": "staging", "to": "prod", "imageTag": "{{tag}}", "dryRun": true, "promoted": false, "recorded": 0, "copyTool": "crane",
            "fingerprint": "{{PromoteFingerprint}}",
            "images": [
              { "service": "api", "repository": "prod.azurecr.io/shop/api", "tag": "{{tag}}", "digest": "sha256:b8120000000000000000000000000000000000000000000000000000000c3f",
                "sourceRepository": "staging.azurecr.io/shop/api", "sourceTag": "{{tag}}", "needsCopy": true, "alreadyPromoted": false, "copied": false,
                "problem": {{(problem is null ? "null" : $"\"{problem}\"")}}, "attestationsCopied": null, "signaturesCopied": null,
                "signatureVerified": {{(signatureVerified is null ? "null" : signatureVerified.Value ? "true" : "false")}} }
            ]
          }
        }
        """;

    public const string Plan = """
        {
          "schemaVersion": 1, "command": "plan", "success": true, "exitCode": 0, "error": null, "environment": "prod",
          "target": { "id": "Kubernetes", "name": "Kubernetes" }, "diagnostics": [],
          "result": {
            "create": [], "update": ["api", "worker"], "delete": ["old"], "unchanged": ["redis"],
            "unknown": [ { "service": "web", "reason": "timed out" } ], "skipped": [],
            "upToDate": false, "deletesOnApply": true, "blocked": false, "blockedReason": null, "manifestFindings": [],
            "fingerprint": "1111111111111111111111111111111111111111111111111111111111111111"
          }
        }
        """;

    /// <summary><c>rollback --dry-run --output json</c>: api goes back a revision, worker was new.</summary>
    public static string RollbackPreview(bool? signaturesVerified = null, bool nothingLeft = false, string? error = null) => $$"""
        {
          "schemaVersion": 1, "command": "rollback", "success": {{(error is null ? "true" : "false")}}, "exitCode": {{(error is null ? 0 : 1)}},
          "error": {{(error is null ? "null" : $"\"{error}\"")}}, "environment": "prod", "target": null,
          "diagnostics": [{{(error is null ? "" : $"{{\"severity\": \"error\", \"message\": \"{error}\"}}")}}],
          "result": { "rolloutId": "20261204-101500-prod", "state": "succeeded", "startedAt": "2026-12-04T10:15:00+00:00",
            "dryRun": true, "rolledBack": false, "newerRollouts": false, "fingerprint": "{{RollbackFingerprint}}",
            "signaturesVerified": {{(signaturesVerified is { } v ? (v ? "true" : "false") : "null")}},
            "services": [{{(nothingLeft ? "" : """
              { "service": "api", "revision": "api-6d9f", "removes": false },
              { "service": "worker", "revision": null, "removes": true }
            """)}}] }
        }
        """;

    public const string Drift = """
        {
          "schemaVersion": 1, "command": "drift", "success": false, "exitCode": 2, "error": null, "environment": null,
          "target": null, "diagnostics": [],
          "result": {
            "drifted": true,
            "environments": [
              { "environment": "prod", "target": { "id": "Kubernetes", "name": "Kubernetes" }, "status": "drifted",
                "checkedAt": "2026-12-04T16:00:00+00:00", "reason": null, "deployed": null,
                "entries": [ { "service": "worker", "kind": "changed", "field": "replicas", "live": "1", "deployed": "2", "reason": null } ],
                "ignored": 0, "fingerprint": "abc", "alert": null },
              { "environment": "staging", "target": null, "status": "inSync", "checkedAt": "2026-12-04T16:00:01+00:00",
                "reason": null, "deployed": null, "entries": [], "ignored": 0, "fingerprint": "", "alert": null }
            ]
          }
        }
        """;
}
