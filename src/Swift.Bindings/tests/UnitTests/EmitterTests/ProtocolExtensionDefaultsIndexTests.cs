#nullable enable
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for ProtocolExtensionDefaultsIndex — the index used by ProtocolConformanceValidator
/// to recognize protocol extension default implementations.
/// </summary>
public class ProtocolExtensionDefaultsIndexTests
{
    [Fact]
    public void HasMethodDefault_LooksUpOnlyMatchingMethodKey()
    {
        // Extension on VectorAnimation.AnyInterpolatable provides _interpolate default (direct protocol lookup)
        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["VectorAnimation.AnyInterpolatable"] = new()
            {
                CreateExtensionMethod("_interpolate", "_interpolate(to:amount:spatialOutTangent:spatialInTangent:)")
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, new List<ProtocolDecl>());

        Assert.True(index.HasMethodDefault("VectorAnimation.AnyInterpolatable",
            "_interpolate(to:amount:spatialOutTangent:spatialInTangent:)"));

        Assert.False(index.HasMethodDefault("VectorAnimation.AnyInterpolatable", "nonExistent()"));
    }

    [Fact]
    public void HasUnconstrainedDirectDefault_OnlyForUnconstrainedInstanceMembersOfTheProtocolItself()
    {
        // Reverse dispatch runs a Swift default for a C# implementer through a forwarding type that
        // conforms to the protocol alone, which picks up exactly these defaults.
        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["Kit.Delegate"] = new()
            {
                CreateExtensionMethod("plain", "plain(value:)"),
                CreateExtensionMethod("constrained", "constrained()", whereConstraints: new() { "Self : AnyObject" }),
                CreateExtensionMethod("both", "both()"),
                CreateExtensionMethod("both", "both()", whereConstraints: new() { "Self : Sendable" }),
                CreateExtensionProperty("readOnly"),
                CreateExtensionProperty("readWrite", hasSetter: true),
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, new List<ProtocolDecl>());

        Assert.True(index.HasUnconstrainedDirectMethodDefault("Kit.Delegate", "plain(value:)"));
        Assert.False(index.HasUnconstrainedDirectMethodDefault("Kit.Delegate", "constrained()"));
        // A constrained member spelling the same key may be the witness Swift picks instead.
        Assert.False(index.HasUnconstrainedDirectMethodDefault("Kit.Delegate", "both()"));
        Assert.False(index.HasUnconstrainedDirectMethodDefault("Kit.Other", "plain(value:)"));

        Assert.True(index.HasUnconstrainedDirectPropertyDefault("Kit.Delegate", "readOnly", requiresSetter: false));
        Assert.False(index.HasUnconstrainedDirectPropertyDefault("Kit.Delegate", "readOnly", requiresSetter: true));
        Assert.True(index.HasUnconstrainedDirectPropertyDefault("Kit.Delegate", "readWrite", requiresSetter: true));
    }

    [Fact]
    public void HasUnconstrainedDirectDefault_SubProtocolDefaultDoesNotCount()
    {
        // A default written on a refinement satisfies the parent's requirement for conformers of the
        // refinement only; a forwarding type conforming to the parent does not get it.
        var protocols = new List<ProtocolDecl>
        {
            CreateProtocolDecl("Parent", "Kit"),
            CreateProtocolDecl("Child", "Kit", inheritedFrom: "Kit.Parent"),
        };
        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["Kit.Child"] = new() { CreateExtensionMethod("ping", "ping()") }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, protocols);

        Assert.True(index.HasMethodDefault("Kit.Parent", "ping()"));
        Assert.False(index.HasUnconstrainedDirectMethodDefault("Kit.Parent", "ping()"));
        Assert.True(index.HasUnconstrainedDirectMethodDefault("Kit.Child", "ping()"));
    }

    [Fact]
    public void HasMethodDefault_ConstrainedExtension_IsIndexed()
    {
        // Constrained extensions (where T: SomeProtocol) ARE indexed — the Swift runtime
        // supplies the witness for any concrete type that satisfies the where-clause,
        // and the generator emits the corresponding C# requirement as a DIM that throws
        // NotSupportedException so the conformance compiles. Reproduces a constrained-
        // extension default on a protocol requirement (a DatabaseValueConvertible property
        // provided via the constrained RawRepresentable extension). The validator's
        // per-conformance-set overload narrows further when the conformance set actually applies.
        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["VectorAnimation.AnyInterpolatable"] = new()
            {
                CreateExtensionMethod("_interpolate", "_interpolate(to:amount:)", whereConstraints: new() { "Self.Value : Comparable" })
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, new List<ProtocolDecl>());

        Assert.True(index.HasMethodDefault("VectorAnimation.AnyInterpolatable", "_interpolate(to:amount:)"));
    }

    [Fact]
    public void HasPropertyDefault_ConstrainedExtension_DirectProto_AcceptedByNarrowOverload()
    {
        // The per-conformance-set narrow overload (HasPropertyDefault with concreteConformances)
        // returns true for a constrained default declared DIRECTLY on the queried protocol —
        // the conformance-set filter narrows sub-protocol providers, not direct-protocol entries.
        // The concrete conformer only directly conforms to DatabaseValueConvertible — not to any
        // sub-protocol that provides the default — so the narrow overload must accept the
        // direct-protocol constrained default by name match alone. The Swift typechecker has
        // already enforced the where-clause; the validator's job here is to confirm a witness
        // exists, not to re-derive Swift's where-clause logic.
        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["RecordStore.DatabaseValueConvertible"] = new()
            {
                CreateExtensionProperty("databaseValue",
                    whereConstraints: new() { "Self : RawRepresentable", "Self.RawValue : DatabaseValueConvertible" })
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, new List<ProtocolDecl>());

        // Conformance set contains ONLY the queried protocol — no sub-protocol detour.
        var conformances = new HashSet<string> { "RecordStore.DatabaseValueConvertible" };
        Assert.True(index.HasPropertyDefault("RecordStore.DatabaseValueConvertible", "databaseValue", conformances));
    }

    [Fact]
    public void HasMethodDefault_ConstrainedExtension_OnSubProtocol_RequiresConformance()
    {
        // The per-conformance-set narrow overload still requires sub-protocol membership for
        // INDIRECT defaults — broadening to include constrained extensions does not loosen
        // the sub-protocol gate. A constrained default that lives on a sub-protocol still
        // only counts when the concrete type actually conforms to that sub-protocol.
        var protocols = new List<ProtocolDecl>
        {
            CreateProtocolDecl("AnyInterpolatable", "VectorAnimation"),
            CreateProtocolDecl("Interpolatable", "VectorAnimation", inheritedFrom: "VectorAnimation.AnyInterpolatable")
        };
        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["VectorAnimation.Interpolatable"] = new()
            {
                CreateExtensionMethod("_interpolate", "_interpolate(to:amount:)",
                    whereConstraints: new() { "Self.Value : Comparable" })
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, protocols);

        // Conforming to the sub-protocol → default is reachable.
        var withSub = new HashSet<string> { "VectorAnimation.AnyInterpolatable", "VectorAnimation.Interpolatable" };
        Assert.True(index.HasMethodDefault("VectorAnimation.AnyInterpolatable", "_interpolate(to:amount:)", withSub));

        // Conforming only to the parent → constrained sub-protocol default does NOT apply.
        var onlyParent = new HashSet<string> { "VectorAnimation.AnyInterpolatable" };
        Assert.False(index.HasMethodDefault("VectorAnimation.AnyInterpolatable", "_interpolate(to:amount:)", onlyParent));
    }

    [Fact]
    public void HasMethodDefault_SubProtocol_SatisfiesParent_ViaInheritanceGraph()
    {
        // Interpolatable inherits AnyInterpolatable. Extension on Interpolatable provides _interpolate.
        // With the inheritance graph enabled, sub-protocol defaults DO satisfy parent
        // protocol requirements (Interpolatable inherits from AnyInterpolatable).
        var protocols = new List<ProtocolDecl>
        {
            CreateProtocolDecl("AnyInterpolatable", "VectorAnimation"),
            CreateProtocolDecl("Interpolatable", "VectorAnimation", inheritedFrom: "VectorAnimation.AnyInterpolatable")
        };

        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["VectorAnimation.Interpolatable"] = new()
            {
                CreateExtensionMethod("_interpolate", "_interpolate(to:amount:spatialOutTangent:spatialInTangent:)")
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, protocols);

        // Sub-protocol default is found for parent via inheritance graph
        Assert.True(index.HasMethodDefault("VectorAnimation.AnyInterpolatable",
            "_interpolate(to:amount:spatialOutTangent:spatialInTangent:)"));
    }

    [Fact]
    public void HasMethodDefault_SubProtocol_WithConcreteConformances_InheritanceGraphEnabled()
    {
        // Interpolatable inherits AnyInterpolatable.
        // With the inheritance graph enabled, sub-protocol defaults are found
        // for parent protocol queries when the concrete type conforms to both.
        var protocols = new List<ProtocolDecl>
        {
            CreateProtocolDecl("AnyInterpolatable", "VectorAnimation"),
            CreateProtocolDecl("Interpolatable", "VectorAnimation", inheritedFrom: "VectorAnimation.AnyInterpolatable")
        };

        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["VectorAnimation.Interpolatable"] = new()
            {
                CreateExtensionMethod("_interpolate", "_interpolate(to:amount:spatialOutTangent:spatialInTangent:)")
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, protocols);

        // Sub-protocol default IS found for parent via inheritance graph
        var conformances = new HashSet<string> { "VectorAnimation.AnyInterpolatable", "VectorAnimation.Interpolatable" };
        Assert.True(index.HasMethodDefault("VectorAnimation.AnyInterpolatable",
            "_interpolate(to:amount:spatialOutTangent:spatialInTangent:)", conformances));

        // Without conformance to the sub-protocol, its default doesn't apply
        var onlyParent = new HashSet<string> { "VectorAnimation.AnyInterpolatable" };
        Assert.False(index.HasMethodDefault("VectorAnimation.AnyInterpolatable",
            "_interpolate(to:amount:spatialOutTangent:spatialInTangent:)", onlyParent));
    }

    [Fact]
    public void HasMethodDefault_QualifiedNameMatching_NoCrossModuleCollision()
    {
        // Two different modules with same protocol name — should not cross-match
        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["ModuleA.Parser"] = new()
            {
                CreateExtensionMethod("parse", "parse()")
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, new List<ProtocolDecl>());

        Assert.True(index.HasMethodDefault("ModuleA.Parser", "parse()"));
        Assert.False(index.HasMethodDefault("ModuleB.Parser", "parse()"));
    }

    [Fact]
    public void HasPropertyDefault_DirectProtocolMatchesOnlyTheIndexedProperty()
    {
        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.Configurable"] = new()
            {
                CreateExtensionProperty("defaultConfig")
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, new List<ProtocolDecl>());

        var conformances = new HashSet<string> { "TestModule.Configurable" };
        Assert.True(index.HasPropertyDefault("TestModule.Configurable", "defaultConfig", conformances));
        Assert.False(index.HasPropertyDefault("TestModule.Configurable", "nonExistent", conformances));

        Assert.True(index.HasDirectPropertyDefault("TestModule.Configurable", "defaultConfig"));
        Assert.False(index.HasDirectPropertyDefault("TestModule.Configurable", "nonExistent"));
    }

    [Fact]
    public void HasPropertyDefault_StaticDefaultDoesNotSatisfyTheInstanceRequirementOfTheSameName()
    {
        // `static var mode` and `var mode` are two requirements. A default for the static one says
        // nothing about the instance one, which every property query asks about.
        var staticDefault = CreateExtensionProperty("mode");
        staticDefault.IsStatic = true;
        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.Twin"] = new() { staticDefault, CreateExtensionProperty("tag") }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, new List<ProtocolDecl>());

        Assert.False(index.HasPropertyDefault("TestModule.Twin", "mode"));
        Assert.False(index.HasDirectPropertyDefault("TestModule.Twin", "mode"));
        Assert.False(index.HasUnconstrainedDirectPropertyDefault("TestModule.Twin", "mode", requiresSetter: false));
        Assert.True(index.HasPropertyDefault("TestModule.Twin", "tag"));
    }

    [Fact]
    public void HasDirectMethodDefault_DirectProtocol_ReturnsTrue()
    {
        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.Configurable"] = new()
            {
                CreateExtensionMethod("configure", "configure()")
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, new List<ProtocolDecl>());

        Assert.True(index.HasDirectMethodDefault("TestModule.Configurable", "configure()"));
        Assert.False(index.HasDirectMethodDefault("TestModule.Configurable", "nonExistent()"));
    }

    [Fact]
    public void HasDirectMethodDefault_SubProtocolDefault_ReturnsFalseForParent()
    {
        // Extension on Worker (sub-protocol) provides process() — parent AnyWorker should NOT match
        var protocols = new List<ProtocolDecl>
        {
            CreateProtocolDecl("AnyWorker", "TestModule"),
            CreateProtocolDecl("Worker", "TestModule", inheritedFrom: "TestModule.AnyWorker")
        };
        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.Worker"] = new()
            {
                CreateExtensionMethod("process", "process()")
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, protocols);

        // Direct check on parent → false (default is on sub-protocol, not parent directly)
        Assert.False(index.HasDirectMethodDefault("TestModule.AnyWorker", "process()"));
        // Direct check on sub-protocol → true
        Assert.True(index.HasDirectMethodDefault("TestModule.Worker", "process()"));
        // Full traversal on parent → true (inheritance graph finds sub-protocol default)
        Assert.True(index.HasMethodDefault("TestModule.AnyWorker", "process()"));
    }

    [Fact]
    public void HasPropertyDefault_RequiresTheRequestedAccessor()
    {
        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.Readable"] = new()
            {
                CreateExtensionProperty("value"),
                CreateExtensionProperty("writable", hasSetter: true)
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, new List<ProtocolDecl>());

        var conformances = new HashSet<string> { "TestModule.Readable" };
        // Getter-only requirement → satisfied by getter-only default
        Assert.True(index.HasPropertyDefault("TestModule.Readable", "value", conformances, requiresSetter: false));
        Assert.False(index.HasPropertyDefault("TestModule.Readable", "value", conformances, requiresSetter: true));
        Assert.True(index.HasPropertyDefault("TestModule.Readable", "writable", conformances, requiresSetter: false));
        Assert.True(index.HasPropertyDefault("TestModule.Readable", "writable", conformances, requiresSetter: true));
    }

    #region Phantom Defaults Detection

    [Fact]
    public void DetectPhantomDefaults_PropertyMissingFromAllConformers_BecomesDefault()
    {
        // Protocol AnyValueProvider requires typeErasedStorage, but no conforming type has it.
        // Models the pattern where the PAT extension is invisible in the ABI JSON.
        var moduleDecl = CreateModuleDeclWithTypes("VectorAnimation");
        var protocol = CreateProtocolDeclWithProperties("AnyValueProvider", "VectorAnimation",
            new[] { ("typeErasedStorage", false), ("valueType", false) });
        protocol.Methods.Add(CreateVoidMethodForProtocol("hasUpdate", moduleDecl));
        moduleDecl.Protocols.Add(protocol);

        // FloatValueProvider conforms but only has valueType and hasUpdate — NOT typeErasedStorage
        var floatProvider = CreateClassDeclWithConformance("FloatValueProvider", moduleDecl, "AnyValueProvider");
        floatProvider.Properties.Add(CreateSimpleProperty("valueType", floatProvider, moduleDecl));
        floatProvider.Methods.Add(CreateSimpleMethod("hasUpdate", floatProvider, moduleDecl));
        moduleDecl.Types.Add(floatProvider);

        var index = new ProtocolExtensionDefaultsIndex(new(), moduleDecl.Protocols);
        index.DetectPhantomDefaults(moduleDecl);

        // typeErasedStorage should be detected as a phantom default
        Assert.True(index.HasDirectPropertyDefault("VectorAnimation.AnyValueProvider", "typeErasedStorage"));
        // valueType should NOT be a phantom default (present on FloatValueProvider)
        Assert.False(index.HasDirectPropertyDefault("VectorAnimation.AnyValueProvider", "valueType"));
    }

    [Fact]
    public void DetectPhantomDefaults_MethodMissingFromAllConformers_BecomesDefault()
    {
        var moduleDecl = CreateModuleDeclWithTypes("TestModule");
        var protocol = CreateProtocolDeclWithMethods("Worker", "TestModule",
            new[] { "process", "cleanup" });
        moduleDecl.Protocols.Add(protocol);

        // ConcreteWorker conforms but only has process — NOT cleanup
        var worker = CreateClassDeclWithConformance("ConcreteWorker", moduleDecl, "Worker");
        worker.Methods.Add(CreateSimpleMethod("process", worker, moduleDecl));
        moduleDecl.Types.Add(worker);

        var index = new ProtocolExtensionDefaultsIndex(new(), moduleDecl.Protocols);
        index.DetectPhantomDefaults(moduleDecl);

        // cleanup should be a phantom default, process should not
        Assert.True(index.HasDirectMethodDefault("TestModule.Worker", "cleanup()"));
        Assert.False(index.HasDirectMethodDefault("TestModule.Worker", "process()"));
    }

    /// <summary>
    /// A subclass that conforms with a property it inherits from a same-module base implements the
    /// requirement: it is not an invisible default. Read as one, the interface member became a
    /// throwing default and the subclass's real witness was unreachable through the interface.
    /// </summary>
    [Fact]
    public void DetectPhantomDefaults_PropertyInheritedFromModuleAncestor_NotPhantomDefault()
    {
        var moduleDecl = CreateModuleDeclWithTypes("TestModule");
        moduleDecl.Protocols.Add(CreateProtocolDeclWithProperties("Carrying", "TestModule", new[] { ("handle", false) }));

        var baseClass = CreateClassDeclWithConformance("CarrierBase", moduleDecl, "Unrelated");
        baseClass.Conformances.Clear();
        baseClass.Properties.Add(CreateSimpleProperty("handle", baseClass, moduleDecl));
        moduleDecl.Types.Add(baseClass);

        var child = CreateClassDeclWithConformance("CarrierChild", moduleDecl, "Carrying");
        child.SuperclassNames = new List<string> { "TestModule.CarrierBase" };
        child.ResolvedSuperclass = baseClass;
        moduleDecl.Types.Add(child);

        var index = new ProtocolExtensionDefaultsIndex(new(), moduleDecl.Protocols);
        index.DetectPhantomDefaults(moduleDecl);

        Assert.False(index.HasDirectPropertyDefault("TestModule.Carrying", "handle"));
    }

    [Fact]
    public void DetectPhantomDefaults_AllConformersHaveProperty_NotPhantomDefault()
    {
        var moduleDecl = CreateModuleDeclWithTypes("TestModule");
        var protocol = CreateProtocolDeclWithProperties("Describable", "TestModule",
            new[] { ("description", false) });
        moduleDecl.Protocols.Add(protocol);

        // Both conforming types have description
        var typeA = CreateClassDeclWithConformance("TypeA", moduleDecl, "Describable");
        typeA.Properties.Add(CreateSimpleProperty("description", typeA, moduleDecl));
        moduleDecl.Types.Add(typeA);

        var typeB = CreateClassDeclWithConformance("TypeB", moduleDecl, "Describable");
        typeB.Properties.Add(CreateSimpleProperty("description", typeB, moduleDecl));
        moduleDecl.Types.Add(typeB);

        var index = new ProtocolExtensionDefaultsIndex(new(), moduleDecl.Protocols);
        index.DetectPhantomDefaults(moduleDecl);

        Assert.False(index.HasDirectPropertyDefault("TestModule.Describable", "description"));
    }

    [Fact]
    public void DetectPhantomDefaults_NoConformingTypes_NoPhantomDefaults()
    {
        var moduleDecl = CreateModuleDeclWithTypes("TestModule");
        var protocol = CreateProtocolDeclWithProperties("Orphan", "TestModule",
            new[] { ("data", false) });
        moduleDecl.Protocols.Add(protocol);
        // No types conform to Orphan

        var index = new ProtocolExtensionDefaultsIndex(new(), moduleDecl.Protocols);
        index.DetectPhantomDefaults(moduleDecl);

        Assert.False(index.HasDirectPropertyDefault("TestModule.Orphan", "data"));
    }

    [Fact]
    public void DetectPhantomDefaults_ExistingExtensionDefault_NotDuplicated()
    {
        var moduleDecl = CreateModuleDeclWithTypes("TestModule");
        var protocol = CreateProtocolDeclWithProperties("Styled", "TestModule",
            new[] { ("theme", false) });
        moduleDecl.Protocols.Add(protocol);

        // ConcreteStyled conforms but doesn't have theme
        var styled = CreateClassDeclWithConformance("ConcreteStyled", moduleDecl, "Styled");
        moduleDecl.Types.Add(styled);

        // But theme already has a known extension default
        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.Styled"] = new() { CreateExtensionProperty("theme") }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, moduleDecl.Protocols);
        index.DetectPhantomDefaults(moduleDecl);

        // Should still report true (was already a default before phantom detection)
        Assert.True(index.HasDirectPropertyDefault("TestModule.Styled", "theme"));
    }

    [Fact]
    public void DetectPhantomDefaults_PropertyWithSetter_SetterDefaultAlsoDetected()
    {
        var moduleDecl = CreateModuleDeclWithTypes("TestModule");
        var protocol = CreateProtocolDeclWithProperties("Mutable", "TestModule",
            new[] { ("value", true) }); // { get set }
        moduleDecl.Protocols.Add(protocol);

        var concrete = CreateClassDeclWithConformance("ConcreteMutable", moduleDecl, "Mutable");
        moduleDecl.Types.Add(concrete);

        var index = new ProtocolExtensionDefaultsIndex(new(), moduleDecl.Protocols);
        index.DetectPhantomDefaults(moduleDecl);

        Assert.True(index.HasDirectPropertyDefault("TestModule.Mutable", "value"));
        Assert.True(index.HasDirectPropertyDefault("TestModule.Mutable", "value", requiresSetter: true));
    }

    [Fact]
    public void DetectPhantomDefaults_StaticPropertyIgnored()
    {
        var moduleDecl = CreateModuleDeclWithTypes("TestModule");
        var protocol = CreateProtocolDeclWithProperties("HasStatic", "TestModule", Array.Empty<(string, bool)>());
        // Add a static property manually
        var staticProp = CreateSimpleProperty("shared", null, moduleDecl);
        staticProp.IsStatic = true;
        protocol.Properties.Add(staticProp);
        moduleDecl.Protocols.Add(protocol);

        var concrete = CreateClassDeclWithConformance("ConcreteHasStatic", moduleDecl, "HasStatic");
        moduleDecl.Types.Add(concrete);

        var index = new ProtocolExtensionDefaultsIndex(new(), moduleDecl.Protocols);
        index.DetectPhantomDefaults(moduleDecl);

        // Static properties are not checked for phantom defaults
        Assert.False(index.HasDirectPropertyDefault("TestModule.HasStatic", "shared"));
    }

    #endregion

    #region Unlabeled-parameter key form

    // The index is keyed on the swiftinterface PrintedName, where a Swift wildcard label renders
    // as `_`. A parsed MethodDecl carries the parser's synthesized `arg{i}` placeholder at that
    // position — a C# identifier, never a Swift label — so the key builder has to render it back
    // to `_`. Rendering it verbatim yields `apply(arg0:context:)`, which can never match the
    // indexed `apply(_:context:)`, and every conformer relying on that default silently loses its
    // whole conformance.
    [Fact]
    public void BuildMethodKey_SynthesizedUnlabeledParam_RendersSwiftWildcard()
    {
        var moduleDecl = CreateModuleDeclWithTypes("TestModule");
        var method = CreateMethodWithArgs(moduleDecl, "apply", ("arg0", "TestModule.StageOutcome"), ("context", "TestModule.StageContext"));

        Assert.Equal("apply(_:context:)", ProtocolExtensionEmitter.BuildMethodKey(method));
    }

    // Companion to the above: a parameter carrying a REAL external label must keep it, so the
    // wildcard rendering cannot swallow ordinary labelled requirements.
    [Fact]
    public void BuildMethodKey_LabeledParams_KeepsLabels()
    {
        var moduleDecl = CreateModuleDeclWithTypes("TestModule");
        var method = CreateMethodWithArgs(moduleDecl, "apply", ("outcome", "TestModule.StageOutcome"), ("context", "TestModule.StageContext"));

        Assert.Equal("apply(outcome:context:)", ProtocolExtensionEmitter.BuildMethodKey(method));
    }

    // A label that is a C# keyword is stored escaped on the parsed decl (`@for`), with Swift's own
    // spelling kept as OriginalSwiftName. The key must be Swift's spelling, or a default for
    // `greeting(for:)` is never found and every conformer relying on it loses its conformance.
    [Fact]
    public void BuildMethodKey_KeywordLabel_UsesSwiftSpelling()
    {
        var moduleDecl = CreateModuleDeclWithTypes("TestModule");
        var method = CreateMethodWithArgs(moduleDecl, "greeting", ("@for", "Swift.String"));
        method.CSSignature[1].OriginalSwiftName = "for";

        Assert.Equal("greeting(for:)", ProtocolExtensionEmitter.BuildMethodKey(method));

        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.DefaultedGreeting"] = new() { CreateExtensionMethod("greeting", "greeting(for:)") }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, new List<ProtocolDecl>());
        Assert.True(index.HasMethodDefault("TestModule.DefaultedGreeting", ProtocolExtensionEmitter.BuildMethodKey(method)));
    }

    // The overload-aware key feeds the extension-injection collision gate against the same
    // extension-side keys, which render the wildcard as `_`. It must agree with BuildMethodKey on
    // the label axis or the gate compares two different label vocabularies.
    [Fact]
    public void BuildOverloadAwareMethodKey_SynthesizedUnlabeledParam_RendersSwiftWildcard()
    {
        var moduleDecl = CreateModuleDeclWithTypes("TestModule");
        var method = CreateMethodWithArgs(moduleDecl, "apply", ("arg0", "TestModule.StageOutcome"), ("context", "TestModule.StageContext"));

        var key = ProtocolExtensionEmitter.BuildOverloadAwareMethodKey(method);
        Assert.StartsWith("apply(_:", key);
        Assert.Contains(",context:", key);
    }

    // End-to-end on the index itself: a swiftinterface-derived default for an unlabeled-first-param
    // requirement must be found when queried with the key rebuilt from the parsed MethodDecl.
    [Fact]
    public void HasMethodDefault_UnlabeledFirstParam_FoundViaRebuiltKey()
    {
        var moduleDecl = CreateModuleDeclWithTypes("TestModule");
        var method = CreateMethodWithArgs(moduleDecl, "apply", ("arg0", "TestModule.StageOutcome"), ("context", "TestModule.StageContext"));

        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.FrameStage"] = new()
            {
                CreateExtensionMethod("apply", "apply(_:context:)")
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, new List<ProtocolDecl>());

        Assert.True(index.HasMethodDefault("TestModule.FrameStage", ProtocolExtensionEmitter.BuildMethodKey(method)));
    }

    // A name or label that is a C# keyword reaches the MethodDecl escaped (`_for`, `_lock`), with the
    // Swift spelling kept beside it. The index is keyed on the swiftinterface's own spelling, so the
    // rebuilt key has to use the Swift one: keyed on the escaped name, a requirement whose only
    // default lives in an extension found none, and lost its default interface member, which every
    // C# implementer that relies on the Swift default then fails to compile against (CS0535).
    [Fact]
    public void HasMethodDefault_KeywordNameAndLabel_FoundViaRebuiltKey()
    {
        var moduleDecl = CreateModuleDeclWithTypes("TestModule");
        var method = CreateMethodWithArgs(moduleDecl, "_lock", ("_for", "Swift.Int32"));
        method.OriginalSwiftName = "lock";
        method.CSSignature[1].OriginalSwiftName = "for";

        Assert.Equal("lock(for:)", ProtocolExtensionEmitter.BuildMethodKey(method));
        Assert.StartsWith("lock(for:", ProtocolExtensionEmitter.BuildOverloadAwareMethodKey(method));

        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.Delegate"] = new() { CreateExtensionMethod("lock", "lock(for:)") }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, new List<ProtocolDecl>());

        Assert.True(index.HasMethodDefault("TestModule.Delegate", ProtocolExtensionEmitter.BuildMethodKey(method)));
    }

    // Two requirements that share a name and labels (`run(for: Int32)`, `run(for: Bool)`) are two
    // requirements, and a protocol extension that defaults one does not default the other. Keyed by
    // name and labels alone, the index took the Int32 default for the Bool requirement too: the
    // interface gave the Bool requirement a default body, the conformance validator accepted a
    // conformer that never implements it, and reverse dispatch treated it as defaulted.
    [Fact]
    public void HasMethodDefault_SameLabelsOtherParameterType_IsNotTheDefault()
    {
        var moduleDecl = CreateModuleDeclWithTypes("TestModule");
        var protocol = CreateProtocolDecl("Runner", "TestModule");
        var takesInt32 = CreateMethodWithArgs(moduleDecl, "run", ("for", "Swift.Int32"));
        var takesBool = CreateMethodWithArgs(moduleDecl, "run", ("for", "Swift.Bool"));
        protocol.Methods.Add(takesInt32);
        protocol.Methods.Add(takesBool);
        var child = CreateProtocolDecl("FastRunner", "TestModule", inheritedFrom: "TestModule.Runner");
        var protocols = new List<ProtocolDecl> { protocol, child };

        var defaultForInt32 = ProtocolExtensionTestHelpers.CreateExtMethod("run", "public func run(for value: Swift.Int32) -> Swift.Int");
        var index = new ProtocolExtensionDefaultsIndex(
            new Dictionary<string, List<ProtocolExtensionMethodDecl>> { ["TestModule.Runner"] = new() { defaultForInt32 } },
            protocols);

        Assert.True(index.HasMethodDefault("TestModule.Runner", takesInt32));
        Assert.False(index.HasMethodDefault("TestModule.Runner", takesBool));
        Assert.True(index.HasMethodDefault("TestModule.Runner", takesInt32, new HashSet<string>()));
        Assert.False(index.HasMethodDefault("TestModule.Runner", takesBool, new HashSet<string>()));

        // The same through a sub-protocol's extension.
        var viaChild = new ProtocolExtensionDefaultsIndex(
            new Dictionary<string, List<ProtocolExtensionMethodDecl>> { ["TestModule.FastRunner"] = new() { defaultForInt32 } },
            protocols);
        Assert.True(viaChild.HasMethodDefault("TestModule.Runner", takesInt32));
        Assert.False(viaChild.HasMethodDefault("TestModule.Runner", takesBool));
        Assert.False(viaChild.HasMethodDefault("TestModule.Runner", takesBool, new HashSet<string> { "TestModule.FastRunner" }));
    }

    // The types are compared through composite types too (optionals, arrays, dictionaries, tuples),
    // which the ABI and the interface print alike once both are module-qualified: a default for
    // `run(for: Int32?)` is not the default of `run(for: Bool?)`, nor of `run(for: Bool)` because
    // both happen to return an array.
    [Theory]
    [InlineData("Swift.Int32?", "Swift.Bool?", "Swift.Int")]
    [InlineData("Swift.Int32", "Swift.Bool", "[Swift.Int32]")]
    [InlineData("[Swift.String : Swift.Int32]", "[Swift.String : Swift.Bool]", "Swift.Int")]
    [InlineData("(Swift.Int32, Swift.Bool)", "(Swift.Bool, Swift.Bool)", "Swift.Int")]
    public void HasMethodDefault_SameLabelsOtherCompositeType_IsNotTheDefault(string defaulted, string other, string returns)
    {
        var moduleDecl = CreateModuleDeclWithTypes("TestModule");
        var protocol = CreateProtocolDecl("Runner", "TestModule");
        var takesDefaulted = CreateParsedMethod(moduleDecl, "run", returns, ("for", defaulted));
        var takesOther = CreateParsedMethod(moduleDecl, "run", returns, ("for", other));
        protocol.Methods.Add(takesDefaulted);
        protocol.Methods.Add(takesOther);

        var extension = ProtocolExtensionTestHelpers.CreateExtMethod("run", $"public func run(for value: {defaulted}) -> {returns}");
        extension.PrintedName = "run(for:)"; // the helper splits a tuple's commas into labels
        var index = new ProtocolExtensionDefaultsIndex(
            new Dictionary<string, List<ProtocolExtensionMethodDecl>> { ["TestModule.Runner"] = new() { extension } },
            new List<ProtocolDecl> { protocol });

        Assert.True(index.HasMethodDefault("TestModule.Runner", takesDefaulted));
        Assert.False(index.HasMethodDefault("TestModule.Runner", takesOther));
    }

    // Phantom detection asks the same question: a requirement whose sibling of the same labels has
    // a real default is not thereby defaulted, so with no conformer able to implement it, it still
    // becomes a phantom default of its own.
    [Fact]
    public void DetectPhantomDefaults_SameLabelsOtherParameterType_IsNotAlreadyDefaulted()
    {
        var moduleDecl = CreateModuleDeclWithTypes("TestModule");
        var protocol = CreateProtocolDecl("Runner", "TestModule");
        var takesInt32 = CreateMethodWithArgs(moduleDecl, "run", ("for", "Swift.Int32"));
        var takesBool = CreateMethodWithArgs(moduleDecl, "run", ("for", "Swift.Bool"));
        protocol.Methods.Add(takesInt32);
        protocol.Methods.Add(takesBool);
        moduleDecl.Protocols.Add(protocol);

        var index = new ProtocolExtensionDefaultsIndex(
            new Dictionary<string, List<ProtocolExtensionMethodDecl>>
            {
                ["TestModule.Runner"] = new() { ProtocolExtensionTestHelpers.CreateExtMethod("run", "public func run(for value: Swift.Int32) -> Swift.Int") }
            },
            moduleDecl.Protocols);
        Assert.False(index.HasMethodDefault("TestModule.Runner", takesBool));

        // A struct conformer with no `run` at all: nothing in C# can implement either requirement.
        var conformer = ProtocolExtensionTestHelpers.CreateClassDecl("Plain", moduleDecl);
        conformer.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Plain"),
            SwiftTypeName.FromModuleQualifiedName("TestModule.Runner"), ""));
        index.DetectPhantomDefaults(moduleDecl);

        Assert.True(index.HasMethodDefault("TestModule.Runner", takesBool));
    }

    #endregion

    #region Helpers

    /// <summary>A requirement whose types are parsed from their printed names, as the ABI reader parses them.</summary>
    private static MethodDecl CreateParsedMethod(ModuleDecl moduleDecl, string name, string returns, params (string Name, string TypeName)[] args)
    {
        var method = CreateMethodWithArgs(moduleDecl, name, args);
        method.CSSignature[0].SwiftTypeSpec = TypeSpecParser.Parse(returns)!;
        for (var i = 0; i < args.Length; i++)
            method.CSSignature[i + 1].SwiftTypeSpec = TypeSpecParser.Parse(args[i].TypeName)!;
        return method;
    }

    private static MethodDecl CreateMethodWithArgs(ModuleDecl moduleDecl, string name, params (string Name, string TypeName)[] args)
    {
        var signature = new List<ArgumentDecl>
        {
            // CSSignature[0] is the return type.
            new ArgumentDecl
            {
                SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                Name = string.Empty,
                PrivateName = string.Empty,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = moduleDecl
            }
        };
        foreach (var (argName, typeName) in args)
        {
            signature.Add(new ArgumentDecl
            {
                SwiftTypeSpec = new NamedTypeSpec(typeName),
                Name = argName,
                PrivateName = argName,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = moduleDecl
            });
        }

        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule{name}",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = signature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static ProtocolExtensionMethodDecl CreateExtensionMethod(string methodName, string printedName,
        List<string>? whereConstraints = null)
    {
        return new ProtocolExtensionMethodDecl
        {
            ProtocolQualifiedName = "",
            MethodName = methodName,
            PrintedName = printedName,
            RawSignature = $"func {methodName}()",
            ReturnsSelf = false,
            IsMainActorIsolated = false,
            IsStatic = false,
            IsProperty = false,
            HasSetter = false,
            IsDeprecated = false,
            IsMutating = false,
            WhereConstraints = whereConstraints ?? new List<string>()
        };
    }

    private static ProtocolExtensionMethodDecl CreateExtensionProperty(string propertyName, bool hasSetter = false,
        List<string>? whereConstraints = null)
    {
        return new ProtocolExtensionMethodDecl
        {
            ProtocolQualifiedName = "",
            MethodName = propertyName,
            PrintedName = propertyName,
            RawSignature = hasSetter ? $"var {propertyName}: Int {{ get set }}" : $"var {propertyName}: Int {{ get }}",
            ReturnsSelf = false,
            IsMainActorIsolated = false,
            IsStatic = false,
            IsProperty = true,
            HasSetter = hasSetter,
            IsDeprecated = false,
            IsMutating = false,
            WhereConstraints = whereConstraints ?? new List<string>()
        };
    }

    private static ProtocolDecl CreateProtocolDecl(string name, string moduleName,
        string? inheritedFrom = null, string? inheritedFrom2 = null)
    {
        var inherited = new List<NamedTypeSpec>();
        if (inheritedFrom != null)
            inherited.Add(new NamedTypeSpec(inheritedFrom));
        if (inheritedFrom2 != null)
            inherited.Add(new NamedTypeSpec(inheritedFrom2));

        var moduleDecl = new ModuleDecl
        {
            Name = moduleName,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        return new ProtocolDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{name}"),
            MangledName = $"$s{moduleName}{name}P",
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            GenericSignature = null,
            AssociatedTypes = new List<AssociatedTypeDecl>(),
            InheritedProtocols = inherited,
            IsClassBound = false,
            HasSelfRequirement = false,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };
    }

    internal static ModuleDecl CreateModuleDeclWithTypes(string name)
    {
        return new ModuleDecl
        {
            Name = name,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    private static ProtocolDecl CreateProtocolDeclWithProperties(string name, string moduleName,
        (string name, bool hasSetter)[] properties)
    {
        var proto = CreateProtocolDecl(name, moduleName);
        foreach (var (propName, hasSetter) in properties)
        {
            var accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = null! } };
            if (hasSetter) accessors.Add(new SetAccessorDecl { Method = null! });
            proto.Properties.Add(new PropertyDecl
            {
                Name = propName,
                SwiftTypeSpec = new NamedTypeSpec($"{moduleName}.SomeType"),
                IsStatic = false,
                HasStorage = false,
                Accessors = accessors,
                ParentDecl = proto,
                ModuleDecl = null
            });
        }
        return proto;
    }

    private static ProtocolDecl CreateProtocolDeclWithMethods(string name, string moduleName, string[] methodNames)
    {
        var proto = CreateProtocolDecl(name, moduleName);
        foreach (var methodName in methodNames)
        {
            proto.Methods.Add(new MethodDecl
            {
                Name = methodName,
                MangledName = $"$s{moduleName}{methodName}F",
                MethodType = MethodType.Instance,
                IsConstructor = false,
                CSSignature = new List<ArgumentDecl>
                {
                    new() { SwiftTypeSpec = TupleTypeSpec.Empty, Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
                },
                GenericParameters = new List<GenericArgumentDecl>(),
                ParentDecl = proto,
                ModuleDecl = null,
                Throws = false,
                IsAsync = false,
                IsSynthesizedAccessor = false
            });
        }
        return proto;
    }

    internal static ClassDecl CreateClassDeclWithConformance(string name, ModuleDecl moduleDecl, string protocolName)
    {
        var cls = new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{name}"),
            MangledName = $"$s{moduleDecl.Name}{name}C",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>
            {
                new(
                    SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{name}"),
                    SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{protocolName}"),
                    $"$s{moduleDecl.Name}{name}_{protocolName}Conformance")
            },
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };
        return cls;
    }

    private static PropertyDecl CreateSimpleProperty(string name, BaseDecl? parent, ModuleDecl moduleDecl)
    {
        return new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = null! } },
            ParentDecl = parent,
            ModuleDecl = moduleDecl
        };
    }

    private static MethodDecl CreateSimpleMethod(string name, BaseDecl? parent, ModuleDecl moduleDecl)
    {
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s{name}F",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { SwiftTypeSpec = TupleTypeSpec.Empty, Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static MethodDecl CreateVoidMethodForProtocol(string name, ModuleDecl moduleDecl)
    {
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s{name}F",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { SwiftTypeSpec = TupleTypeSpec.Empty, Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    #endregion

    #region Inheritance Graph Tests

    [Fact]
    public void InheritanceGraph_ThreeLevelChain_TransitiveDefault()
    {
        // C inherits B inherits A. Extension default on C satisfies A's requirement.
        var protocols = new List<ProtocolDecl>
        {
            CreateProtocolDecl("A", "TestModule"),
            CreateProtocolDecl("B", "TestModule", inheritedFrom: "TestModule.A"),
            CreateProtocolDecl("C", "TestModule", inheritedFrom: "TestModule.B")
        };

        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.C"] = new()
            {
                CreateExtensionMethod("doWork", "doWork()")
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, protocols);

        // C's default should satisfy A's requirement via B (transitive)
        Assert.True(index.HasMethodDefault("TestModule.A", "doWork()"));
        Assert.True(index.HasMethodDefault("TestModule.B", "doWork()"));
        Assert.True(index.HasMethodDefault("TestModule.C", "doWork()"));
    }

    [Fact]
    public void InheritanceGraph_DiamondInheritance_DefaultResolvesCorrectly()
    {
        // D inherits both B and C, which both inherit A (diamond)
        var protocols = new List<ProtocolDecl>
        {
            CreateProtocolDecl("A", "TestModule"),
            CreateProtocolDecl("B", "TestModule", inheritedFrom: "TestModule.A"),
            CreateProtocolDecl("C", "TestModule", inheritedFrom: "TestModule.A"),
            CreateProtocolDecl("D", "TestModule", inheritedFrom: "TestModule.B", inheritedFrom2: "TestModule.C")
        };

        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.D"] = new()
            {
                CreateExtensionMethod("handle", "handle()")
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, protocols);

        // D's default should satisfy A's requirement via both paths
        Assert.True(index.HasMethodDefault("TestModule.A", "handle()"));
        Assert.True(index.HasMethodDefault("TestModule.B", "handle()"));
        Assert.True(index.HasMethodDefault("TestModule.C", "handle()"));
    }

    [Fact]
    public void InheritanceGraph_NoInheritance_SubProtocolDefaultDoesNotSatisfyUnrelatedProtocol()
    {
        // X and Y are unrelated protocols. Y's default should not satisfy X's requirement.
        var protocols = new List<ProtocolDecl>
        {
            CreateProtocolDecl("X", "TestModule"),
            CreateProtocolDecl("Y", "TestModule")
        };

        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.Y"] = new()
            {
                CreateExtensionMethod("doWork", "doWork()")
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, protocols);

        Assert.False(index.HasMethodDefault("TestModule.X", "doWork()"));
        Assert.True(index.HasMethodDefault("TestModule.Y", "doWork()"));
    }

    #endregion

    #region Self-Constraint Attribution Tests

    [Fact]
    public void SelfConstraint_AttributesPropertyAndNarrowOverloadToConstrainedProtocol()
    {
        // `extension TaggedModel where Self : SectionTagging { var sectionTag }` is how Swift
        // supplies SectionTagging's witness to every type conforming to both. The member is
        // spelled on TaggedModel, and TaggedModel does not inherit SectionTagging, so the
        // inheritance walk cannot reach it — the default has to be attributed to the protocol
        // the where-clause names, or SectionTagging's requirement looks unsatisfiable.
        var protocols = new List<ProtocolDecl>
        {
            CreateProtocolDecl("SectionTagging", "TestModule"),
            CreateProtocolDecl("TaggedModel", "TestModule")
        };

        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.TaggedModel"] = new()
            {
                CreateExtensionProperty("sectionTag",
                    whereConstraints: new() { "Self : TestModule.SectionTagging" })
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, protocols);

        Assert.True(index.HasPropertyDefault("TestModule.SectionTagging", "sectionTag"));
        // Still indexed under the extended protocol as well — attribution adds, never moves.
        Assert.True(index.HasPropertyDefault("TestModule.TaggedModel", "sectionTag"));

        Assert.True(index.HasPropertyDefault("TestModule.SectionTagging", "sectionTag",
            new HashSet<string> { "TestModule.SectionTagging" }));
    }

    [Fact]
    public void SelfConstraint_MethodDefault_AttributedToConstrainedProtocol()
    {
        var protocols = new List<ProtocolDecl>
        {
            CreateProtocolDecl("Describing", "TestModule"),
            CreateProtocolDecl("Modeled", "TestModule")
        };

        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.Modeled"] = new()
            {
                CreateExtensionMethod("describe", "describe()",
                    whereConstraints: new() { "Self : TestModule.Describing" })
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, protocols);

        Assert.True(index.HasMethodDefault("TestModule.Describing", "describe()"));
    }

    [Fact]
    public void SelfConstraint_UnqualifiedName_ResolvesThroughDeclaredProtocols()
    {
        // A swiftinterface may print the constraint unqualified. Resolving it against the
        // module's own protocol declarations is what turns it into the qualified key the
        // requirement is later looked up by.
        var protocols = new List<ProtocolDecl>
        {
            CreateProtocolDecl("SectionTagging", "TestModule"),
            CreateProtocolDecl("TaggedModel", "TestModule")
        };

        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.TaggedModel"] = new()
            {
                CreateExtensionProperty("sectionTag", whereConstraints: new() { "Self : SectionTagging" })
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, protocols);

        Assert.True(index.HasPropertyDefault("TestModule.SectionTagging", "sectionTag"));
    }

    [Fact]
    public void SelfConstraint_ProtocolComposition_AttributesToEveryNamedProtocol()
    {
        var protocols = new List<ProtocolDecl>
        {
            CreateProtocolDecl("First", "TestModule"),
            CreateProtocolDecl("Second", "TestModule"),
            CreateProtocolDecl("Modeled", "TestModule")
        };

        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.Modeled"] = new()
            {
                CreateExtensionProperty("tag",
                    whereConstraints: new() { "Self : TestModule.First & TestModule.Second" })
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, protocols);

        Assert.True(index.HasPropertyDefault("TestModule.First", "tag"));
        Assert.True(index.HasPropertyDefault("TestModule.Second", "tag"));
    }

    [Fact]
    public void SelfConstraint_SetterDefault_CarriesThroughToConstrainedProtocol()
    {
        // A getter-only default must not relax a `{ get set }` requirement on the constrained
        // protocol either — the setter fact travels with the attribution.
        var protocols = new List<ProtocolDecl>
        {
            CreateProtocolDecl("Tagging", "TestModule"),
            CreateProtocolDecl("Modeled", "TestModule")
        };

        var getterOnly = new ProtocolExtensionDefaultsIndex(
            new Dictionary<string, List<ProtocolExtensionMethodDecl>>
            {
                ["TestModule.Modeled"] = new()
                {
                    CreateExtensionProperty("tag", hasSetter: false,
                        whereConstraints: new() { "Self : TestModule.Tagging" })
                }
            }, protocols);

        Assert.True(getterOnly.HasPropertyDefault("TestModule.Tagging", "tag"));
        Assert.False(getterOnly.HasPropertyDefault("TestModule.Tagging", "tag", requiresSetter: true));

        var withSetter = new ProtocolExtensionDefaultsIndex(
            new Dictionary<string, List<ProtocolExtensionMethodDecl>>
            {
                ["TestModule.Modeled"] = new()
                {
                    CreateExtensionProperty("tag", hasSetter: true,
                        whereConstraints: new() { "Self : TestModule.Tagging" })
                }
            }, protocols);

        Assert.True(withSetter.HasPropertyDefault("TestModule.Tagging", "tag", requiresSetter: true));
    }

    [Fact]
    public void SelfConstraint_AssociatedTypeConstraint_DoesNotAttribute()
    {
        // `Self.RawValue : Convertible` constrains an associated type. It says nothing about the
        // member witnessing a requirement of Convertible, so attributing there would claim a
        // default for a protocol that never gets one.
        var protocols = new List<ProtocolDecl>
        {
            CreateProtocolDecl("Convertible", "TestModule"),
            CreateProtocolDecl("Modeled", "TestModule")
        };

        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.Modeled"] = new()
            {
                CreateExtensionProperty("value",
                    whereConstraints: new() { "Self.RawValue : TestModule.Convertible" })
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, protocols);

        Assert.False(index.HasPropertyDefault("TestModule.Convertible", "value"));
        Assert.True(index.HasPropertyDefault("TestModule.Modeled", "value"));
    }

    [Fact]
    public void SelfConstraint_SameTypeConstraint_DoesNotAttribute()
    {
        // `Self == Concrete` is a same-type constraint, not a conformance; there is no protocol
        // whose requirement the member could be witnessing.
        var protocols = new List<ProtocolDecl>
        {
            CreateProtocolDecl("Modeled", "TestModule")
        };

        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.Modeled"] = new()
            {
                CreateExtensionProperty("value", whereConstraints: new() { "Self == TestModule.Concrete" })
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, protocols);

        Assert.False(index.HasPropertyDefault("TestModule.Concrete", "value"));
    }

    [Fact]
    public void SelfConstraint_UnresolvableUnqualifiedName_IsNotAttributed()
    {
        // `Self : AnyObject` (and any other unqualified name that is not a declared protocol)
        // resolves to nothing, so no key is invented for it.
        var protocols = new List<ProtocolDecl>
        {
            CreateProtocolDecl("Modeled", "TestModule")
        };

        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["TestModule.Modeled"] = new()
            {
                CreateExtensionProperty("value", whereConstraints: new() { "Self : AnyObject" })
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, protocols);

        Assert.False(index.HasPropertyDefault("AnyObject", "value"));
        Assert.False(index.HasPropertyDefault("TestModule.AnyObject", "value"));
    }

    [Fact]
    public void SelfConstraint_ForeignExtendedProtocol_StillAttributesToLocalProtocol()
    {
        // The mirror case: the extension extends a protocol from a dependency module, so the
        // extended-protocol key is foreign, but the where-clause names a protocol of the module
        // being generated. That local requirement is the one that needs the default.
        var protocols = new List<ProtocolDecl>
        {
            CreateProtocolDecl("RowHeighting", "TestModule")
        };

        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            ["DependencyModule.TaggedModel"] = new()
            {
                CreateExtensionProperty("rowHeight",
                    whereConstraints: new() { "Self : TestModule.RowHeighting" })
            }
        };
        var index = new ProtocolExtensionDefaultsIndex(extensionMethods, protocols);

        Assert.True(index.HasPropertyDefault("TestModule.RowHeighting", "rowHeight"));
    }

    #endregion

}
