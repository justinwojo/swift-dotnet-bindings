// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static BindingsGeneration.Tests.ProtocolExtensionTestHelpers;

namespace BindingsGeneration.Tests;

/// <summary>
/// Protocol-extension shapes bound onto a concrete conformer rather than declined before any
/// conformer is considered: static members, members of a <c>where Self == X</c> extension, settable
/// properties (getter and setter) and members spelled with an associated type (<c>Self.Element</c>).
/// Each shape that a conformer cannot carry is reported with its specific reason.
/// </summary>
[Collection("ReportCollector")]
public class ProtocolExtensionConformerShapeTests
{
    private static readonly ILogger Logger = NullLogger.Instance;

    private static List<SkippedItem> Inject(
        ModuleDecl moduleDecl,
        Dictionary<string, List<ProtocolExtensionMethodDecl>> extMethods,
        TypeDatabase typeDatabase,
        ModuleEmissionContext ctx)
    {
        using var sdk = FakeSdkInterfaces.Standard();
        ReportCollector.Start(moduleDecl);
        try
        {
            ProtocolExtensionEmitter.InjectExtensionMethods(moduleDecl, extMethods, typeDatabase, Logger, ctx);
            return ReportCollector.Complete()!.SkippedItems.ToList();
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    private static string Wrappers(ModuleEmissionContext ctx) => string.Join("\n", ctx.ProtocolExtSwiftWrapperLines);

    // ─── Static members ──────────────────────────────────────────────

    [Fact]
    public void StaticMethod_IsBoundOnTheConformerAndCalledOnItsType()
    {
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        var member = CreateExtMethod("scaled", "public static func scaled(by factor: Swift.Int32) -> Swift.Int32");
        member.IsStatic = true;

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", member), typeDatabase, ctx);

        Assert.Empty(skipped);
        var method = Assert.Single(widget.Methods);
        Assert.Equal(MethodType.Static, method.MethodType);
        var wrappers = Wrappers(ctx);
        Assert.Contains("TestModule.Widget.scaled(by: ", wrappers);
        // A static wrapper takes no receiver.
        Assert.DoesNotContain("self_", wrappers);
    }

    [Fact]
    public void StaticPropertyAndFactory_AreBoundOnAStructConformer()
    {
        var (moduleDecl, thing, typeDatabase) = CreateStructSetup("TestModule", "Thing", "Gadget");
        var property = CreateExtProperty("doubledBase", "public static var doubledBase: Swift.Int32 { get }");
        property.IsStatic = true;
        var factory = CreateExtMethod("make", "public static func make(tag: Swift.Int32) -> Self");
        factory.IsStatic = true;
        factory.ReturnsSelf = true;

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", property, factory), typeDatabase, ctx);

        Assert.Empty(skipped);
        Assert.Equal(2, thing.Methods.Count);
        Assert.All(thing.Methods, m => Assert.Equal(MethodType.Static, m.MethodType));
        var wrappers = Wrappers(ctx);
        Assert.Contains("TestModule.Thing.doubledBase", wrappers);
        Assert.Contains("TestModule.Thing.make(tag: ", wrappers);
        // The factory's struct result is handed back in a buffer the C# value owns.
        Assert.Contains("resultPtr.initializeMemory(as: TestModule.Thing.self", wrappers);
        Assert.DoesNotContain("self_", wrappers);

        // With no receiver, the buffer leads the arguments, in the order the P/Invoke passes them.
        var make = thing.Methods.Single(m => m.Name == "make");
        var signature = ctx.ProtocolExtSwiftWrapperLines.Single(l => l.Contains("func ") && l.Contains("make") && l.Contains("resultPtr"));
        Assert.Contains("(_ resultPtr: Swift.UnsafeMutableRawPointer, _ ", signature);
        Assert.DoesNotContain("->", signature);
        var order = CdeclSignatureContract.DetermineParameterOrder(new MethodEnvironment(make, typeDatabase));
        Assert.Equal(new[] { CdeclPhase.ResultPtr, CdeclPhase.Arguments }, order.Phases.Take(2));
        Assert.DoesNotContain(CdeclPhase.Self, order.Phases);
    }

    [Fact]
    public void StaticAndInstanceMemberOfOneName_GetDistinctWrappers()
    {
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        var shared = CreateExtProperty("value", "public static var value: Swift.Int32 { get }");
        shared.IsStatic = true;
        var instance = CreateExtMethod("value", "public func value(_ x: Swift.Int32) -> Swift.Int32");

        var ctx = new ModuleEmissionContext();
        Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", shared, instance), typeDatabase, ctx);

        Assert.Equal(2, widget.Methods.Count);
        Assert.Equal(2, widget.Methods.Select(m => m.MangledName).Distinct().Count());
    }

    [Fact]
    public void StaticMember_OnAGenericConformer_IsReportedWithItsReason()
    {
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        widget.GenericParameters.Add(new GenericArgumentDecl(
            TypeName: "τ_0_0",
            SugaredTypeName: "Element",
            GenericConformances: new List<GenericParameterConformance>(),
            AssosiatedTypeConformances: new List<GenericParameterConformance>()));
        var member = CreateExtMethod("scaled", "public static func scaled(by factor: Swift.Int32) -> Swift.Int32");
        member.IsStatic = true;

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", member), typeDatabase, ctx);

        Assert.Empty(widget.Methods);
        Assert.Empty(ctx.ProtocolExtSwiftWrapperLines);
        var row = Assert.Single(skipped);
        Assert.Equal("scaled", row.Name);
        Assert.Equal(SkipReason.GenericProtocolConstraint, row.Reason);
        Assert.Contains("static", row.Details);
    }

    // ─── `where Self == X` extensions ────────────────────────────────

    [Theory]
    [InlineData(new[] { "Self == TestModule.Widget" }, "TestModule.Widget")]
    [InlineData(new[] { "Self == TestModule.Widget", "Self == TestModule.Widget" }, "TestModule.Widget")]
    [InlineData(new[] { "Self == TestModule.Widget", "Self == TestModule.Other" }, null)]
    [InlineData(new[] { "Self : Swift.Equatable" }, null)]
    [InlineData(new[] { "Self.Element == Swift.Int32" }, null)]
    [InlineData(new[] { "Self == TestModule.Box<Swift.Int32>" }, null)]
    [InlineData(new[] { "Self == TestModule.Widget", "Self : Swift.Equatable" }, null)]
    [InlineData(new string[0], null)]
    public void SelfSameTypeTarget_IsTheOneTypeTheExtensionIsConstrainedTo(string[] constraints, string? expected)
    {
        var member = CreateExtMethod("reset", "public func reset()");
        member.WhereConstraints.AddRange(constraints);

        Assert.Equal(expected, ProtocolExtensionEmitter.SelfSameTypeTarget(member));
    }

    [Fact]
    public void SelfSameTypeExtension_BindsOntoTheNamedConformerOnly()
    {
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        var sprocket = AddClassConformer(moduleDecl, typeDatabase, "Sprocket", "Gadget");
        var preset = CreateExtProperty("bold", "public static var bold: TestModule.Widget { get }");
        preset.IsStatic = true;
        preset.WhereConstraints.Add("Self == TestModule.Widget");
        var instance = CreateExtProperty("boldness", "public var boldness: Swift.Int32 { get }");
        instance.WhereConstraints.Add("Self == TestModule.Widget");

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", preset, instance), typeDatabase, ctx);

        Assert.Empty(skipped);
        Assert.Empty(sprocket.Methods);
        Assert.Equal(new[] { "bold", "boldness" }, widget.Methods.Select(m => m.Name).OrderBy(n => n));
        // The preset returns the conformer itself, which the Self-return path hands back retained.
        var wrappers = Wrappers(ctx);
        Assert.Contains("TestModule.Widget.bold", wrappers);
        Assert.Contains("passRetained", wrappers);
        Assert.DoesNotContain("Sprocket", wrappers);
    }

    [Fact]
    public void SelfSameTypeExtension_NamingNoTypeOfTheModule_IsReported()
    {
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        var preset = CreateExtProperty("plain", "public static var plain: Other.Style { get }");
        preset.IsStatic = true;
        preset.WhereConstraints.Add("Self == Other.Style");

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", preset), typeDatabase, ctx);

        Assert.Empty(widget.Methods);
        var row = Assert.Single(skipped);
        Assert.Equal("plain", row.Name);
        Assert.Equal("TestModule.Gadget", row.ContainingType);
        Assert.Equal(SkipReason.ProtocolExtensionUncarried, row.Reason);
        Assert.Contains("Self == Other.Style", row.Details);
    }

    // ─── Settable properties ─────────────────────────────────────────

    [Fact]
    public void SettableProperty_BindsTheGetterAndASetterOnAClassConformer()
    {
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        var property = CreateExtProperty("doubledLevel", "public var doubledLevel: Swift.Int32 { get set }", hasSetter: true);

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", property), typeDatabase, ctx);

        Assert.Empty(skipped);
        var getter = Assert.Single(widget.Methods, m => m.IsExtensionPropertyGetter);
        Assert.Equal("doubledLevel", getter.Name);
        var setter = Assert.Single(widget.Methods, m => m.ExtensionPropertySetterOf == "doubledLevel");
        Assert.Equal("setDoubledLevel", setter.Name);
        Assert.Equal(MethodType.Instance, setter.MethodType);
        Assert.Equal(2, setter.CSSignature.Count); // the void result, then the new value
        Assert.NotEqual(getter.MangledName, setter.MangledName);
        Assert.Contains("instance.doubledLevel = newValue", Wrappers(ctx));
    }

    [Fact]
    public void SettableProperty_OnAStructConformer_WritesTheReceiverBack()
    {
        var (moduleDecl, thing, typeDatabase) = CreateStructSetup("TestModule", "Thing", "Gadget");
        var property = CreateExtProperty("doubledLevel", "public var doubledLevel: Swift.Int32 { get set }", hasSetter: true);

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", property), typeDatabase, ctx);

        Assert.Empty(skipped);
        Assert.Equal(2, thing.Methods.Count);
        var wrappers = Wrappers(ctx);
        Assert.Contains("instance.doubledLevel = newValue", wrappers);
        Assert.Contains("self_.assumingMemoryBound(to: TestModule.Thing.self).pointee = instance", wrappers);
    }

    [Fact]
    public void StaticSettableProperty_IsAssignedOnTheConformersType()
    {
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        var property = CreateExtProperty("limit", "public static var limit: Swift.Int32 { get set }", hasSetter: true);
        property.IsStatic = true;

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", property), typeDatabase, ctx);

        Assert.Empty(skipped);
        Assert.Equal(2, widget.Methods.Count);
        Assert.All(widget.Methods, m => Assert.Equal(MethodType.Static, m.MethodType));
        var wrappers = Wrappers(ctx);
        Assert.Contains("TestModule.Widget.limit = newValue", wrappers);
        Assert.DoesNotContain("self_", wrappers);
    }

    [Fact]
    public void SetterOfAPropertyOfTypeSelf_IsReportedWhileItsGetterIsBound()
    {
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        var property = CreateExtProperty("twin", "public var twin: Self { get set }", hasSetter: true);

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", property), typeDatabase, ctx);

        var getter = Assert.Single(widget.Methods);
        Assert.True(getter.IsExtensionPropertyGetter);
        var row = Assert.Single(skipped);
        Assert.Equal("twin", row.Name);
        Assert.Equal("TestModule.Widget", row.ContainingType);
        Assert.Equal(SkipReason.UnsupportedType, row.Reason);
        Assert.Contains("Setter", row.Details);
        Assert.Contains("getter is bound", row.Details);
    }

    [Fact]
    public void SettableProperty_InjectedSetter_IsDescribedAsTheProperty()
    {
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        var property = CreateExtProperty("limit", "public static var limit: Swift.Int32 { get set }", hasSetter: true);
        property.IsStatic = true;

        Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", property), typeDatabase, new ModuleEmissionContext());

        var setter = Assert.Single(widget.Methods, m => m.ExtensionPropertySetterOf != null);
        Assert.Equal(
            $"static var TestModule.Widget.limit ({SwiftDeclarationMapEmitter.ProtocolExtensionMemberOf} TestModule.Gadget)",
            SwiftDeclarationMapEmitter.Describe(setter));
        var getter = Assert.Single(widget.Methods, m => m.IsExtensionPropertyGetter);
        Assert.StartsWith("static var TestModule.Widget.limit", SwiftDeclarationMapEmitter.Describe(getter));
    }

    // ─── Associated-type references ──────────────────────────────────

    [Fact]
    public void AssociatedTypeReference_IsSubstitutedWithTheConformersWitness()
    {
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        moduleDecl.ConformanceGraph.AddWitness("TestModule.Widget", "TestModule.Gadget", "Element", new NamedTypeSpec("Swift.Int32"));
        var method = CreateExtMethod("firstOr", "public func firstOr(_ fallback: Self.Element) -> Self.Element");
        var property = CreateExtProperty("lastElement", "public var lastElement: Self.Element { get }");

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", method, property), typeDatabase, ctx);

        Assert.Empty(skipped);
        Assert.Equal(2, widget.Methods.Count);
        var firstOr = Assert.Single(widget.Methods, m => m.Name == "firstOr");
        Assert.All(firstOr.CSSignature, arg => Assert.Equal("Swift.Int32", arg.SwiftTypeSpec.ToString()));
        var wrappers = Wrappers(ctx);
        Assert.DoesNotContain("Self.Element", wrappers);
        Assert.Contains("Swift.Int32", wrappers);
    }

    [Fact]
    public void AssociatedTypeReference_WitnessedThroughARefinedProtocol_IsSubstituted()
    {
        // The extended protocol refines the one that declares the associated type, and the ABI
        // records the witness on that one's conformance.
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        widget.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Widget"),
            SwiftTypeName.FromModuleQualifiedName("TestModule.Sequenced"),
            ""));
        moduleDecl.ConformanceGraph.AddWitness("TestModule.Widget", "TestModule.Sequenced", "Element", new NamedTypeSpec("Swift.Double"));
        var method = CreateExtMethod("firstOr", "public func firstOr(_ fallback: Self.Element) -> Self.Element");

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", method), typeDatabase, ctx);

        Assert.Empty(skipped);
        var firstOr = Assert.Single(widget.Methods);
        Assert.All(firstOr.CSSignature, arg => Assert.Equal("Swift.Double", arg.SwiftTypeSpec.ToString()));
    }

    [Fact]
    public void AssociatedTypeReference_WithNoWitness_IsReported()
    {
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        var method = CreateExtMethod("firstOr", "public func firstOr(_ fallback: Self.Element) -> Self.Element");

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", method), typeDatabase, ctx);

        Assert.Empty(widget.Methods);
        Assert.Empty(ctx.ProtocolExtSwiftWrapperLines);
        var row = Assert.Single(skipped);
        Assert.Equal("firstOr", row.Name);
        Assert.NotEqual(SkipReason.ProtocolExtensionUncarried, row.Reason);
    }

    [Fact]
    public void AssociatedTypeReference_InAnEscapingClosure_KeepsTheClosureEscaping()
    {
        // An escaping closure outlives the call, so Swift must own its context: substituting the
        // witness into the closure's type must not drop the attribute that says so.
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        moduleDecl.ConformanceGraph.AddWitness("TestModule.Widget", "TestModule.Gadget", "Check", new NamedTypeSpec("Swift.Bool"));
        var method = CreateExtMethod("register", "public func register(_ callback: @escaping () -> Self.Check)");

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", method), typeDatabase, ctx);

        Assert.Empty(skipped);
        var register = Assert.Single(widget.Methods);
        var closure = Assert.IsType<ClosureTypeSpec>(register.CSSignature[1].SwiftTypeSpec);
        Assert.True(closure.IsEscaping);
        Assert.Equal("Swift.Bool", closure.ReturnType.ToString());
        Assert.Contains("[_box]", Wrappers(ctx));
    }

    // ─── Wrapper marshalling of the bound members ────────────────────

    [Fact]
    public void GeometryResult_UnderTheCConvention_IsWrittenToTheLeadingResultBuffer()
    {
        // The C# side imports a C-convention wrapper returning a geometry value as it does a struct
        // result: void, with a leading result buffer the value is read out of.
        var (moduleDecl, _, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        RegisterGeometry(typeDatabase);
        var corner = CreateExtProperty("corner", "public static var corner: CoreFoundation.CGPoint { get }");
        corner.IsStatic = true;
        var offset = CreateExtMethod("offsetCorner", "public func offsetCorner(by delta: Swift.Double) -> CoreFoundation.CGPoint");

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", corner, offset), typeDatabase, ctx);

        Assert.Empty(skipped);
        var wrappers = Wrappers(ctx);
        Assert.Contains("(_ resultPtr: Swift.UnsafeMutableRawPointer) {", wrappers);
        Assert.Contains("(_ resultPtr: Swift.UnsafeMutableRawPointer, _ self_: Swift.UnsafeMutableRawPointer, _ by: Swift.Double) {", wrappers);
        Assert.Equal(2, CountOf(wrappers, "resultPtr.initializeMemory(as: "));
        Assert.DoesNotContain("->", wrappers);
    }

    [Fact]
    public void GeometryResult_OfAClosureBridgedMember_KeepsTheBridgesReceiverFirstShape()
    {
        // ProtocolExtensionClosureBridge builds its own P/Invoke, receiver first, rather than the
        // contract's: a leading result buffer on the Swift side would shift every argument by one.
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        RegisterGeometry(typeDatabase);
        var method = CreateExtMethod("cornerAfter", "public func cornerAfter(_ handler: @escaping () -> ()) -> CoreFoundation.CGPoint");

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", method), typeDatabase, ctx);

        Assert.Empty(skipped);
        var bound = Assert.Single(widget.Methods);
        Assert.True(ProtocolExtensionClosureBridge.Takes(bound.Throws, (ClosureTypeSpec)bound.CSSignature[1].SwiftTypeSpec));
        var signature = ctx.ProtocolExtSwiftWrapperLines.Single(l => l.Contains("func ") && l.Contains("self_"));
        Assert.StartsWith("(_ self_: ", signature[signature.IndexOf('(')..]);
        Assert.DoesNotContain("__sbwResultPtr", Wrappers(ctx));
    }

    // ─── Members the conformer declares itself ───────────────────────

    [Fact]
    public void StaticMember_BesideAnInstanceMethodOfTheSameSignature_IsNotTakenAsCarried()
    {
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        widget.Methods.Add(TestDecls.Method("flavor", returnType: new NamedTypeSpec("Swift.Int32")));
        var member = CreateExtMethod("flavor", "public static func flavor() -> Self");
        member.IsStatic = true;
        member.ReturnsSelf = true;

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", member), typeDatabase, ctx);

        // The conformer's instance method does not carry the static member: it is bound, or reported.
        var injected = widget.Methods.Where(m => m.MethodType == MethodType.Static).ToList();
        Assert.True(injected.Count == 1 || skipped.Any(s => s.Name == "flavor"),
            "the static member was dropped as if the conformer's instance method carried it");
    }

    [Theory]
    [InlineData(false, "Swift.Int32")]
    [InlineData(true, "Swift.Int32")]
    [InlineData(true, "Swift.String")]
    public void ExtensionSetter_BesideTheConformersOwnProperty_IsBoundOnlyWhereAnAssignmentReachesIt(
        bool conformerPropertyIsSettable, string conformerPropertyType)
    {
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        widget.Properties.Add(TestDecls.Property("readout", new NamedTypeSpec(conformerPropertyType), hasSetter: conformerPropertyIsSettable));
        var property = CreateExtProperty("readout", "public var readout: Swift.Int32 { get set }", hasSetter: true);

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", property), typeDatabase, ctx);

        var setterBound = widget.Methods.Any(m => m.ExtensionPropertySetterOf == "readout");
        if (!conformerPropertyIsSettable)
        {
            // A read-only property of the conformer's own leaves the assignment to the extension's setter.
            Assert.Empty(skipped);
            Assert.True(setterBound);
            Assert.Contains("instance.readout = newValue", Wrappers(ctx));
        }
        else if (conformerPropertyType == "Swift.Int32")
        {
            // A settable one of the same type is the conformer's own binding of the property.
            Assert.Empty(skipped);
            Assert.False(setterBound);
        }
        else
        {
            // A settable one of another type may take an assignment meant for the extension's
            // setter (whenever the value converts to it), so the setter is reported, not bound.
            Assert.False(setterBound);
            var row = Assert.Single(skipped);
            Assert.Equal("readout", row.Name);
            Assert.Equal(SkipReason.AmbiguousSwiftOverloadCall, row.Reason);
            Assert.Contains("Swift.String", row.Details);
        }
    }

    [Fact]
    public void ExtensionSetter_BesideASettablePropertyOfAnotherTypeTheConformerInherits_IsReported()
    {
        // The superclass's setter is the conformer's too: an assignment on the conformer reaches it
        // whenever the value converts, exactly as for a property the conformer declares itself.
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        var baseWidget = CreateClassDecl("BaseWidget", moduleDecl);
        baseWidget.Properties.Add(TestDecls.Property("readout", new NamedTypeSpec("Swift.String"), hasSetter: true));
        widget.ResolvedSuperclass = baseWidget;
        var property = CreateExtProperty("readout", "public var readout: Swift.Int32 { get set }", hasSetter: true);

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", property), typeDatabase, ctx);

        Assert.DoesNotContain(widget.Methods, m => m.ExtensionPropertySetterOf == "readout");
        var row = Assert.Single(skipped);
        Assert.Equal(SkipReason.AmbiguousSwiftOverloadCall, row.Reason);
        Assert.Contains("Swift.String", row.Details);
    }

    [Fact]
    public void ExtensionGetter_OfAClosedGenericClassBesideTheConformersPropertyOfAnotherType_ReadsTheExtensionsProperty()
    {
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        typeDatabase.RegisterCrossModuleType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Box"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift.TestModule", "Box"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Box"),
                MetadataAccessor = "$s10TestModule3BoxCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class,
            });
        widget.Properties.Add(TestDecls.Property("held", new NamedTypeSpec("Swift.String")));
        var property = CreateExtProperty("held", "public var held: TestModule.Box<TestModule.Widget> { get }");

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", property), typeDatabase, ctx);

        Assert.Empty(skipped);
        Assert.Contains("__sbwSelf.held as TestModule.Box<TestModule.Widget>)", Wrappers(ctx));
    }

    [Fact]
    public void ExtensionGetter_BesideTheConformersPropertyOfAnotherType_ReadsTheExtensionsProperty()
    {
        // An unannotated `receiver.link` resolves to the conformer's own String property, whose
        // result would then be handed to C# as the extension's class.
        var (moduleDecl, widget, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        widget.Properties.Add(TestDecls.Property("link", new NamedTypeSpec("Swift.String")));
        var property = CreateExtProperty("link", "public var link: TestModule.Widget { get }");

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", property), typeDatabase, ctx);

        Assert.Empty(skipped);
        Assert.Single(widget.Methods, m => m.IsExtensionPropertyGetter);
        Assert.Contains("__sbwSelf.link as TestModule.Widget)", Wrappers(ctx));
    }

    // ─── Mutating getters ────────────────────────────────────────────

    [Fact]
    public void MutatingGetter_OnAStructConformer_WritesTheReceiverBack()
    {
        var (moduleDecl, _, typeDatabase) = CreateStructSetup("TestModule", "Thing", "Gadget");
        var property = CreateExtProperty("tick", "public var tick: Swift.Int32 { mutating get set }", hasSetter: true);
        property.IsMutating = true;

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", property), typeDatabase, ctx);

        Assert.Empty(skipped);
        var wrappers = Wrappers(ctx);
        // The getter runs in place on the caller's buffer, so the mutation it makes is the caller's.
        Assert.Contains("self_.assumingMemoryBound(to: TestModule.Thing.self).pointee.tick as Swift.Int32", wrappers);
    }

    [Fact]
    public void MutatingMember_OnAClassConformer_ReachesTheReceiverThroughAVariable()
    {
        var (moduleDecl, _, typeDatabase) = CreateSetup("TestModule", "Widget", "Gadget");
        var property = CreateExtProperty("tick", "public var tick: Swift.Int32 { mutating get }");
        property.IsMutating = true;

        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", property), typeDatabase, ctx);

        Assert.Empty(skipped);
        var wrappers = Wrappers(ctx);
        Assert.Contains("var __sbwSelf = Swift.Unmanaged<TestModule.Widget>.fromOpaque(self_)", wrappers);
        Assert.DoesNotContain("let __sbwSelf", wrappers);
    }

    // ─── Helpers ─────────────────────────────────────────────────────

    private static int CountOf(string text, string fragment)
    {
        var count = 0;
        for (var at = text.IndexOf(fragment, System.StringComparison.Ordinal); at >= 0;
             at = text.IndexOf(fragment, at + fragment.Length, System.StringComparison.Ordinal))
            count++;
        return count;
    }

    /// <summary>Registers <c>CGPoint</c> as the SDK declares it: a frozen struct.</summary>
    private static void RegisterGeometry(TypeDatabase typeDatabase)
    {
        var geometry = new ModuleTypeDatabase("CoreFoundation", "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation");
        geometry.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("CoreFoundation.CGPoint"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("CoreGraphics", "CGPoint"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("CoreFoundation.CGPoint"),
                MetadataAccessor = "$sSo7CGPointVMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(geometry);
    }

    private static ClassDecl AddClassConformer(ModuleDecl moduleDecl, TypeDatabase typeDatabase, string name, string protocolName)
    {
        var classDecl = CreateClassDecl(name, moduleDecl);
        classDecl.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{name}"),
            SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{protocolName}"),
            ""));
        typeDatabase.RegisterCrossModuleType(
            SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{name}"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName($"Swift.{moduleDecl.Name}", name),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{name}"),
                MetadataAccessor = $"$s10{moduleDecl.Name}{name.Length}{name}CMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class,
            });
        return classDecl;
    }

    private static (ModuleDecl moduleDecl, StructDecl structDecl, TypeDatabase typeDatabase)
        CreateStructSetup(string moduleName, string structName, string protocolName)
    {
        var typeDatabase = CreateStdlibTypeDatabase();
        var testModule = new ModuleTypeDatabase(moduleName, $"/tmp/{moduleName}.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{protocolName}"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName($"Swift.{moduleName}", $"I{protocolName}"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{protocolName}"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Protocol,
            });
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{structName}"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName($"Swift.{moduleName}", structName),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{structName}"),
                MetadataAccessor = $"$s10{moduleName}{structName.Length}{structName}VMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Struct,
            });
        typeDatabase.AddModuleDatabase(testModule);

        var moduleDecl = CreateModuleDecl(moduleName);
        var structDecl = new StructDecl
        {
            Name = structName,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{structName}"),
            MangledName = $"$s10{moduleName}{structName.Length}{structName}VN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            IsFrozen = false,
            MetadataAccessor = $"$s10{moduleName}{structName.Length}{structName}VMa",
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
        };
        moduleDecl.Types.Add(structDecl);
        structDecl.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{structName}"),
            SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{protocolName}"),
            ""));
        return (moduleDecl, structDecl, typeDatabase);
    }
}
