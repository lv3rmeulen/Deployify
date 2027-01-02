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
    "assignPublicIp": false,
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

- `clusterName` is created by apply, tagged as Deployify's, when it doesn't exist. `destroy` leaves it.
- `executionRoleArn` is the role tasks start with: it pulls the image, writes the logs and reads the secrets. Without it,
  apply looks up the account's role named `ecsTaskExecutionRole` (the one the ECS console creates; this needs
  `iam:GetRole`), and stops when there is
  none. Give that role the `AmazonECSTaskExecutionRolePolicy` policy, plus access to the secrets (see below).
- `assignPublicIp` gives tasks a public IP. Leave it `false` for tasks in private subnets, which reach the internet
  (and pull their images) through a NAT gateway or VPC endpoints. Set it to `true` only in public subnets without a NAT
  gateway, where a task couldn't pull its image otherwise; the security group is then all that keeps the tasks off the
  internet. ECS only gives Fargate tasks a public IP, so `true` can't go with `"launchType": "Ec2"`. `deployify init`
  writes `false`; an environment without the setting gets public IPs on Fargate, with a warning, as in earlier versions.
- `serviceConnectNamespace` enables ECS Service Connect so services reach each other by name.
  Without it, inter-service URLs can't be resolved on ECS. Each TCP port of a service is published at
  `{service}:{port}`, where its placeholders point; the first port's discovery name is the service's, the others'
  `{service}-{endpoint}`. A service without ports joins as a client, so it can still call the others. UDP ports
  can't go through Service Connect.
  Without it, inter-service URLs can't be resolved on ECS.
- `targetGroups` puts services behind a load balancer you made: service name → ARN of a target group of target type
  `ip`. ECS registers the service's tasks in it on the port of its external HTTP endpoint (`WithExternalHttpEndpoints`),
  or of its first HTTP endpoint. A target group serves one service. `targetGroupArn` is a shorthand for an app with
  one external service. Deployify doesn't create load balancers (`createLoadBalancer` only warns), and a service with
  an external HTTP endpoint but no target group gets a warning: it's only reachable inside the VPC, or at its tasks'
  public IPs.

  ```json
  "targetGroups": {
    "web": "arn:aws:elasticloadbalancing:eu-west-1:123456789:targetgroup/web/0123456789abcdef"
  }
  ```
- `defaultDesiredCount` (default `1`) is the number of tasks a new service starts with. A deploy leaves an existing
  service's count alone, so Application Auto Scaling or a count set by hand stays; a service's own `count` (in
  `serviceOverrides`) or the AppHost's `WithReplicas` is set on every deploy instead.
- `taskDefinitionFamilyPrefix` names the task definition families: a service's family is `{prefix}-{service}`.
  Families belong to the whole AWS account and region, so the default prefix is the cluster and the Deployify
  environment (`{clusterName}-{environment}`), which keeps environments in one account apart. Environments must not
  share a prefix: `destroy` and `prune` deregister every revision of a removed service's family. Older versions named a
  family after the bare service name; a service moves to its new family on its next deploy, and the old shared
  family's revisions are left alone. Task definitions carry the same `deployify-managed-by` and `deployify-env`
  tags as their service.
- `waitForStable` (default `true`) makes `apply` wait until each service reaches a steady
  state, so a task that crash-loops is reported as a failure instead of a success. It also fails when the service
  settled on another revision than the new one, as it does when the circuit breaker rolled the deploy back.
- `generateHealthChecks` (default `false`) writes a container health check for each service with a
  [health probe](/Deployify/guides/health-probes/) in the AppHost. ECS runs it inside the container, so the image needs a
  shell, and replaces a task whose check fails.
- Secret env vars are SSM Parameter Store SecureStrings under `secretsPrefix` by default. With
  `"secrets": { "backend": "SecretsManager" }` they go to one Secrets Manager secret per service
  instead; `secretsKmsKeyId` picks the KMS key. See
  [secret backends](/Deployify/guides/parameters-and-secrets/#secret-backends-keeping-values-out-of-output-and-state).
- A service with a Dapr sidecar runs `daprio/daprd:{dapr.daprVersion}` in its task; pin the version, since `latest`
  lets tasks started at different times run different versions (it gets a warning). The `.yaml` files in
  `dapr.componentsPath`, a folder next to deployify-state.json, go into the task definition: a small BusyBox
  container writes them to a task volume at `/dapr-components`, and the sidecar starts once it has. They end up in
  the task definition as they are, so keep secrets out of them and use `secretKeyRef` instead.
- Deployify tags the services it makes with `deployify-managed-by` and `deployify-env`. `prune` and `destroy` only
  remove services with both tags, for their own environment; a service from before environments were tagged is left
  alone, with a warning, until its next deploy tags it. A run-once job only removes a service of its name that
  Deployify made for the same environment.
- `diff`, `plan` and drift checks compare the task definition file Deployify would deploy now with the one each service
  was deployed from, whose hash apply puts on the service as its `deployify-spec` tag (this needs `ecs:TagResource`, and
  `ecs:UntagResource` for rollbacks, which take it off). The file holds the image, environment variables, the names of
  secrets, ports, CPU, memory and roles; a secret whose value alone changed doesn't show. A service deployed by an
  earlier version shows as changed until its next deploy.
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

Init flags: `--ecs-region`, `--ecs-cluster`, `--ecs-profile`, `--ecs-subnets`, `--ecs-security-groups`, `--ecs-execution-role`, `--ecs-assign-public-ip`

Requires the [AWS CLI](https://aws.amazon.com/cli/) on `PATH`.

Canary, linear and blue-green deployments are ECS's own (`deploymentConfiguration.strategy`); canary and linear need Service Connect. See [canary and blue-green rollouts](/Deployify/guides/rollout-strategies/).
