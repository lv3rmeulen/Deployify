using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Deployify.Target.Nomad;

/// <summary>
/// Keeps shell syntax in a container's entrypoint and args for the shell. Nomad reads every string of
/// a task's driver config as an HCL template before the container starts, so <c>${PORT:-8080}</c>, or
/// <c>%{http_code}</c> in a curl format, isn't passed on but fails the task.
/// </summary>
/// <remarks>
/// Written as <c>$${</c> and <c>%%{</c>, they reach the container as they were. What Nomad can fill in is
/// left to it: a variable the task sets (<c>${NAME}</c>), its own (<c>${NOMAD_ALLOC_ID}</c>,
/// <c>${node.datacenter}</c>), and anything already escaped.
/// </remarks>
public static partial class NomadInterpolation
{
    /// <summary>
    /// <paramref name="text"/> as the driver config has to spell it for a task with the environment
    /// variables <paramref name="variables"/>. A raw_exec task also has the node's variables
    /// (<paramref name="hostVariables"/>), which nobody knows here, so there every <c>${NAME}</c> is left to Nomad.
    /// </summary>
    public static string Escape(string text, IReadOnlySet<string> variables, bool hostVariables = false)
        => SequenceRegex().Replace(text, m => m.Value == "%{" ? "%%{"
            : m.Groups["name"].Success && (hostVariables || variables.Contains(m.Groups["name"].Value) ||
                                           m.Groups["name"].Value.StartsWith("NOMAD_", StringComparison.Ordinal))
            || m.Groups["reference"].Success
                ? m.Value
                : "$" + m.Value);

    // An unescaped "${", with the variable's name when that is all it holds, or the start of a reference
    // to Nomad's node, attr, meta or env; or an unescaped "%{".
    [GeneratedRegex(@"(?<!\$)\$\{(?:\s*(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\}|\s*(?<reference>(?:node|attr|meta)\.|env\[""))?|(?<!%)%\{")]
    private static partial Regex SequenceRegex();
}
