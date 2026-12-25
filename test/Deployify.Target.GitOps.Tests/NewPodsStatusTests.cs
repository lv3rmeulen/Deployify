using System.Linq;
using Shouldly;
using Xunit;

namespace Deployify.Target.GitOps.Tests;

/// <summary>
/// Reading why a Deployment's new pods can't start, from the cluster, before the controller's
/// deadline makes it say so.
/// </summary>
public sealed class NewPodsStatusTests
{
    /// <summary>The Deployment at rollout revision 2 (generation 3), unless <paramref name="observed"/> lags.</summary>
    internal static string Deployment(long observed = 3, string? deadline = null) => $$"""
        {
          "metadata": { "name": "api", "generation": 3, "annotations": { "deployment.kubernetes.io/revision": "2" } },
          "spec": { "replicas": 2 },
          "status": {
            "observedGeneration": {{observed}}, "replicas": 3, "updatedReplicas": 1, "availableReplicas": 2,
            "conditions": [ { "type": "Progressing", "status": "{{(deadline is null ? "True" : "False")}}",
                              "reason": "{{(deadline is null ? "ReplicaSetUpdated" : "ProgressDeadlineExceeded")}}",
                              "message": "{{deadline ?? "progressing"}}" } ]
          }
        }
        """;

    /// <summary>Revision 1 (the old pods, hash "old") and revision 2 (the new ones, hash "new").</summary>
    internal const string ReplicaSets = """
        { "items": [
          { "metadata": { "name": "api-old", "labels": { "app": "api", "pod-template-hash": "old" }, "annotations": { "deployment.kubernetes.io/revision": "1" } } },
          { "metadata": { "name": "api-new", "labels": { "app": "api", "pod-template-hash": "new" }, "annotations": { "deployment.kubernetes.io/revision": "2" } } }
        ] }
        """;

    internal static string Pod(string name, string hash, string? waiting = null, string? message = null, int? exitCode = null) => $$"""
        {
          "metadata": { "name": "{{name}}", "labels": { "app": "api", "pod-template-hash": "{{hash}}" } },
          "status": { "containerStatuses": [ {
            "name": "api",
            "state": {{(waiting is null ? """{ "running": {} }""" : $$"""{ "waiting": { "reason": "{{waiting}}", "message": "{{message}}" } }""")}},
            "lastState": {{(exitCode is null ? "{}" : $$"""{ "terminated": { "exitCode": {{exitCode}}, "reason": "Error" } }""")}}
          } ] }
        }
        """;

    internal static string Pods(params string[] pods) => $$"""{ "items": [ {{string.Join(", ", pods)}} ] }""";

    [Fact]
    public void ANewPodInCrashLoopBackOff_IsAProblem_WithHowItExited()
        => NewPodsStatus.Problem(Deployment(), ReplicaSets, Pods(
                Pod("api-old-1", "old"),
                Pod("api-new-1", "new", "CrashLoopBackOff", "back-off 40s restarting failed container", exitCode: 1)))
            .ShouldBe("pod api-new-1: container api is in CrashLoopBackOff (it exited with code 1, Error)");

    [Fact]
    public void ANewPodThatCantPullItsImage_IsAProblem_WithTheKubeletsMessage()
        => NewPodsStatus.Problem(Deployment(), ReplicaSets, Pods(
                Pod("api-new-1", "new", "ImagePullBackOff", "Back-off pulling image \\\"registry.example.com/api:v9\\\"")))
            .ShouldBe("pod api-new-1: container api is in ImagePullBackOff: Back-off pulling image \"registry.example.com/api:v9\"");

    [Fact]
    public void AnOldPodCrashing_IsNotTheNewVersionsProblem()
        => NewPodsStatus.Problem(Deployment(), ReplicaSets, Pods(
                Pod("api-old-1", "old", "CrashLoopBackOff", exitCode: 137),
                Pod("api-new-1", "new")))
            .ShouldBeNull();

    [Theory]
    [InlineData("ErrImagePull")] // one failed pull: the kubelet tries again
    [InlineData("ContainerCreating")]
    [InlineData("CreateContainerConfigError")] // a Secret or ConfigMap the same sync is still creating
    public void AReasonThatCanClearByItself_IsNotAProblemYet(string reason)
        => NewPodsStatus.Problem(Deployment(), ReplicaSets, Pods(Pod("api-new-1", "new", reason, "wait"))).ShouldBeNull();

    [Fact]
    public void BeforeTheDeploymentControllerTookUpTheChange_ThePodsAreTheOldVersion()
        => NewPodsStatus.Problem(Deployment(observed: 2), ReplicaSets, Pods(
                Pod("api-new-1", "new", "CrashLoopBackOff", exitCode: 1)))
            .ShouldBeNull();

    [Fact]
    public void APassedProgressDeadline_IsAProblem()
        => NewPodsStatus.Problem(Deployment(deadline: "ReplicaSet \\\"api-new\\\" has timed out progressing."), ReplicaSets, Pods())
            .ShouldBe("ReplicaSet \"api-new\" has timed out progressing.");
}
