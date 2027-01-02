using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Target.AwsEcs.Tests;

/// <summary>The files that carry a secret value to the AWS CLI are only ever readable by their owner.</summary>
public sealed class EcsSecretFileTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheFile_IsCreatedOwnerOnly_AndNeverOverwritesOne()
    {
        var path = Path.Combine(Path.GetTempPath(), $"deployify-test-{Guid.NewGuid():N}.json");
        try
        {
            await EcsCliClient.WriteOwnerOnlyAsync(path, "{\"Value\":\"s3cret\"}", Ct);

            (await File.ReadAllTextAsync(path, Ct)).ShouldBe("{\"Value\":\"s3cret\"}");
            if (!OperatingSystem.IsWindows())
            {
                File.GetUnixFileMode(path).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            await Should.ThrowAsync<IOException>(() => EcsCliClient.WriteOwnerOnlyAsync(path, "other", Ct));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("put-parameter")]
    [InlineData("put-secret-value")]
    public async Task TheInputFile_IsOwnerOnly_WhileTheCliReadsIt_AndGoneAfterwards(string command)
    {
        string? file = null;
        UnixFileMode? mode = null;
        var fake = new FakeProcessRunner().When(spec => spec.Args.Contains(command), spec =>
        {
            file = spec.Args[spec.Args.ToList().IndexOf("--cli-input-json") + 1]["file://".Length..];
            mode = OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(file);
            return new ProcessResult(0, """{"Version":1,"ARN":"arn:s","VersionId":"v1"}""", "");
        });
        var client = new EcsCliClient(new EcsTargetConfig(), NullLogger.Instance, fake);

        if (command == "put-parameter")
        {
            await client.PutSecureStringParameterAsync("/app/db", "s3cret", Ct);
        }
        else
        {
            await client.PutSecretAsync("app/db", "s3cret", Ct);
        }

        file.ShouldNotBeNull();
        if (!OperatingSystem.IsWindows())
        {
            mode.ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Exists(file).ShouldBeFalse();
    }
}
