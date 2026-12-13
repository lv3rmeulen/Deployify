using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Processes;
using Deployify.Core.State;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests.State;

/// <summary>
/// The compare-and-swap contract every state backend has to keep, run against each of them:
/// local files for real, the remote ones against in-memory emulations of their APIs or CLIs.
/// The lock and the inventory are built on this contract alone.
/// </summary>
public abstract class StateBackendContractTests : IDisposable
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private protected readonly TempDir Dir = new();

    protected abstract IStateBackend Backend { get; }

    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    [Fact]
    public async Task Read_OfAMissingKey_IsNull()
        => (await Backend.ReadAsync("deployify/prod/none.json", Ct)).ShouldBeNull();

    [Fact]
    public async Task Create_ThenRead_ReturnsTheDataAndTheSameTag()
    {
        var tag = await Backend.WriteAsync("deployify/prod/a.json", B("{\"v\":1}"), null, Ct);

        var blob = await Backend.ReadAsync("deployify/prod/a.json", Ct);
        blob.ShouldNotBeNull();
        Encoding.UTF8.GetString(blob.Data).ShouldBe("{\"v\":1}");
        blob.ETag.ShouldBe(tag);
    }

    [Fact]
    public async Task Create_OfAnExistingKey_IsAConflict()
    {
        await Backend.WriteAsync("deployify/prod/a.json", B("1"), null, Ct);

        await Should.ThrowAsync<StateConflictException>(() => Backend.WriteAsync("deployify/prod/a.json", B("2"), null, Ct));
    }

    [Fact]
    public async Task Write_WithTheCurrentTag_Succeeds_AndAStaleTag_IsAConflict()
    {
        var first = await Backend.WriteAsync("deployify/prod/a.json", B("1"), null, Ct);
        var second = await Backend.WriteAsync("deployify/prod/a.json", B("2"), first, Ct);

        second.ShouldNotBe(first);
        await Should.ThrowAsync<StateConflictException>(() => Backend.WriteAsync("deployify/prod/a.json", B("3"), first, Ct));
        Encoding.UTF8.GetString((await Backend.ReadAsync("deployify/prod/a.json", Ct))!.Data).ShouldBe("2");
    }

    [Fact]
    public async Task Delete_WithAStaleTag_IsAConflict_AndWithTheCurrentOne_RemovesIt()
    {
        var first = await Backend.WriteAsync("deployify/prod/a.json", B("1"), null, Ct);
        var second = await Backend.WriteAsync("deployify/prod/a.json", B("2"), first, Ct);

        await Should.ThrowAsync<StateConflictException>(() => Backend.DeleteAsync("deployify/prod/a.json", first, Ct));
        await Backend.DeleteAsync("deployify/prod/a.json", second, Ct);

        (await Backend.ReadAsync("deployify/prod/a.json", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Delete_OfAMissingKey_IsFine_WithOrWithoutATag()
    {
        await Backend.DeleteAsync("deployify/prod/none.json", null, Ct);
        await Backend.DeleteAsync("deployify/prod/none.json", "12345", Ct);
    }

    [Fact]
    public async Task List_ReturnsTheKeysUnderAPrefix_Sorted()
    {
        await Backend.WriteAsync("deployify/prod/rollouts/b.json", B("b"), null, Ct);
        await Backend.WriteAsync("deployify/prod/rollouts/a.json", B("a"), null, Ct);
        await Backend.WriteAsync("deployify/staging/rollouts/c.json", B("c"), null, Ct);

        (await Backend.ListAsync("deployify/prod/rollouts/", Ct))
            .ShouldBe(["deployify/prod/rollouts/a.json", "deployify/prod/rollouts/b.json"]);
        (await Backend.ListAsync("deployify/none/", Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task TheLock_IsExclusive_AndFreeAgainAfterRelease()
    {
        var first = await StateLease.AcquireAsync(Backend, "deployify/prod/lock.json", "prod", "apply",
            TimeSpan.FromMinutes(3), TimeSpan.Zero, autoRenew: false, ct: Ct);

        var locked = await Should.ThrowAsync<StateLockedException>(() => StateLease.AcquireAsync(
            Backend, "deployify/prod/lock.json", "prod", "destroy", TimeSpan.FromMinutes(3), TimeSpan.Zero, autoRenew: false, ct: Ct));
        locked.Holder.Id.ShouldBe(first.Info.Id);
        locked.Message.ShouldContain("deployify state unlock " + first.Info.Id);

        await first.DisposeAsync();
        await using var second = await StateLease.AcquireAsync(Backend, "deployify/prod/lock.json", "prod", "destroy",
            TimeSpan.FromMinutes(3), TimeSpan.Zero, autoRenew: false, ct: Ct);
        second.Info.Operation.ShouldBe("destroy");
    }

    public void Dispose()
    {
        (Backend as IDisposable)?.Dispose();
        Dir.Dispose();
    }
}

public sealed class LocalStateBackendContractTests : StateBackendContractTests
{
    private readonly LocalStateBackend _backend;

    public LocalStateBackendContractTests() => _backend = LocalStateBackend.ForStateDirectory(Dir.Path);

    protected override IStateBackend Backend => _backend;

    [Fact]
    public async Task Keys_AreFilesUnderDotDeployifyState()
    {
        await _backend.WriteAsync("deployify/prod/inventory.json", [1], null, Ct);

        File.Exists(Path.Combine(Dir.Path, ".deployify", "state", "deployify", "prod", "inventory.json")).ShouldBeTrue();
    }

    [Fact]
    public async Task AWrite_WaitsForAFileSomeoneHasOpen_InsteadOfFailing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to replace a file that is open.");
        var tag = await _backend.WriteAsync("deployify/prod/parameters.json", [1], null, Ct);
        var path = Path.Combine(Dir.Path, ".deployify", "state", "deployify", "prod", "parameters.json");

        // What an antivirus scan does right after a write: open the file without delete sharing.
        var scanner = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var released = Task.Run(async () =>
        {
            await Task.Delay(300, Ct);
            await scanner.DisposeAsync();
        }, Ct);

        var next = await _backend.WriteAsync("deployify/prod/parameters.json", [2], tag, Ct);
        await released;

        (await _backend.ReadAsync("deployify/prod/parameters.json", Ct))!.ETag.ShouldBe(next);
    }

    [Theory]
    [InlineData("../escape.json")]
    [InlineData("deployify/../../x")]
    [InlineData("")]
    public async Task Keys_ThatLeaveTheRoot_AreRefused(string key)
        => await Should.ThrowAsync<ArgumentException>(() => _backend.WriteAsync(key, [1], null, Ct));
}

public sealed class ConsulStateBackendContractTests : StateBackendContractTests
{
    private readonly FakeConsulKv _consul = new();
    private readonly ConsulStateBackend _backend;

    public ConsulStateBackendContractTests()
        => _backend = new ConsulStateBackend(new ConsulStateConfig { Address = "http://consul:8500", Token = "t0ken" }, _consul.Handler);

    protected override IStateBackend Backend => _backend;

    [Fact]
    public async Task Requests_CarryTheAclToken_AndUseCas()
    {
        await _backend.WriteAsync("deployify/prod/a.json", [1], null, Ct);

        var put = _consul.Handler.Requests.First(r => r.Request.Method == HttpMethod.Put).Request;
        put.Headers.GetValues("X-Consul-Token").ShouldBe(["t0ken"]);
        put.RequestUri!.Query.ShouldBe("?cas=0");
    }
}

public sealed class AzureBlobStateBackendContractTests : StateBackendContractTests
{
    private readonly FakeBlobContainer _blobs = new();
    private readonly AzureBlobStateBackend _backend;

    public AzureBlobStateBackendContractTests()
        => _backend = new AzureBlobStateBackend(
            new AzureBlobStateConfig { AccountName = "acct", Container = "state", SasToken = "?sv=2024&sig=abc" }, _blobs.Handler);

    protected override IStateBackend Backend => _backend;

    [Fact]
    public async Task Requests_CarryTheSasToken_AndConditionalHeaders()
    {
        var tag = await _backend.WriteAsync("deployify/prod/a.json", [1], null, Ct);
        await _backend.WriteAsync("deployify/prod/a.json", [2], tag, Ct);

        var puts = _blobs.Handler.Requests.Where(r => r.Request.Method == HttpMethod.Put).Select(r => r.Request).ToList();
        puts[0].RequestUri!.ToString().ShouldBe("https://acct.blob.core.windows.net/state/deployify/prod/a.json?sv=2024&sig=abc");
        puts[0].Headers.GetValues("If-None-Match").ShouldBe(["*"]);
        puts[1].Headers.GetValues("If-Match").ShouldBe([tag]);
        puts[1].Headers.GetValues("x-ms-blob-type").ShouldBe(["BlockBlob"]);
    }

    [Fact]
    public async Task WithoutASasToken_ItUsesAnAzureCliToken()
    {
        var az = new FakeProcessRunner().When(["get-access-token"], new ProcessResult(0, "eyJ-token\n", ""));
        using var backend = new AzureBlobStateBackend(new AzureBlobStateConfig { AccountName = "acct", Container = "state" },
            _blobs.Handler, az);

        await backend.ReadAsync("deployify/prod/a.json", Ct);
        await backend.ReadAsync("deployify/prod/b.json", Ct);

        _blobs.Handler.Requests.Last().Request.Headers.Authorization!.ToString().ShouldBe("Bearer eyJ-token");
        az.Calls.Count.ShouldBe(1); // cached
        az.Calls[0].Sensitive.ShouldBeTrue();
    }

    /// <summary>The Blob REST API in memory: ETags, If-Match / If-None-Match, list with paging.</summary>
    private sealed class FakeBlobContainer
    {
        private int _version;
        private readonly Dictionary<string, (byte[] Data, string ETag)> _blobs = [];

        public FakeHttpHandler Handler { get; }

        public FakeBlobContainer() => Handler = new FakeHttpHandler(Handle);

        private HttpResponseMessage Handle(HttpRequestMessage req, string? body)
        {
            var path = Uri.UnescapeDataString(req.RequestUri!.AbsolutePath).TrimStart('/');
            var query = req.RequestUri.Query;
            lock (_blobs)
            {
                if (req.Method == HttpMethod.Get && query.Contains("comp=list"))
                {
                    var prefix = Uri.UnescapeDataString(query.Split("prefix=")[1].Split('&')[0]);
                    var marker = query.Contains("marker=") ? Uri.UnescapeDataString(query.Split("marker=")[1].Split('&')[0]) : null;
                    var keys = _blobs.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Order().ToList();
                    // One blob per page, to exercise NextMarker.
                    var start = marker is null ? 0 : keys.IndexOf(marker);
                    var page = keys.Skip(start).Take(1).ToList();
                    var next = start + 1 < keys.Count ? keys[start + 1] : "";
                    var xml = $"<EnumerationResults><Blobs>{string.Concat(page.Select(k => $"<Blob><Name>{k}</Name></Blob>"))}</Blobs><NextMarker>{next}</NextMarker></EnumerationResults>";
                    return FakeHttpHandler.Text(HttpStatusCode.OK, xml);
                }

                var key = path["state/".Length..];
                var exists = _blobs.TryGetValue(key, out var blob);
                var ifMatch = req.Headers.TryGetValues("If-Match", out var m) ? m.First() : null;
                var ifNoneMatch = req.Headers.TryGetValues("If-None-Match", out var n) ? n.First() : null;

                if (req.Method == HttpMethod.Get)
                {
                    if (!exists)
                    {
                        return FakeHttpHandler.Text(HttpStatusCode.NotFound);
                    }

                    var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(blob.Data) };
                    ok.Headers.TryAddWithoutValidation("ETag", blob.ETag);
                    return ok;
                }

                if (req.Method == HttpMethod.Put)
                {
                    if (ifNoneMatch == "*" && exists)
                    {
                        return FakeHttpHandler.Text(HttpStatusCode.Conflict, "BlobAlreadyExists");
                    }

                    if (ifMatch is not null && (!exists || blob.ETag != ifMatch))
                    {
                        return FakeHttpHandler.Text(HttpStatusCode.PreconditionFailed, "ConditionNotMet");
                    }

                    var etag = $"\"0x8D{++_version:X}\"";
                    _blobs[key] = (Encoding.UTF8.GetBytes(body ?? ""), etag);
                    var created = new HttpResponseMessage(HttpStatusCode.Created);
                    created.Headers.TryAddWithoutValidation("ETag", etag);
                    return created;
                }

                if (req.Method == HttpMethod.Delete)
                {
                    if (!exists)
                    {
                        return FakeHttpHandler.Text(HttpStatusCode.NotFound);
                    }

                    if (ifMatch is not null && blob.ETag != ifMatch)
                    {
                        return FakeHttpHandler.Text(HttpStatusCode.PreconditionFailed);
                    }

                    _blobs.Remove(key);
                    return FakeHttpHandler.Text(HttpStatusCode.Accepted);
                }
            }

            return FakeHttpHandler.Text(HttpStatusCode.MethodNotAllowed);
        }
    }
}

public sealed class S3StateBackendContractTests : StateBackendContractTests
{
    private readonly FakeS3 _s3 = new();
    private readonly S3StateBackend _backend;

    public S3StateBackendContractTests()
        => _backend = new S3StateBackend(new S3StateConfig { Bucket = "deploy-state", Region = "eu-west-1", Profile = "ci" }, _s3.Runner);

    protected override IStateBackend Backend => _backend;

    [Fact]
    public async Task Writes_UseConditionalPuts_WithProfileAndRegion()
    {
        var tag = await _backend.WriteAsync("deployify/prod/a.json", [1], null, Ct);
        await _backend.WriteAsync("deployify/prod/a.json", [2], tag, Ct);

        var puts = _s3.Runner.Calls.Where(c => c.Args.Contains("put-object")).Select(c => c.Args.ToList()).ToList();
        puts[0][..5].ShouldBe(["--profile", "ci", "--region", "eu-west-1", "s3api"]);
        puts[0].ShouldContain("--if-none-match");
        puts[0][puts[0].IndexOf("--if-none-match") + 1].ShouldBe("*");
        puts[1][puts[1].IndexOf("--if-match") + 1].ShouldBe(tag);
    }

    [Fact]
    public async Task AnOldAwsCli_GetsAHintAboutConditionalWrites()
    {
        _s3.Runner.When(s => s.Args.Contains("put-object"), _ => new ProcessResult(252, "", "Unknown options: --if-none-match, *"));

        var ex = await Should.ThrowAsync<StateBackendException>(() => _backend.WriteAsync("deployify/prod/a.json", [1], null, Ct));
        ex.Message.ShouldContain("AWS CLI 2.22");
    }

    /// <summary><c>aws s3api</c> against an in-memory bucket.</summary>
    private sealed class FakeS3
    {
        private int _version;
        private readonly Dictionary<string, (byte[] Data, string ETag)> _objects = [];

        public FakeProcessRunner Runner { get; } = new();

        public FakeS3() => Runner.When(s => s.FileName == "aws", Handle);

        private ProcessResult Handle(ProcessSpec spec)
        {
            var a = spec.Args.ToList();
            string Arg(string name) => a[a.IndexOf(name) + 1];
            var op = a[a.IndexOf("s3api") + 1];
            lock (_objects)
            {
                switch (op)
                {
                    case "get-object":
                    {
                        var key = Arg("--key");
                        if (!_objects.TryGetValue(key, out var o))
                        {
                            return new ProcessResult(254, "", "An error occurred (NoSuchKey) when calling the GetObject operation: The specified key does not exist.");
                        }

                        File.WriteAllBytes(a[a.IndexOf("--key") + 2], o.Data);
                        return new ProcessResult(0, $$"""{"ETag":"{{o.ETag.Replace("\"", "\\\"")}}"}""", "");
                    }
                    case "put-object":
                    {
                        var key = Arg("--key");
                        var exists = _objects.TryGetValue(key, out var o);
                        if ((a.Contains("--if-none-match") && exists) || (a.Contains("--if-match") && (!exists || o.ETag != Arg("--if-match"))))
                        {
                            return new ProcessResult(254, "", "An error occurred (PreconditionFailed) when calling the PutObject operation: At least one of the pre-conditions you specified did not hold");
                        }

                        var etag = $"\"e{++_version}\"";
                        _objects[key] = (File.ReadAllBytes(Arg("--body")), etag);
                        return new ProcessResult(0, $$"""{"ETag":"{{etag.Replace("\"", "\\\"")}}"}""", "");
                    }
                    case "delete-object":
                        _objects.Remove(Arg("--key"));
                        return new ProcessResult(0, "", "");
                    case "list-objects-v2":
                    {
                        var keys = _objects.Keys.Where(k => k.StartsWith(Arg("--prefix"), StringComparison.Ordinal)).ToList();
                        return new ProcessResult(0, keys.Count == 0 ? "null" : System.Text.Json.JsonSerializer.Serialize(keys), "");
                    }
                    default:
                        return new ProcessResult(1, "", $"unexpected {op}");
                }
            }
        }
    }
}

public sealed class KubernetesStateBackendContractTests : StateBackendContractTests
{
    private readonly FakeSecrets _k8s = new();
    private readonly KubernetesStateBackend _backend;

    public KubernetesStateBackendContractTests()
        => _backend = new KubernetesStateBackend(new KubernetesStateConfig { Namespace = "deploy-state", Context = "prod" }, _k8s.Runner);

    protected override IStateBackend Backend => _backend;

    [Fact]
    public async Task Values_GoThroughStdin_AndCallsThatSeeThem_AreMarkedSensitive()
    {
        await _backend.WriteAsync("deployify/prod/parameters.json", Encoding.UTF8.GetBytes("{\"pw\":\"hunter2\"}"), null, Ct);
        await _backend.ReadAsync("deployify/prod/parameters.json", Ct);

        var create = _k8s.Runner.Single("create", "-f", "-");
        create.Args.ShouldNotContain(a => a.Contains("hunter2") || a.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"pw\":\"hunter2\"}"))));
        create.Stdin.ShouldNotBeNull();
        create.Sensitive.ShouldBeTrue();
        create.Args.Take(4).ShouldBe(["--context", "prod", "-n", "deploy-state"]);
        _k8s.Runner.Calls.Where(c => c.Args.Contains("get") && c.Args.Contains("secret")).ShouldAllBe(c => c.Sensitive);
    }

    [Fact]
    public void SecretNames_AreValidDnsNames_AndStablePerKey()
    {
        var name = KubernetesStateBackend.SecretName("deployify/prod/rollouts/20261108-120000-prod.json");

        name.ShouldMatch("^[a-z0-9-]{1,63}$");
        KubernetesStateBackend.SecretName("deployify/prod/rollouts/20261108-120000-prod.json").ShouldBe(name);
        KubernetesStateBackend.SecretName("deployify/prod/inventory.json").ShouldNotBe(name);
    }

    /// <summary>kubectl against in-memory Secrets with resourceVersions.</summary>
    private sealed class FakeSecrets
    {
        private int _rv = 100;
        private readonly Dictionary<string, JsonObject> _secrets = [];

        public FakeProcessRunner Runner { get; } = new();

        public FakeSecrets() => Runner.When(s => s.FileName == "kubectl", Handle);

        private ProcessResult Handle(ProcessSpec spec)
        {
            var a = spec.Args.ToList();
            var cmd = a[a.IndexOf("deploy-state") + 1];
            lock (_secrets)
            {
                switch (cmd)
                {
                    case "get" when a.Contains("secret"):
                        return _secrets.TryGetValue(a[a.IndexOf("secret") + 1], out var s)
                            ? new ProcessResult(0, s.ToJsonString(), "")
                            : new ProcessResult(0, "", "");
                    case "get" when a.Contains("secrets"):
                        return new ProcessResult(0, string.Concat(_secrets.Values.Select(v =>
                            v["metadata"]!["annotations"]![KubernetesStateBackend.KeyAnnotation]!.GetValue<string>() + "\n")), "");
                    case "create" or "replace":
                    {
                        var obj = JsonNode.Parse(spec.Stdin!)!.AsObject();
                        var name = obj["metadata"]!["name"]!.GetValue<string>();
                        var exists = _secrets.TryGetValue(name, out var current);
                        if (cmd == "create" && exists)
                        {
                            return new ProcessResult(1, "", $"Error from server (AlreadyExists): secrets \"{name}\" already exists");
                        }

                        if (cmd == "replace")
                        {
                            if (!exists)
                            {
                                return new ProcessResult(1, "", $"Error from server (NotFound): secrets \"{name}\" not found");
                            }

                            if (current!["metadata"]!["resourceVersion"]!.GetValue<string>() != obj["metadata"]!["resourceVersion"]!.GetValue<string>())
                            {
                                return new ProcessResult(1, "", "Error from server (Conflict): Operation cannot be fulfilled on secrets: the object has been modified");
                            }
                        }

                        obj["metadata"]!["resourceVersion"] = (++_rv).ToString();
                        _secrets[name] = obj;
                        return new ProcessResult(0, obj.ToJsonString(), "");
                    }
                    case "delete":
                        _secrets.Remove(a[a.IndexOf("secret") + 1]);
                        return new ProcessResult(0, "", "");
                    default:
                        return new ProcessResult(1, "", $"unexpected {cmd}");
                }
            }
        }
    }
}

public sealed class GcsStateBackendContractTests : StateBackendContractTests
{
    private readonly FakeGcsBucket _gcs = new();
    private readonly List<TimeSpan> _delays = [];
    private readonly GcsStateBackend _backend;

    public GcsStateBackendContractTests()
        => _backend = new GcsStateBackend(new GcsStateConfig { Bucket = "deploy-state", AccessToken = "ya29.token" },
            _gcs.Handler, delay: RecordDelay);

    protected override IStateBackend Backend => _backend;

    private Task RecordDelay(TimeSpan d, CancellationToken _)
    {
        _delays.Add(d);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Writes_UseGenerationPreconditions_AndEscapeTheWholeObjectName()
    {
        var tag = await _backend.WriteAsync("deployify/prod/a.json", [1], null, Ct);
        await _backend.WriteAsync("deployify/prod/a.json", [2], tag, Ct);
        await _backend.ReadAsync("deployify/prod/a.json", Ct);

        var posts = _gcs.Handler.Requests.Where(r => r.Request.Method == HttpMethod.Post).Select(r => r.Request).ToList();
        posts[0].RequestUri!.AbsoluteUri.ShouldBe(
            "https://storage.googleapis.com/upload/storage/v1/b/deploy-state/o?uploadType=media&name=deployify%2Fprod%2Fa.json&ifGenerationMatch=0");
        posts[1].RequestUri!.Query.ShouldEndWith($"&ifGenerationMatch={tag}");
        posts[0].Headers.Authorization!.ToString().ShouldBe("Bearer ya29.token");
        _gcs.Handler.Requests.Last().Request.RequestUri!.AbsolutePath.ShouldBe("/storage/v1/b/deploy-state/o/deployify%2Fprod%2Fa.json");
    }

    [Fact]
    public async Task WithoutAToken_ItUsesAGcloudToken_Once()
    {
        var gcloud = new FakeProcessRunner().When(["print-access-token"], new ProcessResult(0, "ya29.from-gcloud\n", ""));
        using var backend = new GcsStateBackend(new GcsStateConfig { Bucket = "deploy-state" }, _gcs.Handler, gcloud);

        await backend.ReadAsync("deployify/prod/a.json", Ct);
        await backend.ReadAsync("deployify/prod/b.json", Ct);

        _gcs.Handler.Requests.Last().Request.Headers.Authorization!.ToString().ShouldBe("Bearer ya29.from-gcloud");
        gcloud.Calls.Count.ShouldBe(1);
        gcloud.Calls[0].Sensitive.ShouldBeTrue();
    }

    [Fact]
    public async Task AnExpiredGcloudToken_IsReplaced_AndTheRequestSentAgain()
    {
        var issued = 0;
        var gcloud = new FakeProcessRunner().When(
            s => s.Args.Contains("print-access-token"),
            _ => new ProcessResult(0, $"ya29.token-{++issued}\n", ""));
        using var backend = new GcsStateBackend(new GcsStateConfig { Bucket = "deploy-state" }, _gcs.Handler, gcloud);
        await backend.WriteAsync("deployify/prod/a.json", [1], null, Ct);
        _gcs.RejectedTokens.Add("ya29.token-1"); // it expired while the backend still held it

        var tag = await backend.WriteAsync("deployify/prod/b.json", [2], null, Ct);

        tag.ShouldNotBeNullOrEmpty();
        gcloud.Calls.Count.ShouldBe(2);
        _gcs.Handler.Requests.Last().Request.Headers.Authorization!.ToString().ShouldBe("Bearer ya29.token-2");
        _delays.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARejectedToken_IsAskedForAgainOnlyOnce()
    {
        var gcloud = new FakeProcessRunner().When(["print-access-token"], new ProcessResult(0, "ya29.revoked\n", ""));
        _gcs.RejectedTokens.Add("ya29.revoked");
        using var backend = new GcsStateBackend(new GcsStateConfig { Bucket = "deploy-state" }, _gcs.Handler, gcloud);

        var ex = await Should.ThrowAsync<StateBackendException>(() => backend.ReadAsync("deployify/prod/a.json", Ct));

        ex.Message.ShouldContain("(401)");
        gcloud.Calls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task AConfiguredToken_IsNotReplaced()
    {
        _gcs.RejectedTokens.Add("ya29.token");

        await Should.ThrowAsync<StateBackendException>(() => _backend.ReadAsync("deployify/prod/a.json", Ct));

        _gcs.Handler.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task WithoutGcloud_ItSaysHowToSignIn()
    {
        var none = new FakeProcessRunner();
        none.Missing.Add("gcloud");
        using var backend = new GcsStateBackend(new GcsStateConfig { Bucket = "deploy-state" }, _gcs.Handler, none);

        var ex = await Should.ThrowAsync<StateBackendException>(() => backend.ReadAsync("deployify/prod/a.json", Ct));
        ex.Message.ShouldContain("state.gcs.accessToken");
    }

    [Fact]
    public async Task ARateLimitedWrite_IsSentAgain_WithBackoff()
    {
        _gcs.RateLimitNext = 2;

        var tag = await _backend.WriteAsync("deployify/prod/lock.json", [1], null, Ct);

        tag.ShouldNotBeNullOrEmpty();
        _delays.ShouldBe([TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1)]);
    }

    [Fact]
    public async Task AProject_IsBilledForRequesterPays()
    {
        using var backend = new GcsStateBackend(
            new GcsStateConfig { Bucket = "deploy-state", AccessToken = "t", Project = "acme-ops" }, _gcs.Handler);

        await backend.ReadAsync("deployify/prod/a.json", Ct);

        _gcs.Handler.Requests.Last().Request.Headers.GetValues("x-goog-user-project").ShouldBe(["acme-ops"]);
    }

    [Fact]
    public void ABucket_IsRequired()
        => Should.Throw<StateBackendException>(() => StateBackendFactory.Create(
                new StateBackendConfig { Backend = StateBackendType.Gcs, Gcs = new GcsStateConfig() }, Dir.Path))
            .Message.ShouldContain("state.gcs.bucket");

    /// <summary>The GCS JSON API in memory: generations, ifGenerationMatch, list with paging, 429s.</summary>
    private sealed class FakeGcsBucket
    {
        private long _generation = 1700000000000000;
        private readonly Dictionary<string, (byte[] Data, long Generation)> _objects = [];

        public FakeHttpHandler Handler { get; }

        /// <summary>How many of the next requests are answered with 429.</summary>
        public int RateLimitNext { get; set; }

        /// <summary>Bearer tokens answered with 401, as an expired or revoked one is.</summary>
        public HashSet<string> RejectedTokens { get; } = [];

        public FakeGcsBucket() => Handler = new FakeHttpHandler(Handle);

        private HttpResponseMessage Handle(HttpRequestMessage req, string? body)
        {
            lock (_objects)
            {
                if (req.Headers.Authorization?.Parameter is { } bearer && RejectedTokens.Contains(bearer))
                {
                    return FakeHttpHandler.Text(HttpStatusCode.Unauthorized, "Invalid Credentials");
                }

                if (RateLimitNext > 0)
                {
                    RateLimitNext--;
                    return FakeHttpHandler.Text(HttpStatusCode.TooManyRequests, "rateLimitExceeded");
                }

                var segments = req.RequestUri!.AbsolutePath.Trim('/').Split('/');
                var query = req.RequestUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                    .Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p.Length > 1 ? p[1] : ""));
                long? match = query.TryGetValue("ifGenerationMatch", out var m) ? long.Parse(m) : null;

                // upload/storage/v1/b/{bucket}/o
                if (req.Method == HttpMethod.Post && segments[0] == "upload")
                {
                    var name = query["name"];
                    var exists = _objects.TryGetValue(name, out var o);
                    if (match is { } want && (want == 0 ? exists : !exists || o.Generation != want))
                    {
                        return FakeHttpHandler.Text(HttpStatusCode.PreconditionFailed, "conditionNotMet");
                    }

                    var gen = ++_generation;
                    _objects[name] = (Encoding.UTF8.GetBytes(body ?? ""), gen);
                    return FakeHttpHandler.Text(HttpStatusCode.OK, $$"""{"name":"{{name}}","generation":"{{gen}}"}""");
                }

                // storage/v1/b/{bucket}/o  (list)
                if (req.Method == HttpMethod.Get && segments.Length == 5)
                {
                    var keys = _objects.Keys.Where(k => k.StartsWith(query["prefix"], StringComparison.Ordinal)).Order().ToList();
                    // One object per page, to exercise nextPageToken.
                    var start = query.TryGetValue("pageToken", out var token) ? int.Parse(token) : 0;
                    var items = keys.Skip(start).Take(1).Select(k => new JsonObject { ["name"] = k }).ToArray<JsonNode?>();
                    var page = new JsonObject();
                    if (items.Length > 0)
                    {
                        page["items"] = new JsonArray(items);
                    }

                    if (start + 1 < keys.Count)
                    {
                        page["nextPageToken"] = (start + 1).ToString();
                    }

                    return FakeHttpHandler.Text(HttpStatusCode.OK, page.ToJsonString());
                }

                // storage/v1/b/{bucket}/o/{object}
                var key = Uri.UnescapeDataString(segments[5]);
                var found = _objects.TryGetValue(key, out var obj);
                if (req.Method == HttpMethod.Get)
                {
                    if (!found)
                    {
                        return FakeHttpHandler.Text(HttpStatusCode.NotFound);
                    }

                    var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(obj.Data) };
                    ok.Headers.TryAddWithoutValidation("x-goog-generation", obj.Generation.ToString());
                    return ok;
                }

                if (req.Method == HttpMethod.Delete)
                {
                    if (!found)
                    {
                        return FakeHttpHandler.Text(HttpStatusCode.NotFound);
                    }

                    if (match is { } want && obj.Generation != want)
                    {
                        return FakeHttpHandler.Text(HttpStatusCode.PreconditionFailed);
                    }

                    _objects.Remove(key);
                    return FakeHttpHandler.Text(HttpStatusCode.NoContent);
                }
            }

            return FakeHttpHandler.Text(HttpStatusCode.MethodNotAllowed);
        }
    }
}
