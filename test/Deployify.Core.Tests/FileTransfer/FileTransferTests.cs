using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.FileTransfer;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests.FileTransfer;

public sealed class FileTransferTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "deployify-transfer-" + Guid.NewGuid().ToString("N"));

    public FileTransferTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // ignore
        }
    }

    private static readonly FileTransferContext s_linux =
        new("host.files", "/opt/deployify", WindowsServer: false, "deploy@web01", "deploy", "/keys/id", "HOST_FILES_PASSWORD");

    private static readonly FileTransferContext s_windows =
        new("iis.files", @"C:\inetpub\deployify", WindowsServer: true, "web01", "admin", null, "IIS_FILES_PASSWORD");

    private static IFileTransfer Create(FileTransferConfig config, FileTransferContext context, FakeProcessRunner fake)
        => FileTransfers.Create(config, context, fake, NullLogger.Instance)!;

    private string LocalFile(string name = "package-abc.zip")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, "package bytes");
        return path;
    }

    // ── Settings ─────────────────────────────────────────────────────────────

    [Fact]
    public void Session_IsNoTransfer()
    {
        FileTransfers.Create(null, s_linux, new FakeProcessRunner(), NullLogger.Instance).ShouldBeNull();
        FileTransfers.Create(new FileTransferConfig(), s_linux, new FakeProcessRunner(), NullLogger.Instance).ShouldBeNull();
        FileTransfers.Validate(new FileTransferConfig(), "host.files", remote: false).ShouldBeEmpty();
    }

    [Fact]
    public void Validate_RefusesPlainFtp_UnlessAllowed()
    {
        var ftp = new FileTransferConfig { Method = FileTransferMethod.Ftp, Root = "sites" };

        FileTransfers.Validate(ftp, "iis.files", remote: true).ShouldHaveSingleItem().ShouldContain("allowInsecure");

        ftp.AllowInsecure = true;
        FileTransfers.Validate(ftp, "iis.files", remote: true).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(FileTransferMethod.Ftps)]
    [InlineData(FileTransferMethod.Share)]
    public void Validate_NeedsTheRoot_WhereItCantBeGuessed(FileTransferMethod method)
    {
        FileTransfers.Validate(new FileTransferConfig { Method = method }, "iis.files", remote: true)
            .ShouldHaveSingleItem().ShouldContain("iis.files.root is needed");
        FileTransfers.Validate(new FileTransferConfig { Method = FileTransferMethod.Sftp }, "iis.files", remote: true).ShouldBeEmpty();
    }

    [Fact]
    public void Validate_RefusesAnUpload_ToThisMachine()
        => FileTransfers.Validate(new FileTransferConfig { Method = FileTransferMethod.Sftp }, "host.files", remote: false)
            .ShouldHaveSingleItem().ShouldContain("machine Deployify runs on");

    [Fact]
    public void Validate_FlagsSettingsTheMethodIgnores()
    {
        var errors = FileTransfers.Validate(
            new FileTransferConfig { Method = FileTransferMethod.Sftp, Password = "env:X", CaCertificateFile = "ca.pem", Port = 70000 },
            "host.files", remote: true);

        errors.Count.ShouldBe(3);
    }

    [Theory]
    [InlineData("/opt/deployify", "/opt/deployify/api/incoming/r1.tar.gz", false, "api/incoming/r1.tar.gz")]
    [InlineData("/opt/deployify/", "/opt/deployify/api/incoming/r1.tar.gz", false, "api/incoming/r1.tar.gz")]
    [InlineData(@"C:\Deployify", @"c:\deployify\api\incoming\r1.zip", true, "api/incoming/r1.zip")]
    public void RelativeSegments_AreThePathBelowTheRoot(string root, string path, bool windows, string expected)
        => string.Join('/', FileTransfers.RelativeSegments(root, path, windows)).ShouldBe(expected);

    [Theory]
    [InlineData("/opt/other/api/r1.tar.gz", false)]
    [InlineData("/opt/deployify/../etc/passwd", false)]
    [InlineData("/opt/Deployify/api/r1.tar.gz", false)]
    [InlineData("/opt/deployify", false)]
    public void RelativeSegments_RefusesPathsOutsideTheRoot(string path, bool windows)
        => Should.Throw<InvalidOperationException>(() => FileTransfers.RelativeSegments("/opt/deployify", path, windows));

    // ── SFTP ─────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("web01")]
    [InlineData("deploy@web01.acme.internal")]
    [InlineData("[fd00::1]")]
    [InlineData("{host}")]
    public void A_host_name_is_fine(string host) => FileTransfers.WhyNotHost(host).ShouldBeNull();

    [Theory]
    [InlineData("-oProxyCommand=touch /tmp/x", "would read as an option")]
    [InlineData("-F/dev/null", "would read as an option")]
    [InlineData("web01 -v", "space or control character")]
    [InlineData("web01\nx", "space or control character")]
    public void A_host_that_could_be_an_option_is_refused(string host, string why)
        => FileTransfers.WhyNotHost(host.Replace("\\n", "\n")).ShouldNotBeNull().ShouldContain(why);

    [Fact]
    public void Validate_refuses_a_transfer_host_that_could_be_an_option()
        => FileTransfers.Validate(new FileTransferConfig { Method = FileTransferMethod.Sftp, Host = "-oProxyCommand=x" }, "host.files", remote: true)
            .ShouldHaveSingleItem().ShouldStartWith("host.files.host '-oProxyCommand=x' starts with '-'");

    [Fact]
    public async Task Sftp_PutsThePartFile_ThenRenamesIt()
    {
        var fake = new FakeProcessRunner();
        var local = LocalFile("package-abc.tar.gz");

        await Create(new FileTransferConfig { Method = FileTransferMethod.Sftp, Port = 2222 }, s_linux, fake)
            .UploadAsync(local, "/opt/deployify/api/incoming/r1.tar.gz", Ct);

        var call = fake.Calls.ShouldHaveSingleItem();
        call.FileName.ShouldBe("sftp");
        call.Args.ShouldBe(["-b", "-", "-q", "-o", "BatchMode=yes", "-o", "ConnectTimeout=20", "-P", "2222", "-i", "/keys/id", "-o", "User=deploy", "--", "deploy@web01"]);
        call.WorkingDirectory.ShouldBe(_dir);
        call.Stdin.ShouldBe(
            "-rm \"/opt/deployify/api/incoming/r1.tar.gz.part\"\n" +
            "put \"package-abc.tar.gz\" \"/opt/deployify/api/incoming/r1.tar.gz.part\"\n" +
            "-rm \"/opt/deployify/api/incoming/r1.tar.gz\"\n" +
            "rename \"/opt/deployify/api/incoming/r1.tar.gz.part\" \"/opt/deployify/api/incoming/r1.tar.gz\"\n");
    }

    [Fact]
    public async Task Sftp_WritesWindowsPathsTheWayOpenSshShowsThem()
    {
        var fake = new FakeProcessRunner();

        await Create(new FileTransferConfig { Method = FileTransferMethod.Sftp, UserName = "uploader", KeyFilePath = "up.key" }, s_windows, fake)
            .UploadAsync(LocalFile(), @"C:\inetpub\deployify\prod-api\incoming\r1.zip", Ct);

        var call = fake.Calls.ShouldHaveSingleItem();
        call.Args.ShouldContain("User=uploader");
        call.Args.ShouldContain("up.key");
        call.Stdin!.ShouldContain("put \"package-abc.zip\" \"/C:/inetpub/deployify/prod-api/incoming/r1.zip.part\"");
    }

    [Fact]
    public async Task Sftp_UsesTheConfiguredRootAndHost()
    {
        var fake = new FakeProcessRunner();

        await Create(new FileTransferConfig { Method = FileTransferMethod.Sftp, Host = "files.{host}.lan", Root = "/upload/{host}" }, s_linux, fake)
            .UploadAsync(LocalFile(), "/opt/deployify/api/incoming/r1.zip", Ct);

        var call = fake.Calls.ShouldHaveSingleItem();
        call.Args[^1].ShouldBe("files.web01.lan");
        call.Stdin!.ShouldContain("\"/upload/web01/api/incoming/r1.zip.part\"");
    }

    [Fact]
    public async Task Sftp_SaysWhatFailed()
    {
        var fake = new FakeProcessRunner { Default = new ProcessResult(1, "", "remote open(\"/x\"): Permission denied") };

        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            Create(new FileTransferConfig { Method = FileTransferMethod.Sftp }, s_linux, fake)
                .UploadAsync(LocalFile(), "/opt/deployify/api/incoming/r1.zip", Ct));

        ex.Message.ShouldContain("SFTP to web01");
        ex.Message.ShouldContain("Permission denied");
    }

    [Fact]
    public async Task Sftp_IsUnavailable_WithoutTheClient()
    {
        var fake = new FakeProcessRunner();
        fake.Missing.Add("sftp");

        (await Create(new FileTransferConfig { Method = FileTransferMethod.Sftp }, s_linux, fake).UnavailableReasonAsync(Ct))
            .ShouldNotBeNull().ShouldContain("sftp was not found");
    }

    // ── FTP / FTPS ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Ftps_GivesCurlEverything_OnStandardInput()
    {
        Environment.SetEnvironmentVariable("DEPLOYIFY_TEST_FTP_PASSWORD", "p\"a\\ss");
        try
        {
            var fake = new FakeProcessRunner();
            var local = LocalFile();
            var config = new FileTransferConfig
            {
                Method = FileTransferMethod.Ftps, Root = "sites", UserName = "deployer", Password = "env:DEPLOYIFY_TEST_FTP_PASSWORD",
                CaCertificateFile = "ca.pem", Port = 990
            };

            await Create(config, s_windows, fake).UploadAsync(local, @"C:\inetpub\deployify\prod api\incoming\r1.zip", Ct);

            var call = fake.Calls.ShouldHaveSingleItem();
            call.FileName.ShouldBe("curl");
            call.Args.ShouldBe(["--config", "-"]);
            var settings = call.Stdin!.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            settings.ShouldContain("url = \"ftp://web01:990/sites/prod%20api/incoming/r1.zip.part\"");
            settings.ShouldContain("ssl-reqd");
            settings.ShouldContain("cacert = \"ca.pem\"");
            settings.ShouldContain("user = \"deployer:p\\\"a\\\\ss\"");
            settings.ShouldContain($"upload-file = {FtpTransfer.Value(local)}");
            settings.ShouldContain("ftp-create-dirs");
            settings.Where(s => s.StartsWith("quote", StringComparison.Ordinal)).ShouldBe(
                ["quote = \"-*DELE r1.zip\"", "quote = \"-RNFR r1.zip.part\"", "quote = \"-RNTO r1.zip\""]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEPLOYIFY_TEST_FTP_PASSWORD", null);
        }
    }

    [Fact]
    public async Task Ftp_StartsAtTheServersTop_ForARootWithASlash()
    {
        var fake = new FakeProcessRunner();

        await Create(new FileTransferConfig { Method = FileTransferMethod.Ftp, AllowInsecure = true, Root = "/data/deployify" }, s_linux, fake)
            .UploadAsync(LocalFile(), "/opt/deployify/api/incoming/r1.tar.gz", Ct);

        var settings = fake.Calls.ShouldHaveSingleItem().Stdin!.Split('\n');
        settings.ShouldContain("url = \"ftp://web01/%2Fdata/deployify/api/incoming/r1.tar.gz.part\"");
        settings.ShouldNotContain("ssl-reqd");
        settings.ShouldNotContain(s => s.StartsWith("user", StringComparison.Ordinal)); // anonymous
    }

    [Fact]
    public async Task Ftp_NeedsAPassword_ForAUser()
    {
        var config = new FileTransferConfig { Method = FileTransferMethod.Ftps, Root = "sites", UserName = "deployer" };

        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            Create(config, s_windows, new FakeProcessRunner()).UploadAsync(LocalFile(), @"C:\inetpub\deployify\a\incoming\r.zip", Ct));

        ex.Message.ShouldContain("IIS_FILES_PASSWORD");
    }

    [Fact]
    public async Task Ftps_IsUnavailable_WithACurlThatCantDoIt()
    {
        var fake = new FakeProcessRunner
        {
            Default = new ProcessResult(0, "curl 8.4.0 (x86_64-pc-linux-gnu)\nProtocols: dict file ftp http https\nFeatures: IPv6\n", "")
        };
        var transfer = Create(new FileTransferConfig { Method = FileTransferMethod.Ftps, Root = "x" }, s_linux, fake);

        (await transfer.UnavailableReasonAsync(Ct)).ShouldNotBeNull().ShouldContain("FTPS");

        fake.Default = new ProcessResult(0, "curl 8.4.0\nProtocols: dict file ftp ftps http https\n", "");
        (await transfer.UnavailableReasonAsync(Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Ftp_IsUnavailable_UntilAllowed()
        => (await Create(new FileTransferConfig { Method = FileTransferMethod.Ftp, Root = "x" }, s_linux, new FakeProcessRunner())
                .UnavailableReasonAsync(Ct))
            .ShouldNotBeNull().ShouldContain("allowInsecure");

    // ── Share ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Share_CopiesUnderTheRoot_AndReplacesAnOlderUpload()
    {
        var share = Path.Combine(_dir, "share-web01");
        var transfer = Create(new FileTransferConfig { Method = FileTransferMethod.Share, Root = Path.Combine(_dir, "share-{host}") },
            s_windows, new FakeProcessRunner());
        var target = Path.Combine(share, "prod-api", "incoming", "r1.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "old");

        (await transfer.CheckAsync(Ct)).ShouldBeEmpty();
        await transfer.UploadAsync(LocalFile(), @"C:\inetpub\deployify\prod-api\incoming\r1.zip", Ct);

        File.ReadAllText(target).ShouldBe("package bytes");
        File.Exists(target + ".part").ShouldBeFalse();
    }

    [Fact]
    public async Task Share_CheckSaysWhenTheRootIsMissing()
        => (await Create(new FileTransferConfig { Method = FileTransferMethod.Share, Root = Path.Combine(_dir, "nope") }, s_windows,
                new FakeProcessRunner()).CheckAsync(Ct))
            .ShouldHaveSingleItem().ShouldContain("can't be opened");

    // ── Archives ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("package-aaa.zip", "package-bbb.zip")]
    [InlineData("package-aaa.tar.gz", "package-bbb.tar.gz")]
    public async Task PackageArchives_AreMadeOnce_AndReplaceOlderOnes(string first, string second)
    {
        var package = Path.Combine(_dir, "package");
        Directory.CreateDirectory(Path.Combine(package, "wwwroot"));
        File.WriteAllText(Path.Combine(package, "Api.dll"), "dll");
        File.WriteAllText(Path.Combine(package, "wwwroot", "index.html"), "<html/>");

        var a = await PackageArchives.EnsureAsync(package, Path.Combine(_dir, first), Ct);
        var written = File.GetLastWriteTimeUtc(a);
        (await PackageArchives.EnsureAsync(package, a, Ct)).ShouldBe(a);
        File.GetLastWriteTimeUtc(a).ShouldBe(written);

        var b = await PackageArchives.EnsureAsync(package, Path.Combine(_dir, second), Ct);
        File.Exists(a).ShouldBeFalse();
        File.Exists(b).ShouldBeTrue();

        if (b.EndsWith(".zip", StringComparison.Ordinal))
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(b);
            var names = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
            names.ShouldContain("Api.dll");
            names.ShouldContain("wwwroot/index.html");
        }
    }
}
