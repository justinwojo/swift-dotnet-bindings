// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Members of an enum that projects as a C# <c>enum</c> live in its <c>{Enum}Extensions</c> class,
/// each calling its own <c>@_cdecl</c> wrapper. A member that <c>throws</c> has to reach the C#
/// caller through the same error channel as any other throwing member: an <c>errorOut</c> slot the
/// wrapper fills from a <c>do</c>/<c>catch</c>, and a managed check that raises the Swift error.
/// An <c>async</c> member has no lane here and is reported, not emitted as a wrapper that cannot
/// compile.
/// </summary>
[Collection("ReportCollector")]
public class SimpleEnumThrowingMemberTests
{
    private const string ErrorOutParam = "errorOut: Swift.UnsafeMutablePointer<Swift.UnsafeMutableRawPointer?>";
    private const string ErrorStore = "errorOut.pointee = Swift.Unmanaged.passRetained(error as Swift.AnyObject).toOpaque()";

    public enum Shape
    {
        StaticReturningEnum,
        StaticReturningString,
        StaticReturningVoid,
        StaticReturningBool,
        InstanceReturningScalar,
        InstanceReturningEnum,
        InstanceReturningString,
    }

    [Theory]
    [InlineData(Shape.StaticReturningEnum, "Parse", "parse")]
    [InlineData(Shape.StaticReturningString, "Describe", "describe")]
    [InlineData(Shape.StaticReturningVoid, "Validate", "validate")]
    [InlineData(Shape.StaticReturningBool, "Check", "check")]
    [InlineData(Shape.InstanceReturningScalar, "Weight", "weight")]
    [InlineData(Shape.InstanceReturningEnum, "Next", "next")]
    [InlineData(Shape.InstanceReturningString, "Label", "label")]
    public void ThrowingMethod_BindsThroughTheSharedErrorChannel(Shape shape, string csName, string swiftName)
    {
        var (enumDecl, module) = CreateLevel();
        enumDecl.Methods.Add(CreateMethod(shape, swiftName, enumDecl, module, throws: true));

        var (cs, swift, report) = Emit(enumDecl, module);

        // The wrapper takes the error slot, calls the member with `try` inside a do/catch, and
        // stores a thrown error in the slot rather than leaving `try` out (which does not compile).
        var wrapper = SwiftWrapper(swift, $"_sbw_Level_{swiftName}");
        Assert.Contains(ErrorOutParam, wrapper);
        Assert.Contains("errorOut.pointee = nil", wrapper);
        Assert.Matches($@"try [\w.]*\b{swiftName}\(", wrapper);
        Assert.Contains("} catch {", wrapper);
        Assert.Contains(ErrorStore, wrapper);

        // The managed member passes the slot and raises a non-null error as a Swift exception.
        var member = ExtensionsMember(cs, csName);
        Assert.Matches(@"out \w+\)", member);
        Assert.Contains("SwiftMarshal.ThrowSwiftError(", member);
        var pinvoke = Assert.Single(ExtensionsClass(cs).Members.OfType<MethodDeclarationSyntax>(),
            m => m.Identifier.ValueText == $"PInvoke_{csName}");
        Assert.Equal("out IntPtr", string.Join(" ", pinvoke.ParameterList.Parameters.Last().Modifiers.Select(t => t.Text)
            .Append(pinvoke.ParameterList.Parameters.Last().Type!.ToString())));
        // The error helpers the check calls are declared in the extensions class.
        var declared = ExtensionsClass(cs).Members.OfType<MethodDeclarationSyntax>().Select(m => m.Identifier.ValueText).ToList();
        Assert.Contains("SBW_GetErrorDescription", declared);
        Assert.Contains("SBW_ReleaseError", declared);

        AssertParses(cs);
        Assert.DoesNotContain(report.SkippedItems, s => s.Name == swiftName);
    }

    [Fact]
    public void TwoThrowingMembers_ShareOneSetOfErrorHelpers()
    {
        var (enumDecl, module) = CreateLevel();
        enumDecl.Methods.Add(CreateMethod(Shape.StaticReturningEnum, "parse", enumDecl, module, throws: true));
        enumDecl.Methods.Add(CreateMethod(Shape.InstanceReturningScalar, "weight", enumDecl, module, throws: true));
        enumDecl.Properties.Add(CreateGetter("rank", "Swift.Int", enumDecl, module, isStatic: false, throws: true));

        var (cs, _, _) = Emit(enumDecl, module);

        var declared = ExtensionsClass(cs).Members.OfType<MethodDeclarationSyntax>().Select(m => m.Identifier.ValueText).ToList();
        Assert.Single(declared, n => n == "SBW_GetErrorDescription");
        Assert.Single(declared, n => n == "SBW_ReleaseError");
        AssertParses(cs);
    }

    [Theory]
    [InlineData(false, "Swift.Int", "GetRank")]
    [InlineData(false, "Swift.String", "GetRank")]
    [InlineData(false, "Swift.Optional<Swift.String>", "GetRank")]
    [InlineData(true, "Swift.Int", "Rank")]
    [InlineData(true, "Swift.String", "Rank")]
    [InlineData(true, "Swift.Optional<Swift.String>", "Rank")]
    [InlineData(true, "TestModule.Level", "Rank")]
    public void ThrowingGetter_BindsThroughTheSharedErrorChannel(bool isStatic, string swiftType, string csName)
    {
        var (enumDecl, module) = CreateLevel();
        enumDecl.Properties.Add(CreateGetter("rank", swiftType, enumDecl, module, isStatic, throws: true));

        var (cs, swift, report) = Emit(enumDecl, module);

        var wrapper = SwiftWrapper(swift, "_sbw_Level_get_rank");
        Assert.Contains(ErrorOutParam, wrapper);
        Assert.Matches(@"try [\w.]*\brank\b", wrapper);
        Assert.Contains(ErrorStore, wrapper);

        var accessor = isStatic
            ? Assert.Single(ExtensionsClass(cs).Members.OfType<PropertyDeclarationSyntax>(), p => p.Identifier.ValueText == csName).ToString()
            : ExtensionsMember(cs, csName);
        Assert.Contains("SwiftMarshal.ThrowSwiftError(", accessor);

        AssertParses(cs);
        Assert.DoesNotContain(report.SkippedItems, s => s.Name == "rank");
    }

    // An extensions-class member is public surface like any other: the API manifest lists it against
    // the wrapper it calls, so the manifest gate sees it renamed or removed.
    [Fact]
    public void ExtensionsMembers_AreListedInTheApiManifest()
    {
        var (enumDecl, module) = CreateLevel();
        enumDecl.Methods.Add(CreateMethod(Shape.StaticReturningEnum, "parse", enumDecl, module, throws: true));
        enumDecl.Properties.Add(CreateGetter("rank", "Swift.Int", enumDecl, module, isStatic: false, throws: false));
        var emissionContext = new ModuleEmissionContext();

        var (cs, _, _) = Emit(enumDecl, module, emissionContext);

        var entries = emissionContext.ApiManifestEntries.Where(e => e.Key.StartsWith("LevelExtensions.", StringComparison.Ordinal)).ToList();
        Assert.Contains(entries, e => e.Key.StartsWith("LevelExtensions.Parse(", StringComparison.Ordinal));
        Assert.Contains(entries, e => e.Key.StartsWith("LevelExtensions.GetRank(", StringComparison.Ordinal));
        Assert.All(entries, e => Assert.Contains($"EntryPoint = \"{e.Value}\"", cs));
    }

    [Fact]
    public void NonThrowingMembers_KeepTheirPlainWrappers()
    {
        var (enumDecl, module) = CreateLevel();
        enumDecl.Methods.Add(CreateMethod(Shape.StaticReturningEnum, "parse", enumDecl, module, throws: false));
        enumDecl.Properties.Add(CreateGetter("rank", "Swift.Int", enumDecl, module, isStatic: false, throws: false));

        var (cs, swift, _) = Emit(enumDecl, module);

        Assert.DoesNotContain("errorOut", swift);
        Assert.DoesNotContain("ThrowSwiftError", cs);
        Assert.DoesNotContain("SBW_GetErrorDescription", cs);
    }

    // An async instance member binds through the enum-receiver async bridge, which is a generated
    // Swift wrapper (SimpleEnumAsyncStaticTests). A run that builds no wrapper must refuse it with a
    // row, never emit a synchronous member over the async entry point.
    [Fact]
    public void AsyncMethod_IsReported_NotEmittedAsAWrapperThatCannotCompile()
    {
        var (enumDecl, module) = CreateLevel();
        var method = CreateMethod(Shape.InstanceReturningScalar, "load", enumDecl, module, throws: false);
        method.IsAsync = true;
        enumDecl.Methods.Add(method);

        var (cs, swift, report) = Emit(enumDecl, module);

        Assert.DoesNotContain("_sbw_Level_load", swift);
        Assert.DoesNotContain(" Load(", cs);
        var row = Assert.Single(report.SkippedItems, s => s.Name == "load");
        Assert.Equal(SkipReason.UnsupportedSignature, row.Reason);
        Assert.Contains("Swift wrapper", row.Details);
    }

    [Fact]
    public void AsyncGetter_IsReported_NotEmittedAsAWrapperThatCannotCompile()
    {
        var (enumDecl, module) = CreateLevel();
        var property = CreateGetter("rank", "Swift.Int", enumDecl, module, isStatic: false, throws: false);
        property.Accessors.OfType<GetAccessorDecl>().Single().Method.IsAsync = true;
        enumDecl.Properties.Add(property);

        var (cs, swift, report) = Emit(enumDecl, module);

        Assert.DoesNotContain("_sbw_Level_get_rank", swift);
        Assert.DoesNotContain("Rank", cs);
        var row = Assert.Single(report.SkippedItems, s => s.Name == "rank");
        Assert.Equal(SkipReason.AsyncProperty, row.Reason);
    }

    // A C# enum has no indexer, so a subscript cannot bind; it must still leave a row rather than
    // vanish from the report.
    [Fact]
    public void Subscript_IsReported_NotDroppedUnrecorded()
    {
        var (enumDecl, module) = CreateLevel();
        enumDecl.Subscripts.Add(new SubscriptDecl
        {
            Name = "subscript",
            ReturnTypeSpec = new NamedTypeSpec("Swift.Int"),
            IndexParameters = [Arg("Swift.Int", "offset", module)],
            IsStatic = false,
            Accessors = [],
            MangledName = "$s10TestModule5LevelOyS2icig",
            ParentDecl = enumDecl,
            ModuleDecl = module,
        });

        var (cs, _, report) = Emit(enumDecl, module);

        Assert.DoesNotContain("this[", cs);
        var row = Assert.Single(report.SkippedItems, s => s.Name == "subscript");
        Assert.Equal(SkipReason.UnsupportedSignature, row.Reason);
    }

    /// <summary>
    /// Each wrapper binds the receiver's case to a local and calls the member on it. A parameter
    /// named <c>value</c> once shared that local's name, so the wrapper redeclared it (or the call
    /// passed the receiver as the argument) and the member was withdrawn. The local is reserved.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InstanceMethod_WithAParameterNamedValue_KeepsTheReceiverLocalApart(bool throws)
    {
        var (enumDecl, module) = CreateLevel();
        var method = CreateMethod(Shape.InstanceReturningScalar, "scaled", enumDecl, module, throws);
        method.CSSignature[1] = Arg("Swift.Int", "value", module);
        enumDecl.Methods.Add(method);

        var (cs, swift, report) = Emit(enumDecl, module);

        var wrapper = SwiftWrapper(swift, "_sbw_Level_scaled");
        Assert.Contains($"let {EnumHandler.SwiftCaseLocal}", wrapper);
        // The receiver is the reserved local; the argument is the caller's `value`.
        Assert.Matches($@"{Regex.Escape(EnumHandler.SwiftCaseLocal)}\.scaled\((value: )?value\)", wrapper);
        Assert.DoesNotMatch(@"\blet value\b", wrapper);
        Assert.StartsWith("__sb", EnumHandler.SwiftCaseLocal);
        Assert.Contains("Scaled", ExtensionsClass(cs).Members.OfType<MethodDeclarationSyntax>().Select(m => m.Identifier.ValueText));
        Assert.DoesNotContain(report.SkippedItems, s => s.Name == "scaled");
    }

    // ─── Harness ─────────────────────────────────────────────────────────────

    private static (string Cs, string Swift, BindingReport Report) Emit(EnumDecl enumDecl, ModuleDecl module,
        ModuleEmissionContext? emissionContext = null)
    {
        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        module.Types.Add(enumDecl);
        ReportCollector.Reset();
        try
        {
            ReportCollector.Start(module);
            var handler = new EnumHandler(new NullLogger<EnumHandler>());
            var typeDatabase = CreateTypeDatabase();
            var env = handler.Marshal(enumDecl, typeDatabase);
            var context = new TypeHandlerContext(null, new(), null, EmissionContext: emissionContext ?? new ModuleEmissionContext());
            handler.Emit(new CSharpWriter(csOutput), new SwiftWriter(swiftOutput), env,
                new Conductor(new NullLoggerFactory()), context);
            var report = ReportCollector.Complete();
            Assert.NotNull(report);
            return (csOutput.ToString(), swiftOutput.ToString(), report);
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    private static ClassDeclarationSyntax ExtensionsClass(string cs) =>
        Assert.Single(CSharpSyntaxTree.ParseText(cs).GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>(),
            c => c.Identifier.ValueText == "LevelExtensions");

    private static string ExtensionsMember(string cs, string name) =>
        Assert.Single(ExtensionsClass(cs).Members.OfType<MethodDeclarationSyntax>(),
            m => m.Identifier.ValueText == name).ToString();

    private static string SwiftWrapper(string swift, string function)
    {
        var wrapper = Regex.Match(swift, @"(?ms)^(?<indent>[ \t]*)public func " + Regex.Escape(function) + @"\(.*?^\k<indent>\}");
        Assert.True(wrapper.Success, $"Expected wrapper {function} in:\n{swift}");
        return wrapper.Value;
    }

    private static void AssertParses(string cs)
    {
        var errors = CSharpSyntaxTree.ParseText(cs).GetDiagnostics()
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToList();
        Assert.Empty(errors);
    }

    private static (EnumDecl, ModuleDecl) CreateLevel()
    {
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = new EnumDecl
        {
            Name = "Level",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Level"),
            MangledName = "$s10TestModule5LevelON",
            Cases = [Case("low", module), Case("high", module)],
            Properties = [],
            Methods = [],
            Types = [],
            Operators = [],
            Subscripts = [],
            GenericParameters = [],
            Conformances = [],
            ParentDecl = module,
            ModuleDecl = module,
            IsFrozen = true,
            MetadataAccessor = "$s10TestModule5LevelOMa",
        };
        return (enumDecl, module);
    }

    private static EnumCaseDecl Case(string name, ModuleDecl module) => new()
    {
        Name = name,
        ParentDecl = null,
        ModuleDecl = module,
        MangledName = $"$s10TestModule5LevelO{name.Length}{name}yA2CmF",
        AssociatedValues = [],
    };

    private static ArgumentDecl Arg(string swiftType, string name, ModuleDecl module) => new()
    {
        SwiftTypeSpec = swiftType == "()" ? new TupleTypeSpec() : new NamedTypeSpec(swiftType),
        Name = name,
        PrivateName = name,
        IsInOut = false,
        IsGeneric = false,
        ParentDecl = null,
        ModuleDecl = module,
    };

    private static MethodDecl CreateMethod(Shape shape, string name, EnumDecl enumDecl, ModuleDecl module, bool throws)
    {
        var (isStatic, returnType, parameters) = shape switch
        {
            Shape.StaticReturningEnum => (true, "TestModule.Level", new[] { ("Swift.String", "text") }),
            Shape.StaticReturningString => (true, "Swift.String", new[] { ("Swift.Int", "code") }),
            Shape.StaticReturningVoid => (true, "()", new[] { ("Swift.Int", "code") }),
            Shape.StaticReturningBool => (true, "Swift.Bool", new[] { ("TestModule.Level", "level") }),
            Shape.InstanceReturningScalar => (false, "Swift.Int", new[] { ("Swift.Int", "scale") }),
            Shape.InstanceReturningEnum => (false, "TestModule.Level", System.Array.Empty<(string, string)>()),
            Shape.InstanceReturningString => (false, "Swift.String", new[] { ("Swift.String", "prefix") }),
            _ => throw new System.ArgumentOutOfRangeException(nameof(shape)),
        };
        var signature = new List<ArgumentDecl> { Arg(returnType, string.Empty, module) };
        signature.AddRange(parameters.Select(p => Arg(p.Item1, p.Item2, module)));
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule5LevelO{name.Length}{name}{(isStatic ? "Z" : "")}{(throws ? "K" : "")}",
            MethodType = isStatic ? MethodType.Static : MethodType.Instance,
            IsConstructor = false,
            CSSignature = signature,
            GenericParameters = [],
            ParentDecl = enumDecl,
            ModuleDecl = module,
            Throws = throws,
            IsAsync = false,
            IsSynthesizedAccessor = false,
        };
    }

    private static PropertyDecl CreateGetter(string name, string swiftType, EnumDecl enumDecl, ModuleDecl module, bool isStatic, bool throws)
    {
        TypeSpec typeSpec = swiftType == "Swift.Optional<Swift.String>"
            ? new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.String"))
            : new NamedTypeSpec(swiftType);
        return new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = typeSpec,
            IsStatic = isStatic,
            HasStorage = false,
            Accessors =
            [
                new GetAccessorDecl
                {
                    Method = new MethodDecl
                    {
                        Name = $"{name}_Get",
                        MangledName = $"$s10TestModule5LevelO{name.Length}{name}vg{(isStatic ? "Z" : "")}",
                        MethodType = isStatic ? MethodType.Static : MethodType.Instance,
                        IsConstructor = false,
                        CSSignature = [new() { SwiftTypeSpec = typeSpec, Name = string.Empty, PrivateName = string.Empty, IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = module }],
                        GenericParameters = [],
                        ParentDecl = enumDecl,
                        ModuleDecl = module,
                        Throws = throws,
                        IsAsync = false,
                        IsSynthesizedAccessor = false,
                    },
                },
            ],
            ParentDecl = enumDecl,
            ModuleDecl = module,
        };
    }

    private static TypeDatabase CreateTypeDatabase()
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        foreach (var (swift, ns, cs, accessor) in new[]
        {
            ("Swift.Int", "System", "nint", "$sSiMa"),
            ("Swift.Bool", "System", "Boolean", "$sSbMa"),
            ("Swift.String", "System", "String", "$sSSMa"),
        })
        {
            swiftModule.RegisterType(SwiftTypeName.FromModuleQualifiedName(swift), new TypeRecord
            {
                CSharpTypeName = cs == "nint" ? CSharpTypeName.NIntType : CSharpTypeName.FromNamespaceAndName(ns, cs),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(swift),
                MetadataAccessor = accessor,
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
            });
        }
        typeDatabase.AddModuleDatabase(swiftModule);
        typeDatabase.AddModuleDatabase(new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib"));
        return typeDatabase;
    }
}
