using System;
using System.IO;
using Deployify.Core.Processes;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests.Processes;

public sealed class PrivateScriptTests
{
    [Fact]
    public void Write_PutsTheScriptInANewFolder_AndDisposeRemovesIt()
    {
        string folder;
        using (var script = PrivateScript.Write("deployify-host.ps1", "Write-Output 'hi'"))
        {
            Path.GetFileName(script.Path).ShouldBe("deployify-host.ps1");
            File.ReadAllText(script.Path).ShouldBe("Write-Output 'hi'");
            folder = Path.GetDirectoryName(script.Path)!;
        }

        Directory.Exists(folder).ShouldBeFalse();
    }

    [Fact]
    public void EveryRun_GetsAFolderOfItsOwn()
    {
        using var first = PrivateScript.Write("s.ps1", "1");
        using var second = PrivateScript.Write("s.ps1", "2");

        Path.GetDirectoryName(first.Path).ShouldNotBe(Path.GetDirectoryName(second.Path));
        File.ReadAllText(first.Path).ShouldBe("1");
    }

    [Fact]
    public void OnUnix_OnlyTheUserCanOpenTheFolder()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes.");
        using var script = PrivateScript.Write("s.ps1", "x");

        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(Path.GetDirectoryName(script.Path)!)
                .ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
