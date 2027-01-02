using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Processes;
using Deployify.Core.SecretBackends;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.AwsEcs;

/// <summary>
/// Thin wrapper around the AWS CLI for ECS operations.
/// All operations require the AWS CLI to be installed and configured.
///
/// Uses the CLI rather than the SDK to avoid a heavy dependency and to
/// keep credentials management simple (honors all standard AWS credential
/// sources: env vars, ~/.aws/credentials, instance profiles, etc.).
/// </summary>
public sealed class EcsCliClient(EcsTargetConfig config, ILogger logger, IProcessRunner? runner = null)
    : ISsmParameterClient, ISecretsManagerClient
{
    private readonly IProcessRunner _runner = runner ?? ProcessRunner.Default;

    // ── Availability ──────────────────────────────────────────────────────────

    public static Task<bool> IsAvailableAsync(CancellationToken ct = default)
        => IsAvailableAsync(ProcessRunner.Default, ct);

    public static Task<bool> IsAvailableAsync(IProcessRunner runner, CancellationToken ct = default)
        => runner.IsAvailableAsync("aws", ["--version"], ct: ct);

    // ── Ping ──────────────────────────────────────────────────────────────────

    public async Task<(bool Ok, string? Error)> PingAsync(CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs("ecs", "describe-clusters", "--clusters", config.ClusterName, "--output", "json"), ct);
        if (exit != 0)
        {
            return (false, $"Cannot reach AWS ECS: {output.Trim()}");
        }

        try
        {
            var doc = JsonDocument.Parse(output);
            var clusters = doc.RootElement.GetProperty("clusters");
            if (clusters.GetArrayLength() == 0)
            {
                return (false, $"ECS cluster '{config.ClusterName}' not found in {config.Region}; apply creates it.");
            }

            return (true, null);
        }
        catch
        {
            return (false, $"Unexpected response from AWS CLI: {output.Trim()}");
        }
    }

    // ── Cluster and execution role ────────────────────────────────────────────

    /// <summary>The role ECS tasks run with when <c>executionRoleArn</c> isn't set: AWS's usual name for it.</summary>
    public const string DefaultExecutionRoleName = "ecsTaskExecutionRole";

    private string? _executionRoleArn;
    private bool _clusterChecked;

    /// <summary>
    /// <c>executionRoleArn</c>, or the ARN of the account's <c>ecsTaskExecutionRole</c>. Fargate needs an execution role to
    /// write <c>awslogs</c> logs, pull from ECR and read secrets, so a missing one stops the deploy with what to do.
    /// </summary>
    public async Task<string> ResolveExecutionRoleArnAsync(CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(config.ExecutionRoleArn))
        {
            return config.ExecutionRoleArn;
        }

        if (_executionRoleArn is not null)
        {
            return _executionRoleArn;
        }

        var (exit, output) = await RunAsync(BuildArgs("iam", "get-role", "--role-name", DefaultExecutionRoleName, "--output", "json"), ct);
        if (exit != 0)
        {
            if (output.Contains("NoSuchEntity", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"ecs.executionRoleArn isn't set, and the account has no role named {DefaultExecutionRoleName}. Tasks need an " +
                    "execution role to pull images, write logs and read secrets. Create one with the AmazonECSTaskExecutionRolePolicy " +
                    "policy and set ecs.executionRoleArn (deployify init --ecs-execution-role).");
            }

            throw new InvalidOperationException(
                $"ecs.executionRoleArn isn't set, and the role {DefaultExecutionRoleName} couldn't be looked up: {output.Trim()} " +
                "Set ecs.executionRoleArn to skip the lookup.");
        }

        using var doc = JsonDocument.Parse(output);
        _executionRoleArn = doc.RootElement.GetProperty("Role").GetProperty("Arn").GetString()!;
        logger.LogInformation("Using execution role {Arn}, as ecs.executionRoleArn isn't set.", _executionRoleArn);
        return _executionRoleArn;
    }

    /// <summary>Creates the cluster, tagged as Deployify's, unless it exists and is active. Throws when ECS can't be asked.</summary>
    public async Task EnsureClusterAsync(CancellationToken ct = default)
    {
        if (_clusterChecked)
        {
            return;
        }

        var (exit, output) = await RunAsync(BuildArgs("ecs", "describe-clusters", "--clusters", config.ClusterName, "--output", "json"), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to describe ECS cluster '{config.ClusterName}': {output.Trim()}");
        }

        using (var doc = JsonDocument.Parse(output))
        {
            if (doc.RootElement.GetProperty("clusters").EnumerateArray()
                .Any(c => c.TryGetProperty("status", out var s) && s.GetString() == "ACTIVE"))
            {
                _clusterChecked = true;
                return;
            }
        }

        var (cExit, cOutput) = await RunAsync(BuildArgs(
            ["ecs", "create-cluster", "--cluster-name", config.ClusterName, "--tags", .. OwnershipTagArgs(), "--output", "json"]), ct);
        if (cExit != 0)
        {
            throw new InvalidOperationException($"ECS cluster '{config.ClusterName}' doesn't exist, and creating it failed: {cOutput.Trim()}");
        }

        logger.LogInformation("Created ECS cluster {Cluster} in {Region}.", config.ClusterName, config.Region);
        _clusterChecked = true;
    }

    // ── Running services ──────────────────────────────────────────────────────

    /// <summary>
    /// The names of the cluster's services. Throws when ECS can't be asked (no credentials, no permission, a missing
    /// cluster), so an error is never taken for an empty cluster.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetRunningServiceNamesAsync(CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs("ecs", "list-services", "--cluster", config.ClusterName, "--output", "json"), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to list the services of ECS cluster '{config.ClusterName}': {output.Trim()}");
        }

        try
        {
            using var doc = JsonDocument.Parse(output);
            return
            [
                .. doc.RootElement
                    .GetProperty("serviceArns")
                    .EnumerateArray()
                    .Select(e => e.GetString()!)
                    .Select(arn => arn.Split('/').Last()) // ARN → service name
            ];
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException($"Unexpected answer from ecs list-services: {output.Trim()}", ex);
        }
    }

    // ── Register task definition ──────────────────────────────────────────────

    public async Task<string> RegisterTaskDefinitionAsync(
        string taskDefJsonPath, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "ecs", "register-task-definition", "--cli-input-json", $"file://{taskDefJsonPath}", "--output", "json"), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException(
                $"Failed to register task definition from {taskDefJsonPath}: {output.Trim()}");
        }

        var doc = JsonDocument.Parse(output);
        return doc.RootElement
            .GetProperty("taskDefinition")
            .GetProperty("taskDefinitionArn")
            .GetString()!;
    }

    // ── Secrets ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates or overwrites a SecureString parameter in SSM Parameter Store. The value goes
    /// through a temporary owner-only input file rather than the command line, so it doesn't
    /// show up in the process list.
    /// </summary>
    public async Task<long> PutSecureStringParameterAsync(string name, string value, CancellationToken ct = default)
    {
        var inputPath = Path.Combine(Path.GetTempPath(), $"deployify-ssm-{Guid.NewGuid():N}.json");
        try
        {
            var json = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["Name"] = name,
                ["Value"] = value,
                ["Type"] = "SecureString",
                ["Overwrite"] = true
            });
            await WriteOwnerOnlyAsync(inputPath, json, ct);

            var (exit, output) = await RunAsync(BuildArgs(
                "ssm", "put-parameter", "--cli-input-json", $"file://{inputPath}", "--output", "json"), ct);
            if (exit != 0)
            {
                throw new InvalidOperationException($"Failed to store secret parameter {name}: {output.Trim()}");
            }

            using var doc = JsonDocument.Parse(output);
            return doc.RootElement.TryGetProperty("Version", out var v) ? v.GetInt64() : 0;
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    /// <inheritdoc />
    public async Task<SsmParameter?> GetParameterAsync(string name, CancellationToken ct = default)
    {
        // Output holds the decrypted value: it's parsed and wrapped, never logged.
        var (exit, output) = await RunAsync(
            BuildArgs("ssm", "get-parameter", "--name", name, "--with-decryption", "--output", "json"), ct, sensitive: true);
        if (exit != 0)
        {
            if (output.Contains("ParameterNotFound", StringComparison.Ordinal))
            {
                return null;
            }

            throw new InvalidOperationException($"Failed to read secret parameter {name}: {output.Trim()}");
        }

        using var doc = JsonDocument.Parse(output);
        return ReadParameter(doc.RootElement.GetProperty("Parameter"));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, SsmParameter>> GetParametersByPathAsync(
        string path, CancellationToken ct = default)
    {
        // The CLI follows NextToken itself and returns every page.
        var (exit, output) = await RunAsync(
            BuildArgs("ssm", "get-parameters-by-path", "--path", path, "--recursive", "--with-decryption", "--output", "json"),
            ct, sensitive: true);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to read secret parameters under {path}: {output.Trim()}");
        }

        return ParseParameters(output);
    }

    /// <summary>Parses <c>get-parameters-by-path</c> output.</summary>
    internal static IReadOnlyDictionary<string, SsmParameter> ParseParameters(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = new Dictionary<string, SsmParameter>(StringComparer.Ordinal);
        foreach (var p in doc.RootElement.GetProperty("Parameters").EnumerateArray())
        {
            var parameter = ReadParameter(p);
            result[parameter.Name] = parameter;
        }

        return result;
    }

    private static SsmParameter ReadParameter(JsonElement p) => new(
        p.GetProperty("Name").GetString()!,
        new SensitiveValue(p.GetProperty("Value").GetString() ?? ""),
        p.TryGetProperty("Version", out var v) ? v.GetInt64() : 0);

    // ── Secrets Manager ───────────────────────────────────────────────────────

    /// <summary>Days a deleted secret can still be restored. Re-deploying the service restores it.</summary>
    public const int SecretRecoveryWindowDays = 7;

    /// <inheritdoc />
    public async Task<SecretsManagerSecret?> GetSecretAsync(string name, CancellationToken ct = default)
    {
        // Output holds the value: it's parsed and wrapped, never logged.
        var (exit, output) = await RunAsync(
            BuildArgs("secretsmanager", "get-secret-value", "--secret-id", name, "--output", "json"), ct, sensitive: true);
        if (exit != 0)
        {
            if (IsNotFound(output) || IsMarkedForDeletion(output))
            {
                return null;
            }

            throw new InvalidOperationException($"Failed to read secret {name}: {output.Trim()}");
        }

        return ParseSecretValue(output);
    }

    /// <summary>Parses <c>get-secret-value</c> output.</summary>
    internal static SecretsManagerSecret ParseSecretValue(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        return new SecretsManagerSecret(
            root.GetProperty("ARN").GetString()!,
            root.GetProperty("Name").GetString()!,
            new SensitiveValue(root.TryGetProperty("SecretString", out var s) ? s.GetString() ?? "" : ""),
            root.GetProperty("VersionId").GetString()!);
    }

    /// <inheritdoc />
    public async Task<SecretsManagerVersion> PutSecretAsync(string name, string value, CancellationToken ct = default)
    {
        var (exit, output) = await RunWithInputAsync(
            ["secretsmanager", "put-secret-value"],
            new Dictionary<string, object> { ["SecretId"] = name, ["SecretString"] = value }, ct);
        if (exit != 0 && IsMarkedForDeletion(output))
        {
            // Destroyed earlier and deployed again within the recovery window.
            var (rExit, rOutput) = await RunAsync(BuildArgs("secretsmanager", "restore-secret", "--secret-id", name, "--output", "json"), ct);
            if (rExit != 0)
            {
                throw new InvalidOperationException($"Failed to restore secret {name}, which is scheduled for deletion: {rOutput.Trim()}");
            }

            logger.LogInformation("Restored secret {Name}, which was scheduled for deletion.", name);
            (exit, output) = await RunWithInputAsync(
                ["secretsmanager", "put-secret-value"],
                new Dictionary<string, object> { ["SecretId"] = name, ["SecretString"] = value }, ct);
        }
        else if (exit != 0 && IsNotFound(output))
        {
            (exit, output) = await RunWithInputAsync(["secretsmanager", "create-secret"], CreateSecretInput(name, value), ct);
        }

        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to store secret {name}: {output.Trim()}");
        }

        using var doc = JsonDocument.Parse(output);
        return new SecretsManagerVersion(
            doc.RootElement.GetProperty("ARN").GetString()!,
            doc.RootElement.GetProperty("VersionId").GetString()!);
    }

    /// <summary>The <c>create-secret</c> input: tagged like Deployify's services, encrypted with <c>secretsKmsKeyId</c> if set.</summary>
    internal Dictionary<string, object> CreateSecretInput(string name, string value)
    {
        var tags = new List<Dictionary<string, string>>
        {
            new() { ["Key"] = EcsOwnership.ManagedByTag, ["Value"] = EcsOwnership.ManagedByValue }
        };
        if (!string.IsNullOrWhiteSpace(config.DeployifyEnvironment))
        {
            tags.Add(new() { ["Key"] = EcsOwnership.EnvironmentTag, ["Value"] = config.DeployifyEnvironment });
        }

        var input = new Dictionary<string, object>
        {
            ["Name"] = name,
            ["Description"] = "Managed by Deployify",
            ["SecretString"] = value,
            ["Tags"] = tags
        };
        if (!string.IsNullOrWhiteSpace(config.SecretsKmsKeyId))
        {
            input["KmsKeyId"] = config.SecretsKmsKeyId;
        }

        return input;
    }

    /// <inheritdoc />
    public async Task<bool> DeleteSecretAsync(string name, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "secretsmanager", "delete-secret", "--secret-id", name,
            "--recovery-window-in-days", SecretRecoveryWindowDays.ToString(CultureInfo.InvariantCulture), "--output", "json"), ct);
        if (exit == 0)
        {
            return true;
        }

        if (IsNotFound(output) || IsMarkedForDeletion(output))
        {
            return false;
        }

        throw new InvalidOperationException($"Failed to delete secret {name}: {output.Trim()}");
    }

    private static bool IsNotFound(string output) => output.Contains("ResourceNotFoundException", StringComparison.Ordinal);

    private static bool IsMarkedForDeletion(string output)
        => output.Contains("InvalidRequestException", StringComparison.Ordinal) &&
           output.Contains("deletion", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Runs a command whose input holds a secret value through a temporary owner-only file rather
    /// than the command line, so the value doesn't show up in the process list.
    /// </summary>
    private async Task<(int ExitCode, string Output)> RunWithInputAsync(
        string[] command, Dictionary<string, object> input, CancellationToken ct)
    {
        var inputPath = Path.Combine(Path.GetTempPath(), $"deployify-sm-{Guid.NewGuid():N}.json");
        try
        {
            await WriteOwnerOnlyAsync(inputPath, JsonSerializer.Serialize(input), ct);

            return await RunAsync(BuildArgs([.. command, "--cli-input-json", $"file://{inputPath}", "--output", "json"]), ct);
        }
        finally
        {
            File.Delete(inputPath);
        }
    }

    /// <summary>
    /// Writes a file that holds a secret, readable by its owner only from the moment it exists: it is created with that
    /// mode (on Unix), never created first and restricted afterwards. It must not exist yet.
    /// </summary>
    internal static async Task WriteOwnerOnlyAsync(string path, string content, CancellationToken ct)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using var stream = new FileStream(path, options);
        await using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false));
        await writer.WriteAsync(content.AsMemory(), ct);
    }

    // ── Create or update service ──────────────────────────────────────────────

    /// <summary>
    /// Creates the service with <paramref name="desiredCount"/> tasks, or points an existing one at the task definition.
    /// An existing service keeps its task count (set by autoscaling or by hand) unless <paramref name="setCountOnUpdate"/>.
    /// </summary>
    public async Task<string> UpsertServiceAsync(
        string serviceName,
        string taskDefinitionArn,
        int desiredCount,
        CancellationToken ct = default,
        bool setCountOnUpdate = true)
    {
        var running = await GetRunningServiceNamesAsync(ct);
        if (running.Contains(serviceName))
        {
            return await UpdateServiceAsync(serviceName, taskDefinitionArn, setCountOnUpdate ? desiredCount : null, ct);
        }

        return await CreateServiceAsync(serviceName, taskDefinitionArn, desiredCount, ct);
    }

    // ── Logs ──────────────────────────────────────────────────────────────────

    /// <summary>The CloudWatch log group the task definitions send container output to.</summary>
    public string LogGroup => config.LogGroupName ?? $"/deployify/{config.ClusterName}";

    /// <summary>IDs of the service's running tasks (<c>ecs list-tasks</c>). Throws when ECS can't be asked.</summary>
    public async Task<IReadOnlyList<string>> ListServiceTaskIdsAsync(string serviceName, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "ecs", "list-tasks", "--cluster", config.ClusterName, "--service-name", serviceName,
            "--desired-status", "RUNNING", "--output", "json"), ct);
        if (exit != 0)
        {
            if (output.Contains("ServiceNotFoundException", StringComparison.Ordinal))
            {
                throw new Core.ServiceLogs.ServiceLogsException(
                    $"ECS cluster '{config.ClusterName}' has no service '{serviceName}'. Is it deployed to this environment?");
            }

            throw new InvalidOperationException($"ecs list-tasks failed: {output.Trim()}");
        }

        using var doc = JsonDocument.Parse(output);
        return
        [
            .. doc.RootElement.TryGetProperty("taskArns", out var arns) && arns.ValueKind == JsonValueKind.Array
                ? arns.EnumerateArray().Select(a => a.GetString() ?? "").Where(a => a.Length > 0).Select(a => a[(a.LastIndexOf('/') + 1)..])
                : []
        ];
    }

    /// <summary>The log stream under <paramref name="prefix"/> with the latest event, or null.</summary>
    public async Task<string?> GetLatestLogStreamAsync(string prefix, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "logs", "describe-log-streams", "--log-group-name", LogGroup, "--log-stream-name-prefix", prefix,
            "--output", "json"), ct);
        if (exit != 0)
        {
            if (output.Contains("ResourceNotFoundException", StringComparison.Ordinal))
            {
                return null;
            }

            throw new InvalidOperationException($"logs describe-log-streams failed: {output.Trim()}");
        }

        using var doc = JsonDocument.Parse(output);
        return doc.RootElement.TryGetProperty("logStreams", out var streams) && streams.ValueKind == JsonValueKind.Array
            ? streams.EnumerateArray()
                .OrderByDescending(s => s.TryGetProperty("lastEventTimestamp", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt64() : 0)
                .Select(s => s.TryGetProperty("logStreamName", out var n) ? n.GetString() : null)
                .FirstOrDefault(n => n is not null)
            : null;
    }

    /// <summary>
    /// The last <paramref name="limit"/> events of one log stream (<c>logs get-log-events</c>),
    /// oldest first, optionally only those since <paramref name="since"/>. A stream that doesn't
    /// exist (yet) has none.
    /// </summary>
    public async Task<IReadOnlyList<(DateTimeOffset Time, string Message)>> GetLogEventsAsync(
        string stream, int limit, DateTimeOffset? since, CancellationToken ct = default)
    {
        var args = new List<string>
        {
            "logs", "get-log-events", "--log-group-name", LogGroup, "--log-stream-name", stream,
            "--limit", limit.ToString(System.Globalization.CultureInfo.InvariantCulture), "--no-start-from-head", "--output", "json"
        };
        if (since is { } s)
        {
            args.AddRange(["--start-time", s.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }

        // The events are the app's output: keep them out of Deployify's log.
        var (exit, output) = await RunAsync(BuildArgs([.. args]), ct, sensitive: true);
        if (exit != 0)
        {
            if (output.Contains("ResourceNotFoundException", StringComparison.Ordinal))
            {
                return [];
            }

            throw new InvalidOperationException($"logs get-log-events failed: {output.Trim()}");
        }

        return ParseLogEvents(output);
    }

    internal static IReadOnlyList<(DateTimeOffset Time, string Message)> ParseLogEvents(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return
        [
            .. events.EnumerateArray().Select(e => (
                DateTimeOffset.FromUnixTimeMilliseconds(e.TryGetProperty("timestamp", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt64() : 0),
                (e.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "").TrimEnd('\n', '\r')))
        ];
    }

    /// <summary>
    /// <c>aws logs tail --follow</c> of every stream under <paramref name="prefix"/> from
    /// <paramref name="since"/>, so tasks that start later are followed too. Each line reads
    /// "TIME STREAM MESSAGE".
    /// </summary>
    public IAsyncEnumerable<ProcessOutputLine> FollowLogsAsync(string prefix, DateTimeOffset since, CancellationToken ct = default)
        => _runner.StreamAsync(new ProcessSpec("aws", BuildArgs(
            "logs", "tail", LogGroup, "--log-stream-name-prefix", prefix, "--follow", "--format", "detailed",
            "--since", since.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture)))
        {
            Sensitive = true
        }, ct);

    // ── Validate ─────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<string>> ValidateTaskDefinitionAsync(
        string taskDefJsonPath, CancellationToken ct = default)
    {
        // Parse JSON locally — basic structural validation without calling AWS
        var errors = new List<string>();
        try
        {
            var json = await File.ReadAllTextAsync(taskDefJsonPath, ct);
            var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("family", out _))
            {
                errors.Add("Missing required field: family");
            }

            if (!root.TryGetProperty("containerDefinitions", out var containers))
            {
                errors.Add("Missing required field: containerDefinitions");
            }
            else if (containers.GetArrayLength() == 0)
            {
                errors.Add("containerDefinitions must have at least one entry");
            }

            if (!root.TryGetProperty("networkMode", out _))
            {
                errors.Add("Missing required field: networkMode");
            }
        }
        catch (JsonException ex)
        {
            errors.Add($"Invalid JSON: {ex.Message}");
        }

        return errors;
    }

    // ── Describe running service ──────────────────────────────────────────────

    /// <summary>The task definition the service runs, or null when there's no such service. Throws when ECS can't be asked.</summary>
    public async Task<string?> GetRunningTaskDefinitionArnAsync(
        string serviceName, CancellationToken ct = default)
        => (await DescribeServiceAsync(serviceName, ct))?.TaskDefinition;

    // ── Rollout ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Describes one service with its deployments. Returns null when the service doesn't exist;
    /// throws when ECS can't be asked, so "unreachable" is never mistaken for "new service".
    /// </summary>
    public async Task<EcsServiceStatus?> DescribeServiceAsync(string serviceName, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "ecs", "describe-services", "--cluster", config.ClusterName, "--services", serviceName, "--output", "json"), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to describe ECS service '{serviceName}': {output.Trim()}");
        }

        return EcsServiceStatus.Parse(output);
    }

    /// <summary>Points the service back at <paramref name="taskDefinitionArn"/> with the given task count.</summary>
    public Task<string> RestoreServiceAsync(
        string serviceName, string taskDefinitionArn, int desiredCount, CancellationToken ct = default)
        => UpdateServiceAsync(serviceName, taskDefinitionArn, desiredCount, ct);

    /// <summary>Changes only the number of tasks, e.g. to take a new service out of service.</summary>
    public async Task ScaleServiceAsync(string serviceName, int desiredCount, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "ecs", "update-service", "--cluster", config.ClusterName, "--service", serviceName,
            "--desired-count", desiredCount.ToString(CultureInfo.InvariantCulture), "--output", "json"), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to scale ECS service '{serviceName}': {output.Trim()}");
        }
    }

    // ── Private helpers ───────────────────────────────────────────────────────

    /// <summary>The rollout strategy of each service being deployed; services not listed keep the one they have.</summary>
    public Dictionary<string, Deployify.Core.Models.RolloutStrategy> ServiceStrategies { get; } = [];

    /// <summary>
    /// <c>--deployment-configuration</c> for a service: ECS's own canary, linear or blue-green
    /// strategy, or a rolling update, each with the circuit breaker unless it's turned off, so
    /// ECS rolls back a deployment whose tasks keep failing whatever the strategy.
    /// A service going back to rolling gets <c>strategy=ROLLING</c>. A service whose strategy
    /// isn't known (a restore) keeps the strategy it has.
    /// </summary>
    private async Task<string[]> DeploymentConfigurationArgsAsync(string serviceName, bool exists, CancellationToken ct)
    {
        string? live = null;
        if (exists)
        {
            try
            {
                live = (await DescribeServiceAsync(serviceName, ct))?.Strategy;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug("Could not read the deployment strategy of {Service}: {Message}", serviceName, ex.Message);
            }
        }

        var liveIsRolling = live is null || live.Equals("ROLLING", StringComparison.OrdinalIgnoreCase);
        if (!ServiceStrategies.TryGetValue(serviceName, out var desired))
        {
            return liveIsRolling ? CircuitBreakerArgs([]) : [];
        }

        if (desired.IsProgressive)
        {
            return CircuitBreakerArgs([EcsStrategies.Shorthand(desired)]);
        }

        return CircuitBreakerArgs(liveIsRolling ? [] : ["strategy=ROLLING"]);
    }

    private string[] CircuitBreakerArgs(string[] before)
    {
        string[] parts = config.DeploymentCircuitBreaker ? [.. before, "deploymentCircuitBreaker={enable=true,rollback=true}"] : before;
        return parts.Length == 0 ? [] : ["--deployment-configuration", string.Join(',', parts)];
    }

    private async Task<string> CreateServiceAsync(
        string serviceName, string taskDefinitionArn, int desiredCount, CancellationToken ct)
    {
        var networkConfig = BuildNetworkConfig();
        var launchType = config.LaunchType.ToString().ToUpperInvariant();

        var args = BuildArgs(
        [
            "ecs", "create-service",
            "--cluster", config.ClusterName,
            "--service-name", serviceName,
            "--task-definition", taskDefinitionArn,
            "--desired-count", desiredCount.ToString(CultureInfo.InvariantCulture),
            "--launch-type", launchType,
            "--network-configuration", networkConfig,
            .. ServiceConnectArgs(serviceName),
            .. LoadBalancerArgs(serviceName),
            .. await DeploymentConfigurationArgsAsync(serviceName, exists: false, ct),
            "--tags", .. OwnershipTagArgs(),
            "--output", "json"
        ]);

        var (exit, output) = await RunAsync(args, ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to create ECS service '{serviceName}': {output.Trim()}");
        }

        var doc = JsonDocument.Parse(output);
        return doc.RootElement.GetProperty("service").GetProperty("serviceArn").GetString()!;
    }

    private async Task<string> UpdateServiceAsync(
        string serviceName, string taskDefinitionArn, int? desiredCount, CancellationToken ct)
    {
        var args = BuildArgs(
        [
            "ecs", "update-service",
            "--cluster", config.ClusterName,
            "--service", serviceName,
            "--task-definition", taskDefinitionArn,
            .. (desiredCount is { } count ? ["--desired-count", count.ToString(CultureInfo.InvariantCulture)] : Array.Empty<string>()),
            .. ServiceConnectArgs(serviceName),
            .. LoadBalancerArgs(serviceName),
            .. await DeploymentConfigurationArgsAsync(serviceName, exists: true, ct),
            "--output", "json"
        ]);

        var (exit, output) = await RunAsync(args, ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to update ECS service '{serviceName}': {output.Trim()}");
        }

        var doc = JsonDocument.Parse(output);
        var arn = doc.RootElement.GetProperty("service").GetProperty("serviceArn").GetString()!;
        await TagServiceAsync(serviceName, arn, ct);
        return arn;
    }

    /// <summary>
    /// Puts the ownership tags on an existing service, so services created before Deployify
    /// tagged them become prunable from their next deploy on. A failure (for example no
    /// ecs:TagResource permission) is only a warning: the deploy itself worked.
    /// </summary>
    private async Task TagServiceAsync(string serviceName, string serviceArn, CancellationToken ct)
    {
        var (exit, output) = await RunAsync(BuildArgs(["ecs", "tag-resource", "--resource-arn", serviceArn, "--tags", .. OwnershipTagArgs()]), ct);
        if (exit != 0)
        {
            logger.LogWarning("Could not tag ECS service {Service} as Deployify's ({Output}); destroy and prune will leave it alone.",
                serviceName, output.Trim());
        }
    }

    /// <summary>
    /// Puts the hash of the task definition file a service was deployed from on it, for diff. A failure is only a
    /// warning: the deploy itself worked, and diff then shows the service as changed.
    /// </summary>
    public async Task TagSpecAsync(string serviceName, string serviceArn, string specHash, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "ecs", "tag-resource", "--resource-arn", serviceArn, "--tags", $"key={EcsOwnership.SpecTag},value={specHash}"), ct);
        if (exit != 0)
        {
            logger.LogWarning("Could not tag ECS service {Service} with what was deployed ({Output}); diff will show it as changed.",
                serviceName, output.Trim());
        }
    }

    /// <summary>Takes the <c>deployify-spec</c> tag off a service, e.g. after it was rolled back. A failure is only a warning.</summary>
    public async Task UntagSpecAsync(string serviceName, CancellationToken ct = default)
    {
        try
        {
            if ((await DescribeServicesAsync([serviceName], ct)).TryGetValue(serviceName, out var svc))
            {
                var (exit, output) = await RunAsync(BuildArgs(
                    "ecs", "untag-resource", "--resource-arn", svc.Arn, "--tag-keys", EcsOwnership.SpecTag), ct);
                if (exit != 0)
                {
                    throw new InvalidOperationException(output.Trim());
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Could not take the {Tag} tag off ECS service {Service} ({Message}); diff may show it as unchanged.",
                EcsOwnership.SpecTag, serviceName, ex.Message);
        }
    }

    /// <summary>
    /// The task definition and tags of each of <paramref name="serviceNames"/> that exists and isn't deleted. Throws when
    /// ECS can't be asked.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, EcsDescribedService>> DescribeServicesAsync(
        IEnumerable<string> serviceNames, CancellationToken ct = default)
    {
        var result = new Dictionary<string, EcsDescribedService>(StringComparer.Ordinal);
        foreach (var batch in serviceNames.Distinct().Chunk(10))
        {
            var (exit, output) = await RunAsync(BuildArgs(
                ["ecs", "describe-services", "--cluster", config.ClusterName, "--services", .. batch, "--include", "TAGS", "--output", "json"]), ct);
            if (exit != 0)
            {
                throw new InvalidOperationException($"Failed to describe ECS services in {config.ClusterName}: {output.Trim()}");
            }

            foreach (var svc in EcsDescribedService.Parse(output))
            {
                result[svc.Name] = svc;
            }
        }

        return result;
    }

    /// <summary><c>key=…,value=…</c> items for <c>--tags</c>: the ownership marker and the environment.</summary>
    private string[] OwnershipTagArgs()
        => config.DeployifyEnvironment is { Length: > 0 } env
            ? [$"key={EcsOwnership.ManagedByTag},value={EcsOwnership.ManagedByValue}", $"key={EcsOwnership.EnvironmentTag},value={env}"]
            : [$"key={EcsOwnership.ManagedByTag},value={EcsOwnership.ManagedByValue}"];

    // ── Lifecycle (destroy / prune) ───────────────────────────────────────────

    /// <summary>
    /// Services in the cluster that carry Deployify's ownership tag, with their environment tag.
    /// Throws when ECS can't be asked.
    /// </summary>
    public async Task<IReadOnlyList<EcsManagedService>> GetManagedServicesAsync(CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs("ecs", "list-services", "--cluster", config.ClusterName, "--output", "json"), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to list ECS services in {config.ClusterName}: {output.Trim()}");
        }

        var arns = JsonDocument.Parse(output).RootElement.GetProperty("serviceArns").EnumerateArray()
            .Select(e => e.GetString()!).ToList();
        var result = new List<EcsManagedService>();

        // describe-services takes at most 10 services per call.
        foreach (var batch in arns.Chunk(10))
        {
            var (dExit, dOutput) = await RunAsync(BuildArgs(
                ["ecs", "describe-services", "--cluster", config.ClusterName, "--services", .. batch, "--include", "TAGS", "--output", "json"]), ct);
            if (dExit != 0)
            {
                throw new InvalidOperationException($"Failed to describe ECS services in {config.ClusterName}: {dOutput.Trim()}");
            }

            result.AddRange(EcsOwnership.ParseManaged(dOutput));
        }

        return result;
    }

    /// <summary>
    /// Whether a service of this name is active, and Deployify's tags when it carries them. Throws when ECS can't be asked.
    /// </summary>
    public async Task<(bool Active, EcsManagedService? Managed)> DescribeOwnershipAsync(string serviceName, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "ecs", "describe-services", "--cluster", config.ClusterName, "--services", serviceName, "--include", "TAGS", "--output", "json"), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to describe ECS service '{serviceName}': {output.Trim()}");
        }

        var active = EcsServiceStatus.Parse(output) is { Status: "ACTIVE" };
        return (active, EcsOwnership.ParseManaged(output).FirstOrDefault(m => m.Name == serviceName));
    }

    /// <summary>Deletes the service (draining its tasks first: --force scales it down). An already deleted service is fine.</summary>
    public async Task DeleteServiceAsync(string serviceName, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "ecs", "delete-service", "--cluster", config.ClusterName, "--service", serviceName, "--force", "--output", "json"), ct);
        if (exit != 0 && !output.Contains("ServiceNotFoundException", StringComparison.Ordinal) &&
            !output.Contains("ServiceNotActiveException", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Failed to delete ECS service '{serviceName}': {output.Trim()}");
        }
    }

    /// <summary>Deregisters every active revision of one task definition family (see <see cref="EcsTaskDefinitionGenerator.Family"/>). Returns how many.</summary>
    public async Task<int> DeregisterTaskDefinitionsAsync(string family, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "ecs", "list-task-definitions", "--family-prefix", family, "--status", "ACTIVE", "--output", "json"), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to list task definitions of '{family}': {output.Trim()}");
        }

        // --family-prefix is a prefix: "api" also lists "api-gateway". Keep the exact family only.
        var arns = JsonDocument.Parse(output).RootElement.GetProperty("taskDefinitionArns").EnumerateArray()
            .Select(e => e.GetString()!)
            .Where(arn => arn.Split('/').Last().Split(':')[0] == family)
            .ToList();
        foreach (var arn in arns)
        {
            var (dExit, dOutput) = await RunAsync(BuildArgs("ecs", "deregister-task-definition", "--task-definition", arn, "--output", "json"), ct);
            if (dExit != 0)
            {
                throw new InvalidOperationException($"Failed to deregister task definition {arn}: {dOutput.Trim()}");
            }
        }

        return arns.Count;
    }

    /// <summary>Deletes every SSM parameter under <paramref name="path"/>. Returns how many.</summary>
    public async Task<int> DeleteParametersByPathAsync(string path, CancellationToken ct = default)
    {
        // Names only: no --with-decryption, no secret values in the output.
        var (exit, output) = await RunAsync(BuildArgs(
            "ssm", "get-parameters-by-path", "--path", path, "--recursive", "--query", "Parameters[].Name", "--output", "json"), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to list SSM parameters under {path}: {output.Trim()}");
        }

        var names = string.IsNullOrWhiteSpace(output) || output.Trim() == "null"
            ? []
            : JsonSerializer.Deserialize<List<string>>(output) ?? [];
        await DeleteParametersAsync(names, ct);
        return names.Count;
    }

    /// <summary>The existing target group of each service being deployed that has one (see <see cref="EcsLoadBalancing"/>).</summary>
    public Dictionary<string, EcsLoadBalancer> ServiceLoadBalancers { get; } = [];

    /// <summary><c>--load-balancers</c> for a service with a target group; nothing for the rest, which keep what they have.</summary>
    private string[] LoadBalancerArgs(string serviceName)
        => ServiceLoadBalancers.TryGetValue(serviceName, out var lb) ? ["--load-balancers", lb.Shorthand] : [];

    /// <inheritdoc />
    public async Task DeleteParametersAsync(IReadOnlyList<string> names, CancellationToken ct = default)
    {
        // delete-parameters takes at most 10 names per call.
        foreach (var batch in names.Chunk(10))
        {
            var (exit, output) = await RunAsync(BuildArgs(["ssm", "delete-parameters", "--names", .. batch, "--output", "json"]), ct);
            if (exit != 0)
            {
                throw new InvalidOperationException($"Failed to delete SSM parameters {string.Join(", ", batch)}: {output.Trim()}");
            }
        }
    }

    /// <summary>
    /// The <c>valueFrom</c> of every secret in a task definition's containers (<c>ecs describe-task-definition</c>). Throws
    /// when ECS can't be asked.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetTaskDefinitionSecretSourcesAsync(string taskDefinitionArn, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "ecs", "describe-task-definition", "--task-definition", taskDefinitionArn, "--output", "json"), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to describe task definition {taskDefinitionArn}: {output.Trim()}");
        }

        using var doc = JsonDocument.Parse(output);
        var containers = doc.RootElement.GetProperty("taskDefinition").TryGetProperty("containerDefinitions", out var c) &&
                         c.ValueKind == JsonValueKind.Array
            ? c.EnumerateArray()
            : default;
        return
        [
            .. containers
                .Where(x => x.TryGetProperty("secrets", out var s) && s.ValueKind == JsonValueKind.Array)
                .SelectMany(x => x.GetProperty("secrets").EnumerateArray())
                .Select(s => s.TryGetProperty("valueFrom", out var v) ? v.GetString() : null)
                .OfType<string>()
        ];
    }

    /// <summary>
    /// The TCP port mappings (name → port) of each service being deployed, used for Service Connect. A service that
    /// isn't listed (a restore) keeps the Service Connect configuration it has.
    /// </summary>
    public Dictionary<string, IReadOnlyList<(string Name, int Port)>> ServicePorts { get; } = [];

    /// <summary>
    /// The Service Connect argument when a namespace is configured. Each port is published under the name its
    /// placeholders resolve to, <c>{service}:{port}</c>: the first as discovery name <c>{service}</c>, the others as
    /// <c>{service}-{port name}</c>. A service without ports is a client only, so it can still reach the others by name.
    /// </summary>
    internal string[] ServiceConnectArgs(string serviceName)
    {
        if (config.ServiceConnectNamespace is null || !ServicePorts.TryGetValue(serviceName, out var ports))
        {
            return [];
        }

        var json = JsonSerializer.Serialize(new
        {
            enabled = true,
            @namespace = config.ServiceConnectNamespace,
            services = ports.Select((p, i) => new
            {
                portName = p.Name,
                discoveryName = i == 0 ? serviceName : DiscoveryName(serviceName, p.Name),
                clientAliases = new[] { new { port = p.Port, dnsName = serviceName } }
            }).ToArray()
        });
        return ["--service-connect-configuration", json];
    }

    /// <summary>
    /// <c>{service}-{port name}</c> in the characters Cloud Map allows, cut to its 64. ECS wants discovery names unique
    /// in the namespace.
    /// </summary>
    private static string DiscoveryName(string service, string portName)
    {
        var name = new string([.. $"{service}-{portName}".ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' ? c : '-')]);
        return name.Length > 64 ? name[..64] : name;
    }

    /// <summary>
    /// Waits until the service reaches a steady state (ECS gives up after about ten
    /// minutes). Throws when it doesn't, e.g. because tasks keep crashing.
    /// </summary>
    public async Task WaitForStableAsync(string serviceName, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "ecs", "wait", "services-stable", "--cluster", config.ClusterName, "--services", serviceName), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException(
                $"Service '{serviceName}' did not become stable. Check its task logs. {output.Trim()}");
        }
    }

    // ── Run-once tasks ────────────────────────────────────────────────────────

    /// <summary>
    /// Starts one standalone task of <paramref name="taskDefinitionArn"/> (<c>ecs run-task</c>) on
    /// the services' network, tagged as Deployify's. Returns the task ARN.
    /// </summary>
    public async Task<string> RunTaskAsync(string taskDefinitionArn, string startedBy, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
        [
            "ecs", "run-task",
            "--cluster", config.ClusterName,
            "--task-definition", taskDefinitionArn,
            "--count", "1",
            "--launch-type", config.LaunchType.ToString().ToUpperInvariant(),
            "--network-configuration", BuildNetworkConfig(),
            "--started-by", startedBy,
            "--tags", .. OwnershipTagArgs(),
            "--output", "json"
        ]), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"ecs run-task failed: {output.Trim()}");
        }

        using var doc = JsonDocument.Parse(output);
        if (doc.RootElement.TryGetProperty("tasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array &&
            tasks.GetArrayLength() > 0 && tasks[0].TryGetProperty("taskArn", out var arn) && arn.GetString() is { Length: > 0 } taskArn)
        {
            return taskArn;
        }

        var failures = doc.RootElement.TryGetProperty("failures", out var f) && f.ValueKind == JsonValueKind.Array
            ? string.Join("; ", f.EnumerateArray().Select(x => $"{Str(x, "reason")} {Str(x, "detail")}".Trim()))
            : "";
        throw new InvalidOperationException($"ECS didn't start the task{(failures.Length > 0 ? $": {failures}" : ".")}");
    }

    /// <summary>The task's state (<c>ecs describe-tasks</c>), or null when ECS no longer knows it.</summary>
    public async Task<EcsTaskStatus?> DescribeTaskAsync(string taskArn, string container, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "ecs", "describe-tasks", "--cluster", config.ClusterName, "--tasks", taskArn, "--output", "json"), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"ecs describe-tasks failed: {output.Trim()}");
        }

        return EcsTaskStatus.Parse(output, container);
    }

    /// <summary>Stops a task (<c>ecs stop-task</c>).</summary>
    public async Task StopTaskAsync(string taskArn, string reason, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "ecs", "stop-task", "--cluster", config.ClusterName, "--task", taskArn, "--reason", reason, "--output", "json"), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"ecs stop-task failed: {output.Trim()}");
        }
    }

    private static string? Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int s_warnedPublicIp;

    internal string BuildNetworkConfig()
    {
        var subnets = string.Join(",", config.SubnetIds);
        var sgs = string.Join(",", config.SecurityGroupIds);
        return $"awsvpcConfiguration={{subnets=[{subnets}],securityGroups=[{sgs}],assignPublicIp={(AssignsPublicIp() ? "ENABLED" : "DISABLED")}}}";
    }

    /// <summary>Whether tasks get a public IP: <c>assignPublicIp</c>, or (unset, on Fargate) yes, with a warning once per run.</summary>
    private bool AssignsPublicIp()
    {
        if (config.LaunchType == EcsLaunchType.Ec2)
        {
            return config.AssignPublicIp == true
                ? throw new InvalidOperationException(
                    "ecs.assignPublicIp can't be true with the Ec2 launch type: ECS only gives Fargate tasks a public IP. " +
                    "Set it to false, and reach the internet through a NAT gateway.")
                : false;
        }

        if (config.AssignPublicIp is { } assign)
        {
            return assign;
        }

        if (Interlocked.Exchange(ref s_warnedPublicIp, 1) == 0)
        {
            logger.LogWarning(
                "Every ECS task gets a public IP, because ecs.assignPublicIp isn't set. Set it to false for tasks in private " +
                "subnets, or to true to keep public IPs (public subnets without a NAT gateway) and drop this warning.");
        }

        return true;
    }

    internal IReadOnlyList<string> BuildArgs(params string[] command)
        => config.AwsProfile is not null
            ? ["--profile", config.AwsProfile, "--region", config.Region, .. command]
            : ["--region", config.Region, .. command];

    private async Task<(int ExitCode, string Output)> RunAsync(
        IReadOnlyList<string> args, CancellationToken ct, bool sensitive = false)
    {
        var result = await _runner.RunAsync(new ProcessSpec("aws", args) { Log = logger, Sensitive = sensitive }, ct);
        return (result.ExitCode, result.Output);
    }
}
