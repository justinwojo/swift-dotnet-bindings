// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Covers the availability DELTA — the floors an inner declaration needs that its enclosing
/// scope does not already guarantee.
///
/// <para>Two emitters read it, and the tests below pin them to the same answer on purpose. A
/// reverse-dispatch witness takes the delta as a declaration-level <c>@available</c>: without it,
/// a requirement introduced later than its protocol names types introduced alongside it at the
/// protocol's older floor, which swiftc rejects outright — and because the conformance extension
/// carries no <c>@_cdecl</c> symbol, that error tiles to module scope and costs the whole binding
/// rather than the one member. A sibling fan-out branch takes the same delta as a runtime
/// <c>#available</c> guard. Both must also go QUIET in the same cases: a redundant guard makes
/// swiftc warn the check is always true and dead-codes the else branch it exists to reach, and a
/// redundant annotation restates a floor the scope already has.</para>
/// </summary>
public class AvailabilityDeltaEmissionTests
{
    private static AvailabilityAnnotation Ann(string platform, string? introduced) =>
        new(platform, introduced, null, null, false, false, null, null);

    private static string Emit(
        IReadOnlyList<AvailabilityAnnotation>? member,
        IReadOnlyList<AvailabilityAnnotation>? enclosing)
    {
        var stringWriter = new StringWriter();
        var writer = new SwiftWriter(stringWriter);
        WrapperEmitterHelpers.EmitSwiftAvailabilityDelta(writer, member, enclosing);
        writer.Flush();
        return stringWriter.ToString();
    }

    // --- The witness case: a requirement newer than the protocol that owns it ---

    [Fact]
    public void EmitSwiftAvailabilityDelta_MemberNewerThanExtension_EmitsMemberFloor()
    {
        var member = new List<AvailabilityAnnotation> { Ann("iOS", "16.0"), Ann("iOS", "17.0") };
        var enclosing = new List<AvailabilityAnnotation> { Ann("iOS", "16.0") };

        Assert.Equal("@available(iOS 17.0, *)" + Environment.NewLine, Emit(member, enclosing));
    }

    [Theory]
    [InlineData(null, "16.0", null)]
    [InlineData("14.0", "16.0", null)]
    [InlineData("10.0", "9.0", "10.0")] // Numeric order differs from text order.
    [InlineData("17.0", null, "17.0")]
    public void EmitSwiftAvailabilityDelta_EmitsOnlyTheAdditionalIOSFloor(
        string? memberVersion, string? enclosingVersion, string? expectedVersion)
    {
        var member = memberVersion is null ? null : new[] { Ann("iOS", memberVersion) };
        var enclosing = enclosingVersion is null ? null : new[] { Ann("iOS", enclosingVersion) };
        var expected = expectedVersion is null
            ? string.Empty
            : $"@available(iOS {expectedVersion}, *)" + Environment.NewLine;

        Assert.Equal(expected, Emit(member, enclosing));
    }

    [Fact]
    public void EmitSwiftAvailabilityDelta_PlatformAbsentFromExtension_IsEmitted()
    {
        // The protocol names iOS only; the requirement also names visionOS. The extension
        // guarantees nothing on visionOS, so the member has to carry that floor itself.
        var member = new List<AvailabilityAnnotation> { Ann("iOS", "16.0"), Ann("visionOS", "1.0") };
        var enclosing = new List<AvailabilityAnnotation> { Ann("iOS", "16.0") };

        Assert.Equal("@available(visionOS 1.0, *)" + Environment.NewLine, Emit(member, enclosing));
    }

    // --- The two readers agree ---

    [Fact]
    public void BranchGuardAndDeclarationDelta_AgreeOnWhichFloorsAreNeeded()
    {
        var inner = new List<AvailabilityAnnotation> { Ann("iOS", "17.0"), Ann("macOS", "13.0") };
        var enclosing = new List<AvailabilityAnnotation> { Ann("iOS", "16.0"), Ann("macOS", "13.0") };

        var guard = WrapperEmitterHelpers.BuildBranchAvailabilityGuard(inner, enclosing);
        var declaration = Emit(inner, enclosing);

        Assert.Equal("#available(iOS 17.0, *)", guard);
        Assert.Equal("@available(iOS 17.0, *)" + Environment.NewLine, declaration);
    }

    [Fact]
    public void BranchGuardAndDeclarationDelta_BothGoQuiet_WhenEnclosingScopeAlreadyCovers()
    {
        var inner = new List<AvailabilityAnnotation> { Ann("iOS", "16.0") };
        var enclosing = new List<AvailabilityAnnotation> { Ann("iOS", "16.0") };

        Assert.Equal(string.Empty, WrapperEmitterHelpers.BuildBranchAvailabilityGuard(inner, enclosing));
        Assert.Equal(string.Empty, Emit(inner, enclosing));
    }

    // --- Runtime-support floors: the binding's need, not the library's declaration ---

    private static AvailabilityAnnotation RuntimeFloor(string platform, string introduced) =>
        Ann(platform, introduced) with { IsRuntimeSupportFloor = true };

    private static string EmitGuard(IReadOnlyList<AvailabilityAnnotation>? member)
    {
        var stringWriter = new StringWriter();
        var writer = new SwiftWriter(stringWriter);
        WrapperEmitterHelpers.EmitRuntimeSupportFloorGuard(writer, member, "Client.fetch");
        writer.Flush();
        return stringWriter.ToString();
    }

    [Fact]
    public void WitnessDeclaration_OmitsRuntimeSupportFloor_ButKeepsDeclaredFloor()
    {
        var member = new List<AvailabilityAnnotation> { Ann("iOS", "15.4"), RuntimeFloor("iOS", "16.0") };

        Assert.Equal("@available(iOS 15.4, *)" + Environment.NewLine,
            Emit(WrapperEmitterHelpers.DeclaredAvailability(member), null));
    }

    [Fact]
    public void WitnessBody_GuardsAndTraps_BelowRuntimeSupportFloor()
    {
        var member = new List<AvailabilityAnnotation> { RuntimeFloor("iOS", "16.0"), RuntimeFloor("macOS", "13.0") };

        var guard = EmitGuard(member);

        Assert.StartsWith("guard #available(", guard);
        Assert.Contains("iOS 16.0", guard);
        Assert.Contains("macOS 13.0", guard);
        // Module-qualified: the guard sits in an EveryProtocol witness body, where a conformed
        // protocol's extension can declare a static `fatalError` that shadows the free function.
        Assert.Contains("Swift.fatalError(", guard);
    }

    [Fact]
    public void WitnessBody_BlamesTheOs_ForAnInferredOsFloor()
    {
        var inferred = EmitGuard(new List<AvailabilityAnnotation> { RuntimeFloor("iOS", "27.2") with { IsInferredOsFloor = true } });
        var runtimeSupport = EmitGuard(new List<AvailabilityAnnotation> { RuntimeFloor("iOS", "27.2") });

        // Both trap below the same floor; only the cause they name differs.
        Assert.StartsWith("guard #available(", inferred);
        Assert.Contains("iOS 27.2", inferred);
        Assert.NotEqual(runtimeSupport, inferred);
        Assert.Equal(runtimeSupport.Split("fatalError(")[0], inferred.Split("fatalError(")[0]);
    }

    [Fact]
    public void WitnessBody_HasNoGuard_WhenEveryFloorIsDeclared()
    {
        Assert.Equal(string.Empty, EmitGuard(new List<AvailabilityAnnotation> { Ann("iOS", "17.0") }));
        Assert.Equal(string.Empty, EmitGuard(null));
    }

    [Fact]
    public void WitnessBody_HasNoGuard_WhenDeclaredFloorAlreadyExceedsRuntimeSupport()
    {
        var member = new List<AvailabilityAnnotation> { Ann("iOS", "17.0"), RuntimeFloor("iOS", "16.0") };

        Assert.Equal(string.Empty, EmitGuard(member));
    }
}
