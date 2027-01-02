using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Deployify.Core.Deployments;
using Deployify.Core.Expressions;
using Deployify.Core.Models;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests;

/// <summary>Files from <c>WithContainerFiles</c> in the manifest (#55).</summary>
public sealed class ContainerFilesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("deployify-files-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private AspireManifest Load(string source) => JsonSerializer.Deserialize<AspireManifest>($$"""
        {
          "resources": {
            "web": { "type": "container.v1", "image": "nginx:1" },
            "deployify": {
              "type": "deployify.v0",
              "settings": { "containerFiles": { "web": { "files": [ { "path": "/etc/x.conf", "source": "{{source}}", "mode": "0600", "uid": 5, "gid": 6 } ] } } }
            }
          }
        }
        """)!.WithContainerFilesRelativeTo(Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName).WithTargetSettings();

    [Fact]
    public void AFileFromDisk_IsReadWhenTheManifestIsLoaded()
    {
        File.WriteAllText(Path.Combine(_dir, "x.conf"), "a {web.value}");

        var file = ContainerFiles.Read(Load("../x.conf").Resources["web"])!.Files.ShouldHaveSingleItem();

        ExpressionTemplate.Parse(file.Content!).Segments.ShouldBe([new LiteralSegment("a {web.value}")]);
        (file.Source, file.Mode, file.Uid, file.Gid).ShouldBe((null, "0600", 5, 6));
    }

    [Fact]
    public void AFileThatIsGone_Binary_OrTooLarge_IsLeftOut_WithTheReason()
    {
        File.WriteAllBytes(Path.Combine(_dir, "binary"), [0xff, 0xfe, 0, 1]);
        File.WriteAllBytes(Path.Combine(_dir, "large"), new byte[ContainerFiles.MaxBytes + 1]);

        foreach (var (source, reason) in new[] { ("gone", "gone"), ("binary", "isn't a text file"), ("large", "larger than 1 MB") })
        {
            var set = ContainerFiles.Read(Load($"../{source}").Resources["web"])!;
            set.Files.ShouldBeEmpty();
            set.Problems.ShouldHaveSingleItem().ShouldContain(reason);
        }
    }

    [Fact]
    public void ATargetWithoutFiles_Warns_AndOneWithThem_OnlyAboutProblems()
    {
        File.WriteAllText(Path.Combine(_dir, "x.conf"), "a");
        var reporter = Substitute.For<IDeploymentReporter>();

        ContainerFiles.Report(Load("../x.conf"), supported: true, "Docker Compose", reporter);
        reporter.DidNotReceiveWithAnyArgs().Warn(default!);

        ContainerFiles.Report(Load("../gone"), supported: true, "Docker Compose", reporter);
        reporter.Received(1).Warn(Arg.Is<string>(m => m.Contains("/etc/x.conf is left out")));

        ContainerFiles.Report(Load("../x.conf"), supported: false, "Nomad", reporter);
        reporter.Received(1).Warn(Arg.Is<string>(m => m.Contains("'web'") && m.Contains("Nomad")));
    }

    [Theory]
    [InlineData("{a.b}")]
    [InlineData("{{a.b}}")]
    [InlineData("{{{a.b}}}")]
    [InlineData("{ \"a\": {} } {{ .x }} {a.b}{c.d} }")]
    public void EscapedText_ParsesBackToItself(string text)
        => string.Concat(ExpressionTemplate.Parse(ExpressionTemplate.Escape(text)).Segments.Select(s => s.ShouldBeOfType<LiteralSegment>().Text))
            .ShouldBe(text);
}
