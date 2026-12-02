// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

public class NativeIntOverloadEmitterTests
{
    [Fact]
    public void TryEmitOverload_SingleNintParam_EmitsIntOverload()
    {
        var method = CreateMethod("skip", MethodType.Instance,
            returnType: "Swift.Int",
            ("count", "Swift.Int"));

        var output = EmitMethodOverload(method);

        // Return type stays as nint — narrowing method returns would change overload resolution
        // and silently truncate 64-bit values when callers use int literals.
        Assert.Contains("Skip(int count) => Skip((nint)count);", output);
    }

    [Theory]
    [InlineData(false, false, "TestClass.TestClass(int)", "(nint)")]
    [InlineData(true, false, "TestClass.TryCreate(int,out TestClass)", "(nint)")]
    // This fixture's database spells Swift.Int as System.IntPtr; the forwarder copies the primary's
    // spelling of every parameter it does not narrow, so its key matches the primary's either way.
    [InlineData(false, true, "TestClass.TestClass(int,ref System.IntPtr)", "(nint,ref System.IntPtr)")]
    public void TryEmitOverload_Constructor_RecordsTheForwarderAsTheForwarderItIs(bool failable, bool inoutSeed, string key, string target)
    {
        // `TestClass(int)` forwards to `init(count: Int)`; a newer SDK's `init(count: Int32)` would
        // take that C# signature with the same labels, so the Swift declaration record must tell the
        // forwarder from a declaration the package merge would otherwise read as unchanged. It is
        // keyed as the member it declares (a failable factory's with its `out` result, as the primary
        // factory records it) and names the C# parameter list it calls.
        // An inout parameter is declared `ref`, and the primary constructor records it so.
        var method = inoutSeed
            ? CreateMethod("init", MethodType.Instance, returnType: TupleTypeSpec.Empty, ("count", "Swift.Int"), ("seed", "Swift.Int"))
            : CreateMethod("init", MethodType.Instance, returnType: TupleTypeSpec.Empty, ("count", "Swift.Int"));
        if (inoutSeed)
            method.CSSignature[2].IsInOut = true;
        method.IsConstructor = true;
        method.IsFailable = failable;
        var context = new ModuleEmissionContext();

        var output = EmitMethodOverload(method, env =>
        {
            env.EmissionContext = context;
            env.EmittedProjectedSignatures = new HashSet<string>(StringComparer.Ordinal);
        });

        Assert.Contains(failable ? "public static bool TryCreate(int count, out TestClass result)" : "public TestClass(int count", output);
        var (recorded, swift) = Assert.Single(context.SwiftMemberDeclarations);
        Assert.Equal(key, recorded);
        Assert.Equal(SwiftDeclarationMapEmitter.DescribeForwarder(
            inoutSeed ? "init TestModule.TestClass.init(count:seed:)" : "init TestModule.TestClass.init(count:)", target), swift);
        Assert.NotEqual(SwiftDeclarationMapEmitter.Describe(method), swift);
    }

    [Theory]
    [InlineData(false, "TestClass.Skip(int)", "(nint)")]
    // The forwarder `Skip(int, ref nint)` is the signature a newer SDK's `skip(count: Int32, seed: inout
    // Int)` declares, and the primary method records that one with its `ref`; keyed without it, the two
    // rows never meet and the merge misses the move.
    [InlineData(true, "TestClass.Skip(int,ref System.IntPtr)", "(nint,ref System.IntPtr)")]
    public void TryEmitOverload_Method_RecordsTheForwarderUnderTheSignatureItDeclares(bool inoutSeed, string key, string target)
    {
        var method = inoutSeed
            ? CreateMethod("skip", MethodType.Instance, returnType: TupleTypeSpec.Empty, ("count", "Swift.Int"), ("seed", "Swift.Int"))
            : CreateMethod("skip", MethodType.Instance, returnType: TupleTypeSpec.Empty, ("count", "Swift.Int"));
        if (inoutSeed)
            method.CSSignature[2].IsInOut = true;
        var context = new ModuleEmissionContext();

        var output = EmitMethodOverload(method, env =>
        {
            env.EmissionContext = context;
            env.EmittedProjectedSignatures = new HashSet<string>(StringComparer.Ordinal);
        });

        Assert.Contains(inoutSeed ? "Skip(int count, ref System.IntPtr seed)" : "Skip(int count)", output);
        var (recorded, swift) = Assert.Single(context.SwiftMemberDeclarations);
        Assert.Equal(key, recorded);
        Assert.Equal(SwiftDeclarationMapEmitter.DescribeForwarder(
            inoutSeed ? "func TestModule.TestClass.skip(count:seed:)" : "func TestModule.TestClass.skip(count:)", target), swift);
    }

    [Fact]
    public void TryEmitOverload_SingleNuintParam_EmitsUintOverload()
    {
        var method = CreateMethod("index", MethodType.Instance,
            returnType: "Swift.UInt",
            ("position", "Swift.UInt"));

        var output = EmitMethodOverload(method);

        // Return type stays as nuint — same overload resolution safety
        Assert.Contains("Index(uint position) => Index((nuint)position);", output);
    }

    [Fact]
    public void TryEmitOverload_MultipleNintParams_EmitsOverloadForAll()
    {
        var method = CreateMethod("limit", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("count", "Swift.Int"), ("offset", "Swift.Int"));

        var output = EmitMethodOverload(method);

        Assert.Contains("public void Limit(int count, int offset) => Limit((nint)count, (nint)offset);", output);
    }

    [Fact]
    public void TryEmitOverload_MixedParams_OnlyConvertsNintParams()
    {
        var method = CreateMethod("setItem", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("name", "Swift.String"), ("index", "Swift.Int"));

        var output = EmitMethodOverload(method);

        Assert.Contains("int index", output);
        Assert.Contains("string name", output);
        Assert.Contains("(nint)index", output);
        Assert.DoesNotContain("(nint)name", output);
    }

    [Fact]
    public void TryEmitOverload_NoNintParams_EmitsNothing()
    {
        var method = CreateMethod("getName", MethodType.Instance,
            returnType: "Swift.String",
            ("id", "Swift.String"));

        var output = EmitMethodOverload(method);

        Assert.Equal(string.Empty, output);
    }

    [Fact]
    public void TryEmitOverload_StaticMethod_IncludesStaticModifier()
    {
        var method = CreateMethod("create", MethodType.Static,
            returnType: TupleTypeSpec.Empty,
            ("count", "Swift.Int"));

        var output = EmitMethodOverload(method);

        Assert.Contains("public static void Create(int count)", output);
    }

    [Fact]
    public void TryEmitOverload_ModuleLevelFunction_IncludesStaticModifier()
    {
        // A free function carries MethodType.Instance but is emitted static, so an overload keyed
        // only on MethodType lands as an instance method on the free-function holder class —
        // compiling, but unreachable through the type name every consumer calls it by.
        var method = CreateMethod("takeCount", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("count", "Swift.Int"));
        method.ParentDecl = method.ModuleDecl;

        var output = EmitMethodOverload(method);

        Assert.Contains("public static void TakeCount(int count)", output);
    }

    [Fact]
    public void TryEmitOverload_Constructor_EmitsChainingIntOverload()
    {
        // A constructor taking Swift.Int must accept the same idiomatic range the narrowed
        // `int` property reading that value back accepts — otherwise a value a consumer can
        // construct with is not one they can read.
        var method = CreateMethod("init", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("count", "Swift.Int"));
        method.IsConstructor = true;

        var output = EmitMethodOverload(method);

        Assert.Contains("public TestClass(int count) : this((nint)count) { }", output);
        // A constructor has no return type to declare and nothing to return.
        Assert.DoesNotContain("=>", output);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void TryEmitOverload_Constructor_RecordsTheChainedConstructorAndTheNarrowedPositions(bool failable, bool recorded)
    {
        // A class override bridge lists the chaining constructor beside the one it chains to; a
        // failable initializer's static factory is no constructor a subclass can chain to.
        var method = CreateMethod("init", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("flag", "Swift.Bool"),
            ("count", "Swift.Int"));
        method.IsConstructor = true;
        method.IsFailable = failable;
        var context = new ModuleEmissionContext();

        EmitMethodOverload(method, env => env.EmissionContext = context);

        if (!recorded)
        {
            Assert.Empty(context.NativeIntConstructorForwarders);
            return;
        }
        var (constructor, narrowed) = Assert.Single(context.NativeIntConstructorForwarders);
        Assert.Same(method, constructor);
        Assert.Equal(new[] { 1 }, narrowed);
    }

    [Fact]
    public void TryEmitOverload_Constructor_UnsignedParam_EmitsUintOverload()
    {
        var method = CreateMethod("init", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("sizeLimit", "Swift.UInt"));
        method.IsConstructor = true;

        var output = EmitMethodOverload(method);

        Assert.Contains("public TestClass(uint sizeLimit) : this((nuint)sizeLimit) { }", output);
    }

    [Fact]
    public void TryEmitOverload_FailableConstructor_EmitsForwardingTryCreateOverload()
    {
        // A failable init emits as a static TryCreate factory rather than a constructor. It is
        // still an initializer, so it must offer the same idiomatic 32-bit entry point the plain
        // constructor lane does — forwarding, since there is no constructor to chain to.
        var method = CreateMethod("init", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("count", "Swift.Int"));
        method.IsConstructor = true;
        method.IsFailable = true;

        var output = EmitMethodOverload(method);

        Assert.Contains(
            "public static bool TryCreate(int count, out TestClass result) => TryCreate((nint)count, out result);",
            output);
    }

    [Fact]
    public void TryEmitOverload_FailableConstructor_UsesDisambiguatedFactoryName()
    {
        // A failable init whose TryCreate signature collided is recovered under a label-suffixed
        // factory name; the convenience overload has to be declared on THAT name, or it forwards
        // to a member that does not exist.
        var method = CreateMethod("init", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("limit", "Swift.Int"));
        method.IsConstructor = true;
        method.IsFailable = true;

        var output = EmitMethodOverload(method, env => env.FailableFactoryName = "TryCreateWithLimit");

        Assert.Contains(
            "public static bool TryCreateWithLimit(int limit, out TestClass result) => TryCreateWithLimit((nint)limit, out result);",
            output);
    }

    [Fact]
    public void TryEmitOverload_FailableConstructor_NoParameters_EmitsNothing()
    {
        // Nothing narrows, so there is no second entry point to offer — and a bare
        // `TryCreate(out TestClass)` would be a duplicate of the primary factory.
        var method = CreateMethod("init", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("name", "Swift.String"));
        method.IsConstructor = true;
        method.IsFailable = true;

        var output = EmitMethodOverload(method);

        Assert.Equal(string.Empty, output);
    }

    [Fact]
    public void TryEmitOverload_RecoveredInitFactory_EmitsForwardingStaticOverload()
    {
        // A non-failable init whose constructor signature was taken emits as a static
        // `CreateWith…` factory. Same argument: the recovered lane gets the same range.
        var method = CreateMethod("init", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("threshold", "Swift.Int"));
        method.IsConstructor = true;

        var output = EmitMethodOverload(method, env => env.InitFactoryName = "CreateWithThreshold");

        Assert.Contains(
            "public static TestClass CreateWithThreshold(int threshold) => CreateWithThreshold((nint)threshold);",
            output);
        // A factory returns an instance; it must not be emitted as a constructor chain.
        Assert.DoesNotContain(": this(", output);
    }

    [Fact]
    public void TryEmitOverload_RecoveredInitFactory_DoesNotCollideWithConstructorSibling()
    {
        // The recovered factory and the type's constructor are different members, so a sibling
        // constructor with the same narrowed parameter list must not suppress the factory's
        // convenience overload — that would leave one lane reachable with an int and the other not.
        var method = CreateMethod("init", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("threshold", "Swift.Int"));
        method.IsConstructor = true;

        var sibling = CreateMethod("init", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("count", "Swift.Int32")) with
        { MangledName = "$s10TestModule9TestClassC5countACs5Int32V_tcfc" };
        sibling.IsConstructor = true;

        var parentType = (ClassDecl)method.ParentDecl!;
        sibling.ParentDecl = parentType;
        parentType.Methods.Add(method);
        parentType.Methods.Add(sibling);

        var output = EmitMethodOverload(method, env => env.InitFactoryName = "CreateWithThreshold");

        Assert.Contains("CreateWithThreshold(int threshold)", output);
    }

    [Fact]
    public void TryEmitOverload_ConstructorCollidingWithNarrowedSibling_Skips()
    {
        // `init(count: Int32)` already emits `TestClass(int)`; a convenience overload for
        // `init(count: Int)` would be a second declaration of the same signature (CS0111).
        var method = CreateMethod("init", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("count", "Swift.Int"));
        method.IsConstructor = true;

        var sibling = CreateMethod("init", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("count", "Swift.Int32")) with
        { MangledName = "$s10TestModule9TestClassC5countACs5Int32V_tcfc" };
        sibling.IsConstructor = true;

        var parentType = (ClassDecl)method.ParentDecl!;
        sibling.ParentDecl = parentType;
        parentType.Methods.Add(method);
        parentType.Methods.Add(sibling);

        var output = EmitMethodOverload(method);

        Assert.Equal(string.Empty, output);
    }

    [Fact]
    public void TryEmitOverload_DeclinedFailableOverload_LeavesItsSignatureFree()
    {
        // `init?(exact: Int32)` declares `TryCreate(int, out …)` itself, so the convenience overload of
        // `init?(wide: Int)` is declined. It must not keep that signature reserved: the real factory,
        // emitted later, would read it as taken and lose its plain `TryCreate` name to the wide init.
        var method = CreateMethod("init", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("wide", "Swift.Int"));
        method.IsConstructor = true;
        method.IsFailable = true;

        var sibling = CreateMethod("init", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("exact", "Swift.Int32")) with
        { MangledName = "$s10TestModule9TestClassC5exactACSgs5Int32V_tcfc" };
        sibling.IsConstructor = true;
        sibling.IsFailable = true;

        var parentType = (ClassDecl)method.ParentDecl!;
        sibling.ParentDecl = parentType;
        parentType.Methods.Add(method);
        parentType.Methods.Add(sibling);

        var signatures = new HashSet<string>();
        var output = EmitMethodOverload(method, env => env.EmittedProjectedSignatures = signatures);

        Assert.Equal(string.Empty, output);
        Assert.Empty(signatures);
    }

    [Fact]
    public void TryEmitOverload_Accessor_Skips()
    {
        var method = CreateMethod("value_Get", MethodType.Instance,
            returnType: "Swift.Int");
        method.IsAccessor = true;

        var output = EmitMethodOverload(method);

        Assert.Equal(string.Empty, output);
    }

    [Fact]
    public void TryEmitOverload_AsyncMethod_Skips()
    {
        var method = CreateMethod("fetch", MethodType.Instance,
            returnType: "Swift.Int",
            ("count", "Swift.Int"));
        method.IsAsync = true;

        var output = EmitMethodOverload(method);

        Assert.Equal(string.Empty, output);
    }

    [Fact]
    public void TryEmitOverload_MissingExportedSymbol_Skips()
    {
        var method = CreateMethod("broken", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("count", "Swift.Int"));
        method.IsMissingExportedSymbol = true;

        var output = EmitMethodOverload(method);

        Assert.Equal(string.Empty, output);
    }

    [Fact]
    public void TryEmitOverload_MethodWithOwnGenerics_Skips()
    {
        var method = CreateMethod("randomInteger", MethodType.Static,
            returnType: "Swift.Int",
            ("width", "Swift.Int"));
        // Method has its own generic parameter beyond the parent type's
        method.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };

        var output = EmitMethodOverload(method);

        Assert.Equal(string.Empty, output);
    }

    [Fact]
    public void TryEmitOverload_MethodOnGenericType_InheritsParentGenerics()
    {
        // Parent type has 1 generic param, method inherits it (no own generics)
        var moduleDecl = CreateModuleDecl();
        var parentType = CreateClassDecl("Observable", moduleDecl);
        parentType.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "Element", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };

        var method = CreateMethod("skip", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("count", "Swift.Int"));
        method.ParentDecl = parentType;
        // Method inherits parent's generic params
        method.GenericParameters = new List<GenericArgumentDecl>
        {
            new("τ_0_0", "Element", new List<GenericParameterConformance>(), new List<GenericParameterConformance>())
        };

        var output = EmitMethodOverload(method);

        Assert.Contains("public void Skip(int count) => Skip((nint)count);", output);
    }

    [Fact]
    public void TryEmitOverload_UnqualifiedInt_RecognizedFromProtocolExtension()
    {
        // Protocol extension methods parse from swiftinterface → unqualified "Int"
        var method = CreateMethod("take", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("count", "Int"));

        var output = EmitMethodOverload(method);

        Assert.Contains("public void Take(int count) => Take((nint)count);", output);
    }

    [Fact]
    public void TryGetNarrowedType_UnqualifiedInt_ReturnsInt()
    {
        // Bare "Int" / "UInt" reach this path from swiftinterface-parsed protocol extensions.
        Assert.True(NativeIntOverloadEmitter.TryGetNarrowedType(new NamedTypeSpec("Int"), out var narrowed));
        Assert.Equal("int", narrowed);
        Assert.True(NativeIntOverloadEmitter.TryGetNarrowedType(new NamedTypeSpec("UInt"), out var uNarrowed));
        Assert.Equal("uint", uNarrowed);
    }

    [Fact]
    public void TryEmitOverload_DuplicateSignature_SkipsSecond()
    {
        var method1 = CreateMethod("process", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("count", "Swift.Int"));
        var method2 = CreateMethod("process", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("count", "Swift.Int"));

        var typeDb = CreateTypeDatabase();
        var signatures = new HashSet<string>();
        var writer = new StringWriter();
        var csWriter = new CSharpWriter(writer);

        var env1 = new MethodEnvironment(method1, typeDb);
        env1.EmittedProjectedSignatures = signatures;
        NativeIntOverloadEmitter.TryEmitOverload(csWriter, env1);
        var firstOutput = writer.ToString();

        writer = new StringWriter();
        csWriter = new CSharpWriter(writer);
        var env2 = new MethodEnvironment(method2, typeDb);
        env2.EmittedProjectedSignatures = signatures;
        NativeIntOverloadEmitter.TryEmitOverload(csWriter, env2);
        var secondOutput = writer.ToString();

        Assert.NotEmpty(firstOutput);
        Assert.Equal(string.Empty, secondOutput);
    }

    [Fact]
    public void TryEmitIndexerOverload_NintParam_EmitsIntIndexer()
    {
        var subscriptDecl = CreateSubscriptDecl(hasGetter: true, hasSetter: false);
        var paramInfos = new List<(string typeName, string paramName, ITypeProjection? projection)>
        {
            ("nint", "index", null)
        };

        var writer = new StringWriter();
        var csWriter = new CSharpWriter(writer);
        NativeIntOverloadEmitter.TryEmitIndexerOverload(csWriter, subscriptDecl, "string", paramInfos);
        var output = writer.ToString();

        Assert.Contains("public string this[int index] => this[(nint)index];", output);
    }

    [Fact]
    public void TryEmitIndexerOverload_GetterAndSetter_EmitsBlockForm()
    {
        var subscriptDecl = CreateSubscriptDecl(hasGetter: true, hasSetter: true);
        var paramInfos = new List<(string typeName, string paramName, ITypeProjection? projection)>
        {
            ("nint", "index", null)
        };

        var writer = new StringWriter();
        var csWriter = new CSharpWriter(writer);
        NativeIntOverloadEmitter.TryEmitIndexerOverload(csWriter, subscriptDecl, "string", paramInfos);
        var output = writer.ToString();

        Assert.Contains("public string this[int index]", output);
        Assert.Contains("get => this[(nint)index];", output);
        Assert.Contains("set => this[(nint)index] = value;", output);
    }

    [Fact]
    public void TryEmitIndexerOverload_NoNintParams_EmitsNothing()
    {
        var subscriptDecl = CreateSubscriptDecl(hasGetter: true, hasSetter: false);
        var paramInfos = new List<(string typeName, string paramName, ITypeProjection? projection)>
        {
            ("string", "key", null)
        };

        var writer = new StringWriter();
        var csWriter = new CSharpWriter(writer);
        NativeIntOverloadEmitter.TryEmitIndexerOverload(csWriter, subscriptDecl, "string", paramInfos);
        var output = writer.ToString();

        Assert.Equal(string.Empty, output);
    }

    [Fact]
    public void TryEmitIndexerOverload_DuplicateSignature_SkipsSecond()
    {
        var subscriptDecl = CreateSubscriptDecl(hasGetter: true, hasSetter: false);
        var paramInfos1 = new List<(string typeName, string paramName, ITypeProjection? projection)>
        {
            ("nint", "index", null)
        };
        var paramInfos2 = new List<(string typeName, string paramName, ITypeProjection? projection)>
        {
            ("nint", "position", null)
        };
        var emittedKeys = new HashSet<string>();

        var writer1 = new StringWriter();
        var csWriter1 = new CSharpWriter(writer1);
        NativeIntOverloadEmitter.TryEmitIndexerOverload(csWriter1, subscriptDecl, "string", paramInfos1, emittedKeys);

        var writer2 = new StringWriter();
        var csWriter2 = new CSharpWriter(writer2);
        NativeIntOverloadEmitter.TryEmitIndexerOverload(csWriter2, subscriptDecl, "string", paramInfos2, emittedKeys);

        Assert.NotEmpty(writer1.ToString());
        Assert.Equal(string.Empty, writer2.ToString());
    }

    [Fact]
    public void TryEmitIndexerOverload_ExistingIntIndexer_SkipsDuplicate()
    {
        // Simulates the two-pass approach in SubscriptHandler: all primary indexers
        // are emitted first (populating emittedKeys), then convenience overloads are
        // emitted in a second pass. A primary this[int] from subscript(Int32) takes
        // precedence over a convenience this[int] from subscript(Int).
        var subscriptDecl = CreateSubscriptDecl(hasGetter: true, hasSetter: false);
        var paramInfos = new List<(string typeName, string paramName, ITypeProjection? projection)>
        {
            ("nint", "index", null)
        };
        // Pre-populate with "int" to simulate existing subscript(Int32) → this[int]
        var emittedKeys = new HashSet<string> { "int" };

        var writer = new StringWriter();
        var csWriter = new CSharpWriter(writer);
        NativeIntOverloadEmitter.TryEmitIndexerOverload(csWriter, subscriptDecl, "string", paramInfos, emittedKeys);

        Assert.Equal(string.Empty, writer.ToString());
    }

    [Fact]
    public void TryEmitIndexerOverload_PoisonedGetter_MirrorsPoisonInsteadOfForwarding()
    {
        // When the primary this[nint] getter was SB0006-poisoned (its suppressed-proxy read can
        // only throw), the getter emits [Obsolete(error:true)] with a throwing body. A convenience
        // int overload that forwarded `=> this[(nint)index]` would READ that poisoned getter and
        // fail to compile with CS0619. The overload must mirror the poison instead of forwarding.
        var subscriptDecl = CreateSubscriptDecl(hasGetter: true, hasSetter: false);
        var paramInfos = new List<(string typeName, string paramName, ITypeProjection? projection)>
        {
            ("nint", "index", null)
        };
        var emissionContext = new ModuleEmissionContext();
        emissionContext.RecordSubscriptGetterProduceThrow(subscriptDecl);

        var writer = new StringWriter();
        var csWriter = new CSharpWriter(writer);
        NativeIntOverloadEmitter.TryEmitIndexerOverload(
            csWriter, subscriptDecl, "string", paramInfos, emittedIndexerKeys: null, emissionContext);
        var output = writer.ToString();

        Assert.Contains("public string this[int index]", output);
        Assert.Contains("DiagnosticId = \"SB0006\"", output);
        Assert.Contains("get => throw new NotSupportedException(", output);
        // Must NOT forward into the poisoned primary getter (would be CS0619).
        Assert.DoesNotContain("get => this[(nint)index];", output);
        Assert.DoesNotContain("=> this[(nint)index];", output);
    }

    [Fact]
    public void TryEmitIndexerOverload_PoisonedGetterWithSetter_ThrowsGetterButKeepsSetterForward()
    {
        // A poisoned getter alongside a usable setter: the getter must mirror the poison (throw),
        // but the setter is still functional and should forward normally into the primary setter.
        var subscriptDecl = CreateSubscriptDecl(hasGetter: true, hasSetter: true);
        var paramInfos = new List<(string typeName, string paramName, ITypeProjection? projection)>
        {
            ("nint", "index", null)
        };
        var emissionContext = new ModuleEmissionContext();
        emissionContext.RecordSubscriptGetterProduceThrow(subscriptDecl);

        var writer = new StringWriter();
        var csWriter = new CSharpWriter(writer);
        NativeIntOverloadEmitter.TryEmitIndexerOverload(
            csWriter, subscriptDecl, "string", paramInfos, emittedIndexerKeys: null, emissionContext);
        var output = writer.ToString();

        Assert.Contains("DiagnosticId = \"SB0006\"", output);
        Assert.Contains("get => throw new NotSupportedException(", output);
        Assert.Contains("set => this[(nint)index] = value;", output);
        Assert.DoesNotContain("get => this[(nint)index];", output);
    }

    [Fact]
    public void TryEmitIndexerOverload_UnpoisonedGetter_StillForwards()
    {
        // Control: an emissionContext that has NOT recorded the poison must forward normally,
        // proving the poison mirror is gated on the recorded flag, not on the context's presence.
        var subscriptDecl = CreateSubscriptDecl(hasGetter: true, hasSetter: false);
        var paramInfos = new List<(string typeName, string paramName, ITypeProjection? projection)>
        {
            ("nint", "index", null)
        };
        var emissionContext = new ModuleEmissionContext();

        var writer = new StringWriter();
        var csWriter = new CSharpWriter(writer);
        NativeIntOverloadEmitter.TryEmitIndexerOverload(
            csWriter, subscriptDecl, "string", paramInfos, emittedIndexerKeys: null, emissionContext);
        var output = writer.ToString();

        Assert.Contains("public string this[int index] => this[(nint)index];", output);
        Assert.DoesNotContain("SB0006", output);
        Assert.DoesNotContain("NotSupportedException", output);
    }

    #region Optional nint/nuint Tests

    [Fact]
    public void TryEmitOverload_OptionalNintParam_EmitsOptionalIntOverload()
    {
        var optNint = new NamedTypeSpec("Swift.Optional");
        optNint.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        var method = CreateMethodWithOptionalParam("setLimit", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("limit", optNint));

        var output = EmitMethodOverload(method);

        Assert.Contains("int? limit", output);
        Assert.Contains("(nint?)limit", output);
    }

    [Fact]
    public void TryEmitOverload_OptionalNuintParam_EmitsOptionalUintOverload()
    {
        var optNuint = new NamedTypeSpec("Swift.Optional");
        optNuint.GenericParameters.Add(new NamedTypeSpec("Swift.UInt"));
        var method = CreateMethodWithOptionalParam("setIndex", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("index", optNuint));

        var output = EmitMethodOverload(method);

        Assert.Contains("uint? index", output);
        Assert.Contains("(nuint?)index", output);
    }

    [Fact]
    public void TryEmitOverload_MixedOptionalAndNonOptional_ConvertsBoth()
    {
        var optNint = new NamedTypeSpec("Swift.Optional");
        optNint.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        var method = CreateMethodWithMixedParams("setRange", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("count", new NamedTypeSpec("Swift.Int")),
            ("limit", optNint));

        var output = EmitMethodOverload(method);

        Assert.Contains("int count", output);
        Assert.Contains("int? limit", output);
        Assert.Contains("(nint)count", output);
        Assert.Contains("(nint?)limit", output);
    }

    [Fact]
    public void TryEmitOverload_OptionalNonNintParam_EmitsNothing()
    {
        var optString = new NamedTypeSpec("Swift.Optional");
        optString.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        var method = CreateMethodWithOptionalParam("setName", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("name", optString));

        var output = EmitMethodOverload(method);

        Assert.Equal(string.Empty, output);
    }

    #endregion

    #region Primary signature oracle

    [Fact]
    public void TryEmitOverload_PlaceholderReturn_EmitsNothing()
    {
        // Return type is unregistered → primary signature oracle projects AnyType/placeholder.
        // Forwarding an int overload to a primary that was not emitted must not happen.
        var method = CreateMethod("fetch", MethodType.Instance,
            returnType: "SomeModule.UnknownType",
            ("count", "Swift.Int"));

        var typeDb = CreateTypeDatabase();
        var env = new MethodEnvironment(method, typeDb);
        var primary = new SignatureHandler(env).GetWrapperSignature();
        Assert.True(primary.ContainsPlaceholder);

        var output = EmitMethodOverload(method);

        Assert.Equal(string.Empty, output);
    }

    [Fact]
    public void TryEmitOverload_NonNarrowedParam_DeclaredExactlyAsThePrimaryDeclaresIt()
    {
        // The forwarder repeats every parameter it does not narrow, so those spellings come from
        // the primary's own signature rather than a second, independent derivation. A second
        // derivation runs without the enclosing declaration in scope, which is how a parameter
        // whose type depends on that context ends up spelled as the placeholder — and a signature
        // carrying the placeholder is declined outright, so the success path is worth pinning
        // alongside the decline.
        var method = CreateMethod("setName", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("name", "Swift.String"),
            ("index", "Swift.Int"));

        var typeDb = CreateTypeDatabase();
        var env = new MethodEnvironment(method, typeDb);
        var primary = new SignatureHandler(env).GetWrapperSignature();
        Assert.False(primary.ContainsPlaceholder);
        var primaryNameParam = primary.Parameters.Single(p => p.Name == "name");

        var writer = new StringWriter();
        NativeIntOverloadEmitter.TryEmitOverload(new CSharpWriter(writer), env);
        var output = writer.ToString();

        Assert.NotEmpty(output);
        Assert.Contains(primaryNameParam.SignatureString(), output);
        Assert.Contains("int index", output);
        Assert.DoesNotContain(TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName, output);
    }

    [Fact]
    public void TryEmitOverload_OrdinaryNintParam_ReturnMatchesPrimarySignature()
    {
        // Overload return type is taken from the primary's GetWrapperSignature(), not a
        // local re-projection. Ordinary nint-param method still emits; return spelling matches.
        var method = CreateMethod("getName", MethodType.Instance,
            returnType: "Swift.String",
            ("index", "Swift.Int"));

        var typeDb = CreateTypeDatabase();
        var env = new MethodEnvironment(method, typeDb);
        var primary = new SignatureHandler(env).GetWrapperSignature();
        Assert.False(primary.ContainsPlaceholder);

        var writer = new StringWriter();
        NativeIntOverloadEmitter.TryEmitOverload(new CSharpWriter(writer), env);
        var output = writer.ToString();

        Assert.NotEmpty(output);
        Assert.Contains($"{primary.ReturnType} GetName(int index) => GetName((nint)index);", output);
    }

    [Fact]
    public void TryEmitOverload_NintParamAndNintReturn_ReturnMatchesPrimaryNint()
    {
        var method = CreateMethod("getCount", MethodType.Instance,
            returnType: "Swift.Int",
            ("offset", "Swift.Int"));

        var typeDb = CreateTypeDatabase();
        var env = new MethodEnvironment(method, typeDb);
        var primary = new SignatureHandler(env).GetWrapperSignature();
        Assert.False(primary.ContainsPlaceholder);

        var writer = new StringWriter();
        NativeIntOverloadEmitter.TryEmitOverload(new CSharpWriter(writer), env);
        var output = writer.ToString();

        Assert.Contains($"{primary.ReturnType} GetCount(int offset) => GetCount((nint)offset);", output);
        // Method returns are not narrowed to int.
        Assert.DoesNotContain("int GetCount(int offset)", output);
    }

    #endregion

    #region F1: Method Return NOT Narrowed Tests

    [Fact]
    public void TryEmitOverload_NintParamAndNintReturn_ReturnStaysNint()
    {
        // Method return types are NOT narrowed — only params get narrowed.
        // Narrowing returns would change overload resolution: int literals prefer
        // int overload → silent truncation for 64-bit nint values.
        var method = CreateMethod("getCount", MethodType.Instance,
            returnType: "Swift.Int",
            ("offset", "Swift.Int"));

        var output = EmitMethodOverload(method);

        // Return type resolves via TypeDatabase: Swift.Int → System.IntPtr (nint)
        Assert.Contains("GetCount(int offset) => GetCount((nint)offset);", output);
        Assert.DoesNotContain("(int)GetCount", output);
    }

    [Fact]
    public void TryEmitOverload_NintParamButNonNintReturn_ReturnUnchanged()
    {
        var method = CreateMethod("getName", MethodType.Instance,
            returnType: "Swift.String",
            ("index", "Swift.Int"));

        var output = EmitMethodOverload(method);

        Assert.Contains("string GetName(int index) => GetName((nint)index);", output);
        Assert.DoesNotContain("(string)", output);
    }

    [Fact]
    public void TryEmitOverload_VoidReturn_Unchanged()
    {
        var method = CreateMethod("doWork", MethodType.Instance,
            returnType: TupleTypeSpec.Empty,
            ("count", "Swift.Int"));

        var output = EmitMethodOverload(method);

        Assert.Contains("public void DoWork(int count) => DoWork((nint)count);", output);
    }

    #endregion

    #region F1: Shared Helper Tests

    [Theory]
    [InlineData("nint", "int")]
    [InlineData("nuint", "uint")]
    [InlineData("nint?", "int?")]
    [InlineData("nuint?", "uint?")]
    [InlineData("string", "string")]
    [InlineData("bool", "bool")]
    public void NarrowNativeIntType_ReturnsExpected(string input, string expected)
    {
        Assert.Equal(expected, NativeIntOverloadEmitter.NarrowNativeIntType(input));
    }

    [Fact]
    public void SwiftInt_WidensAtBoundaryAndNarrowsForPublicOverload()
    {
        var typeSpec = new NamedTypeSpec("Swift.Int");

        Assert.True(NativeIntOverloadEmitter.TryGetAbiWideningType(typeSpec, out var abiType));
        Assert.Equal("nint", abiType);

        Assert.True(NativeIntOverloadEmitter.TryGetNarrowedType(typeSpec, out var narrowed));
        Assert.Equal("int", narrowed);
    }

    [Fact]
    public void SwiftUInt_WidensAtBoundaryAndNarrowsForPublicOverload()
    {
        var typeSpec = new NamedTypeSpec("Swift.UInt");

        Assert.True(NativeIntOverloadEmitter.TryGetAbiWideningType(typeSpec, out var abiType));
        Assert.Equal("nuint", abiType);

        Assert.True(NativeIntOverloadEmitter.TryGetNarrowedType(typeSpec, out var narrowed));
        Assert.Equal("uint", narrowed);
    }

    [Fact]
    public void OptionalSwiftInt_NarrowsForPublicOverloadWithoutDirectWidening()
    {
        var typeSpec = new NamedTypeSpec("Swift.Optional");
        typeSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));

        Assert.False(NativeIntOverloadEmitter.TryGetAbiWideningType(typeSpec, out _));

        Assert.True(NativeIntOverloadEmitter.TryGetNarrowedType(typeSpec, out var narrowed));
        Assert.Equal("int?", narrowed);
    }

    [Fact]
    public void SwiftString_RequiresNeitherNativeIntConversion()
    {
        var typeSpec = new NamedTypeSpec("Swift.String");

        Assert.False(NativeIntOverloadEmitter.TryGetAbiWideningType(typeSpec, out _));

        Assert.False(NativeIntOverloadEmitter.TryGetNarrowedType(typeSpec, out _));
    }

    [Fact]
    public void TryGetNarrowedType_OptionalSwiftUInt_ReturnsNullableUint()
    {
        var typeSpec = new NamedTypeSpec("Swift.Optional");
        typeSpec.GenericParameters.Add(new NamedTypeSpec("Swift.UInt"));
        Assert.True(NativeIntOverloadEmitter.TryGetNarrowedType(typeSpec, out var narrowed));
        Assert.Equal("uint?", narrowed);
    }

    #endregion

    #region Helpers

    private static ModuleDecl CreateModuleDecl()
    {
        return new ModuleDecl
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
    }

    private static ClassDecl CreateClassDecl(string name, ModuleDecl moduleDecl)
    {
        return new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}CN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
        };
    }

    private static TypeDatabase CreateTypeDatabase()
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "IntPtr"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.UInt"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "UIntPtr"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.UInt"),
                MetadataAccessor = "$sSuMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int32"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Int32"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int32"),
                MetadataAccessor = "$ss5Int32VMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.String"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "String"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                MetadataAccessor = "$sSSMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        return typeDatabase;
    }

    private static MethodDecl CreateMethod(
        string name,
        MethodType methodType,
        object returnType,
        params (string name, string swiftType)[] parameters)
    {
        var moduleDecl = CreateModuleDecl();
        var parentType = CreateClassDecl("TestClass", moduleDecl);

        TypeSpec returnTypeSpec = returnType switch
        {
            string s => new NamedTypeSpec(s),
            TypeSpec ts => ts,
            _ => TupleTypeSpec.Empty
        };

        var csSignature = new List<ArgumentDecl>
        {
            new()
            {
                Name = "",
                PrivateName = "",
                SwiftTypeSpec = returnTypeSpec,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = parentType,
                ModuleDecl = moduleDecl
            }
        };

        foreach (var (pName, pType) in parameters)
        {
            csSignature.Add(new ArgumentDecl
            {
                Name = pName,
                PrivateName = pName,
                SwiftTypeSpec = new NamedTypeSpec(pType),
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = parentType,
                ModuleDecl = moduleDecl
            });
        }

        return new MethodDecl
        {
            Name = name,
            MangledName = "$s10TestModule9TestClassC",
            MethodType = methodType,
            IsConstructor = false,
            CSSignature = csSignature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentType,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static SubscriptDecl CreateSubscriptDecl(bool hasGetter, bool hasSetter)
    {
        var moduleDecl = CreateModuleDecl();
        var parentType = CreateClassDecl("TestClass", moduleDecl);

        // Every parsed accessor leads its CSSignature with a return-type entry; an empty one is a
        // shape the parser never produces, and consumers that inspect the return type (entry-point
        // resolution, for one) read it unguarded.
        List<ArgumentDecl> ReturnOnlySignature(string returnType) => new()
        {
            new()
            {
                Name = "",
                PrivateName = "",
                SwiftTypeSpec = new NamedTypeSpec(returnType),
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = parentType,
                ModuleDecl = moduleDecl
            }
        };

        var accessors = new List<AccessorDecl>();
        if (hasGetter)
            accessors.Add(new GetAccessorDecl { Method = new MethodDecl
            {
                Name = "subscript_Get",
                MangledName = "$sGet",
                MethodType = MethodType.Instance,
                IsConstructor = false,
                CSSignature = ReturnOnlySignature("Swift.String"),
                GenericParameters = new List<GenericArgumentDecl>(),
                ParentDecl = parentType,
                ModuleDecl = moduleDecl,
                Throws = false,
                IsAsync = false,
                IsSynthesizedAccessor = false
            }});
        if (hasSetter)
            accessors.Add(new SetAccessorDecl { Method = new MethodDecl
            {
                Name = "subscript_Set",
                MangledName = "$sSet",
                MethodType = MethodType.Instance,
                IsConstructor = false,
                CSSignature = ReturnOnlySignature("()"),
                GenericParameters = new List<GenericArgumentDecl>(),
                ParentDecl = parentType,
                ModuleDecl = moduleDecl,
                Throws = false,
                IsAsync = false,
                IsSynthesizedAccessor = false
            }});

        return new SubscriptDecl
        {
            Name = "subscript",
            MangledName = "$sSubscript",
            IsStatic = false,
            Accessors = accessors,
            ReturnTypeSpec = new NamedTypeSpec("Swift.String"),
            IndexParameters = new List<ArgumentDecl>(),
            ParentDecl = parentType,
            ModuleDecl = moduleDecl,
        };
    }

    private static string EmitMethodOverload(MethodDecl method, Action<MethodEnvironment>? configure = null)
    {
        var typeDb = CreateTypeDatabase();
        var writer = new StringWriter();
        var csWriter = new CSharpWriter(writer);
        var env = new MethodEnvironment(method, typeDb);
        configure?.Invoke(env);
        NativeIntOverloadEmitter.TryEmitOverload(csWriter, env);
        return writer.ToString();
    }

    private static MethodDecl CreateMethodWithOptionalParam(
        string name,
        MethodType methodType,
        object returnType,
        (string name, TypeSpec swiftType) parameter)
    {
        var moduleDecl = CreateModuleDecl();
        var parentType = CreateClassDecl("TestClass", moduleDecl);

        TypeSpec returnTypeSpec = returnType switch
        {
            string s => new NamedTypeSpec(s),
            TypeSpec ts => ts,
            _ => TupleTypeSpec.Empty
        };

        var csSignature = new List<ArgumentDecl>
        {
            new()
            {
                Name = "",
                PrivateName = "",
                SwiftTypeSpec = returnTypeSpec,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = parentType,
                ModuleDecl = moduleDecl
            },
            new()
            {
                Name = parameter.name,
                PrivateName = parameter.name,
                SwiftTypeSpec = parameter.swiftType,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = parentType,
                ModuleDecl = moduleDecl
            }
        };

        return new MethodDecl
        {
            Name = name,
            MangledName = "$s10TestModule9TestClassC",
            MethodType = methodType,
            IsConstructor = false,
            CSSignature = csSignature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentType,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static MethodDecl CreateMethodWithMixedParams(
        string name,
        MethodType methodType,
        object returnType,
        (string name, TypeSpec swiftType) param1,
        (string name, TypeSpec swiftType) param2)
    {
        var moduleDecl = CreateModuleDecl();
        var parentType = CreateClassDecl("TestClass", moduleDecl);

        TypeSpec returnTypeSpec = returnType switch
        {
            string s => new NamedTypeSpec(s),
            TypeSpec ts => ts,
            _ => TupleTypeSpec.Empty
        };

        var csSignature = new List<ArgumentDecl>
        {
            new()
            {
                Name = "",
                PrivateName = "",
                SwiftTypeSpec = returnTypeSpec,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = parentType,
                ModuleDecl = moduleDecl
            },
            new()
            {
                Name = param1.name,
                PrivateName = param1.name,
                SwiftTypeSpec = param1.swiftType,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = parentType,
                ModuleDecl = moduleDecl
            },
            new()
            {
                Name = param2.name,
                PrivateName = param2.name,
                SwiftTypeSpec = param2.swiftType,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = parentType,
                ModuleDecl = moduleDecl
            }
        };

        return new MethodDecl
        {
            Name = name,
            MangledName = "$s10TestModule9TestClassC",
            MethodType = methodType,
            IsConstructor = false,
            CSSignature = csSignature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentType,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    #endregion
}
