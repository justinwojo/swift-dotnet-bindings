// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using BindingsGeneration.Demangling;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Contract tests for <see cref="SwiftInterfaceFacts"/>: drift-loud completeness,
/// with-mutation safety, and pass-through verification that each field reaches
/// its consumer in <see cref="SwiftABIParser"/>.
/// </summary>
public class SwiftInterfaceFactsTests
{
    #region Structural / drift-loud tests

    [Fact]
    public void Facts_AreRequiredInitCollectionsAndEmptyPopulatesEveryField()
    {
        var properties = typeof(SwiftInterfaceFacts)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.Equal(34, properties.Length);

        var empty = SwiftInterfaceFacts.Empty;
        foreach (var property in properties)
        {
            var name = "SwiftInterfaceFacts." + property.Name;
            Assert.True(property.IsDefined(typeof(RequiredMemberAttribute)),
                $"{name} should be required.");
            Assert.True(property.GetMethod is { IsPublic: true }, $"{name} should have a public getter.");
            Assert.True(property.SetMethod is { IsPublic: true } setter &&
                setter.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit)),
                $"{name} should have a public init-only setter.");

            var type = property.PropertyType;
            Assert.True(type.IsGenericType &&
                (type.GetGenericTypeDefinition() == typeof(HashSet<>) ||
                 type.GetGenericTypeDefinition() == typeof(Dictionary<,>) ||
                 type.GetGenericTypeDefinition() == typeof(List<>)),
                $"{name} is {type}; expected HashSet, Dictionary, or List.");

            Assert.True(property.GetValue(empty) is IEnumerable values && !values.Cast<object>().Any(),
                $"Empty.{property.Name} should be populated with an empty collection.");
        }
    }

    [Fact]
    public void With_ReplacesSingleField_LeavesOthersUnchanged()
    {
        var customAvailability = new Dictionary<string, List<AvailabilityAnnotation>>
        {
            ["TestModule.Foo"] = new() { new AvailabilityAnnotation(
                Platform: "iOS",
                IntroducedVersion: "16.0",
                DeprecatedVersion: null,
                ObsoletedVersion: null,
                IsUnconditionallyDeprecated: false,
                IsUnconditionallyUnavailable: false,
                Message: null,
                Renamed: null) }
        };

        var baseline = SwiftInterfaceFacts.Empty;
        var facts = baseline with { AvailabilityAnnotations = customAvailability };

        Assert.Same(customAvailability, facts.AvailabilityAnnotations);
        // `with` re-uses the source's references for non-replaced fields.
        Assert.Same(baseline.InternalMemberKeys, facts.InternalMemberKeys);
        Assert.Same(baseline.PublicTypeNames, facts.PublicTypeNames);
        Assert.Same(baseline.MainActorTypes, facts.MainActorTypes);
    }

    [Fact]
    public void Empty_ReturnsFreshInstance_CollectionsAreIsolated()
    {
        // Per-access isolation: a caller mutating Empty's collections cannot contaminate
        // another caller's baseline. Required because the field types are concrete mutable
        // HashSet/Dictionary (chosen to match producer return types — see SwiftInterfaceFacts.cs).
        var first = SwiftInterfaceFacts.Empty;
        var second = SwiftInterfaceFacts.Empty;

        Assert.NotSame(first.InternalMemberKeys, second.InternalMemberKeys);
        Assert.NotSame(first.PublicTypeNames, second.PublicTypeNames);
        Assert.NotSame(first.AvailabilityAnnotations, second.AvailabilityAnnotations);

        first.InternalMemberKeys.Add("Contaminator");
        Assert.Empty(second.InternalMemberKeys);
    }

    #endregion

    #region Pass-through tests — representative facts reach their consumer
    // Type-level facts are checked on declarations from a normal ABI parse.

    [Fact]
    public void TypeFacts_ReachTheirConsumers()
    {
        var facts = SwiftInterfaceFacts.Empty with
        {
            MainActorTypes = new HashSet<string> { "Widget" },
            CustomActorTypes = new HashSet<string> { "Worker" },
            CustomActorIsolatorMap = new Dictionary<string, string> { ["Pipeline"] = "PipelineActor" },
            AvailabilityAnnotations = new Dictionary<string, List<AvailabilityAnnotation>>
            {
                ["Gadget"] = new() { new AvailabilityAnnotation("iOS", "16.0", null, null, false, false, null, null) },
            },
            ConventionCProtocols = new HashSet<string> { "Callback" },
        };
        var types = ParseModuleDecl(facts,
            ("Widget", "Struct"), ("Worker", "Class"), ("Pipeline", "Class"),
            ("Gadget", "Struct"), ("Callback", "Protocol")).Types.ToDictionary(t => t.Name);

        Assert.True(types["Widget"].IsMainActorIsolated, "Widget should be MainActor-isolated.");
        Assert.True(types["Worker"].IsCustomActor, "Worker should be a custom actor.");
        Assert.False(types["Widget"].IsCustomActor, "Widget should not be a custom actor.");
        Assert.Null(types["Widget"].AvailabilityAnnotations);
        var pipeline = types["Pipeline"];
        Assert.True(pipeline.IsCustomActorIsolated, "Pipeline should be custom actor-isolated.");
        Assert.Equal("PipelineActor", pipeline.CustomActorIsolatorName);
        Assert.False(types["Gadget"].IsMainActorIsolated, "Gadget should not be MainActor-isolated.");
        var gadgetAvailability = types["Gadget"].AvailabilityAnnotations;
        Assert.True(gadgetAvailability is { Count: 1 }, "Gadget should have one availability annotation.");
        var entry = Assert.Single(gadgetAvailability!);
        Assert.Equal("iOS", entry.Platform);
        Assert.Equal("16.0", entry.IntroducedVersion);
        var callback = Assert.IsType<ProtocolDecl>(types["Callback"]);
        Assert.True(callback.HasConventionCClosureParameters, "Callback should carry the convention(c) fact.");
    }

    [Fact]
    public void EmptyFacts_LeavesAllConsumerFlagsAtDefaults()
    {
        // Smoke test: every fact field empty produces a clean parse with no flags set.
        var typeDecl = ParseSingleType(SwiftInterfaceFacts.Empty, "Plain", "Struct");

        Assert.False(typeDecl.IsMainActorIsolated);
        Assert.False(typeDecl.IsCustomActor);
        Assert.False(typeDecl.IsCustomActorIsolated);
        Assert.Null(typeDecl.CustomActorIsolatorName);
        Assert.Null(typeDecl.AvailabilityAnnotations);
        Assert.False(typeDecl.IsModuleInternal);
    }

    [Fact]
    public void PublicTypeNames_NonEmpty_KeepsOnlyListedTypesPublic()
    {
        // The interface lists public types, so absence marks an ABI-only type internal.
        var facts = SwiftInterfaceFacts.Empty with
        {
            PublicTypeNames = new HashSet<string> { "Listed", "OtherPublic" }
        };
        var types = ParseModuleDecl(facts, ("Listed", "Struct"), ("SecretImpl", "Struct"))
            .Types.ToDictionary(t => t.Name);

        Assert.False(types["Listed"].IsModuleInternal, "Listed should remain public.");
        Assert.True(types["SecretImpl"].IsModuleInternal, "SecretImpl should become internal.");
    }

    // Finding 23 — @objc(CustomName) end-to-end generator-golden (full chain, not just pass-through).
    [Fact]
    public void ObjCRuntimeName_FlowsThroughToEmittedSidecar()
    {
        // ISSUE C(#1) generator-golden for F23's linchpin (@objc(CustomName)). A true sim
        // "round-trip through ObjC registration" is infeasible AND meaningless here: the custom
        // runtime name never reaches the generated C# — the .cs is byte-identical with or without
        // the rename. objcRuntimeName lives ONLY in the swift-types.json sidecar, consumed at BUILD
        // time to drop ObjC @interface decls a mixed framework's Swift side already owns. BindingTests
        // is a pure-Swift pipeline, so that consumer never fires on-device. The single ABI-observable
        // artifact is therefore the emitted sidecar, asserted full-chain below:
        //   ObjCRuntimeNames fact (top-level key "Widget" → "MOSWidget")
        //     → SwiftABIParser.ApplyObjCRuntimeName (qualified-path bridge → TypeDecl.ObjCRuntimeName)
        //     → SwiftTypeOwnershipManifestEmitter.Emit (swift-types.json) → ReadOwnedObjCRuntimeNames
        // The host's extraction of @objc(CustomName) from real .swiftinterface text into the
        // ObjCRuntimeNames fact is covered by
        // SwiftSyntaxInterfaceFactsProducerTests.ObjCRuntimeName_ExtractsCustomName; this test starts
        // from that fact and exercises the ApplyObjCRuntimeName bridge no other test covers.
        var outDir = Directory.CreateTempSubdirectory("sb-objc-customname-");
        try
        {
            // 1. The ObjCRuntimeNames fact as the host produces it (top-level key = "Widget").
            var runtimeNames = new Dictionary<string, string> { ["Widget"] = "MOSWidget" };

            // 2. Facts → parser → model. Exercises ApplyObjCRuntimeName + BuildTypeQualifiedPath, the
            //    one bridge no other test covers (producer tests stop at the map; manifest tests start
            //    from a model with ObjCRuntimeName already set).
            var facts = SwiftInterfaceFacts.Empty with { ObjCRuntimeNames = runtimeNames };
            var module = ParseModuleDecl(facts, ("Widget", "Class"));
            var classDecl = Assert.Single(module.Types);
            Assert.Equal("MOSWidget", classDecl.ObjCRuntimeName);

            // 3. Emit the real sidecar and read the owned ObjC runtime names back out of it.
            SwiftTypeOwnershipManifestEmitter.Emit(module, outDir.FullName, NullLogger.Instance);
            Assert.True(File.Exists(Path.Combine(outDir.FullName, SwiftTypeOwnershipManifest.FileName)));
            var owned = SwiftTypeOwnershipManifestEmitter.ReadOwnedObjCRuntimeNames(outDir.FullName);

            // The @objc(CustomName) value is what survives into emitted output as the dedup key …
            Assert.Contains("MOSWidget", owned);
            // … and the C# projection (the Swift source name) is NOT the key.
            Assert.DoesNotContain("Widget", owned);
        }
        finally
        {
            outDir.Delete(recursive: true);
        }
    }

    #endregion

    #region ResolveForeignExtensions partition tests

    [Fact]
    public void ResolveForeignExtensions_QualifiedSameModule_IsExcluded()
    {
        // `Mod.LocalType` when moduleName="Mod" is owned by this module — not foreign.
        var facts = SwiftInterfaceFacts.Empty with
        {
            ExtensionMemberCandidates = new List<ExtensionMemberCandidate>
            {
                MakeCandidate("Mod.LocalType", "ping"),
            },
        };

        var result = facts.ResolveForeignExtensions("Mod", new HashSet<string> { "LocalType" });

        Assert.Empty(result);
    }

    [Theory]
    [InlineData("Mod.Token")]
    [InlineData("Token")]
    public void ResolveForeignExtensions_OwnObjCClass_IsIncludedUnderItsQualifiedName(string spelling)
    {
        // The module's own Objective-C class (the Objective-C half of a mixed framework) has no Swift
        // declaration to carry its extension members, so they take the foreign-extension path.
        var facts = SwiftInterfaceFacts.Empty with
        {
            ExtensionMemberCandidates = new List<ExtensionMemberCandidate>
            {
                MakeCandidate(spelling, "doubled"),
                MakeCandidate("Mod.LocalType", "ping"),
            },
        };

        var result = facts.ResolveForeignExtensions(
            "Mod", new HashSet<string> { "LocalType" }, new HashSet<string> { "Mod.Token" });

        var entry = Assert.Single(result);
        Assert.Equal("Mod.Token", entry.Key);
        Assert.Equal("doubled", Assert.Single(entry.Value).MethodName);
    }

    [Fact]
    public void ResolveForeignExtensions_QualifiedForeignModule_IsIncluded()
    {
        // `UIKit.UIView` when moduleName="Mod" is foreign — module prefix mismatches.
        // Result key is the verbatim ExtendedTypeName.
        var facts = SwiftInterfaceFacts.Empty with
        {
            ExtensionMemberCandidates = new List<ExtensionMemberCandidate>
            {
                MakeCandidate("UIKit.UIView", "addBorder"),
            },
        };

        var result = facts.ResolveForeignExtensions("Mod", new HashSet<string>());

        var entry = Assert.Single(result);
        Assert.Equal("UIKit.UIView", entry.Key);
        var decl = Assert.Single(entry.Value);
        Assert.Equal("UIKit.UIView", decl.ProtocolQualifiedName);
        Assert.Equal("addBorder", decl.MethodName);
    }

    [Fact]
    public void ResolveForeignExtensions_UnqualifiedOwnedType_IsExcluded()
    {
        // `MyType` (no dot) when moduleTypeNames contains it — owned, not foreign.
        var facts = SwiftInterfaceFacts.Empty with
        {
            ExtensionMemberCandidates = new List<ExtensionMemberCandidate>
            {
                MakeCandidate("MyType", "doStuff"),
            },
        };

        var result = facts.ResolveForeignExtensions("Mod",
            new HashSet<string> { "MyType" });

        Assert.Empty(result);
    }

    [Fact]
    public void ResolveForeignExtensions_UnqualifiedUnknownType_IsIncluded()
    {
        // `Stranger` (no dot) — not in moduleTypeNames, not a protocol — treated as foreign.
        var facts = SwiftInterfaceFacts.Empty with
        {
            ExtensionMemberCandidates = new List<ExtensionMemberCandidate>
            {
                MakeCandidate("Stranger", "act"),
            },
        };

        var result = facts.ResolveForeignExtensions("Mod", new HashSet<string>());

        var entry = Assert.Single(result);
        Assert.Equal("Stranger", entry.Key);
        Assert.Equal("Stranger", entry.Value[0].ProtocolQualifiedName);
    }

    [Fact]
    public void ResolveForeignExtensions_UnqualifiedProtocol_IsExcluded()
    {
        // `MyProto` (no dot) listed in ProtocolNames — surfaced via ProtocolExtensionMethods,
        // never as a foreign-type extension.
        var facts = SwiftInterfaceFacts.Empty with
        {
            ProtocolNames = new HashSet<string> { "MyProto" },
            ExtensionMemberCandidates = new List<ExtensionMemberCandidate>
            {
                MakeCandidate("MyProto", "describe"),
            },
        };

        var result = facts.ResolveForeignExtensions("Mod", new HashSet<string>());

        Assert.Empty(result);
    }

    [Fact]
    public void ResolveForeignExtensions_QualifiedProtocol_IsExcluded()
    {
        // `Mod.MyProto` where the typePath segment ("MyProto") matches a ProtocolNames entry —
        // even though it's qualified, the protocol-exclusion check uses typePath after the
        // first dot.
        var facts = SwiftInterfaceFacts.Empty with
        {
            ProtocolNames = new HashSet<string> { "MyProto" },
            ExtensionMemberCandidates = new List<ExtensionMemberCandidate>
            {
                MakeCandidate("Mod.MyProto", "describe"),
            },
        };

        var result = facts.ResolveForeignExtensions("Mod", new HashSet<string>());

        Assert.Empty(result);
    }

    /// <summary>
    /// A protocol of this module named like another module's type does not hide that type's
    /// extensions: the module qualifier decides, for members and for dropped declarations alike.
    /// </summary>
    [Fact]
    public void ResolveForeignExtensions_OtherModulesTypeNamedLikeALocalProtocol_IsIncluded()
    {
        var facts = SwiftInterfaceFacts.Empty with
        {
            ProtocolNames = new HashSet<string> { "Measurement" },
            ExtensionMemberCandidates = new List<ExtensionMemberCandidate>
            {
                MakeCandidate("Foundation.Measurement", "describe"),
            },
            DroppedExtensionCandidates = new List<DroppedExtensionCandidate>
            {
                new()
                {
                    ExtendedTypeName = "Foundation.Measurement", Kind = "initializer", Name = "init",
                    PrintedName = "init(seed:)", RawSignature = "public init(seed: Swift.Int)",
                    IsStatic = false, Reason = "not read",
                },
            },
        };

        Assert.Single(facts.ResolveForeignExtensions("Mod", new HashSet<string>()));
        Assert.Single(facts.ResolveForeignDroppedExtensionCandidates("Mod", new HashSet<string>()));
    }

    [Fact]
    public void ResolveForeignDroppedExtensionCandidates_UnqualifiedOwnObjCClass_IsKeyedByItsQualifiedName()
    {
        // A dropped declaration pairs with the parser's parked row by receiver name, which the parser
        // records module-qualified.
        var facts = SwiftInterfaceFacts.Empty with
        {
            DroppedExtensionCandidates = new List<DroppedExtensionCandidate>
            {
                new()
                {
                    ExtendedTypeName = "Token", Kind = "initializer", Name = "init",
                    PrintedName = "init(seed:)", RawSignature = "public convenience init(seed: Swift.Int)",
                    IsStatic = false, WhereClause = "", Reason = "not read",
                },
            },
        };

        var candidate = Assert.Single(facts.ResolveForeignDroppedExtensionCandidates(
            "Mod", new HashSet<string>(), new HashSet<string> { "Mod.Token" }));
        Assert.Equal("Mod.Token", candidate.ExtendedTypeName);
        Assert.Equal(("init(seed:)", "not read"), (candidate.PrintedName, candidate.Reason));
    }

    [Fact]
    public void ResolveForeignExtensions_GroupsCandidates_BySameExtendedTypeName()
    {
        // Multiple candidates on the same foreign type accumulate under a single dictionary
        // entry, in source order.
        var facts = SwiftInterfaceFacts.Empty with
        {
            ExtensionMemberCandidates = new List<ExtensionMemberCandidate>
            {
                MakeCandidate("UIKit.UIView", "first"),
                MakeCandidate("UIKit.UIView", "second"),
                MakeCandidate("UIKit.UILabel", "third"),
            },
        };

        var result = facts.ResolveForeignExtensions("Mod", new HashSet<string>());

        Assert.Equal(2, result.Count);
        Assert.Equal(new[] { "first", "second" },
            result["UIKit.UIView"].Select(d => d.MethodName).ToArray());
        Assert.Equal(new[] { "third" },
            result["UIKit.UILabel"].Select(d => d.MethodName).ToArray());
    }

    [Fact]
    public void ResolveForeignExtensions_CandidateToDecl_PreservesEveryField()
    {
        // The 1:1 candidate→decl conversion must carry every behavioral field through.
        // Drift-loud guard: if a field is added to ExtensionMemberCandidate without updating
        // CandidateToDecl, this assertion fails.
        var candidate = new ExtensionMemberCandidate
        {
            ExtendedTypeName = "Foreign.Type",
            MethodName = "exotic",
            RawSignature = "public mutating func exotic<T>() async throws -> Self where T : Bound",
            PrintedName = "exotic()",
            ReturnsSelf = true,
            IsMainActorIsolated = true,
            IsStatic = true,
            IsProperty = false,
            HasSetter = false,
            IsDeprecated = true,
            IsMutating = true,
            WhereConstraints = new List<string> { "T : Bound" },
        };
        var facts = SwiftInterfaceFacts.Empty with
        {
            ExtensionMemberCandidates = new List<ExtensionMemberCandidate> { candidate },
        };

        var decl = facts.ResolveForeignExtensions("Mod", new HashSet<string>())["Foreign.Type"][0];

        Assert.Equal("Foreign.Type", decl.ProtocolQualifiedName);
        Assert.Equal(candidate.MethodName, decl.MethodName);
        Assert.Equal(candidate.RawSignature, decl.RawSignature);
        Assert.Equal(candidate.PrintedName, decl.PrintedName);
        Assert.Equal(candidate.ReturnsSelf, decl.ReturnsSelf);
        Assert.Equal(candidate.IsMainActorIsolated, decl.IsMainActorIsolated);
        Assert.Equal(candidate.IsStatic, decl.IsStatic);
        Assert.Equal(candidate.IsProperty, decl.IsProperty);
        Assert.Equal(candidate.HasSetter, decl.HasSetter);
        Assert.Equal(candidate.IsDeprecated, decl.IsDeprecated);
        Assert.Equal(candidate.IsMutating, decl.IsMutating);
        Assert.Equal(candidate.WhereConstraints, decl.WhereConstraints);
        // Defensive copy — mutating the source must not contaminate the decl.
        candidate.WhereConstraints.Add("INTRUDER");
        Assert.DoesNotContain("INTRUDER", decl.WhereConstraints);
    }

    private static ExtensionMemberCandidate MakeCandidate(string extendedTypeName, string methodName) =>
        new()
        {
            ExtendedTypeName = extendedTypeName,
            MethodName = methodName,
            RawSignature = $"public func {methodName}()",
            PrintedName = $"{methodName}()",
        };

    #endregion

    #region Helpers

    private static TypeDecl ParseSingleType(SwiftInterfaceFacts facts, string typeName, string declKind)
        => Assert.Single(ParseModuleDecl(facts, (typeName, declKind)).Types);

    private static ModuleDecl ParseModuleDecl(SwiftInterfaceFacts facts, params (string Name, string Kind)[] types)
    {
        var moduleNode = new
        {
            Kind = "Import",
            DeclKind = "",
            Name = "TestModule",
            MangledName = "",
            PrintedName = "TestModule",
            ModuleName = "TestModule",
            DeclAttributes = System.Array.Empty<string>(),
            @static = false,
            IsInternal = false,
            GenericSig = "",
            sugared_genericSig = "",
            throwing = false,
            AccessorKind = "",
            EnumRawTypeName = "",
            paramValueOwnership = "",
            hasDefaultArg = false,
            Children = System.Array.Empty<object>(),
            Conformances = System.Array.Empty<object>(),
            Accessors = System.Array.Empty<object>(),
        };

        var typeNodes = types.Select(type => new
        {
            Kind = "TypeDecl",
            DeclKind = type.Kind,
            Name = type.Name,
            MangledName = "$s10TestModule" + type.Name.Length + type.Name +
                (type.Kind == "Protocol" ? "P" : type.Kind == "Class" ? "CN" : "V"),
            PrintedName = type.Name,
            ModuleName = "TestModule",
            DeclAttributes = System.Array.Empty<string>(),
            @static = false,
            IsInternal = false,
            GenericSig = "",
            sugared_genericSig = "",
            throwing = false,
            AccessorKind = "",
            EnumRawTypeName = "",
            paramValueOwnership = "",
            hasDefaultArg = false,
            Children = System.Array.Empty<object>(),
            Conformances = System.Array.Empty<object>(),
            Accessors = System.Array.Empty<object>(),
        });

        var root = new
        {
            ABIRoot = new
            {
                Kind = "Root",
                Name = "Root",
                PrintedName = "Root",
                Children = new object[] { moduleNode }.Concat(typeNodes).ToArray(),
            },
        };

        var path = Path.GetTempFileName();
        File.WriteAllText(path, JsonConvert.SerializeObject(root));
        try
        {
            var parser = new SwiftABIParser(
                path,
                new TypeDatabase(),
                CreateEmptyDemanglingResults(),
                NullLogger.Instance,
                facts);
            return parser.ParseModule().ModuleDecl;
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static DemanglingResults CreateEmptyDemanglingResults()
    {
        var ctor = typeof(DemanglingResults).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            [typeof(IReduction[]), typeof(HashSet<string>)],
            modifiers: null)!;
        return (DemanglingResults)ctor.Invoke([System.Array.Empty<IReduction>(), null!]);
    }

    #endregion
}
