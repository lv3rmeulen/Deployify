using System;
using System.Linq;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using Deployify.Core.Jobs;
using Deployify.Hosting;
using Deployify.Target.AzureContainerApps;
using Deployify.Target.Compose;
using Deployify.Target.Kubernetes;

namespace Aspire.Hosting;

public static class DeployifyBuilderExtensions
{
    /// <summary>
    /// Deploys this app with Deployify when you run <c>aspire deploy</c>. Adds one pipeline step
    /// (<c>{name}-deploy</c>, required by <c>deploy</c>) that reads the manifest Aspire publishes,
    /// then plans, publishes images, and applies to the environment in deployify-state.json,
    /// exactly as <c>deployify apply</c> would. Run <c>deployify init</c> first.
    /// </summary>
    /// <param name="builder">The AppHost builder.</param>
    /// <param name="name">Resource name; also names the step.</param>
    /// <param name="configure">Settings; configuration under <c>Deployify:</c> overrides them per run.</param>
    public static IResourceBuilder<DeployifyEnvironmentResource> AddDeployify(
        this IDistributedApplicationBuilder builder,
        string name = "deployify",
        Action<DeployifyDeployOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var options = new DeployifyDeployOptions();
        configure?.Invoke(options);
        var resource = new DeployifyEnvironmentResource(name, builder.AppHostDirectory, options);

        // Nothing to run locally: keep it off the dashboard.
        if (builder.ExecutionContext.IsRunMode)
        {
            return builder.CreateResourceBuilder(resource);
        }

        // Aspire only writes the manifest when it has an output path. Pin the folder it would
        // use anyway, so the manifest lands where this step looks for it.
        if (string.IsNullOrEmpty(builder.Configuration["Pipeline:OutputPath"]))
        {
            builder.Configuration["Pipeline:OutputPath"] = DeployifyDeployStep.DefaultOutputPath(builder.AppHostDirectory);
        }

        builder.Pipeline.AddPipelineConfiguration(context => DeployifyAzureSteps.DetachAsync(context, resource));

        // The resource's manifest entry carries the AppHost's waits, which Aspire's manifest leaves
        // out: Deployify reads them to run WaitForCompletion targets as run-once jobs. And it carries the settings
        // resources have for a target.
        return builder.AddResource(resource)
            .WithManifestPublishingCallback(async context =>
            {
                var files = await DeployifyContainerFiles.ReadAsync(context, [.. builder.Resources]);
                DeployifyWaits.Write(context, builder.Resources);
                DeployifyTargetSettings.Write(context, builder.Resources, files);
            })
            .WithPipelineStepFactory(_ => new PipelineStep
            {
                Name = resource.StepName,
                Description = "Deploys the app with Deployify: plan, publish images, apply.",
                Action = context => DeployifyDeployStep.RunAsync(context, resource),
                DependsOnSteps = [DeployifyDeployStep.PublishManifestStep],
                RequiredBySteps = [WellKnownPipelineSteps.Deploy],
                Resource = resource
            });
    }

    /// <summary>
    /// Settings for this service's Azure Container App when Deployify deploys it to Container Apps, from
    /// <c>aspire deploy</c> or its own CLI: CPU, memory, replicas, and any other property of the Container App, laid
    /// over what Deployify generates. Other targets ignore them. An environment can change them under
    /// <c>aca.services</c> in deployify-state.json. Needs <see cref="AddDeployify"/>, which writes them into the manifest.
    /// </summary>
    /// <example>
    /// <code>
    /// builder.AddDotnetProject("api", "../Api/Api.csproj")
    ///     .WithDeployifyContainerApp(app =>
    ///     {
    ///         app.Cpu = 1;          // and 2Gi of memory
    ///         app.MaxReplicas = 10;
    ///         app.Ingress["stickySessions"] = new JsonObject { ["affinity"] = "sticky" };
    ///     });
    /// </code>
    /// </example>
    /// <param name="builder">A project, container or executable.</param>
    /// <param name="configure">Runs when the manifest is written. Several calls add up, in order.</param>
    public static IResourceBuilder<T> WithDeployifyContainerApp<T>(this IResourceBuilder<T> builder, Action<AcaServiceSettings> configure)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        RequireDeployify(builder, nameof(WithDeployifyContainerApp));
        return builder.WithAnnotation(new DeployifyContainerAppAnnotation(configure), ResourceAnnotationMutationBehavior.Append);
    }

    /// <summary>
    /// Settings for this service when Deployify deploys it to Kubernetes (the Kubernetes, Helm, OpenShift, OVHcloud, Argo CD and
    /// Flux targets), from <c>aspire deploy</c> or its own CLI: CPU, memory, and any other property of the pod and the Deployment,
    /// laid over what Deployify generates. Other targets ignore them. An environment can change them under
    /// <c>kubernetes.services</c> in deployify-state.json. Needs <see cref="AddDeployify"/>, which writes them into the manifest.
    /// </summary>
    /// <example>
    /// <code>
    /// builder.AddDotnetProject("api", "../Api/Api.csproj")
    ///     .WithDeployifyKubernetes(k8s =>
    ///     {
    ///         k8s.MemoryLimit = "2Gi";
    ///         k8s.Pod["nodeSelector"] = new JsonObject { ["disk"] = "ssd" };
    ///     });
    /// </code>
    /// </example>
    /// <param name="builder">A project, container or executable.</param>
    /// <param name="configure">Runs when the manifest is written. Several calls add up, in order.</param>
    public static IResourceBuilder<T> WithDeployifyKubernetes<T>(this IResourceBuilder<T> builder, Action<KubernetesServiceSettings> configure)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        RequireDeployify(builder, nameof(WithDeployifyKubernetes));
        return builder.WithAnnotation(new DeployifyKubernetesAnnotation(configure), ResourceAnnotationMutationBehavior.Append);
    }

    /// <summary>
    /// Settings for this service when Deployify deploys it to Docker Compose, from <c>aspire deploy</c> or its own CLI: CPU, memory,
    /// labels, and any other field of a Compose service, laid over what Deployify generates. Other targets ignore them. An
    /// environment can change them under <c>compose.services</c> in deployify-state.json. Needs <see cref="AddDeployify"/>, which
    /// writes them into the manifest.
    /// </summary>
    /// <example>
    /// <code>
    /// builder.AddDotnetProject("web", "../Web/Web.csproj")
    ///     .WithDeployifyCompose(compose =>
    ///     {
    ///         compose.Memory = "512m";
    ///         compose.Labels["traefik.enable"] = "true";
    ///         compose.Service["cap_drop"] = new JsonArray("ALL");
    ///     });
    /// </code>
    /// </example>
    /// <param name="builder">A project, container or executable.</param>
    /// <param name="configure">Runs when the manifest is written. Several calls add up, in order.</param>
    public static IResourceBuilder<T> WithDeployifyCompose<T>(this IResourceBuilder<T> builder, Action<ComposeServiceSettings> configure)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        RequireDeployify(builder, nameof(WithDeployifyCompose));
        return builder.WithAnnotation(new DeployifyComposeAnnotation(configure), ResourceAnnotationMutationBehavior.Append);
    }

    /// <summary>
    /// Serves the service at a host from a parameter, so each environment has its own host. An environment without one sets the
    /// service's <c>hosts</c> to <c>[]</c> under <c>kubernetes.services</c>.
    /// </summary>
    /// <example>
    /// <code>
    /// var host = builder.AddParameter("host");
    /// builder.AddDotnetProject("web", "../Web/Web.csproj")
    ///     .WithExternalHttpEndpoints()
    ///     .WithDeployifyKubernetes(k8s => k8s.AddHost(host));
    /// </code>
    /// </example>
    /// <param name="settings">The settings in the callback of <c>WithDeployifyKubernetes</c>.</param>
    /// <param name="host">Holds the host, e.g. "www.example.com".</param>
    /// <param name="path">The path that leads to the service, with everything below it. The service gets it unchanged.</param>
    public static KubernetesServiceSettings AddHost(
        this KubernetesServiceSettings settings, IResourceBuilder<ParameterResource> host, string path = "/")
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(host);
        return settings.AddHost(host.Resource.ValueExpression, path);
    }

    /// <summary>
    /// Serves the Container App at a domain of your own, from a parameter, so each environment has its own domain. An
    /// environment without one sets the service's <c>customDomains</c> to <c>[]</c> under <c>aca.services</c>.
    /// </summary>
    /// <example>
    /// <code>
    /// var domain = builder.AddParameter("domain");
    /// builder.AddDotnetProject("web", "../Web/Web.csproj")
    ///     .WithExternalHttpEndpoints()
    ///     .WithDeployifyContainerApp(app => app.AddCustomDomain(domain));
    /// </code>
    /// </example>
    /// <param name="settings">The settings in the callback of <c>WithDeployifyContainerApp</c>.</param>
    /// <param name="domain">Holds the domain, e.g. "www.example.com".</param>
    /// <param name="certificate">
    /// Holds the name or resource ID of a certificate in the Container Apps environment. Left out: Azure's free one.
    /// </param>
    public static AcaServiceSettings AddCustomDomain(
        this AcaServiceSettings settings, IResourceBuilder<ParameterResource> domain, IResourceBuilder<ParameterResource>? certificate = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(domain);
        return settings.AddCustomDomain(domain.Resource.ValueExpression, certificate?.Resource.ValueExpression);
    }

    /// <summary>
    /// Deploys this resource as a scheduled job instead of a service: the platform starts it at the times of
    /// <paramref name="cron"/>, and it runs until it exits. Deployify can do this on Azure Container Apps; on a target
    /// that can't, a deploy stops before anything changes. An environment can set another schedule in its service
    /// overrides. Needs <see cref="AddDeployify"/>, which writes it into the manifest. Locally the resource runs as it
    /// always did, when the AppHost starts.
    /// </summary>
    /// <example>
    /// <code>
    /// builder.AddDotnetProject("cleanup", "../Cleanup/Cleanup.csproj")
    ///     .WithReference(db)
    ///     .WithDeployifySchedule("0 3 * * *"); // every night at 03:00 UTC
    /// </code>
    /// </example>
    /// <param name="builder">A project or container that does its work and exits.</param>
    /// <param name="cron">Five fields, in UTC: minute, hour, day of the month, month, day of the week.</param>
    public static IResourceBuilder<T> WithDeployifySchedule<T>(this IResourceBuilder<T> builder, string cron)
        where T : IResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(cron);
        if (CronSchedule.Problem(cron) is { } problem)
        {
            throw new ArgumentException($"'{cron}' isn't a cron expression: {problem}.", nameof(cron));
        }

        RequireDeployify(builder, nameof(WithDeployifySchedule));
        return builder.WithAnnotation(new DeployifyScheduleAnnotation(cron.Trim()), ResourceAnnotationMutationBehavior.Replace);
    }

    /// <summary>Without AddDeployify nothing would write the setting into the manifest, and it'd be ignored without a word.</summary>
    private static void RequireDeployify<T>(IResourceBuilder<T> builder, string method)
        where T : IResource
    {
        if (builder.ApplicationBuilder.ExecutionContext.IsPublishMode)
        {
            builder.ApplicationBuilder.Eventing.Subscribe<BeforeStartEvent>((e, _) =>
                e.Model.Resources.OfType<DeployifyEnvironmentResource>().Any()
                    ? System.Threading.Tasks.Task.CompletedTask
                    : throw new DistributedApplicationException(
                        $"'{builder.Resource.Name}' uses {method}, which needs builder.AddDeployify() in the AppHost."));
        }
    }
}
