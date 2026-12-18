using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>
/// The zip deployify package uploads: the publish output plus a launcher the job runs with the
/// shell, so the app starts whatever it's called and whether or not the zip kept its executable bit.
/// </summary>
public sealed class RawExecPackageTests
{
    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void EntryAssembly_ComesFromTheRuntimeConfig_NotTheServiceName()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "MyCompany.Api.runtimeconfig.json"), "{}");
        File.WriteAllText(Path.Combine(dir.Path, "MyCompany.Api.dll"), "");

        RawExecPackage.EntryAssembly(dir.Path).ShouldBe("MyCompany.Api");
    }

    [Fact]
    public void EntryAssembly_WithSeveralApps_TakesTheProjects_OrRefuses()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "Api.runtimeconfig.json"), "{}");
        File.WriteAllText(Path.Combine(dir.Path, "Tool.runtimeconfig.json"), "{}");

        RawExecPackage.EntryAssembly(dir.Path, "api").ShouldBe("Api");
        Should.Throw<InvalidOperationException>(() => RawExecPackage.EntryAssembly(dir.Path, "Other"));
    }

    [Fact]
    public void EntryAssembly_RefusesAFolderThatIsntAPublishOutput()
    {
        using var dir = new TempDir();

        Should.Throw<InvalidOperationException>(() => RawExecPackage.EntryAssembly(dir.Path))
            .Message.ShouldContain("runtimeconfig.json");
    }

    [Fact]
    public void Script_RunsTheExecutable_OrTheDllWithDotnet()
    {
        var script = RawExecPackage.Script("MyCompany.Api");

        script.ShouldStartWith("#!/bin/sh\n");
        script.ShouldNotContain("\r");
        script.ShouldContain("app='MyCompany.Api'\n");
        script.ShouldContain("chmod +x \"$here/$app\"");
        script.ShouldContain("exec \"$here/$app\" \"$@\"");
        script.ShouldContain("exec dotnet \"$here/$app.dll\" \"$@\"");
    }

    [Fact]
    public void Script_QuotesAnAppNameWithAQuote()
        => RawExecPackage.Script("it's").ShouldContain("app='it'\\''s'\n");

    [Fact]
    public async Task Create_ZipsTheOutputWithTheLauncher_AndReturnsItsChecksum()
    {
        using var dir = new TempDir();
        var publish = Directory.CreateDirectory(Path.Combine(dir.Path, "publish")).FullName;
        File.WriteAllText(Path.Combine(publish, "Api.runtimeconfig.json"), "{}");
        File.WriteAllText(Path.Combine(publish, "Api"), "binary");
        var zipPath = Path.Combine(dir.Path, "api.zip");

        var (app, checksum) = await RawExecPackage.CreateAsync(publish, zipPath, "Api", Ct);

        app.ShouldBe("Api");
        checksum.ShouldBe(await RawExecPackage.ChecksumAsync(zipPath, Ct));
        checksum.ShouldMatch("^sha256:[0-9a-f]{64}$");
        using var zip = ZipFile.OpenRead(zipPath);
        zip.Entries.Select(e => e.FullName).Order().ShouldBe(["Api", "Api.runtimeconfig.json", "deployify-start.sh"]);
        using var reader = new StreamReader(zip.GetEntry("deployify-start.sh")!.Open(), Encoding.UTF8);
        (await reader.ReadToEndAsync(Ct)).ShouldBe(RawExecPackage.Script("Api"));
        File.Exists(Path.Combine(publish, "deployify-start.sh")).ShouldBeFalse(); // the publish output is left alone
    }

    [Fact]
    public async Task Create_RefusesAPublishOutputThatHasALauncherAlready()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "Api.runtimeconfig.json"), "{}");
        File.WriteAllText(Path.Combine(dir.Path, "deployify-start.sh"), "");

        await Should.ThrowAsync<InvalidOperationException>(() =>
            RawExecPackage.CreateAsync(dir.Path, Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.zip"), null, Ct));
    }
}
