using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Services;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests;

/// <summary>Replacing a file that another process has open for a moment, as an antivirus scan does on Windows.</summary>
public sealed class FileReplaceTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempDir _dir = new();

    /// <summary>Writes the destination and opens it without delete sharing, for 300 ms.</summary>
    private (string Source, string Destination, Task Released) Setup()
    {
        var destination = Path.Combine(_dir.Path, "state.json");
        var source = destination + ".tmp";
        File.WriteAllText(destination, "old");
        File.WriteAllText(source, "new");
        var scanner = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
        var released = Task.Run(async () =>
        {
            await Task.Delay(300, Ct);
            await scanner.DisposeAsync();
        }, Ct);
        return (source, destination, released);
    }

    [Fact]
    public async Task ReplaceAsync_WaitsForTheFileToBeClosed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to replace a file that is open.");
        var (source, destination, released) = Setup();

        await FileReplace.ReplaceAsync(source, destination, Ct);
        await released;

        (await File.ReadAllTextAsync(destination, Ct)).ShouldBe("new");
        File.Exists(source).ShouldBeFalse();
    }

    [Fact]
    public async Task Replace_WaitsForTheFileToBeClosed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to replace a file that is open.");
        var (source, destination, released) = Setup();

        FileReplace.Replace(source, destination);
        await released;

        (await File.ReadAllTextAsync(destination, Ct)).ShouldBe("new");
    }

    [Fact]
    public async Task AReplace_MovesTheFileIntoPlace()
    {
        var destination = Path.Combine(_dir.Path, "state.json");
        await File.WriteAllTextAsync(destination, "old", Ct);
        await File.WriteAllTextAsync(destination + ".tmp", "new", Ct);

        await FileReplace.ReplaceAsync(destination + ".tmp", destination, Ct);

        (await File.ReadAllTextAsync(destination, Ct)).ShouldBe("new");
        File.Exists(destination + ".tmp").ShouldBeFalse();
    }

    public void Dispose() => _dir.Dispose();
}
