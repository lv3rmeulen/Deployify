using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Deployify.ControlPlane.Requests;
using Deployify.Core.State;
using Shouldly;
using Xunit;

namespace Deployify.ControlPlane.Tests;

public sealed class RequestStoreTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly ControlPlaneFixture _f = new();

    public void Dispose() => _f.Dispose();

    private static DeploymentRequest Request(string id) => new()
    {
        Id = id,
        Kind = RequestKind.Promote,
        Environment = "prod",
        FromEnvironment = "staging",
        RequestedBy = "jan",
        RequestedAt = DateTimeOffset.UnixEpoch,
        RequiredApprovals = 1
    };

    [Fact]
    public async Task Requests_live_under_the_environment_in_its_state()
    {
        await using var state = _f.Catalog.Open(await _f.EnvironmentAsync("prod"));
        await RequestStore.CreateAsync(state, Request("20261204T170000Z-aaaaaa"), Ct);

        (await state.Backend.ListAsync("", Ct)).ShouldContain(k => k.EndsWith("prod/control-plane/requests/20261204T170000Z-aaaaaa.json"));
        var stored = Encoding.UTF8.GetString((await state.Backend.ReadAsync(RequestStore.Key(state, "20261204T170000Z-aaaaaa"), Ct))!.Data);
        stored.ShouldContain("\"kind\": \"promote\"");
        stored.ShouldContain("\"formatVersion\": 1");
    }

    [Fact]
    public async Task Ids_sort_by_time_and_lists_come_newest_first()
    {
        var first = RequestStore.NewId(new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero));
        var second = RequestStore.NewId(new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero));
        string.CompareOrdinal(first, second).ShouldBeLessThan(0);

        await using var state = _f.Catalog.Open(await _f.EnvironmentAsync("prod"));
        await RequestStore.CreateAsync(state, Request(first), Ct);
        await RequestStore.CreateAsync(state, Request(second), Ct);

        (await RequestStore.ListAsync(state, 10, Ct)).Select(r => r.Id).ShouldBe([second, first]);
        (await RequestStore.ListAsync(state, 1, Ct)).ShouldHaveSingleItem().Id.ShouldBe(second);
    }

    [Fact]
    public async Task A_request_id_is_created_once()
    {
        await using var state = _f.Catalog.Open(await _f.EnvironmentAsync("prod"));
        await RequestStore.CreateAsync(state, Request("r1"), Ct);

        await Should.ThrowAsync<StateConflictException>(() => RequestStore.CreateAsync(state, Request("r1"), Ct));
    }

    [Fact]
    public async Task Updates_apply_to_what_is_stored_now()
    {
        await using var state = _f.Catalog.Open(await _f.EnvironmentAsync("prod"));
        await RequestStore.CreateAsync(state, Request("r1"), Ct);
        await RequestStore.UpdateAsync(state, "r1", r => r with { Decisions = [new Decision("marie", true, DateTimeOffset.UnixEpoch, null)] }, Ct);

        var updated = await RequestStore.UpdateAsync(state, "r1",
            r => r with { Decisions = [.. r.Decisions, new Decision("lies", true, DateTimeOffset.UnixEpoch, null)] }, Ct);

        updated!.Decisions.Select(d => d.By).ShouldBe(["marie", "lies"]);
        (await RequestStore.ReadAsync(state, "r1", Ct))!.Decisions.Count.ShouldBe(2);
        (await RequestStore.UpdateAsync(state, "missing", r => r, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Only_the_end_of_a_long_log_is_kept()
    {
        await using var state = _f.Catalog.Open(await _f.EnvironmentAsync("prod"));
        var log = Enumerable.Range(0, RequestStore.KeptLogLines + 50)
            .Select(i => new RunLine(DateTimeOffset.UnixEpoch, $"line {i}", false)).ToList();
        await RequestStore.CreateAsync(state, Request("r1") with { Log = log }, Ct);

        var stored = (await RequestStore.ReadAsync(state, "r1", Ct))!;

        stored.Log.Count.ShouldBe(RequestStore.KeptLogLines);
        stored.Log[^1].Text.ShouldBe($"line {RequestStore.KeptLogLines + 49}");
    }

    [Fact]
    public void A_request_from_a_newer_control_plane_is_refused()
        => Should.Throw<StateFormatException>(() => RequestStore.Read(
                Encoding.UTF8.GetBytes("""{ "formatVersion": 2, "id": "r1", "kind": "promote", "environment": "prod", "requestedBy": "jan", "requestedAt": "2026-12-04T17:00:00Z" }"""),
                "r1"))
            .Message.ShouldContain("newer control plane");
}
