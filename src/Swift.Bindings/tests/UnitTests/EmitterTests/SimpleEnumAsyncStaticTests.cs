// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// An async static of an enum projected as a C# enum (a static isolated to a global actor, which
/// another module calls with <c>await</c>, or one declared <c>async</c>) has no receiver, so it binds
/// on the enum's extensions class through the same async bridge a static of any other type takes:
/// a Task-returning method whose Swift wrapper awaits the member. An async instance member still
/// has no bridge (its receiver is the enum's tag, which the async bridge does not carry) and stays
/// reported.
/// </summary>
public class SimpleEnumAsyncStaticTests
{
    private const string Module = "TestModule";

    [Fact]
    public void IsolatedStaticMethod_BindsAsATaskOnTheExtensionsClass()
    {
        var enumDecl = CreateEnum();
        var method = CreateStaticMethod("tally", enumDecl, returns: "Swift.Int32");
        method.IsAsync = true;
        method.IsAsyncByIsolation = true;
        method.IsActorIsolated = true;
        enumDecl.Methods.Add(method);

        var (cs, swift) = Emit(enumDecl);

        Assert.Contains("public static partial class StatusExtensions", cs);
        Assert.Contains("public static Task<int> GetTallyAsync(", cs);
        Assert.Contains($"await {Module}.Status.tally(", swift);
        Assert.DoesNotContain("has no async bridge", cs);
        AssertParses(cs);
    }

    [Fact]
    public void IsolatedStaticProperty_BindsAsAnAsyncGetterOnTheExtensionsClass()
    {
        var enumDecl = CreateEnum();
        var property = CreateStaticProperty("count", enumDecl);
        enumDecl.Properties.Add(property);

        var (cs, swift) = Emit(enumDecl);

        Assert.Contains("public static Task<int> GetCountAsync(", cs);
        Assert.Contains($"await {Module}.Status.count", swift);
        AssertParses(cs);
    }

    // The members are declared on the extensions class, so the API manifest and the Swift declaration
    // record key them there: the completeness gate matches each public member of the compiled binding
    // to a record under its own C# path.
    [Fact]
    public void AsyncStatics_AreRecordedUnderTheExtensionsClass()
    {
        var enumDecl = CreateEnum();
        var method = CreateStaticMethod("tally", enumDecl, returns: "Swift.Int32");
        method.IsAsync = true;
        method.IsAsyncByIsolation = true;
        method.IsActorIsolated = true;
        enumDecl.Methods.Add(method);
        enumDecl.Properties.Add(CreateStaticProperty("count", enumDecl));
        var emissionContext = new ModuleEmissionContext();

        Emit(enumDecl, emissionContext);

        foreach (var keys in new[] { emissionContext.ApiManifestEntries.Keys, emissionContext.SwiftMemberDeclarations.Keys })
        {
            Assert.Contains(keys, k => k.StartsWith("StatusExtensions.GetTallyAsync(", System.StringComparison.Ordinal));
            Assert.Contains(keys, k => k.StartsWith("StatusExtensions.GetCountAsync(", System.StringComparison.Ordinal));
            Assert.DoesNotContain(keys, k => k.StartsWith("Status.", System.StringComparison.Ordinal));
        }
    }

    // --- helpers ---

    private static EnumDecl CreateEnum()
    {
        var module = new ModuleDecl
        {
            Name = Module,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
        };
        var enumDecl = new EnumDecl
        {
            Name = "Status",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{Module}.Status"),
            MangledName = "$s10TestModule6StatusON",
            MetadataAccessor = "$s10TestModule6StatusOMa",
            IsFrozen = true,
            Cases = new List<EnumCaseDecl>(),
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = module,
            ModuleDecl = module,
        };
        foreach (var name in new[] { "active", "idle" })
        {
            enumDecl.Cases.Add(new EnumCaseDecl
            {
                Name = name,
                MangledName = $"$s10TestModule6StatusO{name}yA2CmFWC",
                AssociatedValues = new List<TypeSpec>(),
                ParentDecl = enumDecl,
                ModuleDecl = module,
            });
        }
        return enumDecl;
    }

    private static ArgumentDecl Arg(string type, string label, ModuleDecl? module) => new()
    {
        SwiftTypeSpec = new NamedTypeSpec(type), Name = label, PrivateName = label,
        IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = module,
    };

    private static MethodDecl CreateStaticMethod(string name, EnumDecl enumDecl, string returns, string? mangledName = null) => new()
    {
        Name = name,
        MangledName = mangledName ?? $"$s10TestModule6StatusO{name.Length}{name}s5Int32VyFZ",
        MethodType = MethodType.Static,
        IsConstructor = false,
        CSSignature = new List<ArgumentDecl> { Arg(returns, string.Empty, enumDecl.ModuleDecl) },
        GenericParameters = new List<GenericArgumentDecl>(),
        ParentDecl = enumDecl,
        ModuleDecl = enumDecl.ModuleDecl,
        Throws = false,
        IsAsync = false,
        IsSynthesizedAccessor = false,
    };

    private static PropertyDecl CreateStaticProperty(string name, EnumDecl enumDecl)
    {
        var getter = CreateStaticMethod($"{name}_Get", enumDecl, "Swift.Int32",
            mangledName: $"$s10TestModule6StatusO{name.Length}{name}s5Int32VvgZ");
        getter.IsAccessor = true;
        getter.IsAsync = true;
        getter.IsAsyncByIsolation = true;
        getter.IsActorIsolated = true;
        return new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
            IsStatic = true,
            HasStorage = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getter } },
            ParentDecl = enumDecl,
            ModuleDecl = enumDecl.ModuleDecl,
        };
    }

    private static (string CSharp, string Swift) Emit(EnumDecl enumDecl, ModuleEmissionContext? emissionContext = null)
    {
        var typeDatabase = new TypeDatabase { AsyncLibraryName = "TestModuleSwiftBindings" };
        var swift = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        foreach (var (name, cs, accessor) in new[]
        {
            ("Swift.Int32", CSharpTypeName.FromNamespaceAndName("System", "Int32"), "$ss5Int32VMa"),
            ("Swift.Bool", CSharpTypeName.FromNamespaceAndName("System", "Boolean"), "$sSbMa"),
        })
        {
            swift.RegisterType(SwiftTypeName.FromModuleQualifiedName(name), new TypeRecord
            {
                CSharpTypeName = cs,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(name),
                MetadataAccessor = accessor,
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
            });
        }
        typeDatabase.AddModuleDatabase(swift);
        var module = new ModuleTypeDatabase(Module, "/tmp/TestModule.dylib");
        module.RegisterType(enumDecl.SwiftTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName(Module, "Status"),
            SwiftTypeName = enumDecl.SwiftTypeName,
            MetadataAccessor = "$s10TestModule6StatusOMa",
            Flags = TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum,
            Kind = TypeRecordKind.Enum,
        });
        typeDatabase.AddModuleDatabase(module);

        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        var handler = new EnumHandler(new NullLogger<EnumHandler>());
        var env = handler.Marshal(enumDecl, typeDatabase);
        var context = new TypeHandlerContext(null, new(), null, EmissionContext: emissionContext ?? new ModuleEmissionContext());
        handler.Emit(new CSharpWriter(csOutput), new SwiftWriter(swiftOutput), env, new Conductor(new NullLoggerFactory()), context);
        return (csOutput.ToString(), swiftOutput.ToString());
    }

    private static void AssertParses(string cs)
    {
        var errors = CSharpSyntaxTree.ParseText(cs).GetDiagnostics()
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToList();
        Assert.Empty(errors);
    }
}
