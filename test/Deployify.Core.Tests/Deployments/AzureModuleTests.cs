using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Deployments;
using Deployify.Core.Interfaces;
using Deployify.Core.Jobs;
using Deployify.Core.Models;
using Deployify.Core.Rollouts;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests.Deployments;

/// <summary>The AppHost's Azure resources: found next to the manifest, and created before anything is deployed.</summary>
public sealed class AzureModuleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AspireManifest Manifest() => JsonSerializer.Deserialize<AspireManifest>("""
        { "resources": {
            "sku": { "type": "parameter.v0", "value": "{sku.inputs.value}", "inputs": { "value": { "type": "string" } } },
            "storage": { "type": "azure.bicep.v0", "path": "storage.bicep", "params": { "sku": "{sku.value}" } },
            "api": { "type": "container.v0", "image": "nginx", "env": { "BLOBS": "{storage.outputs.blobEndpoint}" } } } }
        """)!;

    [Fact]
    public void TheModulesContent_IsPartOfWhatIsApproved_ButNotWhereItIs()
    {
        using var first = new TempDir();
        using var second = new TempDir();
        var (one, two) = (first.Path, second.Path);
        foreach (var dir in new[] { one, two })
        {
            File.WriteAllText(Path.Combine(dir, "storage.bicep"), "module inner './inner.bicep' = {}");
            File.WriteAllText(Path.Combine(dir, "inner.bicep"), "// one");
        }

        string Fingerprint(string dir) => DeploymentFingerprint.ForApply(Manifest().WithAzureModules(dir), new EnvironmentConfig(), "1", null);
        var before = Fingerprint(one);
        Fingerprint(two).ShouldBe(before, "another folder with the same files");

        File.WriteAllText(Path.Combine(two, "inner.bicep"), "// two");
        Fingerprint(two).ShouldNotBe(before, "a module that the module uses changed");
    }

    [Fact]
    public async Task Audit_KnowsWhatTheTargetCreates_AndWhatTheModulesNeed()
    {
        ManifestAudit.Run(Manifest()).HasErrors.ShouldBeTrue("this target doesn't create it, and api depends on it");

        string[] creates = [ResourceTypes.AzureBicepV0];
        ManifestAudit.Run(Manifest(), handledByTarget: creates).Diagnostics.ShouldBeEmpty();
        ManifestAudit.Run(Manifest(), ["storage"], creates).Skipped.ShouldHaveSingleItem().Name.ShouldBe("storage");

        var parameters = Substitute.For<Core.Expressions.IParameterSource>();
        var audit = await ManifestAudit.CheckParametersAsync(ManifestAuditResult.Empty, Manifest(), parameters, Ct);
        audit.MissingValues.ShouldHaveSingleItem().Resource.ShouldBe("sku");
    }

    private static (IDeploymentTarget Target, List<string> Calls) Target(bool fails)
    {
        var calls = new List<string>();
        var target = Substitute.For<IDeploymentTarget, IRolloutTarget, IInfrastructureTarget>();
        target.DisplayName.Returns("Azure");
        target.ExplainAsync(default!, default!, default).ReturnsForAnyArgs((IReadOnlyList<ServiceExplanation>)[new ServiceExplanation { Name = "api", ImageTag = "1" }]);
        target.GetDependenciesAsync(default!, default!, default).ReturnsForAnyArgs((IReadOnlyList<ServiceDependency>)[]);
        target.ApplyAsync(default!, default!, default!, default).ReturnsForAnyArgs(_ =>
        {
            calls.Add("apply");
            return (IReadOnlyList<DeploymentResult>)[new DeploymentResult { ServiceName = "api", Success = true }];
        });
        var rollout = (IRolloutTarget)target;
        rollout.CaptureAsync(default!, default!, default!, default).ReturnsForAnyArgs(new ServiceSnapshot { ServiceName = "api", Existed = true, Revision = "1" });
        rollout.ApplyServiceAsync(default!, default!, default!, default!, default).ReturnsForAnyArgs(_ =>
        {
            calls.Add("apply");
            return new AppliedRevision { ServiceName = "api", Success = true, Revision = "2" };
        });
        rollout.ObserveAsync(default!, default!, default!, default).ReturnsForAnyArgs(HealthObservation.Healthy());
        var infrastructure = (IInfrastructureTarget)target;
        if (fails)
        {
            infrastructure.ProvisionAsync(default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("quota exceeded"));
        }
        else
        {
            infrastructure.ProvisionAsync(default!, default).ReturnsForAnyArgs(Task.CompletedTask).AndDoes(_ => calls.Add("provision"));
        }

        return (target, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARollout_CreatesThemFirst_AndStopsWhenThatFails(bool fails)
    {
        var (target, calls) = Target(fails);
        using var dir = new TempDir();

        var result = await new RolloutEngine().RunAsync(new RolloutRequest
        {
            Target = target, Rollout = (IRolloutTarget)target, Manifest = Manifest(), Config = new EnvironmentConfig(),
            EnvironmentName = "prod", OutputDirectory = dir.Path, StateDirectory = dir.Path,
            Options = new RolloutOptions { PollInterval = TimeSpan.FromMilliseconds(1), RequiredSuccesses = 1 }
        }, Ct);

        result.Outcome.ShouldBe(fails ? RolloutOutcome.Failed : RolloutOutcome.Succeeded);
        calls.ShouldBe(fails ? [] : ["provision", "apply"]);
        if (fails)
        {
            result.Reason!.ShouldContain("quota exceeded");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APlainApply_CreatesThemFirst_AndStopsWhenThatFails(bool fails)
    {
        var (target, calls) = Target(fails);
        Task Apply() => JobRunner.ApplyAsync(target, Manifest(), new EnvironmentConfig(), "out", JobPlan.Empty, ct: Ct);

        if (fails)
        {
            await Should.ThrowAsync<InvalidOperationException>(Apply);
        }
        else
        {
            await Apply();
        }

        calls.ShouldBe(fails ? [] : ["provision", "apply"]);
    }
}
