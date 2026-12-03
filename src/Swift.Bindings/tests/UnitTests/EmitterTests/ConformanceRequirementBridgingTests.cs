#nullable enable
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// A conforming type whose Swift witness it names differently from the protocol's interface keeps the
/// conformance: the interface carries the protocol's resolved name, the type keeps its own public name,
/// and an explicit interface implementation forwards one to the other. Also pins the two refusals that
/// stay refusals — a same-named method that differs from the requirement only by optionality is an
/// overload in Swift, not the witness — and the honest reasons for the stdlib coding protocols.
/// </summary>
public class ConformanceRequirementBridgingTests
{
    private static readonly string s_dbDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Swift");

    internal static readonly NamedTypeSpec Int = new("Swift.Int");

    #region Divergent names keep the conformance

    /// <summary>
    /// The type's witness `reading(scaledBy:)` shares its base name with the type's own `reading`
    /// property, so the type emits it renamed; the interface, which has no such property, keeps the
    /// plain name. The conformance holds through an explicit implementation.
    /// </summary>
    [Fact]
    public void WitnessRenamedForAPropertyCollision_KeepsConformance()
    {
        var (module, db) = CreateModule("Measuring");
        var protocol = CreateProtocol("Measuring", module, CreateMethod("reading", module, Int, ("scaledBy", Int)));
        var gauge = CreateClass("Gauge", module);
        gauge.Properties.Add(CreateGetOnlyProperty("reading", Int, module, gauge));
        AddWitness(gauge, CreateMethod("reading", module, Int, ("scaledBy", Int)));

        var validator = new ProtocolConformanceValidator(module, db);

        Assert.True(validator.CanFullyImplementProtocol(gauge, protocol, out var gap), gap?.ToString());
    }

    /// <summary>
    /// The protocol folds an overload family onto label-derived names (two requirements that differ
    /// only by an argument label, beside a third of a different arity); the type's own overload
    /// naming leaves the third bare. The conformance holds through an explicit implementation.
    /// </summary>
    [Fact]
    public void OverloadFamilyFoldedOnlyByTheProtocol_KeepsConformance()
    {
        var (module, db) = CreateModule("StageObserver");
        var protocol = CreateProtocol("StageObserver", module, StageFamily(module));
        var recorder = CreateClass("StageRecorder", module);
        foreach (var witness in StageFamily(module))
            AddWitness(recorder, witness);

        var validator = new ProtocolConformanceValidator(module, db);

        Assert.True(validator.CanFullyImplementProtocol(recorder, protocol, out var gap), gap?.ToString());
    }

    /// <summary>A synchronous Swift method witnesses an async requirement; the conformance holds.</summary>
    [Fact]
    public void SynchronousWitnessForAsyncRequirement_KeepsConformance()
    {
        var (module, db) = CreateModule("AsyncRendering");
        var requirement = CreateMethod("render", module, Int, ("_", Int));
        requirement.IsAsync = true;
        var protocol = CreateProtocol("AsyncRendering", module, requirement);
        var renderer = CreateClass("SyncRenderer", module);
        AddWitness(renderer, CreateMethod("render", module, Int, ("_", Int)));

        var validator = new ProtocolConformanceValidator(module, db);

        Assert.True(validator.CanFullyImplementProtocol(renderer, protocol, out var gap), gap?.ToString());
    }

    /// <summary>
    /// The emitted class lists the interface and implements the diverging member explicitly, under the
    /// interface's name, forwarding to its own public method.
    /// </summary>
    [Fact]
    public void EmittedConformer_DeclaresInterfaceAndForwardsTheDivergingMember()
    {
        var (module, db) = CreateModule("Measuring");
        var protocol = CreateProtocol("Measuring", module, CreateMethod("reading", module, Int, ("scaledBy", Int)));
        var gauge = CreateClass("Gauge", module);
        gauge.IsFinal = true;
        gauge.Properties.Add(CreateGetOnlyProperty("reading", Int, module, gauge));
        AddWitness(gauge, CreateMethod("reading", module, Int, ("scaledBy", Int)));
        gauge.Conformances.Add(new TypeConformance(gauge.SwiftTypeName, protocol.SwiftTypeName!, string.Empty));
        module.Types.Add(protocol);
        module.Types.Add(gauge);

        var emitted = Emit(module, db);

        var declaration = emitted.Split('\n').First(l => l.Contains("partial class Gauge"));
        Assert.Contains("IMeasuring", declaration);
        Assert.Contains("global::TestModule.IMeasuring.Reading(", emitted);
    }

    /// <summary>
    /// An earlier sibling already holds the witness's collision rename (`readingMethod(_:)` emits as
    /// `ReadingMethod`), so the emission moves the witness to another name. The bridge forwards to the
    /// name the witness took, not to the sibling.
    /// </summary>
    [Fact]
    public void WitnessMovedOffItsPredictedName_IsForwardedToTheNameItTook()
    {
        var (module, db) = CreateModule("Measuring");
        var protocol = CreateProtocol("Measuring", module, CreateMethod("reading", module, Int, ("scaledBy", Int)));
        var gauge = CreateClass("Gauge", module);
        gauge.IsFinal = true;
        gauge.Properties.Add(CreateGetOnlyProperty("reading", Int, module, gauge));
        AddWitness(gauge, CreateMethod("readingMethod", module, Int, ("_", Int)));
        var witness = CreateMethod("reading", module, Int, ("scaledBy", Int));
        AddWitness(gauge, witness);
        gauge.Conformances.Add(new TypeConformance(gauge.SwiftTypeName, protocol.SwiftTypeName!, string.Empty));
        module.Types.Add(protocol);
        module.Types.Add(gauge);

        var emitted = Emit(module, db);

        Assert.True(witness.WasEmitted);
        Assert.NotEqual("ReadingMethod", witness.EmittedCSharpName);
        var lines = emitted.Split('\n');
        var bridgeAt = Array.FindIndex(lines, l => l.Contains("global::TestModule.IMeasuring.Reading("));
        Assert.True(bridgeAt >= 0, emitted);
        Assert.Contains($"=> this.{witness.EmittedCSharpName}(p0);", lines[bridgeAt + 1]);
    }

    /// <summary>
    /// Every name the witness could take is already held by a sibling, so the emission drops it after
    /// the interface was listed. The interface member is implemented as a throwing stub (as the
    /// interface's default member is for a requirement with no C# witness), not left unimplemented and
    /// not forwarded to a sibling.
    /// </summary>
    [Fact]
    public void WitnessDroppedAfterTheInterfaceWasListed_IsImplementedAsAThrowingStub()
    {
        var (module, db) = CreateModule("Measuring");
        var protocol = CreateProtocol("Measuring", module, CreateMethod("reading", module, Int, ("scaledBy", Int)));
        var gauge = CreateClass("Gauge", module);
        gauge.IsFinal = true;
        gauge.Properties.Add(CreateGetOnlyProperty("reading", Int, module, gauge));
        foreach (var sibling in new[] { "readingMethod", "readingScaledBy", "readingScaledByWithInt", "readingScaledByInt", "readingMethodWithInt" })
            AddWitness(gauge, CreateMethod(sibling, module, Int, ("_", Int)));
        var witness = CreateMethod("reading", module, Int, ("scaledBy", Int));
        AddWitness(gauge, witness);
        gauge.Conformances.Add(new TypeConformance(gauge.SwiftTypeName, protocol.SwiftTypeName!, string.Empty));
        module.Types.Add(protocol);
        module.Types.Add(gauge);

        var emitted = Emit(module, db);

        Assert.False(witness.WasEmitted, emitted);
        var lines = emitted.Split('\n');
        var bridgeAt = Array.FindIndex(lines, l => l.Contains("global::TestModule.IMeasuring.Reading("));
        Assert.True(bridgeAt >= 0, emitted);
        Assert.Contains("throw new global::System.NotSupportedException", lines[bridgeAt + 1]);
    }

    /// <summary>
    /// An inherited witness whose C# name diverges from the interface's is called through its declaring
    /// class, so a same-named member the subclass declares cannot take the call.
    /// </summary>
    [Fact]
    public void InheritedWitnessUnderADivergingName_IsCalledThroughItsDeclaringClass()
    {
        var (module, db) = CreateModule("Measuring", Array.Empty<string>(), new[] { "BaseGauge", "Gauge" });
        var protocol = CreateProtocol("Measuring", module, CreateMethod("reading", module, Int, ("scaledBy", Int)));
        var baseGauge = CreateClass("BaseGauge", module);
        baseGauge.Properties.Add(CreateGetOnlyProperty("reading", Int, module, baseGauge));
        AddWitness(baseGauge, CreateMethod("reading", module, Int, ("scaledBy", Int)));
        var gauge = CreateClass("Gauge", module);
        gauge.ResolvedSuperclass = baseGauge;
        AddWitness(gauge, CreateMethod("readingMethod", module, Int, ("_", Int)));

        var bridge = Assert.Single(new ProtocolConformanceValidator(module, db).GetRequirementBridges(gauge, protocol));

        Assert.Equal("global::TestModule.BaseGauge", bridge.WitnessReceiver);
    }

    /// <summary>
    /// The C16 shape moved onto an inherited witness: its declaring class has a sibling predicting the
    /// witness's name, so that class's emission moves the witness off it or drops it. A bridge to the
    /// predicted name could reach the sibling, so the requirement is not bridged. A static sibling
    /// contests the name too: the class's static and instance methods take their C# names from one set.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InheritedWitnessWhoseNameASiblingContests_IsNotBridged(bool siblingIsStatic)
    {
        var (module, db) = CreateModule("Measuring", Array.Empty<string>(), new[] { "BaseGauge", "Gauge" });
        var protocol = CreateProtocol("Measuring", module, CreateMethod("reading", module, Int, ("scaledBy", Int)));
        var baseGauge = CreateClass("BaseGauge", module);
        baseGauge.Properties.Add(CreateGetOnlyProperty("reading", Int, module, baseGauge));
        var sibling = CreateMethod("readingMethod", module, Int, ("_", Int));
        if (siblingIsStatic)
            sibling.MethodType = MethodType.Static;
        AddWitness(baseGauge, sibling);
        AddWitness(baseGauge, CreateMethod("reading", module, Int, ("scaledBy", Int)));
        var gauge = CreateClass("Gauge", module);
        gauge.ResolvedSuperclass = baseGauge;

        var validator = new ProtocolConformanceValidator(module, db);

        Assert.Empty(validator.GetRequirementBridges(gauge, protocol));
        Assert.False(validator.CanFullyImplementProtocol(gauge, protocol, out _));
    }

    /// <summary>
    /// The base class witnesses `scale(by:)`; a subclass adds `scale(times:)`, an overload under another
    /// label that projects to the same C# name and types. Swift's witness stays the inherited method, so
    /// the subclass keeps the conformance, and nothing routes the requirement to the overload.
    /// </summary>
    [Fact]
    public void InheritedFullNameWitness_WinsOverTheSubclassOverloadUnderAnotherLabel()
    {
        var (module, db) = CreateModule("Scaling", Array.Empty<string>(), new[] { "ScalerBase", "Scaler" });
        var protocol = CreateProtocol("Scaling", module, CreateMethod("scale", module, Int, ("by", Int)));
        var scalerBase = CreateClass("ScalerBase", module);
        AddWitness(scalerBase, CreateMethod("scale", module, Int, ("by", Int)));
        var scaler = CreateClass("Scaler", module);
        scaler.ResolvedSuperclass = scalerBase;
        var overload = CreateMethod("scale", module, Int, ("times", Int));
        AddWitness(scaler, overload);

        var validator = new ProtocolConformanceValidator(module, db);

        Assert.True(validator.CanFullyImplementProtocol(scaler, protocol, out var gap), gap?.ToString());
        Assert.DoesNotContain(validator.GetRequirementBridges(scaler, protocol), b => ReferenceEquals(b.Witness, overload));
    }

    /// <summary>
    /// A declaring class nested in a non-generic type has a closed name to cast to, so its inherited
    /// witness is bridged through it.
    /// </summary>
    [Fact]
    public void InheritedWitnessOfANestedClass_IsCalledThroughItsQualifiedName()
    {
        var (module, db) = CreateModule("Measuring", Array.Empty<string>(), new[] { "Outer", "Outer.BaseGauge", "Outer.Gauge" });
        var protocol = CreateProtocol("Measuring", module, CreateMethod("reading", module, Int, ("scaledBy", Int)));
        var outer = CreateClass("Outer", module);
        var baseGauge = CreateClass("Outer.BaseGauge", module);
        baseGauge.Name = "BaseGauge";
        baseGauge.ParentDecl = outer;
        baseGauge.Properties.Add(CreateGetOnlyProperty("reading", Int, module, baseGauge));
        AddWitness(baseGauge, CreateMethod("reading", module, Int, ("scaledBy", Int)));
        var gauge = CreateClass("Outer.Gauge", module);
        gauge.Name = "Gauge";
        gauge.ParentDecl = outer;
        gauge.ResolvedSuperclass = baseGauge;

        var bridge = Assert.Single(new ProtocolConformanceValidator(module, db).GetRequirementBridges(gauge, protocol));

        Assert.Equal("global::TestModule.Outer.BaseGauge", bridge.WitnessReceiver);
    }

    /// <summary>
    /// A protocol nested in a type is emitted inside that type, so a bridge to its requirement names
    /// the interface through the enclosing type. The protocol's record names it as the module
    /// processor does, by the protocol's own name alone.
    /// </summary>
    [Fact]
    public void RequirementOfANestedProtocol_IsBridgedThroughTheEnclosingTypesInterface()
    {
        var (module, db) = CreateModule("Outer.Measuring", Array.Empty<string>(), new[] { "Outer", "Gauge" }, protocolInterfaceName: "IMeasuring");
        var outer = CreateClass("Outer", module);
        var protocol = CreateProtocol("Outer.Measuring", module, CreateMethod("reading", module, Int, ("scaledBy", Int)));
        protocol.Name = "Measuring";
        module.Protocols.Remove(protocol);
        protocol.ParentDecl = outer;
        outer.Types.Add(protocol);
        var gauge = CreateClass("Gauge", module);
        gauge.Properties.Add(CreateGetOnlyProperty("reading", Int, module, gauge));
        AddWitness(gauge, CreateMethod("reading", module, Int, ("scaledBy", Int)));

        var bridge = Assert.Single(new ProtocolConformanceValidator(module, db).GetRequirementBridges(gauge, protocol));

        Assert.Equal("global::TestModule.Outer.IMeasuring", bridge.InterfaceTypeName);
    }

    /// <summary>
    /// A witness the conformer inherits is named in its declaring class's body, against that class's
    /// properties: a property the subclass adds does not rename it.
    /// </summary>
    [Fact]
    public void InheritedWitness_IsNamedAgainstTheClassThatDeclaresIt()
    {
        var (module, db) = CreateModule("Measuring");
        var protocol = CreateProtocol("Measuring", module, CreateMethod("reading", module, Int, ("scaledBy", Int)));
        var baseGauge = CreateClass("BaseGauge", module);
        AddWitness(baseGauge, CreateMethod("reading", module, Int, ("scaledBy", Int)));
        var gauge = CreateClass("Gauge", module);
        gauge.ResolvedSuperclass = baseGauge;
        gauge.Properties.Add(CreateGetOnlyProperty("reading", Int, module, gauge));

        var validator = new ProtocolConformanceValidator(module, db);

        Assert.True(validator.CanFullyImplementProtocol(gauge, protocol, out var gap), gap?.ToString());
        Assert.Empty(validator.GetRequirementBridges(gauge, protocol));
    }

    /// <summary>
    /// The type has a synchronous and an async overload with the requirement's types. Swift takes the
    /// async one for the async requirement, so that one is bridged rather than the pair refused.
    /// </summary>
    [Fact]
    public void SyncAndAsyncOverloadsWithTheSameTypes_BridgeTheAsyncOne()
    {
        var (module, db) = CreateModule("AsyncRendering");
        var requirement = CreateMethod("render", module, Int, ("value", Int));
        requirement.IsAsync = true;
        var protocol = CreateProtocol("AsyncRendering", module, requirement);
        var renderer = CreateClass("Renderer", module);
        renderer.Properties.Add(CreateGetOnlyProperty("render", Int, module, renderer));
        var asyncWitness = CreateMethod("render", module, Int, ("value", Int));
        asyncWitness.IsAsync = true;
        AddWitness(renderer, asyncWitness);
        AddWitness(renderer, CreateMethod("render", module, Int, ("value", Int)));

        var validator = new ProtocolConformanceValidator(module, db);

        Assert.True(validator.CanFullyImplementProtocol(renderer, protocol, out var gap), gap?.ToString());
        var bridge = Assert.Single(validator.GetRequirementBridges(renderer, protocol));
        Assert.Same(asyncWitness, bridge.Witness);
        Assert.False(bridge.WitnessIsSynchronous);
    }

    /// <summary>
    /// An async requirement, an inherited async method and the conformer's own synchronous overload of
    /// it: Swift takes the inherited async method (its witness thunk calls the ancestor's), so the
    /// synchronous overload is not bridged in its place.
    /// </summary>
    [Fact]
    public void InheritedAsyncWitness_WinsOverTheConformersSynchronousOverload()
    {
        var (module, db) = CreateModule("AsyncRendering", Array.Empty<string>(), new[] { "BaseRenderer", "Renderer" });
        var requirement = CreateMethod("render", module, Int, ("value", Int));
        requirement.IsAsync = true;
        var protocol = CreateProtocol("AsyncRendering", module, requirement);
        var baseRenderer = CreateClass("BaseRenderer", module);
        var inherited = CreateMethod("render", module, Int, ("value", Int));
        inherited.IsAsync = true;
        AddWitness(baseRenderer, inherited);
        var renderer = CreateClass("Renderer", module);
        renderer.ResolvedSuperclass = baseRenderer;
        AddWitness(renderer, CreateMethod("render", module, Int, ("value", Int)));

        var validator = new ProtocolConformanceValidator(module, db);

        Assert.True(validator.CanFullyImplementProtocol(renderer, protocol, out var gap), gap?.ToString());
        Assert.DoesNotContain(validator.GetRequirementBridges(renderer, protocol), b => b.WitnessIsSynchronous);
    }

    /// <summary>
    /// A nonthrowing async requirement, an inherited `async throws` method and the conformer's own
    /// synchronous nonthrowing method. A throwing method cannot witness a nonthrowing requirement, so
    /// Swift takes the synchronous one, and the bridge goes to it.
    /// </summary>
    [Fact]
    public void InheritedThrowingAsyncMethod_DoesNotDisplaceTheSynchronousWitness()
    {
        var (module, db) = CreateModule("AsyncRendering", Array.Empty<string>(), new[] { "BaseRenderer", "Renderer" });
        var requirement = CreateMethod("render", module, Int, ("value", Int));
        requirement.IsAsync = true;
        var protocol = CreateProtocol("AsyncRendering", module, requirement);
        var baseRenderer = CreateClass("BaseRenderer", module);
        var inherited = CreateMethod("render", module, Int, ("value", Int));
        inherited.IsAsync = true;
        inherited.Throws = true;
        AddWitness(baseRenderer, inherited);
        var renderer = CreateClass("Renderer", module);
        renderer.ResolvedSuperclass = baseRenderer;
        var witness = CreateMethod("render", module, Int, ("value", Int));
        AddWitness(renderer, witness);

        var bridge = Assert.Single(new ProtocolConformanceValidator(module, db).GetRequirementBridges(renderer, protocol));

        Assert.Same(witness, bridge.Witness);
        Assert.True(bridge.WitnessIsSynchronous);
    }

    /// <summary>
    /// The @objc nullability widening for an async requirement (compared through the Task) and for a
    /// static one; Swift accepts both witnesses, as it does the synchronous instance one.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ObjCOptionalityOnlyMismatch_AsyncOrStatic_KeepsConformance(bool isStatic, bool isAsync)
    {
        var (module, db) = CreateModule("ObjCCaptionProviding");
        var requirement = CreateMethod("caption", module, new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.String")), ("for", new NamedTypeSpec("Swift.String")));
        var witness = CreateMethod("caption", module, new NamedTypeSpec("Swift.String"), ("for", new NamedTypeSpec("Swift.String")));
        foreach (var method in new[] { requirement, witness })
        {
            method.IsAsync = isAsync;
            if (isStatic)
                method.MethodType = MethodType.Static;
        }
        var protocol = CreateProtocol("ObjCCaptionProviding", module, requirement);
        protocol.IsObjC = true;
        var provider = CreateClass("FixedCaptions", module);
        AddWitness(provider, witness);

        var validator = new ProtocolConformanceValidator(module, db);

        Assert.True(validator.CanFullyImplementProtocol(provider, protocol, out var gap), gap?.ToString());
    }

    #endregion

    #region Refusals that stay refusals, with a true reason

    /// <summary>
    /// The witness shares its Swift signature key with an earlier sibling (Swift overloads on the
    /// return type alone; the key does not), so the type body drops it and the C# method its name
    /// resolves to is the sibling's. Neither a direct match nor a bridge may bind the requirement to
    /// that method: the conformance is dropped, naming why.
    /// </summary>
    [Fact]
    public void WitnessDroppedAsAPrimarySignatureDuplicate_IsNotBoundToItsSibling()
    {
        var (module, db) = CreateModule("Describing");
        var protocol = CreateProtocol("Describing", module, CreateMethod("describe", module, new NamedTypeSpec("Swift.String")));
        var describer = CreateClass("Describer", module);
        AddWitness(describer, CreateMethod("describe", module, Int));
        AddWitness(describer, CreateMethod("describe", module, new NamedTypeSpec("Swift.String")));

        var validator = new ProtocolConformanceValidator(module, db);

        Assert.False(validator.CanFullyImplementProtocol(describer, protocol, out var gap));
        Assert.Contains("same Swift signature key", gap!.Value.Explanation);
        Assert.Empty(validator.GetRequirementBridges(describer, protocol));
    }

    /// <summary>
    /// The type's only same-keyed method carries other argument labels (`sample(secondary:)` for the
    /// requirement `sample(primary:)`): in Swift it is an overload, not the witness, so it is not
    /// bridged to the requirement, and with no default to cover it the conformance drops.
    /// </summary>
    [Fact]
    public void SameKeyedMethodWithOtherLabels_IsNotBridgedToTheRequirement()
    {
        var (module, db) = CreateModule("Sampling");
        var protocol = CreateProtocol("Sampling", module, CreateMethod("sample", module, Int, ("primary", Int)));
        var sampler = CreateClass("Sampler", module);
        sampler.Properties.Add(CreateGetOnlyProperty("sample", Int, module, sampler));
        AddWitness(sampler, CreateMethod("sample", module, Int, ("secondary", Int)));

        var validator = new ProtocolConformanceValidator(module, db);

        Assert.Empty(validator.GetRequirementBridges(sampler, protocol));
        Assert.False(validator.CanFullyImplementProtocol(sampler, protocol, out _));
    }

    /// <summary>
    /// The same labels in other positions (`sample(_:value:)` against `sample(value:_:)`) are another
    /// Swift selector, so that method is not bridged to the requirement either.
    /// </summary>
    [Fact]
    public void SameLabelsInOtherPositions_AreNotBridgedToTheRequirement()
    {
        var (module, db) = CreateModule("Sampling");
        var protocol = CreateProtocol("Sampling", module, CreateMethod("sample", module, Int, ("_", Int), ("value", Int)));
        var sampler = CreateClass("Sampler", module);
        sampler.Properties.Add(CreateGetOnlyProperty("sample", Int, module, sampler));
        AddWitness(sampler, CreateMethod("sample", module, Int, ("value", Int), ("_", Int)));

        var validator = new ProtocolConformanceValidator(module, db);

        Assert.Empty(validator.GetRequirementBridges(sampler, protocol));
        Assert.False(validator.CanFullyImplementProtocol(sampler, protocol, out _));
    }

    /// <summary>
    /// A by-value method for an `inout` requirement is not its witness, so it is not bridged (the
    /// bridge would pass `ref` to a by-value parameter).
    /// </summary>
    [Fact]
    public void ByValueMethodForAnInOutRequirement_IsNotBridged()
    {
        var (module, db) = CreateModule("Adjusting");
        var requirement = CreateMethod("adjust", module, TupleTypeSpec.Empty, ("_", Int));
        requirement.IsAsync = true;
        requirement.CSSignature[1].IsInOut = true;
        var protocol = CreateProtocol("Adjusting", module, requirement);
        var adjuster = CreateClass("Adjuster", module);
        AddWitness(adjuster, CreateMethod("adjust", module, TupleTypeSpec.Empty, ("_", Int)));

        var validator = new ProtocolConformanceValidator(module, db);

        Assert.Empty(validator.GetRequirementBridges(adjuster, protocol));
    }

    /// <summary>
    /// An @objc static requirement returning `String?`, an earlier static overload returning `String`,
    /// and the `String?` witness second. The witness is the exact-typed method, which the type body
    /// drops as a duplicate of the earlier one, so the nullability widening may not bind the overload.
    /// </summary>
    [Fact]
    public void ObjCStaticWitnessShadowedByANonOptionalOverload_IsNotWidenedOnto()
    {
        var (module, db) = CreateModule("ObjCCaptionMaking");
        var optionalString = new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.String"));
        var requirement = CreateMethod("caption", module, optionalString, ("for", new NamedTypeSpec("Swift.String")));
        requirement.MethodType = MethodType.Static;
        var protocol = CreateProtocol("ObjCCaptionMaking", module, requirement);
        protocol.IsObjC = true;
        var maker = CreateClass("CaptionMaker", module);
        var overload = CreateMethod("caption", module, new NamedTypeSpec("Swift.String"), ("for", new NamedTypeSpec("Swift.String")));
        overload.MethodType = MethodType.Static;
        AddWitness(maker, overload);
        var witness = CreateMethod("caption", module, optionalString, ("for", new NamedTypeSpec("Swift.String")));
        witness.MethodType = MethodType.Static;
        AddWitness(maker, witness);

        var validator = new ProtocolConformanceValidator(module, db);

        Assert.False(validator.CanFullyImplementProtocol(maker, protocol, out var gap));
        Assert.Contains("same Swift signature key", gap!.Value.Explanation);
    }

    /// <summary>
    /// Two requirements differing only in a parameter type that projects to AnyType on both (two
    /// unrelated existentials), witnessed by two same-shaped methods. The type body keeps only the
    /// first, so no bridge may forward the second requirement to it.
    /// </summary>
    [Fact]
    public void RequirementsOverTypesThatProjectAlike_AreNotBothForwardedToOneMethod()
    {
        var (module, db) = CreateModule("Consuming", "PayloadA", "PayloadB");
        var payloadA = TypeSpecParser.Parse("any TestModule.PayloadA")!;
        var payloadB = TypeSpecParser.Parse("any TestModule.PayloadB")!;
        var protocol = CreateProtocol("Consuming", module,
            CreateMethod("consume", module, TupleTypeSpec.Empty, ("_", payloadA)),
            CreateMethod("consume", module, TupleTypeSpec.Empty, ("_", payloadB)));
        var consumer = CreateClass("Consumer", module);
        AddWitness(consumer, CreateMethod("consume", module, TupleTypeSpec.Empty, ("_", payloadA)));
        AddWitness(consumer, CreateMethod("consume", module, TupleTypeSpec.Empty, ("_", payloadB)));

        var validator = new ProtocolConformanceValidator(module, db);

        Assert.False(validator.CanFullyImplementProtocol(consumer, protocol, out var gap));
        Assert.Contains("same Swift signature key", gap!.Value.Explanation);
        Assert.Empty(validator.GetRequirementBridges(consumer, protocol));
    }

    /// <summary>
    /// A pure-Swift requirement returning an optional, and a same-named method returning the type
    /// non-optional. Swift does not take that method as the witness (the requirement is witnessed
    /// elsewhere, typically by a protocol-extension default), so the conformance stays dropped — and
    /// the reason says why, instead of reading as a fixable type mismatch.
    /// </summary>
    [Fact]
    public void PureSwiftOptionalityOnlyMismatch_StaysDroppedAndNamesTheOverload()
    {
        var (module, db) = CreateModule("CaptionProviding");
        var protocol = CreateProtocol("CaptionProviding", module,
            CreateMethod("caption", module, new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.String")), ("for", new NamedTypeSpec("Swift.String"))));
        var provider = CreateClass("LegacyCaptions", module);
        AddWitness(provider, CreateMethod("caption", module, new NamedTypeSpec("Swift.String"), ("for", new NamedTypeSpec("Swift.String"))));

        var validator = new ProtocolConformanceValidator(module, db);

        Assert.False(validator.CanFullyImplementProtocol(provider, protocol, out var gap));
        Assert.NotNull(gap);
        Assert.Contains("overload rather than the requirement's witness", gap!.Value.Explanation);
    }

    /// <summary>
    /// The same shape in an @objc protocol, where Swift does take the non-optional method as the
    /// witness: the conformance holds on nullability alone.
    /// </summary>
    [Fact]
    public void ObjCOptionalityOnlyMismatchOnAReferenceReturn_KeepsConformance()
    {
        var (module, db) = CreateModule("ObjCCaptionProviding");
        var protocol = CreateProtocol("ObjCCaptionProviding", module,
            CreateMethod("caption", module, new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.String")), ("for", new NamedTypeSpec("Swift.String"))));
        protocol.IsObjC = true;
        var provider = CreateClass("FixedCaptions", module);
        AddWitness(provider, CreateMethod("caption", module, new NamedTypeSpec("Swift.String"), ("for", new NamedTypeSpec("Swift.String"))));

        var validator = new ProtocolConformanceValidator(module, db);

        Assert.True(validator.CanFullyImplementProtocol(provider, protocol, out var gap), gap?.ToString());
    }

    /// <summary>
    /// A conformance to Swift.Encodable or Swift.Decodable is named in the base list as the runtime's
    /// member-free marker interface, and its conformance dictionary is emitted: the protocol has no
    /// associated types and no Self requirement, and nothing on the marker needs a C# member.
    /// </summary>
    [Theory]
    [InlineData("Swift.Encodable")]
    [InlineData("Swift.Decodable")]
    public void CodingProtocolConformance_IsNamedAsItsMarkerInterface(string protocolName)
    {
        var (module, db) = CreateModule("Unused");
        var conformer = CreateClass("Ticket", module);
        var conformance = new TypeConformance(conformer.SwiftTypeName, SwiftTypeName.FromModuleQualifiedName(protocolName), "$sdescriptor");

        Assert.True(db.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName(protocolName), out var record));
        Assert.False(record!.Flags.HasFlag(TypeRecordFlags.HasAssociatedTypes), $"{protocolName} has no associated types");
        Assert.False(record.Flags.HasFlag(TypeRecordFlags.HasSelfRequirement), $"{protocolName} has no Self requirement");

        Assert.True(ProtocolConformanceHelper.ShouldEmitConformanceDictionary(conformance, db));
        var emits = ProtocolConformanceHelper.ShouldEmitConformanceInterface(conformance, "TestModule", db, out var drop);

        Assert.True(emits, drop?.Details);
        Assert.Null(drop);
    }

    /// <summary>
    /// A generic method constrained `T: Hashable &amp; Encodable` stays skipped, and the reason names
    /// each blocking protocol with its own real cause rather than one blanket claim.
    /// </summary>
    [Fact]
    public void GenericMethodOverHashableAndEncodable_SkipNamesEachRealReason()
    {
        var (module, db) = CreateModule("Unused");
        var holder = CreateClass("Holder", module);
        // The constraint, not the signature, is what blocks: no parameter spells T.
        var method = CreateMethod("store", module, TupleTypeSpec.Empty);
        method.GenericParameters = new List<GenericArgumentDecl>
        {
            new("T", "T",
                new List<GenericParameterConformance>
                {
                    new(Array.Empty<string>(), SwiftTypeName.FromModuleQualifiedName("Swift.Hashable"), ConformanceKind.Protocol),
                    new(Array.Empty<string>(), SwiftTypeName.FromModuleQualifiedName("Swift.Encodable"), ConformanceKind.Protocol),
                },
                new List<GenericParameterConformance>())
        };
        AddWitness(holder, method);

        var reason = MemberEmissionValidator.CanEmitMethod(method, db, out var details, out _);

        Assert.True(SkipReason.GenericProtocolConstraint == reason, $"{reason}: {details}");
        Assert.NotNull(details);
        Assert.Contains("Swift.Hashable (it has a Self requirement", details);
        Assert.Contains("Swift.Encodable (its C# interface is a member-free marker", details);
        Assert.Contains("runtime protocol descriptor", details);
        Assert.DoesNotContain("associated types or self requirements", details);
    }

    #endregion

    #region Helpers

    internal static List<MethodDecl> StageFamily(ModuleDecl module) => new()
    {
        CreateMethod("stage", module, Int, ("_", Int), ("didBegin", Int)),
        CreateMethod("stage", module, Int, ("_", Int), ("didEnd", Int)),
        CreateMethod("stage", module, Int, ("_", Int), ("didFail", Int), ("code", Int)),
    };

    internal static (ModuleDecl Module, TypeDatabase Database) CreateModule(string protocolName, params string[] associatedTypeProtocols)
        => CreateModule(protocolName, associatedTypeProtocols, Array.Empty<string>());

    internal static (ModuleDecl Module, TypeDatabase Database) CreateModule(
        string protocolName, string[] associatedTypeProtocols, string[] classNames, string? protocolInterfaceName = null)
    {
        var module = new ModuleDecl
        {
            Name = "TestModule",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        var db = new TypeDatabase { AsyncLibraryName = "TestModuleSwiftBindings" };
        db.LoadModuleDatabaseFromFile(Path.Combine(s_dbDir, "SwiftDatabase.xml")).Wait();
        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        var protocolTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{protocolName}");
        testModule.RegisterType(protocolTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", protocolInterfaceName ?? $"I{protocolName}"),
            SwiftTypeName = protocolTypeName,
            MetadataAccessor = $"$s10TestModule{protocolName.Length}{protocolName}Ma",
            Flags = TypeRecordFlags.None,
            Kind = TypeRecordKind.Protocol
        });
        foreach (var name in associatedTypeProtocols)
        {
            var typeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}");
            testModule.RegisterType(typeName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", $"I{name}"),
                SwiftTypeName = typeName,
                MetadataAccessor = $"$s10TestModule{name.Length}{name}Ma",
                Flags = TypeRecordFlags.HasAssociatedTypes,
                Kind = TypeRecordKind.Protocol
            });
        }
        foreach (var name in classNames)
        {
            var typeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}");
            testModule.RegisterType(typeName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", name),
                SwiftTypeName = typeName,
                MetadataAccessor = $"$s10TestModule{name.Length}{name}CMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class
            });
        }
        db.AddModuleDatabase(testModule);
        return (module, db);
    }

    internal static ProtocolDecl CreateProtocol(string name, ModuleDecl module, params MethodDecl[] methods)
        => CreateProtocol(name, module, methods.ToList());

    internal static ProtocolDecl CreateProtocol(string name, ModuleDecl module, List<MethodDecl> methods)
    {
        var protocol = new ProtocolDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}P",
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            GenericSignature = null,
            AssociatedTypes = new List<AssociatedTypeDecl>(),
            InheritedProtocols = new List<NamedTypeSpec>(),
            IsClassBound = false,
            HasSelfRequirement = false,
            Properties = new List<PropertyDecl>(),
            Methods = methods,
            Subscripts = new List<SubscriptDecl>(),
            ParentDecl = module,
            ModuleDecl = module
        };
        foreach (var method in methods)
            method.ParentDecl = protocol;
        module.Protocols.Add(protocol);
        return protocol;
    }

    internal static ClassDecl CreateClass(string name, ModuleDecl module) => new()
    {
        Name = name,
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
        MangledName = $"$s10TestModule{name.Length}{name}CN",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = new List<TypeDecl>(),
        Operators = new List<OperatorDecl>(),
        Subscripts = new List<SubscriptDecl>(),
        GenericParameters = new List<GenericArgumentDecl>(),
        Conformances = new List<TypeConformance>(),
        ParentDecl = module,
        ModuleDecl = module
    };

    internal static void AddWitness(TypeDecl owner, MethodDecl method)
    {
        method.ParentDecl = owner;
        owner.Methods.Add(method);
    }

    private static int s_mangleCounter;

    internal static MethodDecl CreateMethod(string name, ModuleDecl module, TypeSpec returnType, params (string Label, TypeSpec Type)[] parameters)
    {
        var signature = new List<ArgumentDecl> { CreateArgument(string.Empty, returnType, module) };
        foreach (var (label, type) in parameters)
            signature.Add(CreateArgument(label, type, module));
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule{name}{Interlocked.Increment(ref s_mangleCounter)}F",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = signature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = module,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static ArgumentDecl CreateArgument(string name, TypeSpec typeSpec, ModuleDecl module) => new()
    {
        SwiftTypeSpec = typeSpec,
        Name = name,
        PrivateName = name,
        IsInOut = false,
        IsGeneric = false,
        ParentDecl = null,
        ModuleDecl = module
    };

    internal static PropertyDecl CreateGetOnlyProperty(string name, TypeSpec typeSpec, ModuleDecl module, BaseDecl owner) => new()
    {
        Name = name,
        SwiftTypeSpec = typeSpec,
        IsStatic = false,
        HasStorage = true,
        Accessors = new List<AccessorDecl>
        {
            new GetAccessorDecl
            {
                Method = new MethodDecl
                {
                    Name = $"{name}_Get",
                    MangledName = $"$s10TestModule{name}vg",
                    MethodType = MethodType.Instance,
                    IsConstructor = false,
                    CSSignature = new List<ArgumentDecl> { CreateArgument(string.Empty, typeSpec, module) },
                    GenericParameters = new List<GenericArgumentDecl>(),
                    ParentDecl = owner,
                    ModuleDecl = module,
                    Throws = false,
                    IsAsync = false,
                    IsSynthesizedAccessor = false
                }
            }
        },
        ParentDecl = owner,
        ModuleDecl = module
    };

    private static string Emit(ModuleDecl module, TypeDatabase db)
    {
        var output = new StringWriter();
        var handler = new ModuleHandler(new NullLogger<ModuleHandler>());
        var env = handler.Marshal(module, db);
        var conductor = new Conductor(new NullLoggerFactory());
        var context = new TypeHandlerContext(null, new(), null, EmissionContext: new ModuleEmissionContext());
        handler.Emit(new CSharpWriter(output), new SwiftWriter(new StringWriter()), env, conductor, context);
        return output.ToString();
    }

    #endregion
}
