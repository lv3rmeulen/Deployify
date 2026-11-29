using System.Collections.Generic;
using System.CommandLine;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Target.Kubernetes;
using Deployify.Target.OpenShift;
using Spectre.Console;
using static Deployify.Commands.Init.TargetInitFlows;

namespace Deployify.Commands.Init;

/// <summary>OpenShift: the Kubernetes target's manifests with Routes, logged in by kubeconfig or by token.</summary>
internal sealed class OpenShiftInitFlow(KubernetesInitOptions kubernetes) : ITargetInitFlow
{
    private readonly Option<string?> _server = new("--openshift-server")
    {
        Description = "OpenShift API server URL, to log in with a token. Default: the kubeconfig 'oc login' wrote."
    };

    private readonly Option<string?> _token = new("--openshift-token")
    {
        Description = $"OpenShift token for --openshift-server, as env:NAME. Default: {OpenShiftDeploymentTarget.TokenVariable} at run time."
    };

    private readonly Option<string?> _routeDomain = new("--openshift-route-domain")
    {
        Description = "Base domain for Route hosts. Default: hosts assigned by OpenShift."
    };

    public IReadOnlyList<DeploymentTargetType> Targets { get; } = [DeploymentTargetType.OpenShift];

    public IEnumerable<Option> Options => [_server, _token, _routeDomain, kubernetes.Context, kubernetes.NamespacePrefix];

    public IEnumerable<SecretFlag> SecretFlags => [new(_token, OpenShiftDeploymentTarget.TokenVariable, ReadWhenOmitted: true)];

    // Routes replace the Ingress, so the ingress domain flag doesn't apply.
    public Dictionary<string, object?> FromOptions(DeploymentTargetType target, ParseResult parseResult, InitContext context)
        => Config(
            KubernetesInitOptions.Build(parseResult.GetValue(kubernetes.Context), parseResult.GetValue(kubernetes.NamespacePrefix)!, null),
            parseResult.GetValue(_server), parseResult.GetValue(_token), parseResult.GetValue(_routeDomain));

    public async Task<Dictionary<string, object?>> PromptAsync(DeploymentTargetType target, InitContext context, CancellationToken ct)
    {
        AnsiConsole.MarkupLine("[dim]OpenShift settings:[/]");
        var server = await ConsolePrompts.AskAsync(
            "API server URL [dim](blank = the kubeconfig from 'oc login')[/]:", string.Empty, ct);
        string? token = null;
        string? kubeContext = null;
        if (string.IsNullOrWhiteSpace(server))
        {
            kubeContext = await KubernetesInitOptions.PromptContextAsync(ct);
        }
        else
        {
            token = await SecretPrompts.AskSourceAsync("OpenShift token", OpenShiftDeploymentTarget.TokenVariable, context.Directory, ct);
        }

        var prefix = await ConsolePrompts.AskAsync("Namespace prefix:", context.EnvironmentName, ct);
        var domain = await ConsolePrompts.AskAsync(
            "Route base domain [dim](blank = hosts assigned by OpenShift)[/]:", string.Empty, ct);
        return Config(KubernetesInitOptions.Build(kubeContext, prefix, null), server, token, domain);
    }

    private static Dictionary<string, object?> Config(
        KubernetesTargetConfig kubernetesConfig, string? server, string? token, string? routeDomain)
        => new()
        {
            ["kubernetes"] = kubernetesConfig,
            ["openshift"] = new OpenShiftTargetConfig
            {
                Server = OrNull(server),
                Token = OrNull(token),
                Routes = new KubernetesRouteConfig { BaseDomain = OrNull(routeDomain) }
            }
        };
}
