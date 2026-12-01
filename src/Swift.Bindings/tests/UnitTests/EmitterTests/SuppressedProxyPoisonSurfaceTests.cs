// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.IO;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Locks the compile-time-visible surface emitted in front of a suppressed-proxy read/return
/// (getter, indexer getter, method return, async producer). The policy: a member whose Swift
/// protocol proxy could not be generated must fail at COMPILE TIME when read — never a silent
/// runtime trap — via <c>[Obsolete(msg, error: true, DiagnosticId = "SB0006")]</c>. These tests
/// assert the marker shape and its constants directly, so a future refactor cannot quietly drop
/// <c>error: true</c> (which would demote the build error back to a suppressible warning) or
/// change the diagnostic id the wiki/troubleshooting docs point consumers to.
/// </summary>
public class SuppressedProxyPoisonSurfaceTests
{
    private static string EmitPoison()
    {
        var output = new StringWriter();
        var csWriter = new CSharpWriter(output);
        WrapperEmitter.EmitSuppressedProxyReadPoison(csWriter);
        return output.ToString();
    }

    [Fact]
    public void EmitSuppressedProxyReadPoison_EmitsTargetedAndEscapedObsoleteError()
    {
        var poison = EmitPoison();

        Assert.Contains("[Obsolete(", poison);
        // error: true is the load-bearing positional arg — it turns a consumer read into a
        // BUILD error, not a suppressible warning. Assert it is present as its own argument
        // (", true," — not ", true)]" which the ConsumerSafetyAttribute path deliberately avoids).
        Assert.Contains(", true, DiagnosticId =", poison);

        Assert.Contains("DiagnosticId = \"SB0006\"", poison);
        Assert.Equal("SB0006", WrapperEmitter.ProxySuppressedDiagnosticId);

        Assert.Contains("UrlFormat = \"https://github.com/justinwojo/swift-dotnet-bindings/wiki/Troubleshooting\"", poison);

        Assert.Contains("setter", WrapperEmitter.ProxySuppressedObsoleteMessage);
        Assert.Contains(WrapperEmitter.ProxySuppressedObsoleteMessage.Substring(0, 20), poison);

        Assert.DoesNotContain("\n\"", poison.TrimEnd());
        Assert.EndsWith(")]", poison.TrimEnd());
    }

    private static string EmitConsumeDegrade()
    {
        var output = new StringWriter();
        var csWriter = new CSharpWriter(output);
        WrapperEmitter.EmitConsumeDegradedWarning(csWriter);
        return output.ToString();
    }

    [Fact]
    public void EmitConsumeDegradedWarning_EmitsTargetedAndEscapedObsoleteWarning()
    {
        var warning = EmitConsumeDegrade();

        Assert.Contains("[Obsolete(", warning);
        // error: FALSE is load-bearing here — the CONSUME arm still round-trips a Swift-vended
        // conformer, so the member remains callable. A warning steers the consumer; an error would
        // wrongly forbid a legitimate use. Distinct from SB0006's ", true,".
        Assert.Contains(", false, DiagnosticId =", warning);
        Assert.DoesNotContain(", true, DiagnosticId =", warning);

        Assert.Contains("DiagnosticId = \"SB0008\"", warning);
        Assert.Equal("SB0008", WrapperEmitter.ProxyConsumeDegradedDiagnosticId);
        // SB0008 must not collide with the produce-throw id — the two arms are distinct diagnostics.
        Assert.NotEqual(WrapperEmitter.ProxySuppressedDiagnosticId, WrapperEmitter.ProxyConsumeDegradedDiagnosticId);

        Assert.Contains("UrlFormat = \"https://github.com/justinwojo/swift-dotnet-bindings/wiki/Troubleshooting\"", warning);

        Assert.Contains("C#-authored conformer", WrapperEmitter.ProxyConsumeDegradedObsoleteMessage);
        Assert.Contains(WrapperEmitter.ProxyConsumeDegradedObsoleteMessage.Substring(0, 20), warning);

        Assert.DoesNotContain("\n\"", warning.TrimEnd());
        Assert.EndsWith(")]", warning.TrimEnd());
    }

}
