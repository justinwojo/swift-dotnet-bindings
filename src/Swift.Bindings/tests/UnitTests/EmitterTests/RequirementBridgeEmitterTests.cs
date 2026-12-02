#nullable enable
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.IO;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// The explicit interface implementations <see cref="RequirementBridgeEmitter"/> writes for a
/// requirement whose witness the conforming type names differently: each restates the interface
/// member and forwards to the type's public method, and a synchronous witness for an async
/// requirement completes the task with its result, its exception, or the requested cancellation.
/// </summary>
public class RequirementBridgeEmitterTests
{
    private const string Interface = "global::TestModule.IRendering";

    [Fact]
    public void SynchronousRequirement_ForwardsUnderTheInterfaceName()
    {
        var text = Write(new RequirementBridge(Interface, "Reading", "nint",
            IsAsync: false, WitnessIsSynchronous: false,
            new[] { new RequirementBridgeParameter("nint", false) }, "ReadingMethod"));

        Assert.Contains($"nint {Interface}.Reading(nint p0)", text);
        Assert.Contains("=> this.ReadingMethod(p0);", text);
    }

    [Fact]
    public void InheritedWitness_IsCalledThroughItsDeclaringClass()
    {
        var text = Write(new RequirementBridge(Interface, "Reading", "nint",
            IsAsync: false, WitnessIsSynchronous: false,
            new[] { new RequirementBridgeParameter("nint", false) }, "ReadingMethod")
        {
            WitnessReceiver = "global::TestModule.BaseGauge",
        });

        Assert.Contains("=> ((global::TestModule.BaseGauge)this).ReadingMethod(p0);", text);
    }

    [Fact]
    public void InOutParameter_IsPassedByRef()
    {
        var text = Write(new RequirementBridge(Interface, "Adjust", "void",
            IsAsync: false, WitnessIsSynchronous: false,
            new[] { new RequirementBridgeParameter("nint", true) }, "AdjustValue"));

        Assert.Contains($"void {Interface}.Adjust(ref nint p0)", text);
        Assert.Contains("=> this.AdjustValue(ref p0);", text);
    }

    [Fact]
    public void AsyncWitnessForAsyncRequirement_PassesTheCancellationTokenThrough()
    {
        var text = Write(new RequirementBridge(Interface, "RenderDidFinishAsync", "nint",
            IsAsync: true, WitnessIsSynchronous: false,
            new[] { new RequirementBridgeParameter("nint", false) }, "RenderAsync"));

        Assert.Contains($"global::System.Threading.Tasks.Task<nint> {Interface}.RenderDidFinishAsync(nint p0, global::System.Threading.CancellationToken cancellationToken)", text);
        Assert.Contains("=> this.RenderAsync(p0, cancellationToken);", text);
    }

    [Fact]
    public void SynchronousWitnessForAsyncRequirement_CompletesTheTask()
    {
        var text = Write(new RequirementBridge(Interface, "RenderAsync", "nint",
            IsAsync: true, WitnessIsSynchronous: true,
            new[] { new RequirementBridgeParameter("nint", false) }, "Render"));

        Assert.Contains($"global::System.Threading.Tasks.Task<nint> {Interface}.RenderAsync(nint p0, global::System.Threading.CancellationToken cancellationToken)", text);
        Assert.Contains("Task.FromCanceled<nint>(cancellationToken)", text);
        Assert.Contains("Task.FromResult<nint>(this.Render(p0))", text);
        Assert.Contains("Task.FromException<nint>(exception)", text);
    }

    [Fact]
    public void SynchronousWitnessForAsyncRequirement_PassesAnInOutParameterByRef()
    {
        var text = Write(new RequirementBridge(Interface, "AdjustAsync", "nint",
            IsAsync: true, WitnessIsSynchronous: true,
            new[] { new RequirementBridgeParameter("nint", true) }, "Adjust"));

        Assert.Contains($"global::System.Threading.Tasks.Task<nint> {Interface}.AdjustAsync(ref nint p0, global::System.Threading.CancellationToken cancellationToken)", text);
        Assert.Contains("Task.FromResult<nint>(this.Adjust(ref p0))", text);
        Assert.DoesNotContain("async ", text);
    }

    [Fact]
    public void SynchronousVoidWitnessForAsyncRequirement_ReturnsTheCompletedTask()
    {
        var text = Write(new RequirementBridge(Interface, "ResetAsync", "void",
            IsAsync: true, WitnessIsSynchronous: true,
            Array.Empty<RequirementBridgeParameter>(), "Reset"));

        Assert.Contains($"global::System.Threading.Tasks.Task {Interface}.ResetAsync(global::System.Threading.CancellationToken cancellationToken)", text);
        Assert.Contains("this.Reset();", text);
        Assert.Contains("return global::System.Threading.Tasks.Task.CompletedTask;", text);
        Assert.Contains("Task.FromException(exception)", text);
    }

    [Fact]
    public void MemberKey_DistinguishesRefFromValueParameters()
    {
        var byValue = new RequirementBridge(Interface, "Adjust", "void", false, false,
            new[] { new RequirementBridgeParameter("nint", false) }, "A");
        var byRef = byValue with { Parameters = new[] { new RequirementBridgeParameter("nint", true) } };

        Assert.NotEqual(byValue.MemberKey, byRef.MemberKey);
    }

    /// <summary>
    /// `processAsync(value:)` and `process(value:) async` project to `ProcessAsync(int)` and
    /// `ProcessAsync(int, CancellationToken)`: two interface members, so two bridges.
    /// </summary>
    [Fact]
    public void MemberKey_DistinguishesTheAsyncFormByItsCancellationToken()
    {
        var synchronous = new RequirementBridge(Interface, "ProcessAsync", "void", false, false,
            new[] { new RequirementBridgeParameter("int", false) }, "ProcessAsyncMethod");
        var asynchronous = synchronous with { IsAsync = true, WitnessIsSynchronous = true, WitnessMethodName = "Process" };

        Assert.NotEqual(synchronous.MemberKey, asynchronous.MemberKey);
    }

    /// <summary>The validator hands the emitter the bridge for the diverging member, and only that one.</summary>
    [Fact]
    public void PropertyCollision_BridgesTheRenamedWitnessUnderTheInterfaceName()
    {
        var (module, db) = ConformanceRequirementBridgingTests.CreateModule("Measuring");
        var protocol = ConformanceRequirementBridgingTests.CreateProtocol("Measuring", module,
            ConformanceRequirementBridgingTests.CreateMethod("reading", module, ConformanceRequirementBridgingTests.Int, ("scaledBy", ConformanceRequirementBridgingTests.Int)),
            ConformanceRequirementBridgingTests.CreateMethod("reset", module, TupleTypeSpec.Empty));
        var gauge = ConformanceRequirementBridgingTests.CreateClass("Gauge", module);
        gauge.Properties.Add(ConformanceRequirementBridgingTests.CreateGetOnlyProperty("reading", ConformanceRequirementBridgingTests.Int, module, gauge));
        ConformanceRequirementBridgingTests.AddWitness(gauge, ConformanceRequirementBridgingTests.CreateMethod("reading", module, ConformanceRequirementBridgingTests.Int, ("scaledBy", ConformanceRequirementBridgingTests.Int)));
        ConformanceRequirementBridgingTests.AddWitness(gauge, ConformanceRequirementBridgingTests.CreateMethod("reset", module, TupleTypeSpec.Empty));

        var bridge = Assert.Single(new ProtocolConformanceValidator(module, db).GetRequirementBridges(gauge, protocol));

        Assert.Equal("global::TestModule.IMeasuring", bridge.InterfaceTypeName);
        Assert.Equal("Reading", bridge.InterfaceMethodName);
        Assert.NotEqual("Reading", bridge.WitnessMethodName);
        Assert.False(bridge.IsAsync);
    }

    /// <summary>
    /// A synchronous witness for an async requirement that a protocol extension also implements: Swift
    /// takes the conforming type's own method as the witness (its witness thunk calls the synchronous
    /// method), so the bridge is written and overrides the interface's default member, which would
    /// otherwise throw.
    /// </summary>
    [Fact]
    public void SynchronousWitnessForAsyncRequirementWithAnExtensionDefault_IsBridged()
    {
        var (module, db) = ConformanceRequirementBridgingTests.CreateModule("AsyncRendering");
        var requirement = ConformanceRequirementBridgingTests.CreateMethod("render", module, ConformanceRequirementBridgingTests.Int, ("_", ConformanceRequirementBridgingTests.Int));
        requirement.IsAsync = true;
        var protocol = ConformanceRequirementBridgingTests.CreateProtocol("AsyncRendering", module, requirement);
        var renderer = ConformanceRequirementBridgingTests.CreateClass("SyncRenderer", module);
        ConformanceRequirementBridgingTests.AddWitness(renderer, ConformanceRequirementBridgingTests.CreateMethod("render", module, ConformanceRequirementBridgingTests.Int, ("_", ConformanceRequirementBridgingTests.Int)));

        var qualifiedName = protocol.SwiftTypeName!.ModuleQualifiedName;
        var methodKey = ProtocolExtensionEmitter.BuildMethodKey(requirement);
        var defaults = new ProtocolExtensionDefaultsIndex(new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            [qualifiedName] = new()
            {
                new ProtocolExtensionMethodDecl
                {
                    ProtocolQualifiedName = qualifiedName,
                    MethodName = "render",
                    PrintedName = methodKey,
                    RawSignature = "func render(_ input: Int) async -> Int",
                    ReturnsSelf = false,
                    IsMainActorIsolated = false,
                    IsStatic = false,
                    IsProperty = false,
                    HasSetter = false,
                    IsDeprecated = false,
                    IsMutating = false,
                    WhereConstraints = new List<string>()
                }
            }
        }, module.Protocols);
        Assert.True(defaults.HasMethodDefault(qualifiedName, methodKey));

        var validator = new ProtocolConformanceValidator(module, db, defaults);

        Assert.True(validator.CanFullyImplementProtocol(renderer, protocol, out var gap), gap?.ToString());
        var bridge = Assert.Single(validator.GetRequirementBridges(renderer, protocol));
        Assert.True(bridge.WitnessIsSynchronous);
        Assert.Equal("Render", bridge.WitnessMethodName);
    }

    /// <summary>Without the default, the synchronous witness is bridged and marked synchronous.</summary>
    [Fact]
    public void SynchronousWitnessForAsyncRequirement_IsBridgedAsSynchronous()
    {
        var (module, db) = ConformanceRequirementBridgingTests.CreateModule("AsyncRendering");
        var requirement = ConformanceRequirementBridgingTests.CreateMethod("render", module, ConformanceRequirementBridgingTests.Int, ("_", ConformanceRequirementBridgingTests.Int));
        requirement.IsAsync = true;
        var protocol = ConformanceRequirementBridgingTests.CreateProtocol("AsyncRendering", module, requirement);
        var renderer = ConformanceRequirementBridgingTests.CreateClass("SyncRenderer", module);
        ConformanceRequirementBridgingTests.AddWitness(renderer, ConformanceRequirementBridgingTests.CreateMethod("render", module, ConformanceRequirementBridgingTests.Int, ("_", ConformanceRequirementBridgingTests.Int)));

        var bridge = Assert.Single(new ProtocolConformanceValidator(module, db).GetRequirementBridges(renderer, protocol));

        Assert.True(bridge.IsAsync);
        Assert.True(bridge.WitnessIsSynchronous);
        Assert.Equal("RenderAsync", bridge.InterfaceMethodName);
        Assert.Equal("Render", bridge.WitnessMethodName);
    }

    /// <summary>
    /// The conformer's only same-named method carries another argument label (`scale(times:)` for
    /// the requirement `scale(by:)`) and projects to the same C# name and types. In Swift it is an
    /// overload, not the witness: with no extension default the conformance drops rather than letting
    /// the overload implicitly implement the interface member.
    /// </summary>
    [Fact]
    public void SameNamedMethodWithAnotherLabel_WithoutADefault_DropsTheConformance()
    {
        var (module, db) = ConformanceRequirementBridgingTests.CreateModule("Scaling");
        var protocol = ConformanceRequirementBridgingTests.CreateProtocol("Scaling", module,
            ConformanceRequirementBridgingTests.CreateMethod("scale", module, ConformanceRequirementBridgingTests.Int, ("by", ConformanceRequirementBridgingTests.Int)));
        var scaler = ConformanceRequirementBridgingTests.CreateClass("Scaler", module);
        ConformanceRequirementBridgingTests.AddWitness(scaler,
            ConformanceRequirementBridgingTests.CreateMethod("scale", module, ConformanceRequirementBridgingTests.Int, ("times", ConformanceRequirementBridgingTests.Int)));

        var validator = new ProtocolConformanceValidator(module, db);

        Assert.False(validator.CanFullyImplementProtocol(scaler, protocol, out var gap));
        Assert.NotNull(gap);
        Assert.Empty(validator.GetRequirementBridges(scaler, protocol));
    }

    /// <summary>
    /// With an extension default for the requirement, Swift's witness is that default. The conformance
    /// is kept and the interface member is implemented explicitly by a bridge that reaches the Swift
    /// witness through the protocol's proxy, so the same-named overload never answers for it.
    /// </summary>
    [Fact]
    public void SameNamedMethodWithAnotherLabel_WithADefault_ForwardsToTheSwiftWitness()
    {
        var (module, db) = ConformanceRequirementBridgingTests.CreateModule("Scaling");
        var requirement = ConformanceRequirementBridgingTests.CreateMethod("scale", module, ConformanceRequirementBridgingTests.Int, ("by", ConformanceRequirementBridgingTests.Int));
        var protocol = ConformanceRequirementBridgingTests.CreateProtocol("Scaling", module, requirement);
        var scaler = ConformanceRequirementBridgingTests.CreateClass("Scaler", module);
        ConformanceRequirementBridgingTests.AddWitness(scaler,
            ConformanceRequirementBridgingTests.CreateMethod("scale", module, ConformanceRequirementBridgingTests.Int, ("times", ConformanceRequirementBridgingTests.Int)));

        var qualifiedName = protocol.SwiftTypeName!.ModuleQualifiedName;
        var methodKey = ProtocolExtensionEmitter.BuildMethodKey(requirement);
        Assert.Equal("scale(by:)", methodKey);
        var defaults = new ProtocolExtensionDefaultsIndex(new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            [qualifiedName] = new()
            {
                new ProtocolExtensionMethodDecl
                {
                    ProtocolQualifiedName = qualifiedName,
                    MethodName = "scale",
                    PrintedName = methodKey,
                    RawSignature = "func scale(by factor: Int) -> Int",
                    ReturnsSelf = false,
                    IsMainActorIsolated = false,
                    IsStatic = false,
                    IsProperty = false,
                    HasSetter = false,
                    IsDeprecated = false,
                    IsMutating = false,
                    WhereConstraints = new List<string>()
                }
            }
        }, module.Protocols);

        var validator = new ProtocolConformanceValidator(module, db, defaults);

        Assert.True(validator.CanFullyImplementProtocol(scaler, protocol, out var gap), gap?.ToString());
        var bridge = Assert.Single(validator.GetRequirementBridges(scaler, protocol));
        Assert.Equal("ScalingProxy", bridge.SwiftWitnessProxy);
        Assert.Null(bridge.Witness);

        var text = Write(bridge);
        Assert.Contains("global::TestModule.IScaling.Scale(", text);
        Assert.Contains("new ScalingProxy(global::Swift.Runtime.ExistentialContainerFactory.GetOrCreate<global::TestModule.IScaling>(this, out var __sbOwnsBox), __sbOwnsBox)", text);
        Assert.Contains("((global::TestModule.IScaling)__sbWitness).Scale(", text);
        Assert.Contains("__sbWitness.Dispose();", text);
        Assert.Contains("throw new global::System.NotSupportedException(", text);
        Assert.DoesNotContain("this.Scale(", text);
    }

    private static string Write(RequirementBridge bridge)
    {
        var output = new StringWriter();
        RequirementBridgeEmitter.Write(new CSharpWriter(output), bridge);
        return output.ToString();
    }
}
