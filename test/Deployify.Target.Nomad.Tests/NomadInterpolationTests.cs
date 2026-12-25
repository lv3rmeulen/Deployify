using System.Collections.Generic;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>What Nomad's template reader would do with each of these was checked with its HCL parser.</summary>
public sealed class NomadInterpolationTests
{
    private static readonly HashSet<string> Variables = ["PORT", "REDIS_PASSWORD"];

    [Theory]
    [InlineData("$PORT $(date) $$ a%b")] // not a template: Nomad passes it on
    [InlineData("${PORT} ${ REDIS_PASSWORD }")] // set by the task: Nomad fills it in
    [InlineData("${NOMAD_ALLOC_ID} ${node.datacenter} ${attr.kernel.name} ${meta.rack} ${env[\"a.b\"]}")]
    [InlineData("$${PORT:-1} %%{x}")] // already escaped
    public void WhatNomadHandles_IsLeftAlone(string text)
        => NomadInterpolation.Escape(text, Variables).ShouldBe(text);

    [Theory]
    [InlineData("${PORT:-8080}", "$${PORT:-8080}")]
    [InlineData("${#PORT}", "$${#PORT}")]
    [InlineData("${i}", "$${i}")]
    [InlineData("${1}${@}", "$${1}$${@}")]
    [InlineData("${", "$${")]
    [InlineData("${PORT}:${HOST}", "${PORT}:$${HOST}")]
    [InlineData("curl -w '%{http_code}'", "curl -w '%%{http_code}'")]
    public void WhatWouldFailTheTask_IsEscaped(string text, string expected)
        => NomadInterpolation.Escape(text, Variables).ShouldBe(expected);

    [Theory]
    [InlineData("${HOME}", "${HOME}")] // the node may set it
    [InlineData("${HOME:-/}", "$${HOME:-/}")]
    public void RawExec_LeavesTheNodesVariablesToNomad(string text, string expected)
        => NomadInterpolation.Escape(text, Variables, hostVariables: true).ShouldBe(expected);
}
