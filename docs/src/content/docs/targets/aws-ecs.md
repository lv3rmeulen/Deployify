---
title: "AWS ECS (Fargate)"
description: "Deploying an Aspire app to AWS ECS (Fargate) with Deployify."
---

Target ID: `AwsEcs`

Generates ECS task definition JSON files and registers/updates services via the AWS CLI.

```json
"targetConfig": {
  "ecs": {
    "region": "us-east-1",
    "clusterName": "my-cluster",
    "launchType": "Fargate",
    "subnetIds": ["subnet-abc123"],
    "securityGroupIds": ["sg-abc123"],
    "executionRoleArn": "arn:aws:iam::123456789:role/ecsTaskExecutionRole",
    "taskRoleArn": "arn:aws:iam::123456789:role/ecsTaskRole",
    "logGroupName": "/ecs/myapp",
    "defaultCpu": 256,
    "defaultMemory": 512,
    "awsProfile": "default",
    "serviceConnectNamespace": "myapp.local",
    "waitForStable": true
  }
}
```

- `serviceConnectNamespace` enables ECS Service Connect so services reach each other by name.
  Without it, inter-service URLs can't be resolved on ECS.
- `waitForStable` (default `true`) makes `apply` wait until each service reaches a steady
  state, so a task that crash-loops is reported as a failure instead of a success.
- `generateHealthChecks` (default `false`) writes a container health check for each service with a
  [health probe](/Deployify/guides/health-probes/) in the AppHost. ECS runs it inside the container, so the image needs a
  shell, and replaces a task whose check fails.
- Secret env vars are SSM Parameter Store SecureStrings under `secretsPrefix` by default. With
  `"secrets": { "backend": "SecretsManager" }` they go to one Secrets Manager secret per service
  instead; `secretsKmsKeyId` picks the KMS key. See
  [secret backends](/Deployify/guides/parameters-and-secrets/#secret-backends-keeping-values-out-of-output-and-state).
- Each task definition revision reads the secrets it was registered with, also when ECS starts its tasks later (the
  circuit breaker going back to it, a task replaced after a host failure). ECS can't pin an SSM parameter to a version,
  so each new set of values gets a path of its own, `{secretsPrefix}/{service}/r{n}/{VAR}`, and is never overwritten;
  unchanged values reuse their revision. The newest five revisions are kept, plus any a running deployment reads.
  Parameters under `{secretsPrefix}/{service}/{VAR}`, from earlier versions, are left as they are. Besides
  `ssm:PutParameter`, whoever deploys needs `ssm:GetParametersByPath`, `ssm:DeleteParameters` and
  `ecs:DescribeTaskDefinition`. With Secrets Manager each revision is pinned to its secret's version instead.
- In CI, leave `awsProfile` empty and sign in with OIDC. See [signing in from CI](/Deployify/guides/ci-cloud-sign-in/).
- The CloudWatch log group is created automatically (`awslogs-create-group`); the execution
  role needs `logs:CreateLogGroup`.

Init flags: `--ecs-region`, `--ecs-cluster`, `--ecs-profile`, `--ecs-subnets`, `--ecs-security-groups`, `--ecs-execution-role`

Requires the [AWS CLI](https://aws.amazon.com/cli/) on `PATH`.

Canary, linear and blue-green deployments are ECS's own (`deploymentConfiguration.strategy`); canary and linear need Service Connect. See [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).
