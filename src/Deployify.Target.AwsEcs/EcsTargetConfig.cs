using System.Collections.Generic;

namespace Deployify.Target.AwsEcs;

/// <summary>
/// AWS ECS-specific settings stored under targetConfig["ecs"] in deployify-state.json.
/// </summary>
public sealed class EcsTargetConfig
{
    /// <summary>AWS region, e.g. "us-east-1".</summary>
    public string Region { get; set; } = "us-east-1";

    /// <summary>ECS cluster name. Apply creates it (tagged as Deployify's) if it doesn't exist.</summary>
    public string ClusterName { get; set; } = "deployify";

    /// <summary>
    /// Whether to use AWS Fargate (serverless) or EC2 launch type.
    /// Fargate is the default — no cluster instances to manage.
    /// </summary>
    public EcsLaunchType LaunchType { get; set; } = EcsLaunchType.Fargate;

    /// <summary>
    /// VPC subnets for Fargate tasks. Required when LaunchType = Fargate.
    /// At least one subnet ID must be provided for apply to succeed.
    /// </summary>
    public List<string> SubnetIds { get; set; } = [];

    /// <summary>Security group IDs to attach to tasks.</summary>
    public List<string> SecurityGroupIds { get; set; } = [];

    /// <summary>
    /// Whether tasks get a public IP. Only needed in public subnets without a NAT gateway, where a task can't pull
    /// its image otherwise. ECS only gives Fargate tasks one, so it can't be true with the Ec2 launch type.
    /// Null keeps what earlier versions did: a public IP for every Fargate task, with a warning. <c>deployify init</c>
    /// writes <c>false</c> unless asked.
    /// </summary>
    public bool? AssignPublicIp { get; set; }

    /// <summary>
    /// IAM role ARN for task execution (pulling images, writing logs).
    /// If null, apply uses the account's role named ecsTaskExecutionRole, and stops when there is none.
    /// </summary>
    public string? ExecutionRoleArn { get; set; }

    /// <summary>IAM role ARN for the task itself (application permissions).</summary>
    public string? TaskRoleArn { get; set; }

    /// <summary>
    /// CloudWatch log group name. Defaults to /deployify/{ClusterName}.
    /// Created automatically if it does not exist.
    /// </summary>
    public string? LogGroupName { get; set; }

    /// <summary>
    /// Prefix of the task definition families: a service's family is <c>{prefix}-{service}</c>. Families belong to
    /// the whole AWS account and region, so environments must not share a prefix. Null = <c>{ClusterName}-{environment}</c>.
    /// </summary>
    public string? TaskDefinitionFamilyPrefix { get; set; }

    /// <summary>Default CPU units for tasks (256 = 0.25 vCPU).</summary>
    public int DefaultCpu { get; set; } = 256;

    /// <summary>Default memory in MiB for tasks.</summary>
    public int DefaultMemory { get; set; } = 512;

    /// <summary>
    /// Number of tasks a new service starts with. An existing service keeps its count (from autoscaling or set by hand);
    /// a service's own <c>count</c>, or the AppHost's <c>WithReplicas</c>, is set on every deploy instead.
    /// </summary>
    public int DefaultDesiredCount { get; set; } = 1;

    /// <summary>
    /// Not supported yet: Deployify doesn't create load balancers. Setting it logs a warning; create the load balancer,
    /// its listeners and target groups yourself and name them in <see cref="TargetGroups"/>.
    /// </summary>
    public bool CreateLoadBalancer { get; set; } = false;

    /// <summary>
    /// ARN of an existing target group (of target type <c>ip</c>) for the app's one service with an external HTTP
    /// endpoint. With more than one such service, use <see cref="TargetGroups"/>.
    /// </summary>
    public string? TargetGroupArn { get; set; }

    /// <summary>
    /// An existing target group (of target type <c>ip</c>) per service: service name → target group ARN. ECS registers
    /// the service's tasks in it on the port of its external HTTP endpoint (or its first HTTP endpoint). A target group
    /// serves one service.
    /// </summary>
    public Dictionary<string, string>? TargetGroups { get; set; }

    /// <summary>AWS profile name from ~/.aws/credentials. Null = default credential chain.</summary>
    public string? AwsProfile { get; set; }

    /// <summary>
    /// Cloud Map namespace for ECS Service Connect. When set, each service registers its
    /// HTTP port under its own name so other services reach it at http://name:port, which
    /// is how Aspire placeholders are resolved for ECS. Without it, services can't
    /// address each other by name.
    /// </summary>
    public string? ServiceConnectNamespace { get; set; }

    /// <summary>
    /// Wait for each service to reach a steady state after deploying, so apply fails
    /// when tasks crash-loop instead of reporting success. Defaults to true.
    /// </summary>
    public bool WaitForStable { get; set; } = true;

    /// <summary>
    /// Turns on the ECS deployment circuit breaker with rollback for every service, so ECS
    /// itself goes back to the last working task definition when a deployment's tasks keep
    /// failing. Deployify's health-gated rollout notices that and doesn't roll back twice.
    /// Defaults to true.
    /// </summary>
    public bool DeploymentCircuitBreaker { get; set; } = true;

    /// <summary>
    /// Write a container health check for each service the AppHost gives a health probe (<c>WithHttpProbe</c>). Off by
    /// default: ECS runs the check inside the container, where it needs a shell, and replaces a task whose check
    /// fails. A container without a shell, such as a chiseled .NET image, would be replaced over and over.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool GenerateHealthChecks { get; set; }

    /// <summary>Base port for services whose Aspire bindings carry no port.</summary>
    public int BasePort { get; set; } = 8080;

    /// <summary>
    /// SSM Parameter Store path under which secret env vars are stored as SecureString
    /// parameters (<c>{prefix}/{service}/{VAR}</c>). The task definition only references them,
    /// so no secret is written to the task definition file. Defaults to
    /// <c>/deployify/{ClusterName}</c>. The execution role needs <c>ssm:GetParameters</c> on
    /// this path (and <c>kms:Decrypt</c> if the parameters use a customer-managed key).
    /// With the <c>SecretsManager</c> backend it is the name prefix of the secrets instead
    /// (<c>{prefix}/{service}</c>, without the leading slash): the execution role needs
    /// <c>secretsmanager:GetSecretValue</c> on them.
    /// </summary>
    public string? SecretsPrefix { get; set; }

    /// <summary>
    /// SecretsManager backend: KMS key (ID, ARN or alias) that new secrets are encrypted with.
    /// Null = the account's <c>aws/secretsmanager</c> key. With a customer-managed key the
    /// execution role also needs <c>kms:Decrypt</c> on it.
    /// </summary>
    public string? SecretsKmsKeyId { get; set; }

    /// <summary>
    /// The Deployify environment this config belongs to. Not part of the config file: filled in
    /// from the environment's name, and written to every service as the deployify-env tag.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DeployifyEnvironment { get; set; }
}

public enum EcsLaunchType
{
    Fargate,
    Ec2
}
