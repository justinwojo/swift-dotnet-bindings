// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using BindingsGeneration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging.Abstractions;
using Swift.Runtime;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// An overload set whose members are each valid can still leave a consumer's call ambiguous
/// (CS0121): when two members carry C# optional tails over the same leading parameters, a call that
/// stops inside both tails binds neither better. These tests emit real overload sets and ask the C#
/// compiler what a consumer's call binds to, against the members' emitted parameter lists.
/// </summary>
public class OverlappingOptionalTailTests
{
    [Fact]
    public void OverlappingTails_ShortCallsBindTheShorterMethod()
    {
        // pick(_:scale:) and pick(_:scale:offset:): Swift binds pick(1) and pick(1, scale: 3) to
        // the shorter declaration. In C# both members accepted Pick(1) and Pick(1, 3) with a default
        // left over, so neither was better (CS0121). The longer member's overlapping default becomes
        // required, which keeps Swift's choice; its value stays in Swift.
        var type = NewClass("Picker");
        type.Methods.Add(Method(type, "pick", Arg("value", "Swift.Int32"), Arg("scale", "Swift.Int32", "2")));
        type.Methods.Add(Method(type, "pick", Arg("value", "Swift.Int32"), Arg("scale", "Swift.Int32", "2"), Arg("offset", "Swift.Int32", "5")));

        AssertCallsBind(EmitClass(type), "Picker", "Pick",
            ("t.Pick(1)", 2), ("t.Pick(1, 3)", 2), ("t.Pick(1, 3, 4)", 3));
    }

    [Fact]
    public void OverlappingTails_CancellationTokenTailCountsAsAnOptionalTail()
    {
        // read(_:) has no Swift default, but its async projection appends an optional
        // CancellationToken, so ReadAsync(7) stopped inside both members' tails.
        var type = NewClass("Reader");
        type.Methods.Add(Method(type, "read", isAsync: true, Arg("id", "Swift.Int32")));
        type.Methods.Add(Method(type, "read", isAsync: true, Arg("id", "Swift.Int32"), Arg("retries", "Swift.Int32", "3")));

        AssertCallsBind(EmitClass(type), "Reader", "ReadAsync",
            ("t.ReadAsync(7)", 2), ("t.ReadAsync(7, 5)", 3), ("t.ReadAsync(7, 5, default)", 3));
    }

    [Fact]
    public void OverlappingTails_ShortCallsBindTheShorterInitializer()
    {
        var type = NewClass("Counter");
        type.Methods.Add(Init(type, Arg("seed", "Swift.Int32"), Arg("step", "Swift.Int32", "1")));
        type.Methods.Add(Init(type, Arg("seed", "Swift.Int32"), Arg("step", "Swift.Int32", "1"), Arg("limit", "Swift.Int32", "10")));

        AssertCallsBind(EmitClass(type), "Counter", "Counter",
            ("new Counter(5)", 2), ("new Counter(5, 2)", 2), ("new Counter(5, 2, 30)", 3));
    }

    [Fact]
    public void OverlappingTails_EqualArityMembersRequireTheDivergingArgument()
    {
        // blend(_:weight:) and blend(_:scale:) diverge at their defaulted position, so Blend(1)
        // fits both equally; Swift rejects blend(1) as ambiguous too. Both members now require the
        // second argument, and a full call binds by its type.
        var type = NewClass("Mixer");
        type.Methods.Add(Method(type, "blend", Arg("a", "Swift.Int32"), Arg("weight", "Swift.Int32", "1")));
        type.Methods.Add(Method(type, "blend", Arg("a", "Swift.Int32"), Arg("scale", "Swift.Double", "1.5")));
        var emitted = EmitClass(type);

        AssertCallsBind(emitted, "Mixer", "Blend", ("t.Blend(1, 4)", 2), ("t.Blend(1, 2.5)", 2));
        var errors = CompileProbe(emitted, "Mixer", "Blend", ["t.Blend(1)"]).Errors;
        Assert.DoesNotContain(errors, e => e.Id == "CS0121");
        Assert.NotEmpty(errors);
    }

    [Fact]
    public void SeparatedMembers_KeepTheirDefaults()
    {
        // Negative control: the two tails sit behind different leading types, so no call reaches both
        // and neither member's defaults change.
        var type = NewClass("Tuner");
        type.Methods.Add(Method(type, "tune", Arg("value", "Swift.Int32"), Arg("scale", "Swift.Int32", "2")));
        type.Methods.Add(Method(type, "tune", Arg("value", "Swift.Double"), Arg("scale", "Swift.Int32", "2"), Arg("offset", "Swift.Int32", "5")));
        var emitted = EmitClass(type);

        AssertCallsBind(emitted, "Tuner", "Tune", ("t.Tune(1)", 2), ("t.Tune(1.5)", 3), ("t.Tune(1.5, 2)", 3));
        var tunes = PublicMembers(emitted, "Tuner", "Tune").ToList();
        Assert.Equal(3, tunes.Sum(m => m.ParameterList.Parameters.Count(p => p.Default != null)));
    }

    [Fact]
    public void OverlappingTails_AsyncInitializerFactoryAndSameNamedMethodShareOneSet()
    {
        // init(id:) async emits as the static factory CreateAsync(int, CancellationToken = default),
        // the same C# name as a static createAsync(id:mode:), so CreateAsync(1) reached both with a
        // default left over. They are one overload set, whatever Swift kind each comes from.
        var type = NewClass("Session");
        type.Methods.Add(Member(type, "init", isConstructor: true, isAsync: true, isStatic: true, [Arg("id", "Swift.Int32")]));
        type.Methods.Add(Member(type, "createAsync", isConstructor: false, isAsync: false, isStatic: true,
            [Arg("id", "Swift.Int32"), Arg("mode", "Swift.Int32", "0")]));
        var db = CreateTypeDatabase(type);

        Assert.Equal(2, OverloadDefaultFloor.RequiredFloor(type.Methods[1], db));
        Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(type.Methods[0], db));
    }

    [Fact]
    public void OverlappingTails_FreeFunctionsAreGroupedUnderTheirDisambiguatedNames()
    {
        // tune(left:step:) and tune(right:step:) project alike, so both are renamed from their labels;
        // tune(left:step:) emits as TuneLeftStep, beside the natural tuneLeftStep(_:step:extent:).
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var left = FreeFunction(module, "tune", Arg("left", "Swift.Int32"), Arg("step", "Swift.Int32", "1"));
        var right = FreeFunction(module, "tune", Arg("right", "Swift.Int32"), Arg("step", "Swift.Int32", "1"));
        var natural = FreeFunction(module, "tuneLeftStep", Arg("value", "Swift.Int32"), Arg("step", "Swift.Int32", "1"), Arg("extent", "Swift.Int32", "2"));
        var db = CreateTypeDatabase();

        Assert.Equal(2, OverloadDefaultFloor.RequiredFloor(natural, db));
        Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(left, db));
        Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(right, db));
    }

    [Fact]
    public void SeparatedMembers_ByRefPositionKeepTheirDefaults()
    {
        // Adjust(int value, int scale = 1) and Adjust(ref int value, string tag = "x"): a value
        // argument is no argument for the ref parameter, so no call reaches both.
        var type = NewClass("Dial");
        var inout = Arg("value", "Swift.Int32");
        inout.IsInOut = true;
        type.Methods.Add(Method(type, "adjust", Arg("value", "Swift.Int32"), Arg("scale", "Swift.Int32", "1")));
        type.Methods.Add(Method(type, "adjust", inout, Arg("tag", "Swift.Double", "1.5")));
        var db = CreateTypeDatabase(type);

        Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(type.Methods[0], db));
        Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(type.Methods[1], db));
    }

    [Fact]
    public void Floors_FollowTheEmissionAttemptsEmittingSet()
    {
        // A recovery retry that denies the shorter member leaves the longer one alone in its set, so
        // the retry's floor must not be the previous attempt's.
        var type = NewClass("Picker");
        var shorter = Method(type, "pick", Arg("value", "Swift.Int32"), Arg("scale", "Swift.Int32", "2"));
        var longer = Method(type, "pick", Arg("value", "Swift.Int32"), Arg("scale", "Swift.Int32", "2"), Arg("offset", "Swift.Int32", "5"));
        type.Methods.Add(shorter);
        type.Methods.Add(longer);
        var db = CreateTypeDatabase(type);

        using (EmissionAttempt.Begin(new EmitterPoisonList()))
            Assert.Equal(2, OverloadDefaultFloor.RequiredFloor(longer, db));

        var poison = new EmitterPoisonList();
        poison.Record(EmitterFaultRecord.ForRecoveryWithdrawal(DeclIdFactory.ForMethod(shorter), RecoveryScope.LeafApi, "denied"));
        using (EmissionAttempt.Begin(poison))
            Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(longer, db));
    }

    [Fact]
    public void TrimmedInitializer_EmittedBesideAnUnrelatedNamedTypeInitializer()
    {
        // init(model:options:) omits a default C# cannot express, so it gets the trimmed form
        // Canvas(Model). Its one-parameter sibling takes a struct, and no argument converts to Model
        // and to it, so the trimmed form is a distinct overload. By projected name both are just "a
        // named type", which used to withhold it.
        var type = NewClass("Canvas");
        type.Methods.Add(Init(type, Arg("frame", "TestModule.Frame")));
        type.Methods.Add(Init(type, Arg("model", "TestModule.Model"), Arg("options", "TestModule.Options", "Options()")));
        var emitted = EmitClass(type, ("Frame", TypeRecordKind.Struct), ("Model", TypeRecordKind.Class), ("Options", TypeRecordKind.Struct));

        var ctors = PublicMembers(emitted, "Canvas", "Canvas")
            .Select(c => string.Join(",", c.ParameterList.Parameters.Select(p => p.Type!.ToString().Split('.').Last())))
            .ToHashSet();
        Assert.Contains("Model", ctors);
        Assert.Contains("Frame", ctors);
        Assert.Contains("Model,Options", ctors);
        Assert.True(ctors.Count == 3, string.Join(" | ", ctors));
    }

    [Fact]
    public void TrimmedInitializer_StillDeclinedBesideAnInitializerItCannotBeToldFrom()
    {
        // Negative control: Canvas(Model) beside Canvas(SubModel), where SubModel derives from Model.
        // A SubModel argument converts to both, so the pair is not separated by type; the trimmed
        // form stays declined rather than tie a consumer's call.
        var type = NewClass("Canvas");
        type.Methods.Add(Init(type, Arg("sub", "TestModule.SubModel")));
        type.Methods.Add(Init(type, Arg("model", "TestModule.Model"), Arg("options", "TestModule.Options", "Options()")));
        var emitted = EmitClass(type, ("SubModel", TypeRecordKind.Class), ("Model", TypeRecordKind.Class), ("Options", TypeRecordKind.Struct));

        var arities = PublicMembers(emitted, "Canvas", "Canvas").Select(c => c.ParameterList.Parameters.Count).OrderBy(n => n).ToList();
        Assert.Equal([1, 2], arities);
    }

    #region Compile probe

    /// <summary>
    /// Compiles each call against stubs carrying the emitted members' own parameter lists (types,
    /// defaults, modifiers) and asserts it compiles and binds the member with the expected parameter
    /// count. The stubs stand in for the generated bodies, which need the runtime to compile.
    /// </summary>
    private static void AssertCallsBind(string emittedCSharp, string typeName, string memberName,
        params (string Call, int Parameters)[] calls)
    {
        var (compilation, trees, errors) = CompileProbe(emittedCSharp, typeName, memberName, calls.Select(c => c.Call).ToArray());
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(e => e.ToString())));

        for (int i = 0; i < calls.Length; i++)
        {
            var call = trees[i].GetRoot().DescendantNodes().OfType<ExpressionSyntax>()
                .First(e => e is InvocationExpressionSyntax or ObjectCreationExpressionSyntax);
            var bound = compilation.GetSemanticModel(trees[i]).GetSymbolInfo(call).Symbol as IMethodSymbol;
            Assert.True(bound?.Parameters.Length == calls[i].Parameters,
                $"{calls[i].Call} should bind the {calls[i].Parameters}-parameter member, bound {bound?.ToDisplayString() ?? "<none>"}.");
        }
    }

    private static (CSharpCompilation Compilation, List<SyntaxTree> CallTrees, Diagnostic[] Errors) CompileProbe(
        string emittedCSharp, string typeName, string memberName, string[] calls)
    {
        var members = PublicMembers(emittedCSharp, typeName, memberName).ToList();
        Assert.NotEmpty(members);

        var stubs = string.Join(Environment.NewLine, members.Select(m => m switch
        {
            ConstructorDeclarationSyntax => $"    public {typeName}{m.ParameterList} {{ }}",
            MethodDeclarationSyntax method => $"    {(method.Modifiers.Any(SyntaxKind.StaticKeyword) ? "public static" : "public")} object {memberName}{m.ParameterList} => null!;",
            _ => throw new InvalidOperationException(m.Kind().ToString()),
        }));
        var declaration = CSharpSyntaxTree.ParseText($$"""
            public class {{typeName}}
            {
            {{stubs}}
            }
            """, path: typeName + ".cs");
        var callTrees = calls.Select((call, i) => CSharpSyntaxTree.ParseText($$"""
            public static class Consumer{{i}}
            {
                public static object Call({{typeName}} t) => {{call}};
            }
            """, path: $"call{i}.cs")).ToList();

        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("OverloadProbe" + Guid.NewGuid().ToString("N"),
            callTrees.Prepend(declaration), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        return (compilation, callTrees, errors);
    }

    private static IEnumerable<BaseMethodDeclarationSyntax> PublicMembers(string emittedCSharp, string typeName, string memberName)
        => CSharpSyntaxTree.ParseText(emittedCSharp).GetRoot().DescendantNodes()
            .OfType<BaseMethodDeclarationSyntax>()
            .Where(m => m.Modifiers.Any(SyntaxKind.PublicKeyword))
            .Where(m => m switch
            {
                ConstructorDeclarationSyntax ctor => memberName == typeName && ctor.Identifier.Text == typeName,
                MethodDeclarationSyntax method => method.Identifier.Text == memberName,
                _ => false,
            });

    #endregion

    #region Emission helpers

    private static int _mangleCounter;

    internal static ClassDecl NewClass(string name)
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var classDecl = new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}CN",
            IsFinal = true,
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
        moduleDecl.Types.Add(classDecl);
        return classDecl;
    }

    internal static ArgumentDecl Arg(string name, string swiftType, string? defaultExpression = null) => new()
    {
        Name = name,
        PrivateName = name,
        SwiftTypeSpec = TypeSpecParser.Parse(swiftType)!,
        HasDefaultArg = defaultExpression != null,
        SwiftDefaultExpression = defaultExpression,
        IsInOut = false,
        IsGeneric = false,
        ParentDecl = null,
        ModuleDecl = null,
    };

    internal static MethodDecl Method(ClassDecl parent, string name, params ArgumentDecl[] args)
        => Method(parent, name, isAsync: false, args);

    internal static MethodDecl Method(ClassDecl parent, string name, bool isAsync, params ArgumentDecl[] args)
        => Member(parent, name, isConstructor: false, isAsync, args);

    internal static MethodDecl Init(ClassDecl parent, params ArgumentDecl[] args)
        => Member(parent, "init", isConstructor: true, isAsync: false, args);

    private static MethodDecl FreeFunction(ModuleDecl module, string name, params ArgumentDecl[] args)
    {
        var labels = string.Concat(args.Select(a => $"{a.Name.Length}{a.Name}"));
        var signature = new List<ArgumentDecl>
        {
            new()
            {
                Name = "",
                PrivateName = "",
                SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = module,
            },
        };
        signature.AddRange(args);
        var function = new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule{name.Length}{name}{labels}_{Interlocked.Increment(ref _mangleCounter)}F",
            MethodType = MethodType.Static,
            IsConstructor = false,
            CSSignature = signature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = module,
            ModuleDecl = module,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
        };
        module.Methods.Add(function);
        return function;
    }

    private static MethodDecl Member(ClassDecl parent, string name, bool isConstructor, bool isAsync, ArgumentDecl[] args)
        => Member(parent, name, isConstructor, isAsync, isStatic: isConstructor, args);

    private static MethodDecl Member(ClassDecl parent, string name, bool isConstructor, bool isAsync, bool isStatic, ArgumentDecl[] args)
    {
        var returnArg = new ArgumentDecl
        {
            Name = "",
            PrivateName = "",
            SwiftTypeSpec = isConstructor
                ? new NamedTypeSpec(parent.SwiftTypeName.ToString())
                : new NamedTypeSpec("Swift.Int32"),
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = parent.ModuleDecl,
        };
        var labels = string.Concat(args.Select(a => $"{a.Name.Length}{a.Name}"));
        var signature = new List<ArgumentDecl> { returnArg };
        signature.AddRange(args);
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule{parent.Name.Length}{parent.Name}C{name.Length}{name}{labels}_{Interlocked.Increment(ref _mangleCounter)}F",
            MethodType = isStatic ? MethodType.Static : MethodType.Instance,
            IsConstructor = isConstructor,
            CSSignature = signature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent,
            ModuleDecl = parent.ModuleDecl,
            Throws = false,
            IsAsync = isAsync,
            IsSynthesizedAccessor = false,
        };
    }

    internal static TypeDatabase CreateTypeDatabase(params ClassDecl[] classes)
        => CreateTypeDatabase(classes, []);

    internal static TypeDatabase CreateTypeDatabase(ClassDecl[] classes, (string Name, TypeRecordKind Kind)[] namedTypes)
    {
        var db = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        foreach (var (swiftName, ns, csName, accessor) in new[]
                 {
                     ("Swift.Int32", "System", "Int32", "$ss5Int32VMa"),
                     ("Swift.Double", "System", "Double", "$sSdMa"),
                     ("Swift.Bool", "System", "Boolean", "$sSbMa"),
                 })
        {
            swiftModule.RegisterType(
                SwiftTypeName.FromModuleQualifiedName(swiftName),
                new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName(ns, csName),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(swiftName),
                    MetadataAccessor = accessor,
                    Flags = TypeRecordFlags.Frozen,
                    Kind = TypeRecordKind.Struct,
                });
        }
        swiftModule.RegisterType(SwiftTypeName.FromModuleQualifiedName("Swift.String"), new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftString"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
            MetadataAccessor = "$sSSMa",
            Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Struct,
        });
        swiftModule.RegisterType(SwiftTypeName.FromModuleQualifiedName("Swift.Array"), new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftArray"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Array"),
            MetadataAccessor = "$sSaMa",
            Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Struct,
        });
        db.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        foreach (var classDecl in classes)
        {
            testModule.RegisterType(
                classDecl.SwiftTypeName,
                new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", classDecl.Name),
                    SwiftTypeName = classDecl.SwiftTypeName,
                    MetadataAccessor = $"{classDecl.MangledName}Ma",
                    Kind = TypeRecordKind.Class,
                    Flags = TypeRecordFlags.None,
                });
        }
        foreach (var (name, kind) in namedTypes)
        {
            testModule.RegisterType(
                SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
                new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", name),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
                    MetadataAccessor = $"$s10TestModule{name.Length}{name}Ma",
                    Kind = kind,
                    Flags = TypeRecordFlags.None,
                    SuperclassTypeName = name == "SubModel" ? SwiftTypeName.FromModuleQualifiedName("TestModule.Model") : null,
                });
        }
        db.AddModuleDatabase(testModule);
        return db;
    }

    internal static string EmitClass(ClassDecl classDecl, params (string Name, TypeRecordKind Kind)[] namedTypes)
    {
        var db = CreateTypeDatabase([classDecl], namedTypes);
        var csOutput = new StringWriter();
        var handler = new ClassHandler(NullLogger<ClassHandler>.Instance);
        var env = handler.Marshal(classDecl, db);
        handler.Emit(new CSharpWriter(csOutput), new SwiftWriter(new StringWriter()), env,
            new Conductor(NullLoggerFactory.Instance), TypeHandlerContext.Empty);
        return csOutput.ToString();
    }

    #endregion
}
