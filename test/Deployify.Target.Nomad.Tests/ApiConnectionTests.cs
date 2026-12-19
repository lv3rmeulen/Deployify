using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>Reaching the Nomad and Consul APIs: address, region and TLS, from settings or the CLIs' variables.</summary>
public sealed class ApiConnectionTests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] vars)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in vars)
        {
            map[name] = value;
        }

        return name => map.GetValueOrDefault(name);
    }

    [Fact]
    public void TheAddress_IsTheSetting_ThenTheClisVariable_ThenLocalhost()
    {
        var env = Env(("NOMAD_ADDR", "https://nomad.example:4646"), ("CONSUL_HTTP_ADDR", "consul.example:8501"), ("CONSUL_HTTP_SSL", "true"));

        ApiConnection.NomadAddress("http://set:4646", env).ShouldBe("http://set:4646");
        ApiConnection.NomadAddress(null, env).ShouldBe("https://nomad.example:4646");
        ApiConnection.NomadAddress(null, Env()).ShouldBe("http://localhost:4646");
        // CONSUL_HTTP_ADDR may leave out the scheme; CONSUL_HTTP_SSL says which.
        ApiConnection.ConsulAddress(null, env).ShouldBe("https://consul.example:8501");
        ApiConnection.ConsulAddress(null, Env(("CONSUL_HTTP_ADDR", "consul:8500"))).ShouldBe("http://consul:8500");
        ApiConnection.ConsulAddress(null, Env()).ShouldBe("http://localhost:8500");
    }

    [Fact]
    public void TheRegion_IsTheSetting_ThenNomadRegion()
    {
        ApiConnection.NomadRegion("eu", Env(("NOMAD_REGION", "us"))).ShouldBe("eu");
        ApiConnection.NomadRegion(null, Env(("NOMAD_REGION", "us"))).ShouldBe("us");
        ApiConnection.NomadRegion(null, Env()).ShouldBeNull();
    }

    [Fact]
    public void TlsSettings_ComeFromTheStateFile_RelativeToItsFolder_OrFromTheClisVariables()
    {
        var env = Env(("NOMAD_CACERT", "/env/ca.pem"), ("NOMAD_TLS_SERVER_NAME", "server.global.nomad"), ("NOMAD_SKIP_VERIFY", "1"),
            ("CONSUL_HTTP_SSL_VERIFY", "false"));

        var set = ApiConnection.NomadTls("certs/ca.pem", null, "certs/cli.pem", "certs/cli-key.pem", null, false, "/repo", env);
        set.CaCert.ShouldBe(Path.GetFullPath("/repo/certs/ca.pem"));
        set.ClientCert.ShouldBe(Path.GetFullPath("/repo/certs/cli.pem"));
        set.ClientKey.ShouldBe(Path.GetFullPath("/repo/certs/cli-key.pem"));
        set.ServerName.ShouldBe("server.global.nomad");
        set.SkipVerify.ShouldBeFalse();

        var fromEnv = ApiConnection.NomadTls(null, null, null, null, null, null, "/repo", env);
        fromEnv.CaCert.ShouldBe(Path.GetFullPath("/env/ca.pem"));
        fromEnv.SkipVerify.ShouldBeTrue();

        ApiConnection.ConsulTls(null, null, null, null, null, null, "/repo", env).SkipVerify.ShouldBeTrue();
        ApiConnection.NomadTls(null, null, null, null, null, null, "/repo", Env()).IsDefault.ShouldBeTrue();
    }

    [Fact]
    public void AClientKey_WithoutItsCertificate_IsAnError()
        => Should.Throw<InvalidOperationException>(() => ApiConnection.Handler(new ApiTls(ClientKey: "/x/key.pem")))
            .Message.ShouldContain("without its client certificate");

    [Fact]
    public async Task TheRegion_GoesWithEveryRequest_AndOnJobsThatDontNameOne()
    {
        using var server = new PlainServer();
        using var client = new NomadClient(server.Address, null, Microsoft.Extensions.Logging.Abstractions.NullLogger<NomadClient>.Instance,
            "apps", handler: ApiConnection.Handler(ApiTls.None, "eu-west"), region: "eu-west");

        await client.SubmitJobAsync(new System.Text.Json.Nodes.JsonObject { ["ID"] = "api" }, TestContext.Current.CancellationToken);
        await client.SubmitJobAsync(new System.Text.Json.Nodes.JsonObject { ["ID"] = "web", ["Region"] = "us" },
            TestContext.Current.CancellationToken);

        server.Queries.ShouldAllBe(q => q.Contains("region=eu-west"));
        server.Queries.ShouldAllBe(q => q.Contains("namespace=apps"));
        var jobs = server.Bodies.Where(b => b.Contains("\"Job\"")).ToList();
        jobs[0].ShouldContain("\"Region\":\"eu-west\"");
        jobs[1].ShouldContain("\"Region\":\"us\"");
    }

    [Fact]
    public async Task ACluster_WithItsOwnCa_IsReached_WhenTheCaIsGiven()
    {
        using var pki = new TestPki();
        using var server = new TlsServer(pki.ServerCertificate("localhost"), requireClientCertificate: false);

        (await GetAsync(server, new ApiTls(CaCert: pki.CaFile))).ShouldBe(HttpStatusCode.OK);
        await Should.ThrowAsync<HttpRequestException>(() => GetAsync(server, ApiTls.None));
        (await GetAsync(server, new ApiTls(SkipVerify: true))).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AServerCertificate_ForAnotherName_IsAccepted_OnlyForTheTlsServerName()
    {
        using var pki = new TestPki();
        // Nomad's servers carry server.<region>.nomad, not the address they're reached at.
        using var server = new TlsServer(pki.ServerCertificate("server.global.nomad"), requireClientCertificate: false);

        await Should.ThrowAsync<HttpRequestException>(() => GetAsync(server, new ApiTls(CaCert: pki.CaFile)));
        (await GetAsync(server, new ApiTls(CaCert: pki.CaFile, ServerName: "server.global.nomad"))).ShouldBe(HttpStatusCode.OK);
        await Should.ThrowAsync<HttpRequestException>(() => GetAsync(server, new ApiTls(CaCert: pki.CaFile, ServerName: "client.global.nomad")));
    }

    [Fact]
    public async Task AClusterThatVerifiesClients_IsReached_WithTheClientCertificate()
    {
        using var pki = new TestPki();
        using var server = new TlsServer(pki.ServerCertificate("localhost"), requireClientCertificate: true);
        var (cert, key) = pki.ClientFiles("cli.global.nomad");

        (await GetAsync(server, new ApiTls(CaCert: pki.CaFile, ClientCert: cert, ClientKey: key))).ShouldBe(HttpStatusCode.OK);
        server.ClientSubjects.ShouldContain("CN=cli.global.nomad");
        await Should.ThrowAsync<HttpRequestException>(() => GetAsync(server, new ApiTls(CaCert: pki.CaFile)));
    }

    [Fact]
    public async Task ACaFolder_IsTrustedLikeACaFile()
    {
        using var pki = new TestPki();
        using var server = new TlsServer(pki.ServerCertificate("localhost"), requireClientCertificate: false);

        (await GetAsync(server, new ApiTls(CaPath: Path.GetDirectoryName(pki.CaFile)))).ShouldBe(HttpStatusCode.OK);
    }

    private static async Task<HttpStatusCode> GetAsync(TlsServer server, ApiTls tls)
    {
        using var http = new HttpClient(ApiConnection.Handler(tls)) { Timeout = TimeSpan.FromSeconds(20) };
        using var response = await http.GetAsync($"https://localhost:{server.Port}/v1/agent/self", TestContext.Current.CancellationToken);
        return response.StatusCode;
    }

    /// <summary>A CA, and server and client certificates it signs, as PEM files in a temp folder.</summary>
    private sealed class TestPki : IDisposable
    {
        private readonly TempDir _dir = new();
        private readonly X509Certificate2 _ca;

        public TestPki()
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=Deployify Test CA", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            _ca = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
            Directory.CreateDirectory(Path.Combine(_dir.Path, "ca"));
            CaFile = Path.Combine(_dir.Path, "ca", "ca.pem");
            File.WriteAllText(CaFile, _ca.ExportCertificatePem());
        }

        public string CaFile { get; }

        public X509Certificate2 ServerCertificate(string dnsName)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var signed = Sign($"CN={dnsName}", key, dnsName, new Oid("1.3.6.1.5.5.7.3.1"));
            using var withKey = signed.CopyWithPrivateKey(key);
            return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
        }

        public (string Cert, string Key) ClientFiles(string name)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var signed = Sign($"CN={name}", key, name, new Oid("1.3.6.1.5.5.7.3.2"));
            var cert = Path.Combine(_dir.Path, "client.pem");
            var keyFile = Path.Combine(_dir.Path, "client-key.pem");
            File.WriteAllText(cert, signed.ExportCertificatePem());
            File.WriteAllText(keyFile, key.ExportPkcs8PrivateKeyPem());
            return (cert, keyFile);
        }

        private X509Certificate2 Sign(string subject, ECDsa key, string dnsName, Oid usage)
        {
            var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(dnsName);
            request.CertificateExtensions.Add(san.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([usage], false));
            var serial = new byte[8];
            RandomNumberGenerator.Fill(serial);
            return request.Create(_ca, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(12), serial);
        }

        public void Dispose()
        {
            _ca.Dispose();
            _dir.Dispose();
        }
    }

    /// <summary>An HTTPS endpoint that answers every request with 200, optionally asking for a client certificate.</summary>
    private sealed class TlsServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2 _certificate;
        private readonly bool _requireClient;
        private readonly CancellationTokenSource _stop = new();

        public TlsServer(X509Certificate2 certificate, bool requireClientCertificate)
        {
            _certificate = certificate;
            _requireClient = requireClientCertificate;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(LoopAsync);
        }

        public int Port { get; }
        public List<string> ClientSubjects { get; } = [];

        private async Task LoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient tcp;
                try
                {
                    tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch
                {
                    return;
                }

                _ = Task.Run(() => ServeAsync(tcp));
            }
        }

        private async Task ServeAsync(TcpClient tcp)
        {
            using (tcp)
            {
                try
                {
                    await using var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, _) => !_requireClient || cert is not null);
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _certificate,
                        ClientCertificateRequired = _requireClient
                    }, _stop.Token);
                    if (ssl.RemoteCertificate is { } client)
                    {
                        lock (ClientSubjects)
                        {
                            ClientSubjects.Add(client.Subject);
                        }
                    }

                    var buffer = new byte[4096];
                    _ = await ssl.ReadAsync(buffer, _stop.Token);
                    await ssl.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}"), _stop.Token);
                    await ssl.FlushAsync(_stop.Token);
                }
                catch
                {
                    // A refused handshake is what some tests expect.
                }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _certificate.Dispose();
        }
    }

    /// <summary>A plain HTTP endpoint that records each request's query and body and answers 200.</summary>
    private sealed class PlainServer : IDisposable
    {
        private readonly HttpListener _listener = new();

        public PlainServer()
        {
            using (var l = new TcpListener(IPAddress.Loopback, 0))
            {
                l.Start();
                Address = $"http://127.0.0.1:{((IPEndPoint)l.LocalEndpoint).Port}";
            }

            _listener.Prefixes.Add(Address + "/");
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        public string Address { get; }
        public List<string> Queries { get; } = [];
        public List<string> Bodies { get; } = [];

        private async Task LoopAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync();
                }
                catch
                {
                    return;
                }

                using var reader = new StreamReader(ctx.Request.InputStream);
                var body = await reader.ReadToEndAsync();
                lock (Queries)
                {
                    Queries.Add(ctx.Request.Url!.Query);
                    Bodies.Add(body);
                }

                // No job exists yet; a submit gets an evaluation.
                var get = ctx.Request.HttpMethod == "GET";
                var bytes = Encoding.UTF8.GetBytes(get ? "job not found" : "{\"EvalID\":\"e1\"}");
                ctx.Response.StatusCode = get ? 404 : 200;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        }

        public void Dispose() => _listener.Close();
    }
}
