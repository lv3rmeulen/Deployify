using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Deployify.Core.Processes;
using Deployify.Core.Services;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests;

public sealed class AppVersionTests
{
    private static System.Func<string, string?> Env(params (string Name, string Value)[] vars)
    {
        var map = vars.ToDictionary(v => v.Name, v => v.Value);
        return name => map.GetValueOrDefault(name);
    }

    private static FakeProcessRunner Git(string describe = "v2.4.0\n", int describeExit = 0, string status = "")
        => new FakeProcessRunner()
            .When(["describe", "--tags", "--exact-match", "HEAD"],
                new ProcessResult(describeExit, describeExit == 0 ? describe : "", describeExit == 0 ? "" : "fatal: no tag exactly matches"))
            .When(["status", "--porcelain"], new ProcessResult(0, status, ""));

    [Theory]
    [InlineData("2.4.0", "2.4.0")]
    [InlineData("v2.4.0", "2.4.0")]
    [InlineData(" V10.1.0-rc.1 ", "10.1.0-rc.1")]
    [InlineData("version-2", "version-2")]
    [InlineData("v", "v")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("2.4 beta", null)]
    public void Normalize_drops_a_leading_v_before_a_digit(string raw, string? expected)
        => AppVersion.Normalize(raw).ShouldBe(expected);

    [Fact]
    public async Task The_variable_wins_without_running_git()
    {
        var runner = Git();

        var version = await AppVersion.ResolveAsync("/repo",
            Env((AppVersion.Variable, "v3.0.0"), ("GITHUB_REF_TYPE", "tag"), ("GITHUB_REF_NAME", "v2.4.0")),
            runner, TestContext.Current.CancellationToken);

        version.ShouldBe("3.0.0");
        runner.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_GitHub_tag_push_names_the_version()
    {
        var version = await AppVersion.ResolveAsync("/repo",
            Env(("GITHUB_REF_TYPE", "tag"), ("GITHUB_REF_NAME", "v2.4.0")), Git(), TestContext.Current.CancellationToken);

        version.ShouldBe("2.4.0");
    }

    [Fact]
    public async Task A_GitHub_branch_push_is_not_a_version()
    {
        var version = await AppVersion.ResolveAsync("/repo",
            Env(("GITHUB_REF_TYPE", "branch"), ("GITHUB_REF_NAME", "main")), Git(describeExit: 128),
            TestContext.Current.CancellationToken);

        version.ShouldBeNull();
    }

    [Fact]
    public async Task GitLab_and_Azure_Pipelines_tags_name_the_version()
    {
        var ct = TestContext.Current.CancellationToken;
        (await AppVersion.ResolveAsync("/repo", Env(("CI_COMMIT_TAG", "v1.2.3")), Git(), ct)).ShouldBe("1.2.3");
        (await AppVersion.ResolveAsync("/repo", Env(("BUILD_SOURCEBRANCH", "refs/tags/v1.2.4")), Git(), ct)).ShouldBe("1.2.4");
    }

    [Fact]
    public async Task Outside_CI_the_git_tag_on_a_clean_HEAD_is_the_version()
    {
        var version = await AppVersion.ResolveAsync("/repo", Env(), Git(), TestContext.Current.CancellationToken);

        version.ShouldBe("2.4.0");
    }

    [Fact]
    public async Task A_tagged_HEAD_with_uncommitted_changes_has_no_version()
    {
        var version = await AppVersion.ResolveAsync("/repo", Env(), Git(status: " M src/Api/Program.cs\n"),
            TestContext.Current.CancellationToken);

        version.ShouldBeNull();
    }

    [Fact]
    public async Task An_untagged_commit_has_no_version()
    {
        var version = await AppVersion.ResolveAsync("/repo", Env(), Git(describeExit: 128),
            TestContext.Current.CancellationToken);

        version.ShouldBeNull();
    }

    [Fact]
    public async Task Without_git_there_is_no_version()
    {
        var runner = Git();
        runner.Missing.Add("git");

        var version = await AppVersion.ResolveAsync("/repo", Env(), runner, TestContext.Current.CancellationToken);

        version.ShouldBeNull();
    }
}
