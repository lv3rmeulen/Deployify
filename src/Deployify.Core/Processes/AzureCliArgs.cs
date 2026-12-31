using System.Collections.Generic;

namespace Deployify.Core.Processes;

/// <summary>Argument helpers for the Azure CLI (<c>az</c>).</summary>
public static class AzureCliArgs
{
    /// <summary>
    /// <paramref name="command"/> with <c>--subscription</c> appended when a subscription is set.
    /// The option must follow the command: az reads whatever comes first as the command name, so
    /// <c>az --subscription X group list</c> fails with "'X' is misspelled or not recognized".
    /// </summary>
    public static IReadOnlyList<string> WithSubscription(IReadOnlyList<string> command, string? subscriptionId)
        => string.IsNullOrWhiteSpace(subscriptionId) ? command : [.. command, "--subscription", subscriptionId];
}
