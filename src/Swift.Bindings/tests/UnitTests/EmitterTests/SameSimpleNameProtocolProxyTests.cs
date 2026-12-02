// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// A top-level protocol and a protocol nested in a type can share a simple name. The nested one gets
/// no proxy (its proxy class would take the top-level one's name), so references to it degrade. That
/// decision belongs to the nested protocol: it must not reach the top-level protocol, which keeps its
/// proxy, its wrap fallback and its read-only standing.
/// </summary>
[Collection("ReportCollector")]
public class SameSimpleNameProtocolProxyTests : IDisposable
{
    public SameSimpleNameProtocolProxyTests() => ReportCollector.Reset();

    public void Dispose() => ReportCollector.Reset();

    private const string ModuleName = "TestModule";
    private const string HostName = "Host";
    private const string TwinName = "Twin";

    [Fact]
    public void TopLevelProtocol_KeepsItsProxy_WhenANestedNamesakeIsSuppressed()
    {
        var (cs, ctx) = EmitModule(topLevelForwardOnly: false);

        Assert.Single(Regex.Matches(cs, @"\bclass TwinProxy\b"));
        Assert.DoesNotContain("TwinProxy", ctx.SuppressedProxyClassNames);

        // The top-level consumer keeps its wrap fallback and is not degraded.
        Assert.Contains("new TwinProxy(", MemberBody(cs, "Apply"));
        Assert.False(MemberCarriesConsumeDegradeMarker(cs, "Apply"),
            "a member consuming the top-level protocol must not carry the nested protocol's degrade");
        Assert.DoesNotContain(ConsumeDegradedRows(), r => r.Name.Contains("apply(") || r.Name.EndsWith(".apply"));
    }

    [Fact]
    public void NestedProtocol_StaysSuppressed_BesideItsTopLevelNamesake()
    {
        var (cs, _) = EmitModule(topLevelForwardOnly: false);

        // The nested protocol has no proxy of its own: its consumer must not wrap a C# value in the
        // top-level protocol's proxy, and it is reported as degraded.
        Assert.DoesNotContain("new TwinProxy(", MemberBody(cs, "ApplyNested"));
        Assert.Contains(ConsumeDegradedRows(), r => r.Name.Contains("applyNested"));
    }

    [Fact]
    public void ForwardOnlyTopLevelProtocol_DoesNotLendItsStandingToANestedNamesake()
    {
        // The top-level protocol is forward-only (an initializer requirement). Its read-only mark must
        // not exempt the nested protocol, which would otherwise emit a second `TwinProxy` class.
        var (cs, ctx) = EmitModule(topLevelForwardOnly: true);

        Assert.Single(Regex.Matches(cs, @"\bclass TwinProxy\b"));
        var topLevel = SwiftTypeName.FromModuleQualifiedName($"{ModuleName}.{TwinName}");
        var nested = SwiftTypeName.FromModuleQualifiedName($"{ModuleName}.{HostName}.{TwinName}");
        Assert.True(ctx.IsReadOnlyProxy(topLevel.ModuleQualifiedName));
        Assert.False(ctx.IsReadOnlyProxy(nested.ModuleQualifiedName));
    }

    [Fact]
    public void ExistentialOracle_SeparatesTheTwoProtocols()
    {
        var (_, ctx) = EmitModule(topLevelForwardOnly: false, out var typeDatabase);
        var handler = new ExistentialHandler(typeDatabase) { CurrentModuleName = ModuleName };

        var topLevel = new ProtocolListTypeSpec(new[] { new NamedTypeSpec($"{ModuleName}.{TwinName}") });
        var nested = new ProtocolListTypeSpec(new[] { new NamedTypeSpec($"{ModuleName}.{HostName}.{TwinName}") });

        Assert.False(handler.IsProxyReferenceUnavailable(topLevel, ctx));
        Assert.False(handler.IsReverseCarrierUnavailable(topLevel, ctx));
        Assert.True(handler.IsProxyReferenceUnavailable(nested, ctx));
        Assert.True(handler.IsProxyStructurallyNeverEmitted(nested));
        Assert.False(handler.IsProxyStructurallyNeverEmitted(topLevel));
    }

    [Fact]
    public void ProxyOfAnotherProtocol_DoesNotWrapTheNestedNamesakeInTheTopLevelProxy()
    {
        // `protocol Source { func makeNested() -> any Host.Twin; func makeTop() -> any Twin }`: the
        // Source proxy reads each result from Swift. Only the top-level protocol has a TwinProxy;
        // wrapping the nested result in it would hand C# the wrong interface.
        var (cs, _) = EmitModule(topLevelForwardOnly: false, withSource: true, out _);

        Assert.Contains("class SourceProxy", cs);
        var nested = MemberBody(cs, "MakeNested");
        Assert.DoesNotContain("new TwinProxy(", nested);
        Assert.Contains("NotSupportedException", nested);
        Assert.Contains("new TwinProxy(", MemberBody(cs, "MakeTop"));
    }

    private List<SkippedItem> _rows = new();

    private IReadOnlyList<SkippedItem> ConsumeDegradedRows() =>
        _rows.Where(r => r.Reason == SkipReason.SuppressedProxyMemberDegraded).ToList();

    private static string MemberBody(string cs, string csMember)
    {
        var lines = cs.Split('\n');
        var start = Array.FindIndex(lines, l => Regex.IsMatch(l, $@"\bpublic\b[^=;]*\b{Regex.Escape(csMember)}\s*\("));
        Assert.True(start >= 0, $"member {csMember} not emitted");
        int depth = 0;
        bool opened = false;
        var body = new System.Text.StringBuilder();
        for (int i = start; i < lines.Length; i++)
        {
            body.AppendLine(lines[i]);
            foreach (var c in lines[i])
            {
                if (c == '{') { depth++; opened = true; }
                else if (c == '}') depth--;
            }
            if (opened && depth == 0)
                break;
        }
        return body.ToString();
    }

    private static bool MemberCarriesConsumeDegradeMarker(string cs, string csMember)
    {
        var lines = cs.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (!Regex.IsMatch(lines[i], $@"\bpublic\b[^=;]*\b{Regex.Escape(csMember)}\s*\("))
                continue;
            for (int j = i - 1; j >= 0 && j >= i - 8; j--)
            {
                var prior = lines[j].Trim();
                if (prior.Length == 0 || prior.StartsWith("///"))
                    continue;
                if (!prior.StartsWith("["))
                    break;
                if (prior.Contains("Obsolete") && prior.Contains("\"SB0008\""))
                    return true;
            }
        }
        return false;
    }

    private static ProtocolDecl BuildProtocol(string qualifiedWithoutModule, string mangledPrefix, bool withInitRequirement)
    {
        var protocol = new ProtocolDecl
        {
            Name = TwinName,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{ModuleName}.{qualifiedWithoutModule}"),
            MangledName = $"{mangledPrefix}P",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            AssociatedTypes = new List<AssociatedTypeDecl>(),
            InheritedProtocols = new List<NamedTypeSpec>(),
            HasSelfRequirement = false,
            IsClassBound = false,
            ParentDecl = null,
            ModuleDecl = null
        };
        protocol.Methods.Add(BuildMethod("ping", $"{mangledPrefix}P4pingyyF", isConstructor: false));
        if (withInitRequirement)
            protocol.Methods.Add(BuildMethod("init", $"{mangledPrefix}PxycfC", isConstructor: true));
        return protocol;
    }

    private static MethodDecl BuildMethod(string name, string mangled, bool isConstructor) => new()
    {
        Name = name,
        MangledName = mangled,
        MethodType = MethodType.Instance,
        IsConstructor = isConstructor,
        CSSignature = new List<ArgumentDecl> { VoidReturn() },
        GenericParameters = new List<GenericArgumentDecl>(),
        ParentDecl = null,
        ModuleDecl = null,
        Throws = false,
        IsAsync = false,
        IsSynthesizedAccessor = false
    };

    private static MethodDecl BuildExistentialReturningMethod(string name, string mangled, string protocolPath)
    {
        var method = BuildMethod(name, mangled, isConstructor: false);
        method.CSSignature[0] = new ArgumentDecl
        {
            Name = "",
            SwiftTypeSpec = new NamedTypeSpec($"{ModuleName}.{protocolPath}") { IsAny = true },
            PrivateName = "",
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = null
        };
        return method;
    }

    private static ArgumentDecl VoidReturn() => new()
    {
        Name = "",
        SwiftTypeSpec = TupleTypeSpec.Empty,
        PrivateName = "",
        IsInOut = false,
        IsGeneric = false,
        ParentDecl = null,
        ModuleDecl = null
    };

    private static MethodDecl BuildConsumerMethod(ClassDecl consumer, ModuleDecl owner, string memberName, string protocolPath) => new()
    {
        Name = memberName,
        MangledName = $"$s10{owner.Name}{consumer.Name.Length}{consumer.Name}C{memberName.Length}{memberName}yyAA{protocolPath.Replace(".", "")}_pF",
        MethodType = MethodType.Instance,
        IsConstructor = false,
        CSSignature = new List<ArgumentDecl>
        {
            VoidReturn(),
            new()
            {
                Name = "base",
                SwiftTypeSpec = new NamedTypeSpec($"{owner.Name}.{protocolPath}") { IsAny = true },
                PrivateName = "base",
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = null
            }
        },
        GenericParameters = new List<GenericArgumentDecl>(),
        ParentDecl = consumer,
        ModuleDecl = owner,
        Throws = false,
        IsAsync = false,
        IsSynthesizedAccessor = false
    };

    private static ClassDecl BuildClass(string name, ModuleDecl owner, params TypeDecl[] nested) => new()
    {
        Name = name,
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{owner.Name}.{name}"),
        MangledName = $"$s10{owner.Name}{name.Length}{name}CN",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = nested.ToList(),
        Operators = new List<OperatorDecl>(),
        Subscripts = new List<SubscriptDecl>(),
        GenericParameters = new List<GenericArgumentDecl>(),
        Conformances = new List<TypeConformance>(),
        ParentDecl = owner,
        ModuleDecl = owner
    };

    private static TypeRecord ProtocolRecord(string qualifiedWithoutModule, string csName) => new()
    {
        CSharpTypeName = CSharpTypeName.FromNamespaceAndName(ModuleName, csName),
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{ModuleName}.{qualifiedWithoutModule}"),
        MetadataAccessor = $"$s10{ModuleName}{qualifiedWithoutModule.Replace(".", "")}Mp",
        Flags = TypeRecordFlags.None,
        Kind = TypeRecordKind.Protocol
    };

    private static TypeRecord ClassRecord(string name) => new()
    {
        CSharpTypeName = CSharpTypeName.FromNamespaceAndName(ModuleName, name),
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{ModuleName}.{name}"),
        MetadataAccessor = $"$s10{ModuleName}{name.Length}{name}CMa",
        Flags = TypeRecordFlags.RequiresMemoryManagement,
        Kind = TypeRecordKind.Class
    };

    private static TypeDatabase BuildTypeDatabase(bool withSource)
    {
        var typeDatabase = new TypeDatabase();
        var module = new ModuleTypeDatabase(ModuleName, "/fake/path");
        module.RegisterType(SwiftTypeName.FromModuleQualifiedName($"{ModuleName}.{TwinName}"), ProtocolRecord(TwinName, $"I{TwinName}"));
        module.RegisterType(SwiftTypeName.FromModuleQualifiedName($"{ModuleName}.{HostName}.{TwinName}"),
            ProtocolRecord($"{HostName}.{TwinName}", $"{HostName}.I{TwinName}"));
        module.RegisterType(SwiftTypeName.FromModuleQualifiedName($"{ModuleName}.{HostName}"), ClassRecord(HostName));
        module.RegisterType(SwiftTypeName.FromModuleQualifiedName($"{ModuleName}.BoxHost"), ClassRecord("BoxHost"));
        if (withSource)
            module.RegisterType(SwiftTypeName.FromModuleQualifiedName($"{ModuleName}.Source"), ProtocolRecord("Source", "ISource"));
        typeDatabase.AddModuleDatabase(module);
        return typeDatabase;
    }

    private (string cs, ModuleEmissionContext ctx) EmitModule(bool topLevelForwardOnly) =>
        EmitModule(topLevelForwardOnly, withSource: false, out _);

    private (string cs, ModuleEmissionContext ctx) EmitModule(bool topLevelForwardOnly, out TypeDatabase typeDatabase) =>
        EmitModule(topLevelForwardOnly, withSource: false, out typeDatabase);

    // Real ModuleHandler.Marshal + Emit: a top-level `Twin`, a nested `Host.Twin`, and a class whose
    // members consume each.
    private (string cs, ModuleEmissionContext ctx) EmitModule(bool topLevelForwardOnly, bool withSource, out TypeDatabase typeDatabase)
    {
        var moduleDecl = new ModuleDecl
        {
            Name = ModuleName,
            Dependencies = new List<string>(),
            Types = new List<TypeDecl>(),
            Methods = new List<MethodDecl>(),
            Properties = new List<PropertyDecl>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };
        var topLevel = BuildProtocol(TwinName, $"$s10{ModuleName}4Twin", topLevelForwardOnly);
        topLevel.ModuleDecl = moduleDecl;
        moduleDecl.Types.Add(topLevel);
        moduleDecl.Protocols.Add(topLevel);

        var nested = BuildProtocol($"{HostName}.{TwinName}", $"$s10{ModuleName}4HostC4Twin", withInitRequirement: false);
        nested.ModuleDecl = moduleDecl;
        var host = BuildClass(HostName, moduleDecl, nested);
        nested.ParentDecl = host;
        moduleDecl.Types.Add(host);

        var consumer = BuildClass("BoxHost", moduleDecl);
        consumer.Methods.Add(BuildConsumerMethod(consumer, moduleDecl, "apply", TwinName));
        consumer.Methods.Add(BuildConsumerMethod(consumer, moduleDecl, "applyNested", $"{HostName}.{TwinName}"));
        moduleDecl.Types.Add(consumer);

        if (withSource)
        {
            var source = BuildProtocol("Source", $"$s10{ModuleName}6Source", withInitRequirement: false);
            source.Name = "Source";
            source.Methods.Clear();
            source.Methods.Add(BuildExistentialReturningMethod("makeNested", $"$s10{ModuleName}6SourceP10makeNestedAA4HostC4Twin_pyF", $"{HostName}.{TwinName}"));
            source.Methods.Add(BuildExistentialReturningMethod("makeTop", $"$s10{ModuleName}6SourceP7makeTopAA4Twin_pyF", TwinName));
            source.ModuleDecl = moduleDecl;
            moduleDecl.Types.Add(source);
            moduleDecl.Protocols.Add(source);
        }

        typeDatabase = BuildTypeDatabase(withSource);
        typeDatabase.AsyncLibraryName = "TestModuleWrapper";

        var csStringWriter = new StringWriter();
        var csWriter = new CSharpWriter(csStringWriter);
        var swiftWriter = new SwiftWriter(new StringWriter());

        ReportCollector.Start(moduleDecl);
        var handler = new ModuleHandler(new NullLogger<ModuleHandler>());
        var env = handler.Marshal(moduleDecl, typeDatabase);
        var emissionCtx = new ModuleEmissionContext();
        var context = new TypeHandlerContext(null, new(), null, EmissionContext: emissionCtx);
        handler.Emit(csWriter, swiftWriter, env, new Conductor(new NullLoggerFactory()), context);
        _rows = ReportCollector.Complete()?.SkippedItems ?? new List<SkippedItem>();
        return (csStringWriter.ToString(), emissionCtx);
    }
}
