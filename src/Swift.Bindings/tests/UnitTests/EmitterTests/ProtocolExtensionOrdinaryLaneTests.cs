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
/// Protocol-extension members on a non-generic conformer ride the ordinary <c>@_cdecl</c> method
/// wrapper: the shapes an ordinary method of the conformer binds (a String argument or result, an
/// array result, an optional closure, a throwing member, an inout argument) bind here too, the
/// declared Swift defaults reach the bound member, and a shape the ordinary wrapper or the ordinary
/// member gates refuse is declined with that reason before any wrapper is written.
/// </summary>
[Collection("ReportCollector")]
public class ProtocolExtensionOrdinaryLaneTests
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

    private static (MethodDecl Method, string Wrappers) BindOnClass(string name, string rawSignature, bool returnsSelf = false)
    {
        var (moduleDecl, widget, typeDatabase) = CreateClassConformer();
        var member = CreateExtMethod(name, rawSignature);
        member.ReturnsSelf = returnsSelf;
        var ctx = new ModuleEmissionContext();
        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", member), typeDatabase, ctx);
        Assert.True(skipped.Count == 0, string.Join("; ", skipped.Select(s => $"{s.Reason}: {s.Details}")));
        return (Assert.Single(widget.Methods), Wrappers(ctx));
    }

    [Fact]
    public void StringParameter_IsBoundThroughTheCdeclWrapper()
    {
        var (method, wrappers) = BindOnClass("title", "public func title(_ text: Swift.String) -> Self", returnsSelf: true);

        Assert.True(method.UsesCdeclMethodWrapper);
        Assert.StartsWith("SBW_", method.MangledName);
        Assert.Contains($"@_cdecl(\"{method.MangledName}\")", wrappers);
        // The String is rebuilt from the words the managed side passes, as an ordinary method's is.
        Assert.Contains("Swift.String.self", wrappers);
        Assert.Contains(".title(", wrappers);
    }

    [Fact]
    public void StringResult_TravelsThroughTheUtf8SliceBuffer()
    {
        var (method, wrappers) = BindOnClass("finish", "public func finish(_ label: Swift.String) -> Swift.String");

        Assert.True(method.UsesCdeclMethodWrapper);
        Assert.Contains("_ resultPtr: Swift.UnsafeMutableRawPointer", wrappers);
        Assert.Contains("SBW_Utf8Slice", wrappers);
    }

    [Fact]
    public void ArrayResult_IsWrittenIntoTheResultBuffer()
    {
        var (method, wrappers) = BindOnClass("collectedTags", "public func collectedTags() -> [Swift.String]");

        Assert.True(method.UsesCdeclMethodWrapper);
        Assert.Contains("_ resultPtr: Swift.UnsafeMutableRawPointer", wrappers);
        Assert.Contains("resultPtr.initializeMemory(as: Swift.Array<Swift.String>.self", wrappers);
        // The call names the bound result, so a same-named member of another type cannot win.
        Assert.Contains("as Swift.Array<Swift.String>)", wrappers);
    }

    [Fact]
    public void OptionalClosureParameter_CrossesAsAFunctionPointerAndContext()
    {
        var (method, wrappers) = BindOnClass("onSuccess",
            "public func onSuccess(_ action: ((Swift.Int32) -> Swift.Void)?) -> Self", returnsSelf: true);

        Assert.True(method.UsesCdeclMethodWrapper);
        // The managed side lowers the closure as an ordinary method's closure: pointer + context.
        Assert.True(method.HasClosureParams);
        Assert.True(method.HasCdeclClosureMarshalling);
        Assert.Contains("FuncPtr: Swift.UnsafeMutableRawPointer?", wrappers);
        Assert.Contains("Context: Swift.UnsafeMutableRawPointer?", wrappers);
    }

    [Fact]
    public void ThrowingMember_ReportsItsErrorThroughTheErrorSlot()
    {
        var (method, wrappers) = BindOnClass("sealTags", "public func sealTags(_ suffix: Swift.String) throws -> [Swift.String]");

        Assert.True(method.Throws);
        Assert.True(method.UsesCdeclMethodWrapper);
        Assert.StartsWith("SBW_", method.MangledName);
        Assert.Contains("_ errorOut: Swift.UnsafeMutablePointer<Swift.UnsafeMutableRawPointer?>", wrappers);
        Assert.Contains("try (__sbwSelf.sealTags(", wrappers);
        Assert.DoesNotContain("@_silgen_name", wrappers);
    }

    [Fact]
    public void ParameterNamedLikeTheReceiver_ReachesTheCallUnshadowed()
    {
        var (_, wrappers) = BindOnClass("attach", "public func attach(instance: Swift.Int32) -> Swift.Int32");

        // The argument, not the conformer, is what the call passes.
        Assert.Contains(".attach(instance: instance)", wrappers);
        Assert.DoesNotContain("let instance =", wrappers);
        Assert.DoesNotContain("var instance =", wrappers);
    }

    [Fact]
    public void ParameterNamedLikeTheReceiverLocal_ReachesTheCallUnshadowed()
    {
        const string parameterName = "__sbwSelf";
        var (_, wrappers) = BindOnClass("blend", $"public func blend({parameterName}: Swift.Int32) -> Swift.Int32");

        // The receiver local keeps its name and the argument travels under its own binding, so the
        // call passes the argument rather than the conformer the local holds.
        Assert.Contains("let __sbwSelf = ", wrappers);
        var call = wrappers.Split('\n').Single(l => l.Contains(".blend("));
        Assert.DoesNotContain($"{parameterName}: {parameterName})", call);
        Assert.Matches($@"__sbwSelf\.blend\({parameterName}: [A-Za-z_][A-Za-z0-9_]*\)", call);
    }

    [Fact]
    public void InoutParameter_IsWrittenBack()
    {
        var (method, wrappers) = BindOnClass("bump", "public func bump(_ value: inout Swift.Int32)");

        var parameter = method.CSSignature[1];
        Assert.True(parameter.IsInOut);
        Assert.Contains("defer {", wrappers);
        Assert.Contains("&", wrappers);
    }

    [Fact]
    public void DeclaredDefaults_ReachTheBoundMember()
    {
        var (method, _) = BindOnClass("describe",
            "public func describe(prefix: Swift.String, count: Swift.Int32 = 3, uppercase: Swift.Bool = false) -> Swift.String");

        var parameters = method.CSSignature.Skip(1).ToList();
        Assert.False(parameters[0].HasDefaultArg);
        Assert.True(parameters[1].HasDefaultArg);
        Assert.Equal("3", parameters[1].SwiftDefaultExpression);
        Assert.True(parameters[2].HasDefaultArg);
        Assert.Equal("false", parameters[2].SwiftDefaultExpression);
    }

    [Fact]
    public void DeclaredDefaultWithoutAManagedLiteral_IsCarriedVerbatim()
    {
        var (method, _) = BindOnClass("pad",
            "public func pad(_ text: Swift.String, insets: Swift.Double = .pi) -> Swift.String");

        var insets = method.CSSignature[2];
        Assert.True(insets.HasDefaultArg);
        Assert.Equal(".pi", insets.SwiftDefaultExpression);
    }

    [Fact]
    public void ParameterModifiers_ReadDefaultsAndInoutPerParameter()
    {
        var member = CreateExtMethod("mix",
            "public func mix(_ a: Swift.String = \"x, y\", b: inout Swift.Int32, c: @escaping () -> Swift.Void = { })");

        var modifiers = ProtocolExtensionEmitter.ParseParameterModifiers(member);

        Assert.Equal(3, modifiers.Count);
        Assert.Equal("\"x, y\"", modifiers[0].DefaultExpression);
        Assert.False(modifiers[0].IsInOut);
        Assert.Null(modifiers[1].DefaultExpression);
        Assert.True(modifiers[1].IsInOut);
        Assert.Equal("{ }", modifiers[2].DefaultExpression);
    }

    [Fact]
    public void MutatingMemberOnAStructConformer_RunsInPlaceOnTheCallersBuffer()
    {
        var (moduleDecl, thing, typeDatabase) = CreateStructConformer();
        var member = CreateExtMethod("reset", "public mutating func reset(to label: Swift.String)");
        member.IsMutating = true;
        var ctx = new ModuleEmissionContext();

        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", member), typeDatabase, ctx);

        Assert.Empty(skipped);
        Assert.Single(thing.Methods);
        Assert.Contains("self_.assumingMemoryBound(to: TestModule.Thing.self).pointee.reset(", Wrappers(ctx));
    }

    [Fact]
    public void ShapeTheOrdinaryWrapperRefuses_IsDeclinedNamingThatRefusal()
    {
        var (moduleDecl, widget, typeDatabase) = CreateClassConformer();
        var member = CreateExtMethod("first", "public func first(_ values: Swift.Int32...) -> Swift.Int32");
        var ctx = new ModuleEmissionContext();

        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", member), typeDatabase, ctx);

        var item = Assert.Single(skipped);
        Assert.Contains("variadic", item.Details);
        Assert.Empty(widget.Methods);
        Assert.Empty(ctx.ProtocolExtSwiftWrapperLines);
    }

    [Fact]
    public void MemberTheOrdinaryMemberGatesRefuse_IsDeclinedBeforeItsWrapperIsWritten()
    {
        // An ordinary method returning a stream is refused by the member gates; the injected one
        // is refused the same way, and no wrapper is left behind for a member nothing declares.
        var (moduleDecl, widget, typeDatabase) = CreateClassConformer();
        var member = CreateExtMethod("updates", "public func updates() -> _Concurrency.AsyncStream<Swift.Int32>");
        var ctx = new ModuleEmissionContext();

        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", member), typeDatabase, ctx);

        Assert.Single(skipped);
        Assert.Empty(widget.Methods);
        Assert.Empty(ctx.ProtocolExtSwiftWrapperLines);
    }

    [Fact]
    public void DefaultOnAMemberOutsideTheOrdinaryLane_StaysARequiredArgument()
    {
        // A Foundation.Data argument keeps the @_silgen_name wrapper, which declares and forwards
        // every parameter: the managed side must pass every one too, a #line default included.
        var (moduleDecl, widget, typeDatabase) = CreateClassConformer();
        var member = CreateExtMethod("read",
            "public func read(_ data: Foundation.Data, line: Swift.UInt = #line, value: Swift.Int32) -> Swift.Int32");
        var ctx = new ModuleEmissionContext();

        Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", member), typeDatabase, ctx);

        var method = Assert.Single(widget.Methods);
        Assert.DoesNotContain("SBW_", method.MangledName);
        Assert.All(method.CSSignature.Skip(1), argument => Assert.False(argument.HasDefaultArg));
    }

    [Fact]
    public void MutatingMemberWithADefault_ShortenedOverloadCallsItOnAMutableReceiver()
    {
        var (moduleDecl, thing, typeDatabase) = CreateStructConformer();
        var member = CreateExtMethod("pad", "public mutating func pad(_ text: Swift.String, by: Swift.Double = .pi) -> Swift.String");
        member.IsMutating = true;
        var ctx = new ModuleEmissionContext();
        Assert.Empty(Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", member), typeDatabase, ctx));
        var method = Assert.Single(thing.Methods);

        Assert.Contains("public mutating func", EmitShortenedOverloads(method, typeDatabase, ctx));
    }

    [Fact]
    public void OverloadsDifferingOnlyInsideAnOptionalCallback_EachBindWithASymbolOfItsOwn()
    {
        var (moduleDecl, widget, typeDatabase) = CreateClassConformer();
        var ints = CreateExtMethod("on", "public func on(_ callback: ((Swift.Int32) -> Swift.Void)?)");
        var strings = CreateExtMethod("on", "public func on(_ callback: ((Swift.String) -> Swift.Void)?)");
        var ctx = new ModuleEmissionContext();

        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", ints, strings), typeDatabase, ctx);

        Assert.True(skipped.Count == 0, string.Join("; ", skipped.Select(s => $"{s.Reason}: {s.Details}")));
        Assert.Equal(2, widget.Methods.Count);
        Assert.Equal(2, widget.Methods.Select(m => m.MangledName).Distinct().Count());
    }

    [Fact]
    public void LabelThatLooksLikeAKeywordEscape_IsCalledAsSwiftSpellsIt()
    {
        var (_, wrappers) = BindOnClass("tag", "public func tag(_class: Swift.Int32) -> Swift.Int32");

        Assert.Contains(".tag(_class: ", wrappers);
    }

    [Fact]
    public void OptionalSelfResult_IsNamedAsTheConformer()
    {
        var (method, wrappers) = BindOnClass("copyIfNeeded", "public func copyIfNeeded() -> Self?");

        Assert.Equal("Swift.Optional<TestModule.Widget>", method.CSSignature[0].SwiftTypeSpec.ToString());
        Assert.Contains("as Swift.Optional<TestModule.Widget>", wrappers);
        Assert.DoesNotContain("Self>", wrappers);
    }

    [Fact]
    public void SelfArgumentOnANonFinalClassConformer_IsDeclinedNamingWhy()
    {
        var (moduleDecl, widget, typeDatabase) = CreateClassConformer();
        var member = CreateExtMethod("merge", "public func merge(_ other: Self) -> Swift.Int32");
        var ctx = new ModuleEmissionContext();

        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", member), typeDatabase, ctx);

        var item = Assert.Single(skipped);
        Assert.Contains("dynamic type", item.Details);
        Assert.Empty(widget.Methods);
        Assert.Empty(ctx.ProtocolExtSwiftWrapperLines);
    }

    [Fact]
    public void SelfArgumentOnAStructConformer_IsReadAsTheConformer()
    {
        var (moduleDecl, thing, typeDatabase) = CreateStructConformer();
        var member = CreateExtMethod("merge", "public func merge(_ other: Self, extra: Swift.Optional<Self>) -> Swift.Int32");
        var ctx = new ModuleEmissionContext();

        Assert.Empty(Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", member), typeDatabase, ctx));

        var method = Assert.Single(thing.Methods);
        Assert.Equal("TestModule.Thing", method.CSSignature[1].SwiftTypeSpec.ToString());
        Assert.Equal("Swift.Optional<TestModule.Thing>", method.CSSignature[2].SwiftTypeSpec.ToString());
        Assert.DoesNotContain("Self", Wrappers(ctx).Replace("self_", "").Replace("__sbwSelf", ""));
    }

    [Fact]
    public void CallerLocationDefault_IsLeftToSwift()
    {
        var (_, wrappers) = BindOnClass("probe", "public func probe(value: Swift.Int32, line: Swift.UInt = #line) -> Swift.Int32");

        Assert.Contains(".probe(value: ", wrappers);
        Assert.DoesNotContain("line:", wrappers);
    }

    [Fact]
    public void CallerLocationDefaultASiblingWouldTakeTheCallWithout_IsDeclinedNamingTheSibling()
    {
        // `probe(value: v)` would reach the conformer's own probe(value:using:), and a written-out
        // #line evaluates at its own token, so nothing keeps the call on the extension member.
        var (moduleDecl, widget, typeDatabase) = CreateClassConformer();
        AddConformerMethod(widget, "probe", ("value", "Swift.Int32", null), ("using", "Swift.String", "\"x\""));
        var member = CreateExtMethod("probe", "public func probe(value: Swift.Int32, line: Swift.UInt = #line) -> Swift.Int32");
        var ctx = new ModuleEmissionContext();

        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", member), typeDatabase, ctx);

        var row = Assert.Single(skipped);
        Assert.Equal(SkipReason.AmbiguousSwiftOverloadCall, row.Reason);
        Assert.Contains("probe(value:using:)", row.Details);
        Assert.Empty(ctx.ProtocolExtSwiftWrapperLines);
    }

    [Fact]
    public void CallerLocationDefaultBesideAConformerMemberNeedingMoreDefaults_IsDeclinedNamingTheSibling()
    {
        // `probe()` reaches the conformer's own probe(using:extra:): Swift ranks a member the
        // conformer declares above a protocol extension's, however many defaults it fills.
        var (moduleDecl, widget, typeDatabase) = CreateClassConformer();
        AddConformerMethod(widget, "probe", ("using", "Swift.String", "\"x\""), ("extra", "Swift.Int", "0"));
        var member = CreateExtMethod("probe", "public func probe(line: Swift.UInt = #line) -> Swift.Int32");
        var ctx = new ModuleEmissionContext();

        var skipped = Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", member), typeDatabase, ctx);

        var row = Assert.Single(skipped);
        Assert.Equal(SkipReason.AmbiguousSwiftOverloadCall, row.Reason);
        Assert.Contains("probe(using:extra:)", row.Details);
        Assert.Empty(ctx.ProtocolExtSwiftWrapperLines);
    }

    [Fact]
    public void PortableCallerLocationDefault_IsSpelledOutWhenASiblingWouldTakeTheCallWithout()
    {
        var (moduleDecl, widget, typeDatabase) = CreateClassConformer();
        AddConformerMethod(widget, "probe", ("value", "Swift.Int32", null), ("using", "Swift.String", "\"x\""));
        var member = CreateExtMethod("probe", "public func probe(value: Swift.Int32, file: Swift.StaticString = #file) -> Swift.Int32");
        var ctx = new ModuleEmissionContext();

        Assert.Empty(Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", member), typeDatabase, ctx));

        Assert.Contains(", file: #file)", Wrappers(ctx));
    }

    [Fact]
    public void MutatingMemberWithADefaultOnAClassConformer_ShortenedOverloadCallsItOnAMutableReference()
    {
        var (moduleDecl, widget, typeDatabase) = CreateClassConformer();
        var member = CreateExtMethod("pad", "public mutating func pad(_ text: Swift.String, by: Swift.Double = .pi) -> Swift.String");
        member.IsMutating = true;
        var ctx = new ModuleEmissionContext();
        Assert.Empty(Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", member), typeDatabase, ctx));

        var swift = EmitShortenedOverloads(Assert.Single(widget.Methods), typeDatabase, ctx);

        Assert.DoesNotContain("mutating func", swift);
        Assert.Contains("var __sbwMutableSelf = self", swift);
        Assert.Contains("__sbwMutableSelf.pad(", swift);
    }

    [Fact]
    public void LabelThatLooksLikeAKeywordEscape_IsCalledAsSwiftSpellsItFromTheShortenedOverload()
    {
        var (moduleDecl, widget, typeDatabase) = CreateClassConformer();
        var member = CreateExtMethod("tag", "public func tag(_class: Swift.Int32, by: Swift.Double = .pi) -> Swift.Int32");
        var ctx = new ModuleEmissionContext();
        Assert.Empty(Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", member), typeDatabase, ctx));

        var swift = EmitShortenedOverloads(Assert.Single(widget.Methods), typeDatabase, ctx);

        Assert.Contains(".tag(_class: ", swift);
    }

    [Theory]
    [InlineData("TestModule.Box<Self>.Nested", "TestModule.Box<TestModule.Thing>.Nested")]
    [InlineData("TestModule.Box<Swift.Int32>.Inner<Self>", "TestModule.Box<Swift.Int32>.Inner<TestModule.Thing>")]
    [InlineData("Swift.Optional<Self>", "Swift.Optional<TestModule.Thing>")]
    public void NestedSelf_IsReplacedWithoutLosingTheNestedSegment(string declared, string expected)
    {
        var rewritten = ProtocolExtensionEmitter.SubstituteSelf(TypeSpecParser.Parse(declared)!, "TestModule.Thing");

        Assert.Equal(expected, rewritten?.ToString());
    }

    [Theory]
    [InlineData("TestModule.Box<Self.Element>.Inner<Self>", "TestModule.Box<Swift.Int32>.Inner<Self>")]
    [InlineData("TestModule.Box<Swift.Int32>.Inner<Self.Element>", "TestModule.Box<Swift.Int32>.Inner<Swift.Int32>")]
    [InlineData("TestModule.Box<Self.Element>.Nested", "TestModule.Box<Swift.Int32>.Nested")]
    public void AssociatedTypeInAGenericArgument_IsResolvedWithoutLosingTheNestedSegment(string declared, string expected)
    {
        var (moduleDecl, widget, _) = CreateClassConformer();
        moduleDecl.ConformanceGraph.AddWitness("TestModule.Widget", "TestModule.Gadget", "Element", new NamedTypeSpec("Swift.Int32"));

        var resolved = ProtocolExtensionEmitter.ResolveSelfElement(TypeSpecParser.Parse(declared)!, widget,
            moduleDecl.ConformanceGraph, "TestModule.Gadget");

        Assert.Equal(expected, resolved.ToString());
    }

    [Fact]
    public void MutatingPropertyGetter_KeepsItsGetterName()
    {
        var (moduleDecl, thing, typeDatabase) = CreateStructConformer();
        var property = CreateExtProperty("tick", "public var tick: Swift.Int32 { mutating get set }", hasSetter: true);
        property.IsMutating = true;

        Assert.Empty(Inject(moduleDecl, CreateExtensionMethodDict("TestModule.Gadget", property), typeDatabase, new ModuleEmissionContext()));

        var getter = Assert.Single(thing.Methods, m => m.IsExtensionPropertyGetter);
        Assert.Equal("GetTick", NameProvider.GetPublicMethodName(PublicMethodNameContext.ForMethod(getter, null)));
    }

    private static void AddConformerMethod(ClassDecl conformer, string name, params (string Label, string Type, string? Default)[] parameters)
    {
        var method = TestDecls.Method(name, returnType: new NamedTypeSpec("Swift.Int32"), module: "TestModule",
            parameters: parameters.Select(p =>
            {
                var arg = TestDecls.Param(p.Label, new NamedTypeSpec(p.Type), hasDefault: p.Default != null);
                arg.SwiftDefaultExpression = p.Default;
                return arg;
            }));
        method.ParentDecl = conformer;
        method.ModuleDecl = conformer.ModuleDecl;
        foreach (var arg in method.CSSignature)
            arg.ParentDecl = method;
        conformer.Methods.Add(method);
    }

    private static string EmitShortenedOverloads(MethodDecl method, TypeDatabase typeDatabase, ModuleEmissionContext ctx)
    {
        var swift = new System.IO.StringWriter();
        DefaultParameterOverloadEmitter.TryEmitOverloads(
            new CSharpWriter(new System.IO.StringWriter()), new SwiftWriter(swift),
            new MethodEnvironment(method, typeDatabase), Logger, ctx);
        return swift.ToString();
    }

    private static void RegisterTestType(ModuleTypeDatabase module, string name, TypeRecordKind kind, string accessor, TypeRecordFlags flags)
        => module.RegisterType(
            SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift.TestModule", kind == TypeRecordKind.Protocol ? $"I{name}" : name),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
                MetadataAccessor = accessor,
                Flags = flags,
                Kind = kind,
            });

    private static (ModuleDecl, ClassDecl, TypeDatabase) CreateClassConformer()
    {
        var typeDatabase = CreateStdlibTypeDatabase();
        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        RegisterTestType(testModule, "Gadget", TypeRecordKind.Protocol, "", TypeRecordFlags.None);
        RegisterTestType(testModule, "Widget", TypeRecordKind.Class, "$s10TestModule6WidgetCMa", TypeRecordFlags.RequiresMemoryManagement);
        typeDatabase.AddModuleDatabase(testModule);

        var moduleDecl = CreateModuleDecl("TestModule");
        var widget = CreateClassDecl("Widget", moduleDecl);
        widget.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Widget"),
            SwiftTypeName.FromModuleQualifiedName("TestModule.Gadget"),
            ""));
        return (moduleDecl, widget, typeDatabase);
    }

    private static (ModuleDecl, StructDecl, TypeDatabase) CreateStructConformer()
    {
        var typeDatabase = CreateStdlibTypeDatabase();
        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        RegisterTestType(testModule, "Gadget", TypeRecordKind.Protocol, "", TypeRecordFlags.None);
        RegisterTestType(testModule, "Thing", TypeRecordKind.Struct, "$s10TestModule5ThingVMa", TypeRecordFlags.None);
        typeDatabase.AddModuleDatabase(testModule);

        var moduleDecl = CreateModuleDecl("TestModule");
        var structDecl = new StructDecl
        {
            Name = "Thing",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Thing"),
            MangledName = "$s10TestModule5ThingVN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            IsFrozen = false,
            MetadataAccessor = "$s10TestModule5ThingVMa",
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
        };
        structDecl.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Thing"),
            SwiftTypeName.FromModuleQualifiedName("TestModule.Gadget"),
            ""));
        moduleDecl.Types.Add(structDecl);
        return (moduleDecl, structDecl, typeDatabase);
    }
}
