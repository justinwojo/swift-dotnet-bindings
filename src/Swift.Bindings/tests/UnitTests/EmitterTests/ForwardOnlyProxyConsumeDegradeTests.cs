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
/// The consume-degrade marker (SB0008) tracks reverse-carrier availability, not proxy-class existence.
/// A protocol with an initializer or static requirement beside instance members gets a forward-only
/// proxy: Swift-vended <c>any P</c> values read through their own witness table, but no EveryProtocol
/// conformance exists, so a C#-authored conformer passed to a CONSUME position never reaches Swift.
/// Such a member must keep its SB0008 marker and its ConsumeDegraded report row, exactly as it did
/// while the proxy was fully suppressed. A protocol with a working reverse carrier must not.
/// </summary>
[Collection("ReportCollector")]
public class ForwardOnlyProxyConsumeDegradeTests : IDisposable
{
    public ForwardOnlyProxyConsumeDegradeTests() => ReportCollector.Reset();

    public void Dispose() => ReportCollector.Reset();

    private const string ModuleName = "TestModule";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ForwardOnlyProxy_ScalarConsumeParameter_CarriesConsumeDegradeMarker(bool wrapperLibrary)
    {
        var protocolDecl = BuildProtocol("Boxable", withInitRequirement: true);
        var (cs, ctx) = EmitModule(protocolDecl, "BoxHost", "apply", ParameterShape.Scalar, wrapperLibrary);

        // Positive control: the real ModuleHandler admitted the protocol as forward-only and emitted
        // its proxy class, so this is the forward-only cell, not the suppressed one.
        Assert.True(ctx.IsReadOnlyProxy("TestModule.Boxable"));
        Assert.Contains("class BoxableProxy", cs);

        var row = Assert.Single(ConsumeDegradedRows(), r => r.Name.Contains("apply"));
        Assert.Contains("BoxableProxy", row.Details);
        // Without a wrapper library the member carries the SB0001 no-wrapper [Obsolete], and C# allows
        // one [Obsolete] per member, so the consume degrade surfaces through its report row alone.
        if (wrapperLibrary)
            Assert.True(MemberCarriesConsumeDegradeMarker(cs, "Apply"),
                "a member consuming a forward-only proxy's existential must carry the SB0008 marker");
    }

    [Fact]
    public void ForwardOnlyProxy_CollectionConsumeParameter_CarriesConsumeDegradeMarker()
    {
        var protocolDecl = BuildProtocol("Boxable", withInitRequirement: true);
        var (cs, ctx) = EmitModule(protocolDecl, "BoxHost", "applyAll", ParameterShape.Array, wrapperLibrary: true);

        Assert.True(ctx.IsReadOnlyProxy("TestModule.Boxable"));
        Assert.True(MemberCarriesConsumeDegradeMarker(cs, "ApplyAll"),
            "a member consuming [any P] for a forward-only proxy must carry the SB0008 marker");
    }

    [Theory]
    [InlineData(ParameterShape.Scalar, "Apply", true)]
    [InlineData(ParameterShape.Scalar, "Apply", false)]
    [InlineData(ParameterShape.Array, "ApplyAll", true)]
    public void FullProxy_ConsumeParameter_HasNoConsumeDegradeMarker(ParameterShape shape, string csMember, bool wrapperLibrary)
    {
        // Negative control: without the initializer requirement the reverse carrier exists, so a
        // C#-authored conformer does reach Swift and nothing degrades.
        var protocolDecl = BuildProtocol("Boxable", withInitRequirement: false);
        var swiftMember = shape == ParameterShape.Scalar ? "apply" : "applyAll";
        var (cs, ctx) = EmitModule(protocolDecl, "BoxHost", swiftMember, shape, wrapperLibrary);

        Assert.False(ctx.IsReadOnlyProxy("TestModule.Boxable"));
        Assert.Contains("class BoxableProxy", cs);
        Assert.False(MemberCarriesConsumeDegradeMarker(cs, csMember));
        Assert.Empty(ConsumeDegradedRows());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ForwardOnlyProxy_ScalarConsumeParameter_KeepsWrapFallback(bool wrapperLibrary)
    {
        // The degrade is a marker, not a removal: the forward-only proxy class exists, so the wrap
        // fallback stays and a C#-authored conformer fails fast through the proxy's own
        // NotSupportedException rather than an InvalidCastException from the no-fallback overload.
        var protocolDecl = BuildProtocol("Boxable", withInitRequirement: true);
        var (cs, _) = EmitModule(protocolDecl, "BoxHost", "apply", ParameterShape.Scalar, wrapperLibrary);

        // Scoped to the consuming member: the proxy's own factories also spell `new BoxableProxy(`.
        Assert.Contains("new BoxableProxy(", MemberBody(cs, "Apply"));
    }

    [Fact]
    public void ForwardOnlyProxy_ReverseReceiverReturn_RecordsConsumeDegradedRow()
    {
        // A full-proxy protocol whose requirement RETURNS `any Boxable`: Swift calls a C#-authored
        // conformer, and the receiver hands its result C#→Swift. A C#-authored Boxable has no reverse
        // carrier there either, so the receiver records the same consume-degraded row.
        var boxable = BuildProtocol("Boxable", withInitRequirement: true);
        var vending = BuildProtocol("BoxVending", withInitRequirement: false);
        vending.Methods.Add(new MethodDecl
        {
            Name = "vend",
            MangledName = $"$s10{ModuleName}10BoxVendingP4vendAA7Boxable_pyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = "",
                    SwiftTypeSpec = new NamedTypeSpec($"{ModuleName}.Boxable") { IsAny = true },
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        });
        var (cs, ctx) = EmitModule(boxable, "BoxHost", "apply", ParameterShape.Scalar, wrapperLibrary: true, extraProtocol: vending);

        Assert.True(ctx.IsReadOnlyProxy("TestModule.Boxable"));
        Assert.False(ctx.IsReadOnlyProxy("TestModule.BoxVending"));
        Assert.Contains("class BoxVendingProxy", cs);
        var row = Assert.Single(ConsumeDegradedRows(), r => r.Name.Contains("vend"));
        Assert.Contains("BoxableProxy", row.Details);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ForwardOnlyProxy_ScalarSubscriptSetter_RecordsOneConsumeDegradedRow(bool wrapperLibrary)
    {
        // A settable `subscript(_:) -> any P` consumes its scalar value through the setter accessor
        // method's own `newValue` parameter, whose consume gate records the degrade, exactly as a scalar
        // property setter's does. The indexer's own projection walk must not record the same value a
        // second time as a subscript row: one member, one row.
        var protocolDecl = BuildProtocol("Boxable", withInitRequirement: true);
        var (cs, ctx) = EmitModule(protocolDecl, "BoxHost", "subscript", ParameterShape.SettableSubscript, wrapperLibrary);

        Assert.True(ctx.IsReadOnlyProxy("TestModule.Boxable"));
        // Positive control: the indexer and its setter were emitted, so the setter's consume path ran.
        Assert.Contains("this[", cs);
        Assert.Contains("subscript_Set", cs);

        // The surviving row is the setter accessor method's, as for a scalar property setter.
        var row = Assert.Single(ConsumeDegradedRows());
        Assert.Equal(BindingItemKind.Method, row.Kind);
        Assert.Equal("subscript_Set", row.Name);
        Assert.Contains("BoxableProxy", row.Details);
    }

    [Theory]
    [InlineData(true, ParameterShape.CountThenDefaultedOptional)]
    [InlineData(false, ParameterShape.CountThenDefaultedOptional)]
    [InlineData(true, ParameterShape.CountThenDefaultedOptionalArray)]
    public void ForwardOnlyProxy_DefaultedExistentialTail_KeepsAnUnmarkedOverloadWithoutIt(bool forwardOnly, ParameterShape shape)
    {
        // apply(count: Int, base: (any P)? = nil). The primary consumes the existential, so on a
        // forward-only proxy it carries SB0008. A caller that leaves `base` out hands C# nothing
        // Swift cannot take, so it must reach an unmarked overload without `base` rather than the
        // marked primary through its C# default. With a reverse carrier nothing degrades and the
        // primary's C# default serves that caller.
        var protocolDecl = BuildProtocol("Boxable", withInitRequirement: forwardOnly);
        var (cs, ctx) = EmitModule(protocolDecl, "BoxHost", "apply", shape, wrapperLibrary: true);

        Assert.Equal(forwardOnly, ctx.IsReadOnlyProxy("TestModule.Boxable"));
        // The int-narrowing forwarders (`=> Apply((nint)count, ...)`) follow their target's marker.
        var declarations = ApplyDeclarations(cs).Where(d => !d.Signature.Contains("=>")).ToList();
        var listing = string.Join("\n", declarations.Select(d => (d.Marked ? "[SB0008] " : "") + d.Signature));
        var primary = Assert.Single(declarations, d => d.Signature.Contains("IBoxable"));
        Assert.Equal(forwardOnly, primary.Marked);
        if (forwardOnly)
        {
            Assert.True(declarations.Count == 2, listing);
            var trimmed = Assert.Single(declarations, d => !d.Signature.Contains("IBoxable"));
            Assert.False(trimmed.Marked, "the overload without the existential must not carry SB0008: " + trimmed.Signature);
        }
        else
        {
            Assert.True(declarations.Count == 1, listing);
            Assert.Contains("= null", primary.Signature);
        }
    }

    [Theory]
    [InlineData(ParameterShape.CountThenDefaultedOptional)]
    [InlineData(ParameterShape.CountThenDefaultedOptionalArray)]
    public void ForwardOnlyProxy_AsyncDefaultedExistentialTail_KeepsAnUnmarkedOverloadWithoutIt(ParameterShape shape)
    {
        // apply(count: Int, base: (any P)? = nil) async. As in the synchronous case, a caller that
        // leaves `base` out must reach an unmarked overload. Both members end in an optional
        // CancellationToken, so the primary's `= null` would tie that call with the trim (CS0121):
        // the primary requires `base` in C# instead, and the trim takes the short call.
        var protocolDecl = BuildProtocol("Boxable", withInitRequirement: true);
        var (cs, ctx) = EmitModule(protocolDecl, "BoxHost", "apply", shape, wrapperLibrary: true, isAsync: true);

        Assert.True(ctx.IsReadOnlyProxy("TestModule.Boxable"));
        var declarations = ApplyDeclarations(cs).Where(d => !d.Signature.Contains("=>")).ToList();
        var listing = string.Join("\n", declarations.Select(d => (d.Marked ? "[SB0008] " : "") + d.Signature));
        Assert.True(declarations.Count == 2, listing);
        var primary = Assert.Single(declarations, d => d.Signature.Contains("IBoxable"));
        Assert.True(primary.Marked, listing);
        Assert.DoesNotContain("= null", primary.Signature);
        Assert.Contains("CancellationToken cancellationToken = default", primary.Signature);
        var trimmed = Assert.Single(declarations, d => !d.Signature.Contains("IBoxable"));
        Assert.False(trimmed.Marked, "the overload without the existential must not carry SB0008: " + trimmed.Signature);
        Assert.Matches(@"ApplyAsync\(\s*nint count, global::System\.Threading\.CancellationToken cancellationToken = default\)", trimmed.Signature);
    }

    // Every public Apply(...) declaration line, with whether an SB0008 [Obsolete] sits directly above it.
    private static List<(string Signature, bool Marked)> ApplyDeclarations(string cs)
    {
        var lines = cs.Split('\n');
        var found = new List<(string, bool)>();
        for (int i = 0; i < lines.Length; i++)
        {
            if (!Regex.IsMatch(lines[i], @"\bpublic\b[^=;]*\bApply(Async)?\s*\("))
                continue;
            bool marked = false;
            for (int j = i - 1; j >= 0 && j >= i - 8; j--)
            {
                var prior = lines[j].Trim();
                if (prior.Length == 0 || prior.StartsWith("///"))
                    continue;
                if (!prior.StartsWith("["))
                    break;
                if (prior.Contains("Obsolete") && prior.Contains("\"SB0008\""))
                    marked = true;
            }
            found.Add((lines[i].Trim(), marked));
        }
        return found;
    }

    public enum ParameterShape { Scalar, Array, SettableSubscript, CountThenDefaultedOptional, CountThenDefaultedOptionalArray }

    private List<SkippedItem> _rows = new();

    private IReadOnlyList<SkippedItem> ConsumeDegradedRows() =>
        _rows.Where(r => r.Reason == SkipReason.SuppressedProxyMemberDegraded
                         && r.Details != null && r.Details.Contains("(consume-degraded)")).ToList();

    // The declaration and body of the first public member named csMember, through its closing brace.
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

    // An [Obsolete(..., DiagnosticId = "SB0008")] attribute directly above the member declaration.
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

    private static ProtocolDecl BuildProtocol(string name, bool withInitRequirement)
    {
        var protocol = new ProtocolDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{ModuleName}.{name}"),
            MangledName = $"$s10{ModuleName}{name.Length}{name}P",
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
        protocol.Methods.Add(BuildMethod("ping", $"$s10{ModuleName}{name.Length}{name}P4pingyyF", isConstructor: false));
        if (withInitRequirement)
            protocol.Methods.Add(BuildMethod("init", $"$s10{ModuleName}{name.Length}{name}PxycfC", isConstructor: true));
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

    // A retained class with one instance member consuming `any P` (or `[any P]`). A type member routes
    // its existential through TypeProjectionFactory -> ExistentialProjection, the consume path under test.
    private static ClassDecl BuildConsumerClass(string typeName, string memberName, string protocolName, ParameterShape shape, ModuleDecl owner, bool isAsync = false)
    {
        var consumer = new ClassDecl
        {
            Name = typeName,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{owner.Name}.{typeName}"),
            MangledName = $"$s10{owner.Name}{typeName.Length}{typeName}CN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = owner,
            ModuleDecl = owner
        };
        TypeSpec existential = new NamedTypeSpec($"{owner.Name}.{protocolName}") { IsAny = true };
        if (shape == ParameterShape.SettableSubscript)
        {
            consumer.Subscripts.Add(BuildSettableSubscript(consumer, owner, existential, protocolName));
            return consumer;
        }
        TypeSpec paramType = shape switch
        {
            ParameterShape.Scalar => existential,
            ParameterShape.Array => new NamedTypeSpec("Swift.Array", existential),
            ParameterShape.CountThenDefaultedOptional => new NamedTypeSpec("Swift.Optional", existential),
            _ => new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.Array", existential)),
        };
        consumer.Methods.Add(new MethodDecl
        {
            Name = memberName,
            MangledName = $"$s10{owner.Name}{typeName.Length}{typeName}C{memberName.Length}{memberName}yy{protocolName}_pF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                VoidReturn(),
                new()
                {
                    Name = "base",
                    SwiftTypeSpec = paramType,
                    PrivateName = "base",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null,
                    HasDefaultArg = shape >= ParameterShape.CountThenDefaultedOptional,
                    SwiftDefaultExpression = shape >= ParameterShape.CountThenDefaultedOptional ? "nil" : null,
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = consumer,
            ModuleDecl = owner,
            Throws = false,
            IsAsync = isAsync,
            IsSynthesizedAccessor = false
        });
        if (shape >= ParameterShape.CountThenDefaultedOptional)
        {
            consumer.Methods[^1].CSSignature.Insert(1, new ArgumentDecl
            {
                Name = "count",
                SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                PrivateName = "count",
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = null
            });
        }
        return consumer;
    }

    // `subscript(index: Int) -> any P { get set }`, shaped as the ABI parser builds it: the getter
    // returns the value after its index, the setter takes `newValue` and then the index.
    private static SubscriptDecl BuildSettableSubscript(ClassDecl consumer, ModuleDecl owner, TypeSpec value, string protocolName)
    {
        ArgumentDecl Index() => new()
        {
            Name = "index",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            PrivateName = "index",
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = consumer,
            ModuleDecl = owner
        };
        var stem = $"$s10{owner.Name}{consumer.Name.Length}{consumer.Name}CyAA{protocolName.Length}{protocolName}_pSici";
        MethodDecl Accessor(string name, string mangled, List<ArgumentDecl> signature) => new()
        {
            Name = name,
            MangledName = mangled,
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = signature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = consumer,
            ModuleDecl = owner,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = true,
            IsAccessor = true
        };
        var getter = Accessor("subscript_Get", stem + "g", new List<ArgumentDecl>
        {
            new() { Name = "", SwiftTypeSpec = value, PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = consumer, ModuleDecl = owner },
            Index()
        });
        var setter = Accessor("subscript_Set", stem + "s", new List<ArgumentDecl>
        {
            VoidReturn(),
            new() { Name = "newValue", SwiftTypeSpec = value, PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = consumer, ModuleDecl = owner },
            Index()
        });
        return new SubscriptDecl
        {
            Name = "subscript",
            ReturnTypeSpec = value,
            IndexParameters = new List<ArgumentDecl> { Index() },
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getter }, new SetAccessorDecl { Method = setter } },
            MangledName = stem,
            ParentDecl = consumer,
            ModuleDecl = owner
        };
    }

    private static TypeDatabase BuildTypeDatabase(string protocolName, string consumerType, string? extraProtocol = null)
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        var module = new ModuleTypeDatabase(ModuleName, "/fake/path");
        module.RegisterType(
            SwiftTypeName.FromModuleQualifiedName($"{ModuleName}.{protocolName}"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(ModuleName, $"I{protocolName}"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{ModuleName}.{protocolName}"),
                MetadataAccessor = $"$s10{ModuleName}{protocolName.Length}{protocolName}Mp",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Protocol
            });
        if (extraProtocol != null)
            module.RegisterType(
                SwiftTypeName.FromModuleQualifiedName($"{ModuleName}.{extraProtocol}"),
                new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName(ModuleName, $"I{extraProtocol}"),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{ModuleName}.{extraProtocol}"),
                    MetadataAccessor = $"$s10{ModuleName}{extraProtocol.Length}{extraProtocol}Mp",
                    Flags = TypeRecordFlags.None,
                    Kind = TypeRecordKind.Protocol
                });
        module.RegisterType(
            SwiftTypeName.FromModuleQualifiedName($"{ModuleName}.{consumerType}"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(ModuleName, consumerType),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{ModuleName}.{consumerType}"),
                MetadataAccessor = $"$s10{ModuleName}{consumerType.Length}{consumerType}CMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        typeDatabase.AddModuleDatabase(module);
        return typeDatabase;
    }

    // Real ModuleHandler.Marshal + Emit over one protocol and one consumer class. The read-only marking
    // is NOT pre-seeded: ModuleHandler's own forward-only admission decides it.
    private (string cs, ModuleEmissionContext ctx) EmitModule(
        ProtocolDecl protocolDecl, string consumerType, string memberName, ParameterShape shape, bool wrapperLibrary,
        ProtocolDecl? extraProtocol = null, bool isAsync = false)
    {
        var moduleDecl = new ModuleDecl
        {
            Name = ModuleName,
            Dependencies = new List<string>(),
            Types = new List<TypeDecl> { protocolDecl },
            Methods = new List<MethodDecl>(),
            Properties = new List<PropertyDecl>(),
            Protocols = new List<ProtocolDecl> { protocolDecl },
            ParentDecl = null,
            ModuleDecl = null
        };
        protocolDecl.ModuleDecl = moduleDecl;
        if (extraProtocol != null)
        {
            // The proxy emitter qualifies proxy names against its protocol's own module.
            extraProtocol.ModuleDecl = moduleDecl;
            moduleDecl.Types.Add(extraProtocol);
            moduleDecl.Protocols.Add(extraProtocol);
        }
        moduleDecl.Types.Add(BuildConsumerClass(consumerType, memberName, protocolDecl.Name, shape, moduleDecl, isAsync));
        var typeDatabase = BuildTypeDatabase(protocolDecl.Name, consumerType, extraProtocol?.Name);
        // A wrapper library routes the member through WrapperEmitter (the @_cdecl wrapper path); without
        // one it takes the direct P/Invoke path (PInvokeEmitter). Both carry their own consume gate.
        typeDatabase.AsyncLibraryName = wrapperLibrary ? "TestModuleWrapper" : null;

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
