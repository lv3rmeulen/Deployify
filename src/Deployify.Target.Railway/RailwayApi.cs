using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Deployify.Target.Railway;

/// <summary>The project and environment a project token is scoped to.</summary>
public sealed record RailwayScope(string ProjectId, string EnvironmentId);

/// <summary>An environment of the project. Ephemeral ones are what Railway makes for pull requests; Deployify creates them for PR environments.</summary>
public sealed record RailwayEnvironmentRef(string Id, string Name, bool IsEphemeral = false);

/// <summary>A project-level resource known by ID and name: a volume or a bucket.</summary>
public sealed record RailwayNamed(string Id, string Name);

/// <summary>A bucket's S3-compatible credentials in one environment.</summary>
public sealed record RailwayBucketCredentials(
    string Endpoint, string AccessKeyId, string SecretAccessKey, string BucketName, string Region, string UrlStyle);

/// <summary>A custom domain on a service, with the DNS records it still needs (empty once they're in place).</summary>
public sealed record RailwayCustomDomain(string Id, string Domain, int? TargetPort, IReadOnlyList<string> PendingDnsRecords);

/// <summary>One log line of a deployment.</summary>
public sealed record RailwayLogLine(string Message, DateTimeOffset? Timestamp, string? Severity, string? Instance);

/// <summary>A service of the project. Railway databases are services created from a template.</summary>
public sealed record RailwayService(string Id, string Name, string? TemplateServiceId);

/// <summary>
/// An environment's live configuration: <see cref="Config"/> as Railway serializes it (services
/// keyed by service ID, variable values masked), the etag that guards an apply against changes made
/// since it was read, and which IaC partial owns each resource address (<c>service.api</c>).
/// </summary>
public sealed record RailwayEnvironmentSnapshot(
    string Id,
    string Name,
    string ProjectId,
    JsonObject Config,
    string ConfigEtag,
    IReadOnlyDictionary<string, string>? Partials);

/// <summary>The latest deployment of a service in an environment.</summary>
public sealed record RailwayDeployment(string ServiceId, string ServiceName, string? DeploymentId, string? Status)
{
    public bool InProgress => IsInProgress(Status);

    public bool Succeeded => IsSuccess(Status);

    public bool Failed => IsFailure(Status);

    public static bool IsInProgress(string? status)
        => status is "BUILDING" or "DEPLOYING" or "INITIALIZING" or "QUEUED" or "WAITING" or "NEEDS_APPROVAL";

    public static bool IsSuccess(string? status) => status is "SUCCESS" or "SLEEPING";

    public static bool IsFailure(string? status) => status is "FAILED" or "CRASHED" or "REMOVED" or "REMOVING" or "SKIPPED";
}

/// <summary>
/// What <c>environmentApplyChangeSet</c> reports: <see cref="Status"/> is <c>applying</c>,
/// <c>applied</c>, <c>staged</c>, <c>partially_applied</c> or <c>failed</c>.
/// </summary>
public sealed record RailwayApplyResult(string Id, string Status, JsonArray Changes, string? StagedPatchId, string? DeploymentId)
{
    public bool IsFinished => Status is not "applying";

    /// <summary>The summaries of the changes Railway reports as failed.</summary>
    public IReadOnlyList<string> FailedChanges =>
    [
        .. Changes.OfType<JsonObject>()
            .Where(c => c["status"]?.GetValue<string>() == "failed")
            .Select(c => c["summary"]?.GetValue<string>() ?? c["path"]?.GetValue<string>() ?? "change")
    ];
}

/// <summary>An error Railway returned, or a request Railway couldn't be asked.</summary>
public sealed class RailwayApiException(string message, HttpStatusCode? statusCode = null) : Exception(message)
{
    public HttpStatusCode? StatusCode { get; } = statusCode;

    /// <summary>True when Railway rejected the token.</summary>
    public bool IsUnauthorized => StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
                                  Message.Contains("Not Authorized", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The Railway API calls the target makes. Tests use a fake.</summary>
public interface IRailwayApi
{
    /// <summary>Null when the token works (for the project, when one is given); otherwise why not.</summary>
    Task<string?> PingAsync(string? projectId, CancellationToken ct);

    /// <summary>The project and environment of a project token.</summary>
    Task<RailwayScope> GetProjectTokenScopeAsync(CancellationToken ct);

    Task<IReadOnlyList<RailwayEnvironmentRef>> ListEnvironmentsAsync(string projectId, CancellationToken ct);

    Task<IReadOnlyList<RailwayService>> ListServicesAsync(string projectId, CancellationToken ct);

    Task<RailwayEnvironmentSnapshot> GetEnvironmentAsync(string environmentId, CancellationToken ct);

    /// <summary>The changes staged in the environment and not yet deployed (the dashboard's purple changes), or null when there are none.</summary>
    Task<JsonObject?> GetStagedPatchAsync(string environmentId, CancellationToken ct);

    Task<IReadOnlyList<RailwayDeployment>> ListLatestDeploymentsAsync(string environmentId, CancellationToken ct);

    /// <summary>
    /// <c>environmentPreviewChangeSet</c>: checks a change set without side effects. Returns
    /// <c>{ changeSet, diagnostics, effects }</c>; the previewed change set drops changes that
    /// wouldn't change anything, comparing variables against their real values.
    /// </summary>
    Task<JsonObject> PreviewChangeSetAsync(string environmentId, JsonObject changeSet, CancellationToken ct);

    /// <summary><c>environmentApplyChangeSet</c>, rejected when the environment changed since <paramref name="baseConfigEtag"/>.</summary>
    Task<RailwayApplyResult> ApplyChangeSetAsync(
        string environmentId, JsonObject changeSet, string baseConfigEtag, string commitMessage, CancellationToken ct);

    Task<RailwayApplyResult> GetChangeSetApplyAsync(string environmentId, string applyId, CancellationToken ct);

    /// <summary>Generates a <c>*.up.railway.app</c> domain for the service, routed to <paramref name="targetPort"/>.</summary>
    Task<string> CreateServiceDomainAsync(string environmentId, string serviceId, int targetPort, CancellationToken ct);

    /// <summary>Creates an ephemeral environment with nothing deployed in it.</summary>
    Task<RailwayEnvironmentRef> CreateEnvironmentAsync(string projectId, string name, CancellationToken ct);

    /// <summary>Deletes an environment with everything in it.</summary>
    Task DeleteEnvironmentAsync(string environmentId, CancellationToken ct);

    Task<IReadOnlyList<RailwayNamed>> ListVolumesAsync(string projectId, CancellationToken ct);

    Task<IReadOnlyList<RailwayNamed>> ListBucketsAsync(string projectId, CancellationToken ct);

    /// <summary>The bucket's credentials in the environment, or null when the bucket isn't deployed there yet.</summary>
    Task<RailwayBucketCredentials?> GetBucketCredentialsAsync(string projectId, string environmentId, string bucketId, CancellationToken ct);

    /// <summary>Deletes a bucket from the environment, with every object in it.</summary>
    Task DeleteBucketAsync(string environmentId, string bucketId, CancellationToken ct);

    /// <summary>Deletes a volume, with its data.</summary>
    Task DeleteVolumeAsync(string volumeId, CancellationToken ct);

    Task<IReadOnlyList<RailwayCustomDomain>> ListCustomDomainsAsync(string projectId, string environmentId, string serviceId, CancellationToken ct);

    Task<RailwayCustomDomain> CreateCustomDomainAsync(
        string projectId, string environmentId, string serviceId, string domain, int targetPort, CancellationToken ct);

    /// <summary>One deployment, or null when Railway doesn't know it.</summary>
    Task<RailwayDeployment?> GetDeploymentAsync(string deploymentId, CancellationToken ct);

    /// <summary>The service's deployments in the environment, newest first.</summary>
    Task<IReadOnlyList<RailwayDeployment>> ListDeploymentsAsync(string environmentId, string serviceId, int first, CancellationToken ct);

    /// <summary>Redeploys an earlier deployment (its image and variables) as a new one.</summary>
    Task RollbackDeploymentAsync(string deploymentId, CancellationToken ct);

    /// <summary>Takes a deployment out of service.</summary>
    Task RemoveDeploymentAsync(string deploymentId, CancellationToken ct);

    /// <summary>A deployment's run logs, oldest first: at most <paramref name="limit"/> lines, from <paramref name="since"/> on.</summary>
    Task<IReadOnlyList<RailwayLogLine>> GetDeploymentLogsAsync(string deploymentId, DateTimeOffset? since, int limit, CancellationToken ct);
}

/// <summary><see cref="IRailwayApi"/> over Railway's public GraphQL API.</summary>
public sealed class RailwayApi : IRailwayApi, IDisposable
{
    public static readonly Uri DefaultEndpoint = new("https://backboard.railway.com/graphql/v2");

    private const string ApplyResultFields = "id status deploymentId stagedPatchId changes { kind path summary status }";

    private readonly HttpClient _http;
    private readonly Uri _endpoint;

    public RailwayApi(RailwayToken token, HttpMessageHandler? handler = null, Uri? endpoint = null)
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromSeconds(100);
        _endpoint = endpoint ?? DefaultEndpoint;
        if (token.IsProjectToken)
        {
            _http.DefaultRequestHeaders.Add("Project-Access-Token", token.Value);
        }
        else
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
        }

        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("deployify-target-railway", "1.0"));
    }

    public void Dispose() => _http.Dispose();

    public async Task<string?> PingAsync(string? projectId, CancellationToken ct)
    {
        try
        {
            if (projectId is not null)
            {
                var data = await QueryAsync("query($id: String!) { project(id: $id) { id } }", new JsonObject { ["id"] = projectId }, ct);
                return data["project"] is null ? $"Railway project {projectId} wasn't found, or the token can't see it." : null;
            }

            await QueryAsync("query { me { id } }", null, ct);
            return null;
        }
        catch (RailwayApiException ex) when (ex.IsUnauthorized)
        {
            return "Railway rejected the token, or it has no access to this project.";
        }
        catch (RailwayApiException ex)
        {
            return ex.Message;
        }
        catch (HttpRequestException ex)
        {
            return $"Couldn't reach Railway: {ex.Message}";
        }
    }

    public async Task<RailwayScope> GetProjectTokenScopeAsync(CancellationToken ct)
    {
        var data = await QueryAsync("query { projectToken { projectId environmentId } }", null, ct);
        var token = data["projectToken"] ?? throw new RailwayApiException("Railway didn't return the project token's scope.");
        return new RailwayScope(Str(token, "projectId")!, Str(token, "environmentId")!);
    }

    public async Task<IReadOnlyList<RailwayEnvironmentRef>> ListEnvironmentsAsync(string projectId, CancellationToken ct)
    {
        var data = await QueryAsync(
            "query($id: String!) { project(id: $id) { environments(first: 500) { edges { node { id name isEphemeral } } } } }",
            new JsonObject { ["id"] = projectId }, ct);
        return
        [
            .. Nodes(data["project"]?["environments"]).Select(n =>
                new RailwayEnvironmentRef(Str(n, "id")!, Str(n, "name")!, n["isEphemeral"]?.GetValueKind() == JsonValueKind.True))
        ];
    }

    public async Task<IReadOnlyList<RailwayService>> ListServicesAsync(string projectId, CancellationToken ct)
    {
        var data = await QueryAsync(
            "query($id: String!) { project(id: $id) { services(first: 1000) { edges { node { id name templateServiceId } } } } }",
            new JsonObject { ["id"] = projectId }, ct);
        return [.. Nodes(data["project"]?["services"]).Select(n => new RailwayService(Str(n, "id")!, Str(n, "name") ?? "", Str(n, "templateServiceId")))];
    }

    public async Task<RailwayEnvironmentSnapshot> GetEnvironmentAsync(string environmentId, CancellationToken ct)
    {
        const string query = "query($id: String!) { environment(id: $id) { id name projectId config(decryptVariables: false) configEtag{0} } }";
        var variables = new JsonObject { ["id"] = environmentId };
        JsonObject data;
        var withPartials = true;
        try
        {
            data = await QueryAsync(query.Replace("{0}", " iacPartials", StringComparison.Ordinal), variables, ct);
        }
        catch (RailwayApiException ex) when (ex.Message.Contains("iacPartials", StringComparison.Ordinal))
        {
            // A server without IaC partials: ownership is unknown, never empty.
            withPartials = false;
            data = await QueryAsync(query.Replace("{0}", "", StringComparison.Ordinal), variables, ct);
        }

        var env = data["environment"] as JsonObject
                  ?? throw new RailwayApiException($"Railway environment {environmentId} wasn't found, or the token can't see it.");
        Dictionary<string, string>? partials = null;
        if (withPartials)
        {
            partials = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (address, owner) in env["iacPartials"] as JsonObject ?? [])
            {
                if (owner?.GetValueKind() == JsonValueKind.String)
                {
                    partials[address] = owner.GetValue<string>();
                }
            }
        }

        return new RailwayEnvironmentSnapshot(
            Str(env, "id")!,
            Str(env, "name")!,
            Str(env, "projectId")!,
            env["config"] as JsonObject ?? [],
            Str(env, "configEtag") ?? "",
            partials);
    }

    public async Task<JsonObject?> GetStagedPatchAsync(string environmentId, CancellationToken ct)
    {
        var data = await QueryAsync(
            "query($id: String!) { environmentStagedChanges(environmentId: $id) { id status patch(decryptVariables: false) } }",
            new JsonObject { ["id"] = environmentId }, ct);
        var staged = data["environmentStagedChanges"];
        return staged is not null && Str(staged, "status") == "STAGED" && staged["patch"] is JsonObject patch && patch.Count > 0
            ? patch
            : null;
    }

    public async Task<IReadOnlyList<RailwayDeployment>> ListLatestDeploymentsAsync(string environmentId, CancellationToken ct)
    {
        var data = await QueryAsync(
            "query($id: String!) { environment(id: $id) { serviceInstances(first: 1000) { edges { node { serviceId serviceName latestDeployment { id status } } } } } }",
            new JsonObject { ["id"] = environmentId }, ct);
        return
        [
            .. Nodes(data["environment"]?["serviceInstances"]).Select(n => new RailwayDeployment(
                Str(n, "serviceId")!, Str(n, "serviceName") ?? "",
                n["latestDeployment"] is { } d ? Str(d, "id") : null,
                n["latestDeployment"] is { } s ? Str(s, "status") : null))
        ];
    }

    public async Task<JsonObject> PreviewChangeSetAsync(string environmentId, JsonObject changeSet, CancellationToken ct)
    {
        var data = await QueryAsync(
            "mutation($id: String!, $input: JSON!) { environmentPreviewChangeSet(environmentId: $id, input: $input) { changeSet diagnostics effects } }",
            new JsonObject { ["id"] = environmentId, ["input"] = changeSet.DeepClone() }, ct);
        return data["environmentPreviewChangeSet"] as JsonObject
               ?? throw new RailwayApiException("Railway didn't return a change set preview.");
    }

    public async Task<RailwayApplyResult> ApplyChangeSetAsync(
        string environmentId, JsonObject changeSet, string baseConfigEtag, string commitMessage, CancellationToken ct)
    {
        var data = await QueryAsync(
            "mutation($id: String!, $input: JSON!, $etag: String, $message: String) { " +
            "environmentApplyChangeSet(environmentId: $id, input: $input, baseConfigEtag: $etag, commitMessage: $message, waitForCompletion: false) { " +
            ApplyResultFields + " } }",
            new JsonObject
            {
                ["id"] = environmentId,
                ["input"] = changeSet.DeepClone(),
                ["etag"] = baseConfigEtag,
                ["message"] = commitMessage
            }, ct);
        return ApplyResult(data["environmentApplyChangeSet"]);
    }

    public async Task<RailwayApplyResult> GetChangeSetApplyAsync(string environmentId, string applyId, CancellationToken ct)
    {
        var data = await QueryAsync(
            "query($env: String!, $id: String!) { environmentChangeSetApply(environmentId: $env, id: $id) { " + ApplyResultFields + " } }",
            new JsonObject { ["env"] = environmentId, ["id"] = applyId }, ct);
        return ApplyResult(data["environmentChangeSetApply"]);
    }

    public async Task<string> CreateServiceDomainAsync(string environmentId, string serviceId, int targetPort, CancellationToken ct)
    {
        var data = await QueryAsync(
            "mutation($input: ServiceDomainCreateInput!) { serviceDomainCreate(input: $input) { domain } }",
            new JsonObject
            {
                ["input"] = new JsonObject { ["environmentId"] = environmentId, ["serviceId"] = serviceId, ["targetPort"] = targetPort }
            }, ct);
        return Str(data["serviceDomainCreate"] ?? new JsonObject(), "domain") ?? "";
    }

    public async Task<RailwayEnvironmentRef> CreateEnvironmentAsync(string projectId, string name, CancellationToken ct)
    {
        var data = await QueryAsync(
            "mutation($input: EnvironmentCreateInput!) { environmentCreate(input: $input) { id name isEphemeral } }",
            new JsonObject
            {
                ["input"] = new JsonObject
                {
                    ["projectId"] = projectId, ["name"] = name, ["ephemeral"] = true, ["skipInitialDeploys"] = true
                }
            }, ct);
        var env = data["environmentCreate"] ?? throw new RailwayApiException("Railway didn't return the new environment.");
        return new RailwayEnvironmentRef(Str(env, "id")!, Str(env, "name")!, IsEphemeral: true);
    }

    public Task DeleteEnvironmentAsync(string environmentId, CancellationToken ct)
        => QueryAsync("mutation($id: String!) { environmentDelete(id: $id) }", new JsonObject { ["id"] = environmentId }, ct);

    public async Task<IReadOnlyList<RailwayNamed>> ListVolumesAsync(string projectId, CancellationToken ct)
    {
        var data = await QueryAsync(
            "query($id: String!) { project(id: $id) { volumes(first: 1000) { edges { node { id name } } } } }",
            new JsonObject { ["id"] = projectId }, ct);
        return [.. Nodes(data["project"]?["volumes"]).Select(n => new RailwayNamed(Str(n, "id")!, Str(n, "name") ?? ""))];
    }

    public async Task<IReadOnlyList<RailwayNamed>> ListBucketsAsync(string projectId, CancellationToken ct)
    {
        var data = await QueryAsync(
            "query($id: String!) { project(id: $id) { buckets(first: 1000) { edges { node { id name } } } } }",
            new JsonObject { ["id"] = projectId }, ct);
        return [.. Nodes(data["project"]?["buckets"]).Select(n => new RailwayNamed(Str(n, "id")!, Str(n, "name") ?? ""))];
    }

    public async Task<RailwayBucketCredentials?> GetBucketCredentialsAsync(
        string projectId, string environmentId, string bucketId, CancellationToken ct)
    {
        var data = await QueryAsync(
            "query($project: String!, $env: String!, $bucket: String!) { bucketS3Credentials(projectId: $project, environmentId: $env, bucketId: $bucket) " +
            "{ endpoint accessKeyId secretAccessKey bucketName region urlStyle } }",
            new JsonObject { ["project"] = projectId, ["env"] = environmentId, ["bucket"] = bucketId }, ct);
        return (data["bucketS3Credentials"] as JsonArray)?.FirstOrDefault() is { } c
            ? new RailwayBucketCredentials(
                Str(c, "endpoint") ?? "", Str(c, "accessKeyId") ?? "", Str(c, "secretAccessKey") ?? "",
                Str(c, "bucketName") ?? "", Str(c, "region") ?? "", Str(c, "urlStyle") ?? "")
            : null;
    }

    public Task DeleteBucketAsync(string environmentId, string bucketId, CancellationToken ct)
        => QueryAsync(
            "mutation($id: String!, $patch: EnvironmentConfig, $message: String) { environmentPatchCommit(environmentId: $id, patch: $patch, commitMessage: $message) }",
            new JsonObject
            {
                ["id"] = environmentId,
                ["patch"] = new JsonObject { ["buckets"] = new JsonObject { [bucketId] = new JsonObject { ["isDeleted"] = true } } },
                ["message"] = "Deployify destroy"
            }, ct);

    public Task DeleteVolumeAsync(string volumeId, CancellationToken ct)
        => QueryAsync("mutation($id: String!) { volumeDelete(volumeId: $id) }", new JsonObject { ["id"] = volumeId }, ct);

    private const string CustomDomainFields = "id domain targetPort status { dnsRecords { fqdn recordType requiredValue status } }";

    public async Task<IReadOnlyList<RailwayCustomDomain>> ListCustomDomainsAsync(
        string projectId, string environmentId, string serviceId, CancellationToken ct)
    {
        var data = await QueryAsync(
            "query($project: String!, $env: String!, $service: String!) { domains(projectId: $project, environmentId: $env, serviceId: $service) " +
            "{ customDomains { " + CustomDomainFields + " } } }",
            new JsonObject { ["project"] = projectId, ["env"] = environmentId, ["service"] = serviceId }, ct);
        return [.. (data["domains"]?["customDomains"] as JsonArray ?? []).OfType<JsonObject>().Select(CustomDomain)];
    }

    public async Task<RailwayCustomDomain> CreateCustomDomainAsync(
        string projectId, string environmentId, string serviceId, string domain, int targetPort, CancellationToken ct)
    {
        var data = await QueryAsync(
            "mutation($input: CustomDomainCreateInput!) { customDomainCreate(input: $input) { " + CustomDomainFields + " } }",
            new JsonObject
            {
                ["input"] = new JsonObject
                {
                    ["projectId"] = projectId, ["environmentId"] = environmentId, ["serviceId"] = serviceId,
                    ["domain"] = domain, ["targetPort"] = targetPort
                }
            }, ct);
        return CustomDomain(data["customDomainCreate"] as JsonObject ?? throw new RailwayApiException("Railway didn't return the custom domain."));
    }

    private static RailwayCustomDomain CustomDomain(JsonObject node) => new(
        Str(node, "id") ?? "",
        Str(node, "domain") ?? "",
        node["targetPort"] is JsonValue port && port.GetValueKind() == JsonValueKind.Number ? port.GetValue<int>() : null,
        [
            .. (node["status"]?["dnsRecords"] as JsonArray ?? []).OfType<JsonObject>()
                .Where(r => Str(r, "status") is not ("DNS_RECORD_STATUS_PROPAGATED" or "PROPAGATED"))
                .Select(r => $"{Str(r, "recordType")?.Replace("DNS_RECORD_TYPE_", "", StringComparison.Ordinal)} {Str(r, "fqdn")} → {Str(r, "requiredValue")}")
        ]);

    public async Task<RailwayDeployment?> GetDeploymentAsync(string deploymentId, CancellationToken ct)
    {
        try
        {
            var data = await QueryAsync(
                "query($id: String!) { deployment(id: $id) { id status serviceId service { name } } }",
                new JsonObject { ["id"] = deploymentId }, ct);
            return data["deployment"] is { } d
                ? new RailwayDeployment(Str(d, "serviceId") ?? "", Str(d["service"] ?? new JsonObject(), "name") ?? "", Str(d, "id"), Str(d, "status"))
                : null;
        }
        catch (RailwayApiException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<RailwayDeployment>> ListDeploymentsAsync(string environmentId, string serviceId, int first, CancellationToken ct)
    {
        var data = await QueryAsync(
            "query($input: DeploymentListInput!, $first: Int) { deployments(input: $input, first: $first) { edges { node { id status serviceId } } } }",
            new JsonObject
            {
                ["input"] = new JsonObject { ["environmentId"] = environmentId, ["serviceId"] = serviceId },
                ["first"] = first
            }, ct);
        return [.. Nodes(data["deployments"]).Select(n => new RailwayDeployment(serviceId, "", Str(n, "id"), Str(n, "status")))];
    }

    public Task RollbackDeploymentAsync(string deploymentId, CancellationToken ct)
        => QueryAsync("mutation($id: String!) { deploymentRollback(id: $id) }", new JsonObject { ["id"] = deploymentId }, ct);

    public Task RemoveDeploymentAsync(string deploymentId, CancellationToken ct)
        => QueryAsync("mutation($id: String!) { deploymentRemove(id: $id) }", new JsonObject { ["id"] = deploymentId }, ct);

    public async Task<IReadOnlyList<RailwayLogLine>> GetDeploymentLogsAsync(
        string deploymentId, DateTimeOffset? since, int limit, CancellationToken ct)
    {
        var variables = new JsonObject { ["id"] = deploymentId, ["limit"] = limit };
        if (since is { } start)
        {
            variables["start"] = start.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        }

        var data = await QueryAsync(
            "query($id: String!, $limit: Int, $start: DateTime) { deploymentLogs(deploymentId: $id, limit: $limit, startDate: $start) " +
            "{ message severity timestamp tags { deploymentInstanceId } } }",
            variables, ct);
        return
        [
            .. (data["deploymentLogs"] as JsonArray ?? []).OfType<JsonObject>().Select(l => new RailwayLogLine(
                Str(l, "message") ?? "",
                DateTimeOffset.TryParse(Str(l, "timestamp"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null,
                Str(l, "severity"),
                l["tags"] is { } tags ? Str(tags, "deploymentInstanceId") : null))
        ];
    }

    // ── GraphQL ───────────────────────────────────────────────────────────────

    private async Task<JsonObject> QueryAsync(string query, JsonObject? variables, CancellationToken ct)
    {
        var body = new JsonObject { ["query"] = query };
        if (variables is not null)
        {
            body["variables"] = variables;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        using var response = await _http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);

        JsonNode? json;
        try
        {
            json = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw new RailwayApiException(
                $"Railway answered {(int)response.StatusCode} {response.ReasonPhrase} with a body that isn't JSON.", response.StatusCode);
        }

        if (json?["errors"] is JsonArray { Count: > 0 } errors)
        {
            var messages = errors.Select(e => e?["message"]?.GetValue<string>()).OfType<string>().Distinct();
            throw new RailwayApiException(string.Join("; ", messages), response.IsSuccessStatusCode ? null : response.StatusCode);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new RailwayApiException($"Railway answered {(int)response.StatusCode} {response.ReasonPhrase}.", response.StatusCode);
        }

        return json?["data"] as JsonObject ?? throw new RailwayApiException("Railway's answer had no data.");
    }

    private static RailwayApplyResult ApplyResult(JsonNode? node)
    {
        if (node is null)
        {
            throw new RailwayApiException("Railway didn't return the result of the change set.");
        }

        return new RailwayApplyResult(
            Str(node, "id") ?? "",
            Str(node, "status") ?? "failed",
            node["changes"] as JsonArray is { } changes ? (JsonArray)changes.DeepClone() : [],
            Str(node, "stagedPatchId"),
            Str(node, "deploymentId"));
    }

    private static IEnumerable<JsonNode> Nodes(JsonNode? connection)
        => (connection?["edges"] as JsonArray ?? []).Select(e => e?["node"]).OfType<JsonNode>();

    private static string? Str(JsonNode node, string name)
        => node[name] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
}
