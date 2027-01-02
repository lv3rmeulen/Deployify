using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

namespace Deployify.Target.DigitalOcean.Tests;

/// <summary>What the client sends to the DigitalOcean API, and how it takes the answers.</summary>
public sealed class DigitalOceanApiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AllowApp_KeepsTheRulesAlreadyThere_DescriptionsIncluded()
    {
        var http = new StubHttp(_ => (HttpStatusCode.OK,
            """{"rules":[{"uuid":"r1","cluster_uuid":"c1","type":"ip_addr","value":"192.0.2.1","description":"office","created_at":"2026-01-01T00:00:00Z"}]}"""));

        (await new DigitalOceanApi("token", http).AllowAppAsync("c1", "app-1", restrictOpen: false, Ct)).ShouldBeTrue();

        JsonNode.DeepEquals(JsonNode.Parse(http.Sent.Single(s => s.Method == HttpMethod.Put).Body!), JsonNode.Parse(
            """{"rules":[{"uuid":"r1","type":"ip_addr","value":"192.0.2.1","description":"office"},{"type":"app","value":"app-1"}]}""")).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task AllowApp_ClosesAnOpenCluster_OnlyWhenAskedTo(bool restrictOpen, int puts)
    {
        var http = new StubHttp(_ => (HttpStatusCode.OK, """{"rules":[]}"""));

        (await new DigitalOceanApi("token", http).AllowAppAsync("c1", "app-1", restrictOpen, Ct)).ShouldBe(restrictOpen);

        http.Sent.Count(s => s.Method == HttpMethod.Put).ShouldBe(puts);
    }

    [Fact]
    public async Task AllowApp_ThatIsTrustedAlready_ChangesNothing()
    {
        var http = new StubHttp(_ => (HttpStatusCode.OK, """{"rules":[{"type":"app","value":"app-1"}]}"""));

        (await new DigitalOceanApi("token", http).AllowAppAsync("c1", "app-1", restrictOpen: false, Ct)).ShouldBeTrue();

        http.Sent.ShouldNotContain(s => s.Method == HttpMethod.Put);
    }

    private sealed class StubHttp(Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Body)> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Sent.Add((request.Method, request.RequestUri!.AbsolutePath, request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            var (status, body) = answer(request);
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }
}
