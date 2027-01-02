using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Models;
using Shouldly;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Deployify.Target.Compose.Tests;

/// <summary>Files from <c>WithContainerFiles</c> reach the container as Compose configs (#55).</summary>
public sealed class ComposeContainerFilesTests : IDisposable
{
    private readonly TempDir _dir = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private static AspireManifest Manifest(string content) => new()
    {
        Resources = new Dictionary<string, AspireResource>
        {
            ["db-password"] = JsonSerializer.Deserialize<AspireResource>(
                """{ "type": "parameter.v0", "value": "{db-password.inputs.value}", "inputs": { "value": { "type": "string", "secret": true } } }""")!,
            ["web"] = new()
            {
                Type = "container.v1",
                Image = "nginx:1",
                Annotations = new()
                {
                    [TargetSettings.Annotation(ContainerFiles.ManifestKey)] = JsonSerializer.Serialize(
                        new ContainerFileSet { Files = [new() { Path = "/etc/web/web.conf", Content = content, Mode = "0640", Uid = 101, Gid = 102 }] },
                        ContainerFiles.JsonOptions)
                }
            }
        }
    };

    private async Task<(YamlMappingNode Merged, YamlMappingNode Service, string Text)> WriteAsync(string content, string password = "S3cret", bool envFile = true)
    {
        var config = Fixtures.ComposeConfig();
        config.Parameters["db-password"] = password;
        var cfg = new ComposeTargetConfig { ProjectName = "testproject", GenerateEnvFile = envFile, GenerateProfiles = false };
        var generator = new ComposeFileGenerator();
        var services = await generator.GenerateAsync(Manifest(content), config, cfg, Ct);
        var service = await File.ReadAllTextAsync(await generator.WriteServiceFileAsync(services[0], _dir.Path, cfg, Ct), Ct);
        var merged = await File.ReadAllTextAsync(await generator.WriteMergedFileAsync(services, _dir.Path, cfg, Ct), Ct);
        return (Root(merged), Root(service), merged);
    }

    private static YamlMappingNode Root(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    private static (string Name, string Content) Config(YamlMappingNode root)
    {
        var (name, value) = ((YamlMappingNode)root["configs"]).Children.ShouldHaveSingleItem();
        return (((YamlScalarNode)name).Value!, ((YamlScalarNode)value["content"]).Value!);
    }

    [Fact]
    public async Task AFile_IsAConfig_InTheMergedFileAndTheServiceFile()
    {
        var (merged, service, _) = await WriteAsync("listen 80;\n");

        foreach (var root in new[] { merged, service })
        {
            var (name, content) = Config(root);
            content.ShouldBe("listen 80;\n");
            var mount = root["services"]["web"]["configs"][0];
            mount["source"].ToString().ShouldBe(name);
            mount["target"].ToString().ShouldBe("/etc/web/web.conf");
            mount["mode"].ToString().ShouldBe("0640");
            mount["uid"].ToString().ShouldBe("101");
            mount["gid"].ToString().ShouldBe("102");
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("no newline at the end")]
    [InlineData("  indented first line\nend  \n\n\n")]
    [InlineData("server {\n\tlisten\t80;\n\n\troot /;\n}\n")]
    [InlineData("windows\r\nlines\r\n")]
    [InlineData("\ttab: \nkey: \n  two: spaces\n")]
    [InlineData("# comment\n---\n...\n- \"quoted\" 'text' \\n é 漢 😀\n")]
    public async Task TheText_ArrivesAsItIs(string text)
        => Config((await WriteAsync(ExpressionTemplate.Escape(text))).Merged).Content.ShouldBe(text);

    [Fact]
    public async Task ADollar_IsEscaped_AndBracesArent()
        => Config((await WriteAsync(ExpressionTemplate.Escape("$uri {web.value} {{ .Name }} ${X}"))).Merged).Content
            .ShouldBe("$$uri {web.value} {{ .Name }} $${X}");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecret_IsAReference_FilledFromEnvFiles(bool envFile)
    {
        var (merged, _, text) = await WriteAsync("password={db-password.value}\n", envFile: envFile);

        Config(merged).Content.ShouldBe("password=${Parameters__db_password}\n");
        text.ShouldNotContain("S3cret");
        (await File.ReadAllTextAsync(Path.Combine(_dir.Path, ".env"), Ct)).ShouldContain("Parameters__db_password='S3cret'");
        (await File.ReadAllTextAsync(Path.Combine(_dir.Path, "web", ".env"), Ct)).ShouldContain("Parameters__db_password='S3cret'");
    }

    /// <summary>Compose leaves a container running when only a config's content changes, so the name has to change.</summary>
    [Fact]
    public async Task TheName_ChangesWithTheContent_AndWithASecretInIt()
    {
        var first = Config((await WriteAsync("a {db-password.value}")).Merged).Name;

        Config((await WriteAsync("a {db-password.value}")).Merged).Name.ShouldBe(first);
        Config((await WriteAsync("b {db-password.value}")).Merged).Name.ShouldNotBe(first);
        Config((await WriteAsync("a {db-password.value}", password: "0ther")).Merged).Name.ShouldNotBe(first);
    }

    [Fact]
    public async Task WithoutFiles_ThereAreNoConfigs()
    {
        var generator = new ComposeFileGenerator();
        var cfg = new ComposeTargetConfig { ProjectName = "testproject" };
        var services = await generator.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.ComposeConfig(), cfg, Ct);

        (await File.ReadAllTextAsync(await generator.WriteMergedFileAsync(services, _dir.Path, cfg, Ct), Ct)).ShouldNotContain("configs:");
    }
}
