// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for class inheritance emission: topological sort, declaration syntax,
/// payload sharing, ISwiftObject handling, and fallback behavior.
/// </summary>
public class ClassInheritanceEmissionTests
{
    #region Topological Sort Tests

    [Fact]
    public void TopologicalSort_NoClasses_PreservesOrder()
    {
        var decls = new List<BaseDecl>
        {
            CreateStructDecl("Alpha"),
            CreateEnumDecl("Beta"),
            CreateStructDecl("Gamma"),
        };

        var sorted = InvokeTopologicalSort(decls);

        Assert.Equal(3, sorted.Count);
        Assert.Equal("Alpha", sorted[0].Name);
        Assert.Equal("Beta", sorted[1].Name);
        Assert.Equal("Gamma", sorted[2].Name);
    }

    [Fact]
    public void TopologicalSort_SingleRootClass_PreservesOrder()
    {
        var decls = new List<BaseDecl>
        {
            CreateClassDecl("OnlyClass"),
        };

        var sorted = InvokeTopologicalSort(decls);

        Assert.Single(sorted);
        Assert.Equal("OnlyClass", sorted[0].Name);
    }

    [Fact]
    public void TopologicalSort_AlreadyCorrectOrder_Unchanged()
    {
        var baseClass = CreateClassDecl("Base");
        var derived = CreateClassDecl("Derived");
        derived.ResolvedSuperclass = baseClass;

        var decls = new List<BaseDecl> { baseClass, derived };

        var sorted = InvokeTopologicalSort(decls);

        Assert.Equal(2, sorted.Count);
        Assert.Equal("Base", sorted[0].Name);
        Assert.Equal("Derived", sorted[1].Name);
    }

    [Fact]
    public void TopologicalSort_DerivedBeforeBase_Reordered()
    {
        var baseClass = CreateClassDecl("Base");
        var derived = CreateClassDecl("Derived");
        derived.ResolvedSuperclass = baseClass;

        // Wrong order: derived first
        var decls = new List<BaseDecl> { derived, baseClass };

        var sorted = InvokeTopologicalSort(decls);

        Assert.Equal(2, sorted.Count);
        Assert.Equal("Base", sorted[0].Name);
        Assert.Equal("Derived", sorted[1].Name);
    }

    [Fact]
    public void TopologicalSort_ThreeLevelChain_CorrectOrder()
    {
        var grandparent = CreateClassDecl("Request");
        var parent = CreateClassDecl("DataRequest");
        var child = CreateClassDecl("UploadRequest");

        parent.ResolvedSuperclass = grandparent;
        child.ResolvedSuperclass = parent;

        // Completely reversed
        var decls = new List<BaseDecl> { child, parent, grandparent };

        var sorted = InvokeTopologicalSort(decls);

        Assert.Equal(3, sorted.Count);
        Assert.Equal("Request", sorted[0].Name);
        Assert.Equal("DataRequest", sorted[1].Name);
        Assert.Equal("UploadRequest", sorted[2].Name);
    }

    [Fact]
    public void TopologicalSort_MixedTypes_NonClassOrderPreserved()
    {
        var baseClass = CreateClassDecl("Base");
        var structA = CreateStructDecl("StructA");
        var derived = CreateClassDecl("Derived");
        var enumB = CreateEnumDecl("EnumB");

        derived.ResolvedSuperclass = baseClass;

        // Order: Derived, StructA, Base, EnumB
        var decls = new List<BaseDecl> { derived, structA, baseClass, enumB };

        var sorted = InvokeTopologicalSort(decls);

        Assert.Equal(4, sorted.Count);
        // Base must come before Derived. StructA and EnumB maintain original relative order.
        int baseIdx = sorted.FindIndex(d => d.Name == "Base");
        int derivedIdx = sorted.FindIndex(d => d.Name == "Derived");
        Assert.True(baseIdx < derivedIdx, "Base must come before Derived");
    }

    [Fact]
    public void TopologicalSort_CyclicDependency_NoDrop()
    {
        // Simulate a cycle (shouldn't happen in valid Swift, but guards against data corruption).
        // Both classes point to each other as superclass.
        var classA = CreateClassDecl("ClassA");
        var classB = CreateClassDecl("ClassB");
        classA.ResolvedSuperclass = classB;
        classB.ResolvedSuperclass = classA;

        var decls = new List<BaseDecl> { classA, classB };

        var sorted = InvokeTopologicalSort(decls);

        // Both declarations must appear — neither should be silently dropped
        Assert.Equal(2, sorted.Count);
        Assert.Contains(sorted, d => d.Name == "ClassA");
        Assert.Contains(sorted, d => d.Name == "ClassB");
    }

    #endregion

    #region Declaration Syntax Tests

    [Fact]
    public void Hierarchy_SharesPayloadAndLifetimeWhileDerivedClassKeepsItsOwnTypeHooks()
    {
        // IDisposable is inherited from base (Dispose is not re-emitted).
        // ISwiftObject is kept (needed for explicit interface re-implementation).
        var baseClass = CreateClassDecl("Animal");
        var derived = CreateClassDecl("Dog");

        var output = EmitClassHierarchy(baseClass, derived);

        // Base should have ISwiftObject, IDisposable
        var baseLine = GetClassDeclarationLine(output, "Animal");
        Assert.Contains("ISwiftObject", baseLine);
        Assert.Contains("IDisposable", baseLine);

        // Derived keeps ISwiftObject but NOT IDisposable. The SB1004 analyzer also relies on every
        // emitted class naming ISwiftObject in its own base list: that is how it tells the
        // generator's derived classes from a consumer's subclass.
        var derivedLine = GetClassDeclarationLine(output, "Dog");
        Assert.Contains("ISwiftObject", derivedLine);
        Assert.DoesNotContain("IDisposable", derivedLine);

        Assert.Contains("public partial class Dog : Animal", derivedLine);

        var baseBody = GetClassBody(output, "Animal");
        Assert.Contains("protected SwiftClassHandle<Animal> _handle", baseBody);
        // A class _payloadSize would resolve Swift metadata at class load time and can cause SIGABRT.
        Assert.DoesNotContain("nuint _payloadSize", baseBody);

        var derivedBody = GetClassBody(output, "Dog");
        Assert.DoesNotContain("_payload = SwiftSafeHandle", derivedBody);
        Assert.DoesNotContain("SwiftSafeHandle<Dog>.Zero", derivedBody);
        Assert.DoesNotContain("nuint _payloadSize", derivedBody);
        Assert.DoesNotContain("public void Dispose()", derivedBody);
        Assert.DoesNotContain("~Dog()", derivedBody);
        Assert.Contains("new SwiftClassHandle<Animal>(handle)", derivedBody);
        Assert.Contains("static TypeMetadata ISwiftObject.GetTypeMetadata()", derivedBody);
        Assert.Contains($"EntryPoint = \"{derived.MangledName}Ma\"", derivedBody);
        Assert.Contains("ISwiftObject.NewFromPayload", derivedBody);
        Assert.Contains("var obj = new Dog(new SwiftHandle(h))", derivedBody);
        Assert.Contains("Swift.Runtime.SwiftDisposeScope.TryRegister(obj)", derivedBody);
        Assert.Contains("return obj", derivedBody);
    }

    [Fact]
    public void DerivedClass_OwnNewProtocolsStillEmitted()
    {
        // Derived has a unique protocol not on base
        var baseClass = CreateClassDecl("Animal");
        var derived = CreateClassDecl("Dog");

        // Register the protocol in the type database for the derived class
        var typeDatabase = CreateTypeDatabaseWithProtocol(
            "TestModule.Fetchable", "TestModule", "IFetchable",
            "$sFetchableMa", TypeRecordKind.Protocol, TypeRecordFlags.None, emittedMemberCount: 0);

        derived.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Dog"),
            SwiftTypeName.FromModuleQualifiedName("TestModule.Fetchable"),
            "$sFetchable"));

        var output = EmitClassHierarchy(baseClass, derived, typeDatabase);

        var derivedLine = GetClassDeclarationLine(output, "Dog");
        Assert.Contains("IFetchable", derivedLine);
        Assert.Contains("Animal", derivedLine);
    }

    #endregion

    #region ISwiftObject Tests

    [Fact]
    public void NewFromPayload_LetsTheRuntimePickTheMostDerivedWrapperOrManagedPeer()
    {
        // A Base-typed return whose instance is a Derived must arrive as the Derived wrapper, and a
        // C# subclass instance must come back as itself. Both decisions belong to the runtime, which
        // knows the instance's class and the live managed peers; NewFromPayload hands it the pointer
        // and a declared-type constructor for the fallback, at every level of the hierarchy.
        var output = EmitClassHierarchy(CreateClassDecl("Animal"), CreateClassDecl("Dog"));

        foreach (var name in new[] { "Animal", "Dog" })
        {
            var body = GetClassBody(output, name);
            Assert.Contains($"SwiftMarshal.SwiftClassFromPayload<{name}>(handle, static h =>", body);
            Assert.Contains($"var obj = new {name}(new SwiftHandle(h))", body);
            // The bare declared-type construction is gone: it would bypass both lookups.
            Assert.DoesNotContain($"new {name}(new SwiftHandle(handle))", body);
        }
    }

    [Fact]
    public void Class_DeclaresAdoptPayloadConstructionSemantics()
    {
        // Finding 11: every emitted ISwiftObject must declare its PayloadConstructionSemantics
        // (the static-abstract forcing function). A Swift class' NewFromPayload wraps the wire handle
        // directly into the SafeHandle, so it adopts — the seam reads Adopt and leaves the temp alone.
        var output = EmitSingleClass(CreateClassDecl("Widget"));

        var body = GetClassBody(output, "Widget");
        Assert.Contains("ISwiftObject.PayloadConstructionSemantics", body);
        Assert.Contains("global::Swift.Runtime.PayloadConstructionSemantics.Adopt", body);
    }

    [Fact]
    public void ThreeLevelHierarchy_GrandchildUsesRootBaseForSafeHandle()
    {
        var grandparent = CreateClassDecl("Request");
        var parent = CreateClassDecl("DataRequest");
        var child = CreateClassDecl("UploadRequest");

        parent.ResolvedSuperclass = grandparent;
        child.ResolvedSuperclass = parent;

        var output = EmitClassHierarchyMulti(new[] { grandparent, parent, child });

        var childBody = GetClassBody(output, "UploadRequest");
        // UploadRequest's constructor should use Request (root), not DataRequest (immediate parent)
        Assert.Contains("new SwiftClassHandle<Request>(handle)", childBody);
    }

    // An SDK-direct consumer's code compiles into the binding's own assembly. A handle-adopting
    // constructor visible there outranks a public numeric initializer for an int argument
    // (SwiftHandle converts implicitly to every numeric type nint does, so it is the better
    // conversion target) and wraps the integer as an object pointer; against a Swift `Int`
    // initializer the call is ambiguous instead. Each case binds to the public initializer.
    [Fact]
    public void HandleConstructor_DoesNotCaptureIntArgumentFromSiblingType()
    {
        var output = EmitClassHierarchy(
            baseClass: CreateClassDecl("Account"),
            derived: CreateClassDecl("SavingsAccount"));

        var parameterTypes = new[] { "long", "double", "float", "decimal", "nint" };
        HandleConstructorOverloadProbe.AssertIntArgumentsBindToPublicInitializers(output,
            from typeName in new[] { "Account", "SavingsAccount" }
            from parameterType in parameterTypes
            select (typeName, parameterType));
    }

    #endregion

    #region Fallback Tests

    [Fact]
    public void ExternalSuperclass_FlatEmission()
    {
        // Class with an ObjC/cross-module base (unresolved)
        var classDecl = CreateClassDecl("MyDelegate");
        classDecl.SuperclassUsr = "c:objc(cs)NSObject";
        classDecl.SuperclassNames = new List<string> { "ObjectiveC.NSObject" };
        // ResolvedSuperclass is null — HasExternalSuperclass is true

        var output = EmitSingleClass(classDecl);

        // Should be flat emission (no ": NSObject")
        var classLine = GetClassDeclarationLine(output, "MyDelegate");
        Assert.Contains("ISwiftObject", classLine);
        Assert.Contains("IDisposable", classLine);
        Assert.DoesNotContain("NSObject", classLine);
    }

    [Fact]
    public void NoResolvedSuperclass_FlatEmission()
    {
        var classDecl = CreateClassDecl("RootClass");

        var output = EmitSingleClass(classDecl);

        var classLine = GetClassDeclarationLine(output, "RootClass");
        Assert.Contains("ISwiftObject", classLine);
        Assert.Contains("IDisposable", classLine);
    }

    [Fact]
    public void SkippedBaseClass_FlatEmission()
    {
        // Base class has unsupported generic constraint (SwiftUI) → will be skipped during emission.
        // Derived should fall back to flat emission (no ": Base"), not reference a non-emitted type.
        var baseClass = CreateClassDecl("GenericBase");
        baseClass.GenericParameters = new List<GenericArgumentDecl>
        {
            new GenericArgumentDecl(
                TypeName: "V",
                SugaredTypeName: "V",
                GenericConformances: new List<GenericParameterConformance>
                {
                    new GenericParameterConformance(
                        Path: Array.Empty<string>(),
                        ConformanceTarget: SwiftTypeName.FromModuleQualifiedName("SwiftUI.View"),
                        Kind: ConformanceKind.Protocol)
                },
                AssosiatedTypeConformances: new List<GenericParameterConformance>())
        };

        var derived = CreateClassDecl("ConcreteChild");
        derived.ResolvedSuperclass = baseClass;

        // Emit only the derived class — base is skipped (unsupported constraint)
        var output = EmitSingleClass(derived);

        // Should be flat emission: ISwiftObject + IDisposable, no "GenericBase"
        var classLine = GetClassDeclarationLine(output, "ConcreteChild");
        Assert.Contains("ISwiftObject", classLine);
        Assert.Contains("IDisposable", classLine);
        Assert.DoesNotContain("GenericBase", classLine);
    }

    [Fact]
    public void SkippedBaseClass_FlatEmission_ConstructorHandleTypeMatchesPayload()
    {
        // P1 regression: When a class falls back to flat emission because its base is non-emittable,
        // the private constructor's SwiftSafeHandle<T> type must match the _payload field's type.
        // Both should use the current class type, not the non-emittable base.
        var baseClass = CreateClassDecl("GenericBase");
        baseClass.GenericParameters = new List<GenericArgumentDecl>
        {
            new GenericArgumentDecl(
                TypeName: "V",
                SugaredTypeName: "V",
                GenericConformances: new List<GenericParameterConformance>
                {
                    new GenericParameterConformance(
                        Path: Array.Empty<string>(),
                        ConformanceTarget: SwiftTypeName.FromModuleQualifiedName("SwiftUI.View"),
                        Kind: ConformanceKind.Protocol)
                },
                AssosiatedTypeConformances: new List<GenericParameterConformance>())
        };

        var derived = CreateClassDecl("ConcreteChild");
        derived.ResolvedSuperclass = baseClass;

        var output = EmitSingleClass(derived);
        var body = GetClassBody(output, "ConcreteChild");

        // _handle field should be SwiftClassHandle<ConcreteChild>, not SwiftClassHandle<GenericBase<V>>
        Assert.Contains("SwiftClassHandle<ConcreteChild> _handle", body);
        // Private constructor should also use SwiftClassHandle<ConcreteChild>
        Assert.Contains("new SwiftClassHandle<ConcreteChild>(handle)", body);
        // Should NOT reference the non-emittable base type anywhere in the handle types
        Assert.DoesNotContain("SwiftSafeHandle<GenericBase", body);
    }

    [Fact]
    public void SkippedBaseClass_NoNewModifier_AvoidsCS0109()
    {
        // When IsEffectivelyDerived returns false (the Swift superclass doesn't surface
        // as a C# base class because it has unsupported constraints), the C# declaration
        // has no base class — it inherits implicitly from System.Object, which has none
        // of the handle/Payload/Dispose members. Emitting `new` on those declarations
        // produces CS0109 ("the new keyword is not required, no member is hidden").
        // Verified end-to-end against WCDB: the prior emission produced 376 CS0109
        // warnings; gating on actual emission of an in-tree base class drops it to 0.
        var baseClass = CreateClassDecl("SwiftUIBase");
        baseClass.GenericParameters = new List<GenericArgumentDecl>
        {
            new GenericArgumentDecl(
                TypeName: "V",
                SugaredTypeName: "V",
                GenericConformances: new List<GenericParameterConformance>
                {
                    new GenericParameterConformance(
                        Path: Array.Empty<string>(),
                        ConformanceTarget: SwiftTypeName.FromModuleQualifiedName("SwiftUI.View"),
                        Kind: ConformanceKind.Protocol)
                },
                AssosiatedTypeConformances: new List<GenericParameterConformance>())
        };

        var derived = CreateClassDecl("ConcreteView");
        derived.ResolvedSuperclass = baseClass;
        derived.SuperclassNames = new List<string> { "SwiftUIBase" };

        var output = EmitSingleClass(derived);
        var body = GetClassBody(output, "ConcreteView");

        Assert.Contains("protected SwiftClassHandle<ConcreteView> _handle", body);
        Assert.Contains("public SwiftClassHandle<ConcreteView> Payload", body);
        Assert.DoesNotContain("new protected SwiftClassHandle", body);
        Assert.DoesNotContain("new public SwiftClassHandle", body);
        Assert.DoesNotContain("new void Dispose", body);
    }

    [Fact]
    public void VariadicPackBaseClass_FallsBackToFlatEmission()
    {
        // A base class with a variadic generic parameter pack (`each T`) is skipped
        // entirely by ClassHandler (no C# equivalent), so a subclass must NOT be
        // emitted as `: GenericPackBase<...>` — that would reference a type that is
        // never declared and fail the binding compile with CS0246. The derived class
        // must fall back to flat emission, exactly like the unsupported-constraint
        // skipped-base case above.
        var baseClass = CreateClassDecl("GenericPackBase");
        baseClass.GenericParameters = new List<GenericArgumentDecl>
        {
            new GenericArgumentDecl(
                TypeName: "each T",
                SugaredTypeName: "each T",
                GenericConformances: new List<GenericParameterConformance>(),
                AssosiatedTypeConformances: new List<GenericParameterConformance>())
        };

        var derived = CreateClassDecl("PackChild");
        derived.ResolvedSuperclass = baseClass;
        derived.SuperclassNames = new List<string> { "GenericPackBase" };

        Assert.False(ClassHandler.IsEffectivelyDerived(derived));

        var output = EmitSingleClass(derived);
        var body = GetClassBody(output, "PackChild");

        // Flat emission: own handle typing, no reference to the never-emitted base.
        Assert.Contains("protected SwiftClassHandle<PackChild> _handle", body);
        Assert.DoesNotContain("GenericPackBase", output);
    }

    [Fact]
    public void PrePassSkippedBaseClass_FallsBackToFlatEmission()
    {
        // A base class can be skipped for a reason the decl-only ancestor predicates
        // cannot see (e.g. an indeterminate PWT shape, which needs the type database).
        // TypeSkipPrePass records every such type into ReportCollector before handlers
        // run; the ancestor gate must consult that record so the subclass falls back
        // to flat emission instead of referencing a never-emitted base (CS0246).
        var baseClass = CreateClassDecl("PrePassSkippedBase");
        var derived = CreateClassDecl("PrePassChild");
        derived.ResolvedSuperclass = baseClass;
        derived.SuperclassNames = new List<string> { "PrePassSkippedBase" };

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        baseClass.ModuleDecl = moduleDecl;
        ReportCollector.Start(moduleDecl);
        try
        {
            ReportCollector.RecordTypeSkipped(
                baseClass, SkipReason.IndeterminatePwtShape, "test-recorded skip");

            Assert.False(ClassHandler.IsEffectivelyDerived(derived));
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    [Fact]
    public void UnresolvedSuperclass_NoNewModifier_AvoidsCS0109()
    {
        // Same root cause as the skipped-base case: when ResolvedSuperclass is null
        // (cross-module base not in the in-tree TypeDatabase), IsEffectivelyDerived
        // returns false and the emitted C# class has no base class. `new` would
        // produce CS0109.
        var child = CreateClassDecl("ChildClass");
        child.SuperclassNames = new List<string> { "ExternalBase" };
        // ResolvedSuperclass intentionally left null

        var output = EmitSingleClass(child);
        var body = GetClassBody(output, "ChildClass");

        Assert.Contains("protected SwiftClassHandle<ChildClass> _handle", body);
        Assert.Contains("public SwiftClassHandle<ChildClass> Payload", body);
        Assert.DoesNotContain("new protected SwiftClassHandle", body);
        Assert.DoesNotContain("new public SwiftClassHandle", body);
    }

    [Fact]
    public void RootClass_NoNewModifier()
    {
        // Root class (no superclass) should NOT have `new` modifiers.
        var root = CreateClassDecl("StandaloneClass");

        var output = EmitSingleClass(root);
        var body = GetClassBody(output, "StandaloneClass");

        Assert.Contains("protected SwiftClassHandle<StandaloneClass> _handle", body);
        Assert.DoesNotContain("new protected", body);
        Assert.DoesNotContain("new public", body);
    }

    [Fact]
    public void ManyClassesWithSharedUnresolvedBase_NoNewModifierAnywhere()
    {
        // Mirrors WCDB's `Statement*` family: many derived classes share a single
        // unresolved (cross-module / non-emittable) base. WCDB used to emit 376
        // CS0109 warnings here — one per `new`-modified handle/Payload/Dispose member
        // across every derived class. After the gate fix, none of the per-class
        // emissions should carry a `new` modifier.
        var siblings = new[]
        {
            "StatementSelect", "StatementUpdate", "StatementInsert",
            "StatementDelete", "StatementDropTrigger", "StatementVacuum",
        };

        foreach (var name in siblings)
        {
            var derived = CreateClassDecl(name);
            derived.SuperclassNames = new List<string> { "StatementBase" };
            // ResolvedSuperclass intentionally null — base lives outside the in-tree TypeDatabase.

            var output = EmitSingleClass(derived);
            var body = GetClassBody(output, name);

            Assert.Contains($"protected SwiftClassHandle<{name}> _handle", body);
            Assert.DoesNotContain("new protected", body);
            Assert.DoesNotContain("new public", body);
            Assert.DoesNotContain("new void Dispose", body);
        }
    }

    #endregion

    #region Disposal Remarks Tests

    [Fact]
    public void Class_HasDisposalRemarks()
    {
        var classDecl = CreateClassDecl("MyClass");

        var output = EmitSingleClass(classDecl);

        Assert.Contains("/// <remarks>", output);
        // ARC bridge: classes use SwiftClassHandle with automatic ARC release
        Assert.Contains("deterministic cleanup", output);
    }

    [Fact]
    public void DerivedClass_HasDisposalRemarks()
    {
        var output = EmitClassHierarchy(
            baseClass: CreateClassDecl("Animal"),
            derived: CreateClassDecl("Dog"));

        // Both base and derived should have disposal remarks
        var derivedBody = GetFullClassSection(output, "Dog");
        Assert.Contains("/// <remarks>", derivedBody);
    }

    #endregion

    #region Equality Inheritance Tests

    [Fact]
    public void DerivedClass_WithEquatable_EmitsOwnEquality()
    {
        // IEquatable<Base> != IEquatable<Derived>, so derived with Equatable
        // conformance gets its own IEquatable<Derived> and equality methods.
        var baseClass = CreateClassDecl("Animal");
        baseClass.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Animal"),
            SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
            "$sEquatable"));

        var derived = CreateClassDecl("Dog");
        derived.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Dog"),
            SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
            "$sEquatable"));

        var output = EmitClassHierarchy(baseClass, derived);

        // Both base and derived should have Equals
        var baseBody = GetClassBody(output, "Animal");
        Assert.Contains("override bool Equals", baseBody);

        var derivedBody = GetClassBody(output, "Dog");
        Assert.Contains("override bool Equals", derivedBody);
    }

    [Fact]
    public void DerivedClass_WithoutEquatable_SkipsEquality()
    {
        // If derived doesn't conform to Equatable, no equality is emitted.
        var baseClass = CreateClassDecl("Animal");
        baseClass.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Animal"),
            SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
            "$sEquatable"));

        var derived = CreateClassDecl("Dog");
        // No Equatable conformance on derived

        var output = EmitClassHierarchy(baseClass, derived);

        // Derived should NOT have Equals
        var derivedBody = GetClassBody(output, "Dog");
        Assert.DoesNotContain("override bool Equals", derivedBody);
    }

    #endregion

    #region Virtual/Override Dispatch Tests

    // A projected member is virtual only where Swift lets an outside subclass override it: an open,
    // non-final member of an open class (SwiftOverridability.IsSwiftOverridable), or where a subclass
    // in the same module overrides it and the C# override needs the base slot.

    [Fact]
    public void OpenClass_OpenInstanceMethod_EmitsVirtual()
    {
        var (csOutput, _) = EmitMethodOnClass("describe", classIsOpen: true, methodIsOpen: true);
        Assert.Contains("public virtual void Describe()", csOutput);
    }

    [Fact]
    public void PublicClass_InstanceMethod_EmitsNoVirtual()
    {
        // `public class` (not open): no code outside the module can subclass it, so no member can be
        // overridden there and a C# virtual would promise a dispatch Swift never makes.
        var (csOutput, _) = EmitMethodOnClass("describe", classIsOpen: false, methodIsOpen: false);
        Assert.Contains("public void Describe()", csOutput);
        Assert.DoesNotContain("virtual", csOutput);
    }

    [Fact]
    public void OpenClass_PublicMethod_EmitsNoVirtual()
    {
        var (csOutput, _) = EmitMethodOnClass("describe", classIsOpen: true, methodIsOpen: false);
        Assert.Contains("public void Describe()", csOutput);
        Assert.DoesNotContain("virtual", csOutput);
    }

    [Fact]
    public void PublicMethod_OverriddenByASubclassInTheModule_EmitsVirtual()
    {
        var (csOutput, _) = EmitMethodOnClass("describe", classIsOpen: false, methodIsOpen: false,
            methodIsOverriddenInModule: true);
        Assert.Contains("public virtual void Describe()", csOutput);
    }

    [Fact]
    public void FinalClass_InstanceMethod_NoVirtual()
    {
        var (csOutput, _) = EmitMethodOnClass("describe", classIsFinal: true, methodIsOverriddenInModule: true);
        Assert.Contains("public void Describe()", csOutput);
        Assert.DoesNotContain("virtual", csOutput);
    }

    [Fact]
    public void OpenClass_FinalMethod_NoVirtual()
    {
        var (csOutput, _) = EmitMethodOnClass("describe", classIsOpen: true, methodIsOpen: false, methodIsFinal: true);
        Assert.Contains("public void Describe()", csOutput);
        Assert.DoesNotContain("virtual", csOutput);
    }

    [Fact]
    public void OpenClass_ExtensionMethod_NoVirtual()
    {
        // An `@objc open` extension member reads isOpen but has no vtable slot.
        var (csOutput, _) = EmitMethodOnClass("describe", classIsOpen: true, methodIsOpen: true, methodIsFromExtension: true);
        Assert.DoesNotContain("virtual", csOutput);
    }

    [Fact]
    public void OpenOverrideMethod_WithResolvedBase_EmitsOverride()
    {
        var (csOutput, _) = EmitMethodOnClass("describe", classIsOpen: true, methodIsOpen: true,
            methodIsOverride: true, hasResolvedBase: true);
        Assert.Contains("public override void Describe()", csOutput);
        Assert.DoesNotContain("sealed", csOutput);
    }

    [Fact]
    public void PublicOverrideMethod_WithResolvedBase_KeepsTheInheritedSlot()
    {
        // A same-module subclass may override a public member. Its override keeps the slot it
        // inherits: sealing it would break an override emitted against it in another pass.
        var (csOutput, _) = EmitMethodOnClass("describe", classIsOpen: false, methodIsOpen: false,
            methodIsOverride: true, hasResolvedBase: true);
        Assert.Contains("public override void Describe()", csOutput);
        Assert.DoesNotContain("sealed", csOutput);
    }

    [Fact]
    public void OverrideMethod_InFinalClass_EmitsSealedOverride()
    {
        // No Swift subclass of a final class exists in any pass, so its override closes the slot.
        var (csOutput, _) = EmitMethodOnClass("describe", classIsFinal: true, methodIsOverride: true, hasResolvedBase: true);
        Assert.Contains("public sealed override void Describe()", csOutput);
    }

    [Fact]
    public void PublicOverrideMethod_OverriddenFurtherInModule_EmitsOpenOverride()
    {
        var (csOutput, _) = EmitMethodOnClass("describe", classIsOpen: false, methodIsOpen: false,
            methodIsOverride: true, hasResolvedBase: true, methodIsOverriddenInModule: true);
        Assert.Contains("public override void Describe()", csOutput);
        Assert.DoesNotContain("sealed", csOutput);
    }

    [Fact]
    public void FinalOverrideMethod_WithResolvedBase_EmitsSealedOverride()
    {
        var (csOutput, _) = EmitMethodOnClass("describe", classIsOpen: true, methodIsOpen: false,
            methodIsOverride: true, methodIsFinal: true, hasResolvedBase: true);
        Assert.Contains("public sealed override void Describe()", csOutput);
    }

    [Fact]
    public void OpenOverrideMethod_WithExternalBase_EmitsVirtualNotOverride()
    {
        // When a class has an external superclass (e.g., NSObject) with no C# base,
        // override keyword would cause CS0115. Emit virtual instead, where Swift allows an override.
        var (csOutput, _) = EmitMethodOnClass("describe", classIsOpen: true, methodIsOpen: true,
            methodIsOverride: true, hasResolvedBase: false);
        Assert.Contains("public virtual void Describe()", csOutput);
        Assert.DoesNotContain("override", csOutput);
    }

    [Fact]
    public void PublicOverrideMethod_WithExternalBase_EmitsNeitherVirtualNorOverride()
    {
        var (csOutput, _) = EmitMethodOnClass("describe", classIsOpen: false, methodIsOpen: false,
            methodIsOverride: true, hasResolvedBase: false);
        Assert.Contains("public void Describe()", csOutput);
        Assert.DoesNotContain("virtual", csOutput);
        Assert.DoesNotContain("override", csOutput);
    }

    [Fact]
    public void StaticMethod_NoVirtualOrOverride()
    {
        var (csOutput, _) = EmitMethodOnClass("create", classIsOpen: true, methodIsOpen: true, isStatic: true);
        Assert.Contains("public static void Create()", csOutput);
        Assert.DoesNotContain("virtual", csOutput);
        Assert.DoesNotContain("override", csOutput);
    }

    [Fact]
    public void Constructor_IsNeverSwiftOverridable()
    {
        // Constructors go through ConstructorHandler, not MethodHandler; the overridability predicate
        // refuses them whatever their access, so an open required init never reads as a virtual slot.
        var classDecl = CreateClassDecl("Animal");
        classDecl.IsOpen = true;
        var method = CreateVoidMethodDecl("init", isOverride: true);
        method.IsConstructor = true;
        method.IsOpen = true;
        method.ParentDecl = classDecl;
        Assert.False(method.IsSwiftOverridable);
        Assert.False(SwiftOverridability.ProjectsVirtualSlot(method));
    }

    [Fact]
    public void AccessorMethod_NoVirtualOrOverride()
    {
        // Accessor methods are private helpers; the property declaration carries the modifier.
        var (csOutput, _) = EmitMethodOnClass("name_Get", classIsOpen: true, methodIsOpen: true, isAccessor: true);
        Assert.DoesNotContain("virtual", csOutput);
        Assert.DoesNotContain("override", csOutput);
    }

    [Fact]
    public void OpenClass_OpenProperty_EmitsVirtualOnProperty()
    {
        var classDecl = CreateClassDecl("Animal");
        classDecl.IsOpen = true;
        var prop = CreateSimplePropertyDecl("name");
        prop.IsOpen = true;
        prop.ParentDecl = classDecl;
        classDecl.Properties.Add(prop);

        var csOutput = EmitPropertyOnClass(prop, classDecl);
        Assert.Contains("public virtual string Name", csOutput);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void PublicProperty_OrPublicClass_NoVirtual(bool classIsOpen, bool propertyIsOpen)
    {
        var classDecl = CreateClassDecl("Animal");
        classDecl.IsOpen = classIsOpen;
        var prop = CreateSimplePropertyDecl("name");
        prop.IsOpen = propertyIsOpen;
        prop.ParentDecl = classDecl;
        classDecl.Properties.Add(prop);

        var csOutput = EmitPropertyOnClass(prop, classDecl);
        Assert.Contains("public string Name", csOutput);
        Assert.DoesNotContain("virtual", csOutput);
    }

    [Fact]
    public void PublicProperty_OverriddenByASubclassInTheModule_EmitsVirtual()
    {
        var classDecl = CreateClassDecl("Animal");
        var prop = CreateSimplePropertyDecl("name");
        prop.IsOverriddenInModule = true;
        prop.ParentDecl = classDecl;
        classDecl.Properties.Add(prop);

        var csOutput = EmitPropertyOnClass(prop, classDecl);
        Assert.Contains("public virtual string Name", csOutput);
    }

    [Fact]
    public void FinalProperty_OnOpenClass_NoVirtual()
    {
        var classDecl = CreateClassDecl("Animation");
        classDecl.IsOpen = true;
        var prop = CreateSimplePropertyDecl("startFrame", isFinal: true);
        prop.ParentDecl = classDecl;
        classDecl.Properties.Add(prop);

        var csOutput = EmitPropertyOnClass(prop, classDecl);
        Assert.Contains("public string StartFrame", csOutput);
        Assert.DoesNotContain("virtual", csOutput);
    }

    [Fact]
    public void OpenOverrideProperty_WithResolvedBase_EmitsOverride()
    {
        var baseClass = CreateClassDecl("Animal");
        baseClass.IsOpen = true;
        // Base class must have the matching property for override resolution
        var baseProp = CreateSimplePropertyDecl("name");
        baseProp.IsOpen = true;
        baseProp.ParentDecl = baseClass;
        baseProp.WasEmitted = true;
        baseClass.Properties.Add(baseProp);
        var classDecl = CreateClassDecl("Dog");
        classDecl.IsOpen = true;
        classDecl.ResolvedSuperclass = baseClass;
        var prop = CreateSimplePropertyDecl("name", isOverride: true);
        prop.IsOpen = true;
        prop.ParentDecl = classDecl;
        classDecl.Properties.Add(prop);

        var csOutput = EmitPropertyOnClass(prop, classDecl);
        Assert.Contains("public override string Name", csOutput);
        Assert.DoesNotContain("sealed", csOutput);
    }

    [Theory]
    [InlineData(false, "public override string Name")]
    [InlineData(true, "public sealed override string Name")]
    public void PublicOrFinalOverrideProperty_WithResolvedBase_SealsOnlyAFinalOverride(bool isFinal, string expected)
    {
        var baseClass = CreateClassDecl("Animal");
        var baseProp = CreateSimplePropertyDecl("name");
        baseProp.ParentDecl = baseClass;
        baseProp.WasEmitted = true;
        baseClass.Properties.Add(baseProp);
        var classDecl = CreateClassDecl("Dog");
        classDecl.ResolvedSuperclass = baseClass;
        var prop = CreateSimplePropertyDecl("name", isOverride: true, isFinal: isFinal);
        prop.ParentDecl = classDecl;
        classDecl.Properties.Add(prop);
        SwiftOverridability.MarkSameModuleOverrides(new[] { baseClass, classDecl });

        var csOutput = EmitPropertyOnClass(prop, classDecl);
        Assert.Contains(expected, csOutput);
    }

    [Fact]
    public void OpenOverrideProperty_WithExternalBase_EmitsVirtualNotOverride()
    {
        // When class has external superclass (no resolved C# base), emit virtual instead of override.
        var classDecl = CreateClassDecl("AnimatedControl");
        classDecl.IsOpen = true;
        classDecl.SuperclassNames.Add("UIKit.UIControl");
        // ResolvedSuperclass is null — external base
        var prop = CreateSimplePropertyDecl("isEnabled", isOverride: true);
        prop.IsOpen = true;
        prop.ParentDecl = classDecl;
        classDecl.Properties.Add(prop);

        var csOutput = EmitPropertyOnClass(prop, classDecl);
        Assert.Contains("public virtual string IsEnabled", csOutput);
        Assert.DoesNotContain("override", csOutput);
    }

    [Fact]
    public void StaticProperty_NoVirtualOrOverride()
    {
        var classDecl = CreateClassDecl("Animal");
        classDecl.IsOpen = true;
        var prop = CreateSimplePropertyDecl("species", isStatic: true);
        prop.IsOpen = true;
        prop.ParentDecl = classDecl;
        classDecl.Properties.Add(prop);

        var csOutput = EmitPropertyOnClass(prop, classDecl);
        Assert.Contains("public static string Species", csOutput);
        Assert.DoesNotContain("virtual", csOutput);
    }

    [Fact]
    public void SameModuleHierarchy_PublicBaseMemberOverriddenByBoundSubclass_KeepsTheSlot()
    {
        // `public class Animal { public func describe() }` and, in the same module,
        // `public class Dog: Animal { public override func describe() }`. Swift allows the override
        // inside the module, so the C# Dog must still compile its `override`: Animal.Describe keeps
        // its virtual slot and Dog closes it.
        var animal = CreateClassDecl("Animal");
        var animalDescribe = CreateVoidMethodDecl("describe");
        animal.Methods.Add(animalDescribe);
        var animalSpeak = CreateVoidMethodDecl("speak");
        animal.Methods.Add(animalSpeak);
        var animalName = CreateSimplePropertyDecl("name");
        animal.Properties.Add(animalName);

        var dog = CreateClassDecl("Dog");
        dog.ResolvedSuperclass = animal;
        dog.Methods.Add(CreateVoidMethodDecl("describe", isOverride: true));
        dog.Properties.Add(CreateSimplePropertyDecl("name", isOverride: true));

        SwiftOverridability.MarkSameModuleOverrides(new[] { animal, dog });
        Assert.True(animalDescribe.IsOverriddenInModule);
        Assert.True(animalName.IsOverriddenInModule);
        Assert.False(animalSpeak.IsOverriddenInModule);

        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.String"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "String"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                MetadataAccessor = "$sSSMa",
                Kind = TypeRecordKind.Struct,
                Flags = TypeRecordFlags.Frozen
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        var output = EmitClassHierarchyMulti(new[] { animal, dog }, typeDatabase);
        var animalBody = GetClassBody(output, "Animal");
        var dogBody = GetClassBody(output, "Dog");
        Assert.Contains("public virtual void Describe()", animalBody);
        Assert.Contains("public void Speak()", animalBody);
        Assert.DoesNotContain("virtual void Speak", animalBody);
        Assert.Contains("public virtual string Name", animalBody);
        Assert.Contains("public override void Describe()", dogBody);
        Assert.Contains("public override string Name", dogBody);
    }

    [Fact]
    public void MarkSameModuleOverrides_MarksEveryMatchingAncestor_AndRecomputes()
    {
        // A grandchild override marks the parent's and the grandparent's member: the emitter binds the
        // C# override to the nearest emitted one, which is the grandparent's when the parent's was
        // withheld. Overload matching uses the parameter types, as the emitter does.
        var root = CreateClassDecl("Root");
        var rootInt = CreateMethodDeclWithParam("tag", "Swift.Int", "value");
        var rootString = CreateMethodDeclWithParam("tag", "Swift.String", "value");
        root.Methods.Add(rootInt);
        root.Methods.Add(rootString);
        var middle = CreateClassDecl("Middle");
        middle.ResolvedSuperclass = root;
        var middleInt = CreateMethodDeclWithParam("tag", "Swift.Int", "value");
        middleInt.IsOverride = true;
        middle.Methods.Add(middleInt);
        var leaf = CreateClassDecl("Leaf");
        leaf.ResolvedSuperclass = middle;
        var leafInt = CreateMethodDeclWithParam("tag", "Swift.Int", "value");
        leafInt.IsOverride = true;
        leaf.Methods.Add(leafInt);

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, middle, leaf });
        Assert.True(rootInt.IsOverriddenInModule);
        Assert.False(rootString.IsOverriddenInModule);
        Assert.True(middleInt.IsOverriddenInModule);
        Assert.False(leafInt.IsOverriddenInModule);

        leaf.Methods.Clear();
        middle.Methods.Clear();
        SwiftOverridability.MarkSameModuleOverrides(new[] { root, middle, leaf });
        Assert.False(rootInt.IsOverriddenInModule);
    }

    [Fact]
    public void SameModuleOverride_StaticAndClassMembersAreNotMarked()
    {
        var root = CreateClassDecl("Root");
        var rootStatic = CreateVoidMethodDecl("make", isStatic: true);
        root.Methods.Add(rootStatic);
        var child = CreateClassDecl("Child");
        child.ResolvedSuperclass = root;
        child.Methods.Add(CreateVoidMethodDecl("make", isOverride: true, isStatic: true));

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, child });
        Assert.False(rootStatic.IsOverriddenInModule);
    }

    // C# binds an `override` to the nearest ancestor member its name lookup finds, by C# name and
    // parameter list; Swift binds it to the member with the same name, labels and types. Where a
    // nearer class gave a different Swift member the same C# projection, the subclass's member must
    // hide that one, never override it: overriding a slotless member is CS0506 (CS0505 for a
    // property), and overriding a slotted one would send the middle member's calls to the leaf.

    private static (ClassDecl root, ClassDecl middle, ClassDecl leaf) CreateOpenChain()
    {
        var root = CreateClassDecl("Root");
        root.IsOpen = true;
        var middle = CreateClassDecl("Middle");
        middle.IsOpen = true;
        middle.ResolvedSuperclass = root;
        var leaf = CreateClassDecl("Leaf");
        leaf.IsFinal = true;
        leaf.ResolvedSuperclass = middle;
        return (root, middle, leaf);
    }

    private static TypeDatabase CreateTypeDatabaseWithString()
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.String"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "String"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                MetadataAccessor = "$sSSMa",
                Kind = TypeRecordKind.Struct,
                Flags = TypeRecordFlags.Frozen
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        return typeDatabase;
    }

    [Fact]
    public void OverrideOfRootMethod_PastMiddleMethodOfTheSameCSharpName_HidesInsteadOfOverriding()
    {
        // open class Root { open func foo() }
        // open class Middle: Root { public func Foo() }
        // final class Leaf: Middle { override func foo() }
        var (root, middle, leaf) = CreateOpenChain();
        var rootFoo = CreateVoidMethodDecl("foo");
        rootFoo.IsOpen = true;
        root.Methods.Add(rootFoo);
        middle.Methods.Add(CreateVoidMethodDecl("Foo"));
        leaf.Methods.Add(CreateVoidMethodDecl("foo", isOverride: true));

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, middle, leaf });
        var output = EmitClassHierarchyMulti(new[] { root, middle, leaf });

        Assert.Contains("public virtual void Foo()", GetClassBody(output, "Root"));
        Assert.Contains("public new void Foo()", GetClassBody(output, "Middle"));
        var leafBody = GetClassBody(output, "Leaf");
        Assert.Contains("public new void Foo()", leafBody);
        Assert.DoesNotContain("override", leafBody);
    }

    [Fact]
    public void OverrideOfRootMethod_PastMiddlePropertyOfItsCSharpName_HidesInsteadOfOverriding()
    {
        // open class Root { open func kind() }
        // open class Middle: Root { public var Kind: String }
        // final class Leaf: Middle { override func kind() }
        var (root, middle, leaf) = CreateOpenChain();
        var rootKind = CreateVoidMethodDecl("kind");
        rootKind.IsOpen = true;
        root.Methods.Add(rootKind);
        middle.Properties.Add(CreateSimplePropertyDecl("Kind"));
        leaf.Methods.Add(CreateVoidMethodDecl("kind", isOverride: true));

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, middle, leaf });
        var output = EmitClassHierarchyMulti(new[] { root, middle, leaf }, CreateTypeDatabaseWithString());

        Assert.Contains("public new string Kind", GetClassBody(output, "Middle"));
        var leafBody = GetClassBody(output, "Leaf");
        Assert.Contains("public new void Kind()", leafBody);
        Assert.DoesNotContain("override", leafBody);
    }

    [Fact]
    public void OverrideOfRootProperty_PastMiddlePropertyOfTheSameCSharpName_HidesInsteadOfOverriding()
    {
        // open class Root { open var color: String }
        // open class Middle: Root { public var Color: String }
        // final class Leaf: Middle { override var color: String }
        var (root, middle, leaf) = CreateOpenChain();
        var rootColor = CreateSimplePropertyDecl("color");
        rootColor.IsOpen = true;
        root.Properties.Add(rootColor);
        middle.Properties.Add(CreateSimplePropertyDecl("Color"));
        leaf.Properties.Add(CreateSimplePropertyDecl("color", isOverride: true));

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, middle, leaf });
        var output = EmitClassHierarchyMulti(new[] { root, middle, leaf }, CreateTypeDatabaseWithString());

        Assert.Contains("public virtual string Color", GetClassBody(output, "Root"));
        Assert.Contains("public new string Color", GetClassBody(output, "Middle"));
        var leafBody = GetClassBody(output, "Leaf");
        Assert.Contains("public new string Color", leafBody);
        Assert.DoesNotContain("override", leafBody);
    }

    [Fact]
    public void OverrideOfRootProperty_PastMiddleMethodOfItsCSharpName_HidesInsteadOfOverriding()
    {
        // open class Root { open var title: String }
        // open class Middle: Root { public func Title() }
        // final class Leaf: Middle { override var title: String }
        var (root, middle, leaf) = CreateOpenChain();
        var rootTitle = CreateSimplePropertyDecl("title");
        rootTitle.IsOpen = true;
        root.Properties.Add(rootTitle);
        middle.Methods.Add(CreateVoidMethodDecl("Title"));
        leaf.Properties.Add(CreateSimplePropertyDecl("title", isOverride: true));

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, middle, leaf });
        var output = EmitClassHierarchyMulti(new[] { root, middle, leaf }, CreateTypeDatabaseWithString());

        Assert.Contains("public new void Title()", GetClassBody(output, "Middle"));
        var leafBody = GetClassBody(output, "Leaf");
        Assert.Contains("public new string Title", leafBody);
        Assert.DoesNotContain("override", leafBody);
    }

    [Fact]
    public void OverrideOfRootMethod_PastMiddleOverloadUnderAnotherLabel_KeepsTheSlotAndNamesTheOverloadApart()
    {
        // open class Root { open func mark(for: String) }
        // open class Middle: Root { public func mark(at: String) }
        // final class Leaf: Middle { override func mark(for: String) }
        // Middle's `mark(at:)` is an overload, not the inherited member: it is named by its label so
        // it never hides Root's `Mark`, and Leaf's override keeps Root's virtual slot.
        var (root, middle, leaf) = CreateOpenChain();
        var rootMark = CreateMethodDeclWithParam("mark", "Swift.String", "for");
        rootMark.IsOpen = true;
        root.Methods.Add(rootMark);
        var middleMark = CreateMethodDeclWithParam("mark", "Swift.String", "at");
        middle.Methods.Add(middleMark);
        var leafMark = CreateMethodDeclWithParam("mark", "Swift.String", "for");
        leafMark.IsOverride = true;
        leaf.Methods.Add(leafMark);

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, middle, leaf });
        Assert.True(rootMark.IsOverriddenInModule);
        Assert.False(middleMark.IsOverriddenInModule);

        var output = EmitClassHierarchyMulti(new[] { root, middle, leaf }, CreateTypeDatabaseWithString());
        Assert.Contains("public virtual void Mark(", GetClassBody(output, "Root"));
        var middleBody = GetClassBody(output, "Middle");
        Assert.Contains("public void MarkAt(", middleBody);
        Assert.DoesNotContain("void Mark(", middleBody);
        Assert.DoesNotContain("virtual", middleBody);
        var leafBody = GetClassBody(output, "Leaf");
        Assert.Contains("override void Mark(", leafBody);
        Assert.DoesNotContain("new void Mark(", leafBody);
    }

    /// <summary>
    /// A subclass method under another label (`scale(times:)` beside the inherited `scale(by:)`) is a
    /// Swift overload. Projected under the inherited C# name it would hide the inherited method, and
    /// with it the base class's protocol witness, so it is named by its label instead.
    /// </summary>
    [Fact]
    public void SubclassOverloadUnderAnotherLabel_IsNamedApartFromTheInheritedMethod()
    {
        var root = CreateClassDecl("Root");
        root.IsOpen = true;
        root.Methods.Add(CreateMethodDeclWithParam("scale", "Swift.String", "by"));
        var child = CreateClassDecl("Child");
        child.IsFinal = true;
        child.ResolvedSuperclass = root;
        child.Methods.Add(CreateMethodDeclWithParam("scale", "Swift.String", "times"));

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, child });
        var output = EmitClassHierarchyMulti(new[] { root, child }, CreateTypeDatabaseWithString());

        Assert.Contains("void Scale(", GetClassBody(output, "Root"));
        var childBody = GetClassBody(output, "Child");
        Assert.Contains("public void ScaleTimes(", childBody);
        Assert.DoesNotContain("new void Scale(", childBody);
    }

    /// <summary>
    /// The label-derived name keeps clear of an inherited PROPERTY too: beside an inherited
    /// `scaleTimes` property, `ScaleTimes` would hide it and a read of the property on the subclass
    /// would name the method group. It takes the property-collision suffix instead.
    /// </summary>
    [Fact]
    public void SubclassOverloadUnderAnotherLabel_DoesNotHideAnInheritedProperty()
    {
        var root = CreateClassDecl("Root");
        root.IsOpen = true;
        root.Methods.Add(CreateMethodDeclWithParam("scale", "Swift.String", "by"));
        var property = CreateSimplePropertyDecl("scaleTimes");
        property.ParentDecl = root;
        root.Properties.Add(property);
        var child = CreateClassDecl("Child");
        child.IsFinal = true;
        child.ResolvedSuperclass = root;
        child.Methods.Add(CreateMethodDeclWithParam("scale", "Swift.String", "times"));

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, child });
        var output = EmitClassHierarchyMulti(new[] { root, child }, CreateTypeDatabaseWithString());

        Assert.Contains("string ScaleTimes", GetClassBody(output, "Root"));
        var childBody = GetClassBody(output, "Child");
        Assert.Contains("public void ScaleTimesMethod(", childBody);
        Assert.DoesNotContain("void ScaleTimes(", childBody);
        Assert.DoesNotContain("new void Scale(", childBody);
    }

    /// <summary>
    /// The same holds for a family renamed against its own sibling rather than an inherited method:
    /// `scale(by:)` and `scale(times:)` declared together beside an inherited `scaleTimes` property.
    /// </summary>
    [Fact]
    public void SiblingOverloadsRenamedByLabel_DoNotHideAnInheritedProperty()
    {
        var root = CreateClassDecl("Root");
        root.IsOpen = true;
        var property = CreateSimplePropertyDecl("scaleTimes");
        property.ParentDecl = root;
        root.Properties.Add(property);
        var child = CreateClassDecl("Child");
        child.IsFinal = true;
        child.ResolvedSuperclass = root;
        child.Methods.Add(CreateMethodDeclWithParam("scale", "Swift.String", "by"));
        child.Methods.Add(CreateMethodDeclWithParam("scale", "Swift.String", "times"));

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, child });
        var output = EmitClassHierarchyMulti(new[] { root, child }, CreateTypeDatabaseWithString());

        Assert.Contains("string ScaleTimes", GetClassBody(output, "Root"));
        var childBody = GetClassBody(output, "Child");
        Assert.Contains("public void ScaleTimesMethod(", childBody);
        Assert.DoesNotContain("void ScaleTimes(", childBody);
    }

    /// <summary>
    /// The renamed overload keeps clear of every inherited name, not only the one it would hide:
    /// beside an inherited `scaleTimes(_:)`, the label-derived `ScaleTimes` would hide that one instead.
    /// </summary>
    [Fact]
    public void SubclassOverloadUnderAnotherLabel_DoesNotLandOnAnotherInheritedName()
    {
        var root = CreateClassDecl("Root");
        root.IsOpen = true;
        root.Methods.Add(CreateMethodDeclWithParam("scale", "Swift.String", "by"));
        root.Methods.Add(CreateMethodDeclWithParam("scaleTimes", "Swift.String", "_"));
        var child = CreateClassDecl("Child");
        child.IsFinal = true;
        child.ResolvedSuperclass = root;
        child.Methods.Add(CreateMethodDeclWithParam("scale", "Swift.String", "times"));

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, child });
        var output = EmitClassHierarchyMulti(new[] { root, child }, CreateTypeDatabaseWithString());

        var rootBody = GetClassBody(output, "Root");
        Assert.Contains("void Scale(", rootBody);
        Assert.Contains("void ScaleTimes(", rootBody);
        var childBody = GetClassBody(output, "Child");
        Assert.DoesNotContain("void Scale(", childBody);
        Assert.DoesNotContain("void ScaleTimes(", childBody);
        Assert.Contains("public void Scale", childBody);
    }

    /// <summary>
    /// A renamed overload's name is adopted by every override below it, however deep: the second
    /// override down must still bind the renamed slot, not the inherited method it was named apart from.
    /// </summary>
    [Fact]
    public void RenamedOverload_IsAdoptedByEveryOverrideBelowIt()
    {
        var root = CreateClassDecl("Root");
        root.IsOpen = true;
        var rootScale = CreateMethodDeclWithParam("scale", "Swift.String", "by");
        rootScale.IsOpen = true;
        root.Methods.Add(rootScale);
        var child = CreateClassDecl("Child");
        child.IsOpen = true;
        child.ResolvedSuperclass = root;
        var childScale = CreateMethodDeclWithParam("scale", "Swift.String", "over");
        childScale.IsOpen = true;
        child.Methods.Add(childScale);
        var grandchild = CreateClassDecl("Grandchild");
        grandchild.IsOpen = true;
        grandchild.ResolvedSuperclass = child;
        var grandchildScale = CreateMethodDeclWithParam("scale", "Swift.String", "over");
        grandchildScale.IsOverride = true;
        grandchildScale.IsOpen = true;
        grandchild.Methods.Add(grandchildScale);
        var leaf = CreateClassDecl("Leaf");
        leaf.IsFinal = true;
        leaf.ResolvedSuperclass = grandchild;
        var leafScale = CreateMethodDeclWithParam("scale", "Swift.String", "over");
        leafScale.IsOverride = true;
        leaf.Methods.Add(leafScale);

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, child, grandchild, leaf });
        var output = EmitClassHierarchyMulti(new[] { root, child, grandchild, leaf }, CreateTypeDatabaseWithString());

        Assert.Contains("virtual void ScaleOver(", GetClassBody(output, "Child"));
        Assert.Contains("override void ScaleOver(", GetClassBody(output, "Grandchild"));
        var leafBody = GetClassBody(output, "Leaf");
        Assert.Contains("override void ScaleOver(", leafBody);
        Assert.DoesNotContain("void Scale(", leafBody);
    }

    /// <summary>
    /// An override whose own shaping already lands on the renamed slot's name (a `scale` property turns
    /// its `Scale` into `ScaleMethod`) still passes the rename on, so the next override adopts it too.
    /// </summary>
    [Fact]
    public void RenamedOverload_IsAdoptedPastAnOverrideThatReachedTheNameByItsOwnShaping()
    {
        var root = CreateClassDecl("Root");
        root.IsOpen = true;
        var rootScale = CreateMethodDeclWithParam("scale", "Swift.String", "by");
        rootScale.IsOpen = true;
        root.Methods.Add(rootScale);
        var child = CreateClassDecl("Child");
        child.IsOpen = true;
        child.ResolvedSuperclass = root;
        var childScale = CreateMethodDeclWithParam("scale", "Swift.String", "method");
        childScale.IsOpen = true;
        child.Methods.Add(childScale);
        var grandchild = CreateClassDecl("Grandchild");
        grandchild.IsOpen = true;
        grandchild.ResolvedSuperclass = child;
        var scaleProperty = CreateSimplePropertyDecl("scale");
        scaleProperty.ParentDecl = grandchild;
        grandchild.Properties.Add(scaleProperty);
        var grandchildScale = CreateMethodDeclWithParam("scale", "Swift.String", "method");
        grandchildScale.IsOverride = true;
        grandchildScale.IsOpen = true;
        grandchild.Methods.Add(grandchildScale);
        var leaf = CreateClassDecl("Leaf");
        leaf.IsFinal = true;
        leaf.ResolvedSuperclass = grandchild;
        var leafScale = CreateMethodDeclWithParam("scale", "Swift.String", "method");
        leafScale.IsOverride = true;
        leaf.Methods.Add(leafScale);

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, child, grandchild, leaf });
        var output = EmitClassHierarchyMulti(new[] { root, child, grandchild, leaf }, CreateTypeDatabaseWithString());

        Assert.Contains("virtual void ScaleMethod(", GetClassBody(output, "Child"));
        Assert.Contains("override void ScaleMethod(", GetClassBody(output, "Grandchild"));
        var leafBody = GetClassBody(output, "Leaf");
        Assert.Contains("override void ScaleMethod(", leafBody);
        Assert.DoesNotContain("void Scale(", leafBody);
    }

    /// <summary>
    /// Labels are compared position by position: `combine(_:at:)` beside an inherited `combine(at:_:)`
    /// is an overload, though both labels flatten to `combineAt`.
    /// </summary>
    [Fact]
    public void SubclassOverloadWithTheSameLabelsInAnotherOrder_IsNamedApart()
    {
        static MethodDecl Combine(string firstLabel, string secondLabel)
        {
            var method = CreateMethodDeclWithParam("combine", "Swift.String", firstLabel);
            method.CSSignature.Add(new ArgumentDecl
            {
                SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
                Name = secondLabel,
                PrivateName = secondLabel == "_" ? "other" : secondLabel,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = null,
            });
            return method;
        }
        var root = CreateClassDecl("Root");
        root.IsOpen = true;
        root.Methods.Add(Combine("at", "_"));
        var child = CreateClassDecl("Child");
        child.IsFinal = true;
        child.ResolvedSuperclass = root;
        child.Methods.Add(Combine("_", "at"));

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, child });
        var output = EmitClassHierarchyMulti(new[] { root, child }, CreateTypeDatabaseWithString());

        Assert.Contains("void Combine(", GetClassBody(output, "Root"));
        var childBody = GetClassBody(output, "Child");
        Assert.DoesNotContain("void Combine(", childBody);
        Assert.Contains("public void Combine", childBody);
    }

    /// <summary>
    /// When an override shares the inherited name with a hiding overload and a member whose Swift name
    /// differs only by case, the override keeps the name: it is the inherited member's slot.
    /// </summary>
    [Fact]
    public void OverrideBesideACaseDistinctSibling_KeepsTheInheritedName()
    {
        var root = CreateClassDecl("Root");
        root.IsOpen = true;
        var rootScale = CreateMethodDeclWithParam("scale", "Swift.String", "_");
        rootScale.IsOpen = true;
        root.Methods.Add(rootScale);
        var child = CreateClassDecl("Child");
        child.IsFinal = true;
        child.ResolvedSuperclass = root;
        child.Methods.Add(CreateMethodDeclWithParam("Scale", "Swift.String", "count"));
        child.Methods.Add(CreateMethodDeclWithParam("scale", "Swift.String", "times"));
        var childOverride = CreateMethodDeclWithParam("scale", "Swift.String", "_");
        childOverride.IsOverride = true;
        child.Methods.Add(childOverride);

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, child });
        var output = EmitClassHierarchyMulti(new[] { root, child }, CreateTypeDatabaseWithString());

        var childBody = GetClassBody(output, "Child");
        Assert.Contains("override void Scale(", childBody);
        Assert.DoesNotContain("new void Scale(", childBody);
    }

    /// <summary>
    /// A subclass that overrides two inherited label overloads and adds a third: the override of the
    /// member that holds the inherited name keeps it, whatever the declaration order, and the
    /// override of the other one keeps that one's name.
    /// </summary>
    [Fact]
    public void OverridesOfTwoInheritedLabelOverloads_EachKeepTheirOwnName()
    {
        var root = CreateClassDecl("Root");
        root.IsOpen = true;
        var rootScale = CreateMethodDeclWithParam("scale", "Swift.String", "_");
        rootScale.IsOpen = true;
        var rootAbout = CreateMethodDeclWithParam("scale", "Swift.String", "about");
        rootAbout.IsOpen = true;
        root.Methods.Add(rootScale);
        root.Methods.Add(rootAbout);
        var child = CreateClassDecl("Child");
        child.IsFinal = true;
        child.ResolvedSuperclass = root;
        var childAbout = CreateMethodDeclWithParam("scale", "Swift.String", "about");
        childAbout.IsOverride = true;
        child.Methods.Add(childAbout);
        child.Methods.Add(CreateMethodDeclWithParam("scale", "Swift.String", "times"));
        var childScale = CreateMethodDeclWithParam("scale", "Swift.String", "_");
        childScale.IsOverride = true;
        child.Methods.Add(childScale);

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, child });
        var output = EmitClassHierarchyMulti(new[] { root, child }, CreateTypeDatabaseWithString());

        var rootBody = GetClassBody(output, "Root");
        Assert.Contains("virtual void Scale(", rootBody);
        Assert.Contains("virtual void ScaleAbout(", rootBody);
        var childBody = GetClassBody(output, "Child");
        Assert.Contains("override void Scale(", childBody);
        Assert.Contains("override void ScaleAbout(", childBody);
        Assert.Contains("void ScaleTimes(", childBody);
        Assert.DoesNotContain("new void Scale", childBody);
    }

    [Fact]
    public void MarkSameModuleOverrides_MatchesTheFullSelector_NotTheBaseNameAlone()
    {
        // `process(first:)` and `process(second:)` share a base name and parameter types. A subclass
        // overriding only `process(second:)` keeps a slot for that one alone.
        var root = CreateClassDecl("Root");
        var first = CreateMethodDeclWithParam("process", "Swift.Int32", "first");
        var second = CreateMethodDeclWithParam("process", "Swift.Int32", "second");
        root.Methods.Add(first);
        root.Methods.Add(second);
        var child = CreateClassDecl("Child");
        child.ResolvedSuperclass = root;
        var childSecond = CreateMethodDeclWithParam("process", "Swift.Int32", "second");
        childSecond.IsOverride = true;
        child.Methods.Add(childSecond);

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, child });
        Assert.False(first.IsOverriddenInModule);
        Assert.True(second.IsOverriddenInModule);
    }

    [Fact]
    public void SameModuleOverride_OfAnAncestorEmittedWithoutASlot_HidesInsteadOfOverriding()
    {
        // The ancestor's declaration has no slot (as when the marker found no override of it). An
        // `override` against it is CS0506, so the subclass declares its own member, which Swift
        // still dispatches to on a call through the ancestor's.
        var root = CreateClassDecl("Root");
        root.Methods.Add(CreateVoidMethodDecl("describe"));
        var leaf = CreateClassDecl("Leaf");
        leaf.IsFinal = true;
        leaf.ResolvedSuperclass = root;
        leaf.Methods.Add(CreateVoidMethodDecl("describe", isOverride: true));

        var output = EmitClassHierarchyMulti(new[] { root, leaf });
        Assert.Contains("public void Describe()", GetClassBody(output, "Root"));
        var leafBody = GetClassBody(output, "Leaf");
        Assert.Contains("public new void Describe()", leafBody);
        Assert.DoesNotContain("override", leafBody);
    }

    [Fact]
    public void ResolveAncestorMethodSlot_NearerDifferentMemberOfTheSameCSharpSignature_IsShadowed()
    {
        var (root, middle, leaf) = CreateOpenChain();
        var rootFoo = CreateVoidMethodDecl("foo");
        rootFoo.ParentDecl = root;
        rootFoo.WasEmitted = true;
        rootFoo.EmittedCSharpName = "Foo";
        rootFoo.EmittedCSharpSignature = "`0()";
        rootFoo.EmittedWithVirtualSlot = true;
        root.Methods.Add(rootFoo);
        var middleFoo = CreateVoidMethodDecl("Foo");
        middleFoo.ParentDecl = middle;
        middleFoo.WasEmitted = true;
        middleFoo.EmittedCSharpName = "Foo";
        middleFoo.EmittedCSharpSignature = "`0()";
        middleFoo.EmittedWithVirtualSlot = false;
        middle.Methods.Add(middleFoo);
        var leafFoo = CreateVoidMethodDecl("foo", isOverride: true);
        leafFoo.ParentDecl = leaf;

        Assert.Equal(WrapperEmitter.AncestorMethodSlot.Shadowed,
            WrapperEmitter.ResolveAncestorMethodSlot(leaf, leafFoo, "Foo", derivedCSharpSignature: "`0()"));
        // An overload of another parameter list does not stop C#'s lookup.
        middleFoo.EmittedCSharpSignature = "`0(int)";
        Assert.Equal(WrapperEmitter.AncestorMethodSlot.Overridable,
            WrapperEmitter.ResolveAncestorMethodSlot(leaf, leafFoo, "Foo", derivedCSharpSignature: "`0()"));
    }

    [Fact]
    public void OverrideOfRootMethod_PastMiddleMethodWithANullableReferenceParameter_HidesInsteadOfOverriding()
    {
        // open class Root { open func route(_: Root) }
        // open class Middle: Root { public func Route(_: Root?) }
        // final class Leaf: Middle { override func route(_: Root) }
        // `Route(Root)` and `Route(Root?)` are one signature to C#.
        var (root, middle, leaf) = CreateOpenChain();
        var rootRoute = CreateMethodDeclWithParam("route", "TestModule.Root", "_");
        rootRoute.IsOpen = true;
        root.Methods.Add(rootRoute);
        var middleRoute = CreateMethodDeclWithParam("Route", "TestModule.Root", "_");
        middleRoute.CSSignature[1].SwiftTypeSpec = new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("TestModule.Root"));
        middle.Methods.Add(middleRoute);
        var leafRoute = CreateMethodDeclWithParam("route", "TestModule.Root", "_");
        leafRoute.IsOverride = true;
        leaf.Methods.Add(leafRoute);

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, middle, leaf });
        var output = EmitClassHierarchyMulti(new[] { root, middle, leaf });

        Assert.Contains("public new void Route(", GetClassBody(output, "Middle"));
        var leafBody = GetClassBody(output, "Leaf");
        Assert.Contains("public new void Route(", leafBody);
        Assert.DoesNotContain("override", leafBody);
    }

    [Fact]
    public void OverrideOfRootMethod_PastMiddleMethodWithANestedNullableReference_HidesInsteadOfOverriding()
    {
        // open class Root { open func route(_: [Root]) }
        // open class Middle: Root { public func Route(_: [Root?]) }
        // final class Leaf: Middle { override func route(_: [Root]) }
        // The element's nullable annotation leaves one C# signature.
        var (root, middle, leaf) = CreateOpenChain();
        var arrayOfRoot = new NamedTypeSpec("Swift.Array", new NamedTypeSpec("TestModule.Root"));
        var rootRoute = CreateMethodDeclWithParam("route", "TestModule.Root", "_");
        rootRoute.CSSignature[1].SwiftTypeSpec = arrayOfRoot;
        rootRoute.IsOpen = true;
        root.Methods.Add(rootRoute);
        var middleRoute = CreateMethodDeclWithParam("Route", "TestModule.Root", "_");
        middleRoute.CSSignature[1].SwiftTypeSpec = new NamedTypeSpec("Swift.Array",
            new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("TestModule.Root")));
        middle.Methods.Add(middleRoute);
        var leafRoute = CreateMethodDeclWithParam("route", "TestModule.Root", "_");
        leafRoute.CSSignature[1].SwiftTypeSpec = arrayOfRoot;
        leafRoute.IsOverride = true;
        leaf.Methods.Add(leafRoute);

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, middle, leaf });
        var output = EmitClassHierarchyMulti(new[] { root, middle, leaf });

        Assert.Contains("public new void Route(", GetClassBody(output, "Middle"));
        var leafBody = GetClassBody(output, "Leaf");
        Assert.Contains("public new void Route(", leafBody);
        Assert.DoesNotContain("override", leafBody);
    }

    [Fact]
    public void ResolveAncestorMethodSlot_NearerAsyncMethodOfTheSameSwiftNameAndTypes_IsNotTheTarget()
    {
        // open class Root { open func workAsync(_: Int32) }            → WorkAsync(int)
        // open class Middle: Root { public func workAsync(_: Int32) async } → WorkAsync(int, CancellationToken)
        // final class Leaf: Middle { override func workAsync(_: Int32) }
        // Only an async member overrides an async one, and C# finds the root's slot past the
        // middle's overload of another parameter list.
        var (root, middle, leaf) = CreateOpenChain();
        var rootWork = CreateMethodDeclWithParam("workAsync", "Swift.Int32", "_");
        rootWork.IsOpen = true;
        rootWork.ParentDecl = root;
        root.Methods.Add(rootWork);
        var middleWork = CreateMethodDeclWithParam("workAsync", "Swift.Int32", "_");
        middleWork.IsAsync = true;
        middleWork.ParentDecl = middle;
        middle.Methods.Add(middleWork);
        var leafWork = CreateMethodDeclWithParam("workAsync", "Swift.Int32", "_");
        leafWork.IsOverride = true;
        leafWork.ParentDecl = leaf;
        leaf.Methods.Add(leafWork);

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, middle, leaf });
        Assert.True(rootWork.IsOverriddenInModule);
        Assert.False(middleWork.IsOverriddenInModule);

        rootWork.WasEmitted = true;
        rootWork.EmittedCSharpName = "WorkAsync";
        rootWork.EmittedCSharpSignature = "`0(int)";
        rootWork.EmittedWithVirtualSlot = true;
        middleWork.WasEmitted = true;
        middleWork.EmittedCSharpName = "WorkAsync";
        middleWork.EmittedCSharpSignature = "`0(int,global::System.Threading.CancellationToken)";
        middleWork.EmittedWithVirtualSlot = false;
        Assert.Equal(WrapperEmitter.AncestorMethodSlot.Overridable,
            WrapperEmitter.ResolveAncestorMethodSlot(leaf, leafWork, "WorkAsync", derivedCSharpSignature: "`0(int)"));
    }

    [Fact]
    public void ResolveAncestorMethodSlot_NearerInOutOverloadOfTheSameSwiftNameAndTypes_IsNotTheTarget()
    {
        // open class Root { open func update(_: Int32) }               → Update(int)
        // open class Middle: Root { public func update(_: inout Int32) } → Update(ref int)
        // final class Leaf: Middle { override func update(_: Int32) }
        var (root, middle, leaf) = CreateOpenChain();
        var rootUpdate = CreateMethodDeclWithParam("update", "Swift.Int32", "_");
        rootUpdate.IsOpen = true;
        rootUpdate.ParentDecl = root;
        root.Methods.Add(rootUpdate);
        var middleUpdate = CreateMethodDeclWithParam("update", "Swift.Int32", "_");
        middleUpdate.CSSignature[1].IsInOut = true;
        middleUpdate.ParentDecl = middle;
        middle.Methods.Add(middleUpdate);
        var leafUpdate = CreateMethodDeclWithParam("update", "Swift.Int32", "_");
        leafUpdate.IsOverride = true;
        leafUpdate.ParentDecl = leaf;
        leaf.Methods.Add(leafUpdate);

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, middle, leaf });
        Assert.True(rootUpdate.IsOverriddenInModule);
        Assert.False(middleUpdate.IsOverriddenInModule);

        StampEmitted(rootUpdate, "Update", "`0(int)", virtualSlot: true);
        StampEmitted(middleUpdate, "Update", "`0(ref int)", virtualSlot: false);
        Assert.Equal(WrapperEmitter.AncestorMethodSlot.Overridable,
            WrapperEmitter.ResolveAncestorMethodSlot(leaf, leafUpdate, "Update", derivedCSharpSignature: "`0(int)"));
    }

    [Fact]
    public void OverrideOfRootMethod_PastMiddleOverloadOfAnotherReturnType_HidesItAndLeavesItWithoutASlot()
    {
        // open class Root { open func measure(_: Int32) -> Int32 }
        // open class Middle: Root { public func measure(_: Int32) -> String }  (a Swift overload)
        // final class Leaf: Middle { override func measure(_: Int32) -> Int32 }
        // C# finds the middle's `Measure(int)` first, a different Swift member: the leaf hides it.
        var (root, middle, leaf) = CreateOpenChain();
        var rootMeasure = CreateMethodDeclWithParam("measure", "Swift.Int32", "_");
        rootMeasure.CSSignature[0].SwiftTypeSpec = new NamedTypeSpec("Swift.Int32");
        rootMeasure.IsOpen = true;
        rootMeasure.ParentDecl = root;
        root.Methods.Add(rootMeasure);
        var middleMeasure = CreateMethodDeclWithParam("measure", "Swift.Int32", "_");
        middleMeasure.CSSignature[0].SwiftTypeSpec = new NamedTypeSpec("Swift.String");
        middleMeasure.ParentDecl = middle;
        middle.Methods.Add(middleMeasure);
        var leafMeasure = CreateMethodDeclWithParam("measure", "Swift.Int32", "_");
        leafMeasure.CSSignature[0].SwiftTypeSpec = new NamedTypeSpec("Swift.Int32");
        leafMeasure.IsOverride = true;
        leafMeasure.ParentDecl = leaf;
        leaf.Methods.Add(leafMeasure);

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, middle, leaf });
        Assert.True(rootMeasure.IsOverriddenInModule);
        Assert.False(middleMeasure.IsOverriddenInModule);

        StampEmitted(rootMeasure, "Measure", "`0(int)", virtualSlot: true);
        StampEmitted(middleMeasure, "Measure", "`0(int)", virtualSlot: false);
        Assert.Equal(WrapperEmitter.AncestorMethodSlot.Shadowed,
            WrapperEmitter.ResolveAncestorMethodSlot(leaf, leafMeasure, "Measure", derivedCSharpSignature: "`0(int)"));
    }

    [Fact]
    public void MarkSameModuleOverrides_CovariantReturn_MarksTheOverriddenMember()
    {
        // open class Root { public func make() -> Root }
        // class Child: Root { override func make() -> Child }
        var root = CreateClassDecl("Root");
        var rootMake = CreateVoidMethodDecl("make");
        rootMake.CSSignature[0].SwiftTypeSpec = new NamedTypeSpec("TestModule.Root");
        root.Methods.Add(rootMake);
        var child = CreateClassDecl("Child");
        child.ResolvedSuperclass = root;
        var childMake = CreateVoidMethodDecl("make", isOverride: true);
        childMake.CSSignature[0].SwiftTypeSpec = new NamedTypeSpec("TestModule.Child");
        child.Methods.Add(childMake);

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, child });
        Assert.True(rootMake.IsOverriddenInModule);
    }

    [Fact]
    public void MarkSameModuleOverrides_IsolationHopIsNotAsync_MarksTheOverriddenMember()
    {
        // open class Root { @SomeGlobalActor public func run() }  (projected async by isolation)
        // class Child: Root { nonisolated override func run() }
        var root = CreateClassDecl("Root");
        var rootRun = CreateVoidMethodDecl("run");
        rootRun.IsAsync = true;
        rootRun.IsAsyncByIsolation = true;
        root.Methods.Add(rootRun);
        var child = CreateClassDecl("Child");
        child.ResolvedSuperclass = root;
        child.Methods.Add(CreateVoidMethodDecl("run", isOverride: true));

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, child });
        Assert.True(rootRun.IsOverriddenInModule);
    }

    [Fact]
    public void SubclassMethod_OfAnOptionalArrayBesideAnAncestorArrayMethod_DoesNotHide()
    {
        // open class Root { public func update(_: [String]) }    → Update(IEnumerable<string>)
        // class Leaf: Root { public func Update(_: [String]?) }  → Update(IReadOnlyList<string>?)
        // The overload key projects both alike; the declarations differ, so `new` would hide nothing.
        var root = CreateClassDecl("Root");
        root.IsOpen = true;
        var rootUpdate = CreateMethodDeclWithParam("update", "Swift.Int32", "_");
        rootUpdate.CSSignature[1].SwiftTypeSpec = new NamedTypeSpec("Swift.Array", new NamedTypeSpec("Swift.String"));
        root.Methods.Add(rootUpdate);
        var leaf = CreateClassDecl("Leaf");
        leaf.IsFinal = true;
        leaf.ResolvedSuperclass = root;
        var leafUpdate = CreateMethodDeclWithParam("Update", "Swift.Int32", "_");
        leafUpdate.CSSignature[1].SwiftTypeSpec = new NamedTypeSpec("Swift.Optional",
            new NamedTypeSpec("Swift.Array", new NamedTypeSpec("Swift.String")));
        leaf.Methods.Add(leafUpdate);

        var output = EmitClassHierarchyMulti(new[] { root, leaf }, CreateTypeDatabaseWithString());

        var leafBody = GetClassBody(output, "Leaf");
        Assert.Contains("public void Update(", leafBody);
        Assert.DoesNotContain("public new void Update(", leafBody);
    }

    [Fact]
    public void Override_WithTwoAncestorReturnTypesAndNeitherItsOwn_ClaimsNoSlot()
    {
        // open class Root { public func choose(_: Int32) -> Value }
        // open class Middle: Root { public func choose(_: Int32) -> String }  (a Swift overload)
        // final class Leaf: Middle { override func choose(_: Int32) -> SpecificValue }
        // Without subtype facts the override's target is ambiguous: no slot is claimed, and the
        // leaf's declaration hides the middle's, never overrides it.
        var (root, middle, leaf) = CreateOpenChain();
        var rootChoose = CreateMethodDeclWithParam("choose", "Swift.Int32", "_");
        rootChoose.CSSignature[0].SwiftTypeSpec = new NamedTypeSpec("TestModule.Value");
        rootChoose.ParentDecl = root;
        root.Methods.Add(rootChoose);
        var middleChoose = CreateMethodDeclWithParam("choose", "Swift.Int32", "_");
        middleChoose.CSSignature[0].SwiftTypeSpec = new NamedTypeSpec("Swift.String");
        middleChoose.ParentDecl = middle;
        middle.Methods.Add(middleChoose);
        var leafChoose = CreateMethodDeclWithParam("choose", "Swift.Int32", "_");
        leafChoose.CSSignature[0].SwiftTypeSpec = new NamedTypeSpec("TestModule.SpecificValue");
        leafChoose.IsOverride = true;
        leafChoose.ParentDecl = leaf;
        leaf.Methods.Add(leafChoose);

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, middle, leaf });
        Assert.False(rootChoose.IsOverriddenInModule);
        Assert.False(middleChoose.IsOverriddenInModule);

        StampEmitted(rootChoose, "Choose", "`0(int)", virtualSlot: false);
        StampEmitted(middleChoose, "Choose", "`0(int)", virtualSlot: false);
        Assert.Equal(WrapperEmitter.AncestorMethodSlot.Shadowed,
            WrapperEmitter.ResolveAncestorMethodSlot(leaf, leafChoose, "Choose", derivedCSharpSignature: "`0(int)"));
    }

    [Fact]
    public void Override_ThroughAnIntermediateCovariantOverride_KeepsTheRootSlot()
    {
        // open class Root { public func choose(_: Int32) -> Value }
        // open class Middle: Root { override func choose(_: Int32) -> SpecificValue }  (projected GetChoose)
        // final class Leaf: Middle { override func choose(_: Int32) -> SpecificValue }
        // All three share Swift's slot; C# finds the root's `Choose(int)` past the renamed middle member.
        var (root, middle, leaf) = CreateOpenChain();
        var rootChoose = CreateMethodDeclWithParam("choose", "Swift.Int32", "_");
        rootChoose.CSSignature[0].SwiftTypeSpec = new NamedTypeSpec("TestModule.Value");
        rootChoose.ParentDecl = root;
        root.Methods.Add(rootChoose);
        var middleChoose = CreateMethodDeclWithParam("choose", "Swift.Int32", "_");
        middleChoose.CSSignature[0].SwiftTypeSpec = new NamedTypeSpec("TestModule.SpecificValue");
        middleChoose.IsOverride = true;
        middleChoose.ParentDecl = middle;
        middle.Methods.Add(middleChoose);
        var leafChoose = CreateMethodDeclWithParam("choose", "Swift.Int32", "_");
        leafChoose.CSSignature[0].SwiftTypeSpec = new NamedTypeSpec("TestModule.SpecificValue");
        leafChoose.IsOverride = true;
        leafChoose.ParentDecl = leaf;
        leaf.Methods.Add(leafChoose);

        SwiftOverridability.MarkSameModuleOverrides(new[] { root, middle, leaf });
        Assert.True(rootChoose.IsOverriddenInModule);
        Assert.True(middleChoose.IsOverriddenInModule);

        StampEmitted(rootChoose, "Choose", "`0(int)", virtualSlot: true);
        StampEmitted(middleChoose, "GetChoose", "`0(int)", virtualSlot: true);
        Assert.Equal(WrapperEmitter.AncestorMethodSlot.Overridable,
            WrapperEmitter.ResolveAncestorMethodSlot(leaf, leafChoose, "Choose", derivedCSharpSignature: "`0(int)"));
    }

    private static void StampEmitted(MethodDecl method, string csharpName, string csharpSignature, bool virtualSlot)
    {
        method.WasEmitted = true;
        method.EmittedCSharpName = csharpName;
        method.EmittedCSharpSignature = csharpSignature;
        method.EmittedWithVirtualSlot = virtualSlot;
    }

    [Fact]
    public void CrossModuleOverride_ParentRecordWithADifferentSwiftMethodOfTheCSharpName_IsShadowed()
    {
        // The parent's pass emitted `Foo()` for its own `Foo()`; the child overrides the
        // grandparent's `foo()`, which also projects as `Foo()`. C# binds the child's member to the
        // parent's, so it must not override it.
        var typeDatabase = new TypeDatabase();
        var grandparentName = SwiftTypeName.FromModuleQualifiedName("ParentModule.Root");
        var parentName = SwiftTypeName.FromModuleQualifiedName("ParentModule.Middle");
        var grandparentRecord = new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ParentModule", "Root"),
            SwiftTypeName = grandparentName,
            MetadataAccessor = string.Empty,
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class,
            EmittedClassMethods = new List<EmittedClassMethod> { new("foo", "Foo", Array.Empty<string>()) },
        };
        var parentRecord = new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ParentModule", "Middle"),
            SwiftTypeName = parentName,
            MetadataAccessor = string.Empty,
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class,
            SuperclassTypeName = grandparentName,
            EmittedClassMethods = new List<EmittedClassMethod> { new("Foo", "Foo", Array.Empty<string>()) },
        };
        var parentModule = new ModuleTypeDatabase("ParentModule", "/fake/ParentModule.dylib");
        parentModule.RegisterType(grandparentName, grandparentRecord);
        parentModule.RegisterType(parentName, parentRecord);
        typeDatabase.AddModuleDatabase(parentModule);

        var derivedClass = CreateClassDecl("Leaf", moduleName: "ChildModule");
        derivedClass.SuperclassNames = new List<string> { "ParentModule.Middle" };
        derivedClass.CrossModuleSuperclassRecord = parentRecord;
        derivedClass.CrossModuleSuperclassCSharpName = "ParentModule.Middle";
        var derivedFoo = CreateVoidMethodDecl("foo", isOverride: true);
        derivedFoo.ParentDecl = derivedClass;

        Assert.Equal(WrapperEmitter.AncestorMethodSlot.Shadowed,
            WrapperEmitter.ResolveAncestorMethodSlot(derivedClass, derivedFoo, "Foo", typeDatabase));
    }

    [Fact]
    public void OverrideMethod_BaseOverloadSkipped_AncestorCheckReturnsFalse()
    {
        // Base class has two overloads: foo(Swift.Int) emitted, foo(Swift.String) skipped.
        // Derived class overrides foo(Swift.String). The guard must not match foo(Swift.Int)
        // and incorrectly return true — that would cause CS0115 from emitting "override".
        var baseClass = CreateClassDecl("Base");

        // foo(Swift.Int) — emitted
        var baseFooInt = CreateMethodDeclWithParam("foo", "Swift.Int", "value");
        baseFooInt.ParentDecl = baseClass;
        baseFooInt.WasEmitted = true;
        baseClass.Methods.Add(baseFooInt);

        // foo(Swift.String) — skipped by validation gates
        var baseFooString = CreateMethodDeclWithParam("foo", "Swift.String", "value");
        baseFooString.ParentDecl = baseClass;
        baseFooString.WasEmitted = false;
        baseClass.Methods.Add(baseFooString);

        var derivedClass = CreateClassDecl("Derived");
        derivedClass.ResolvedSuperclass = baseClass;

        // Derived overrides foo(Swift.String) — but base's foo(Swift.String) was not emitted
        var derivedFoo = CreateMethodDeclWithParam("foo", "Swift.String", "value");
        derivedFoo.IsOverride = true;

        // Guard should return false — the specific overload was not emitted
        Assert.False(WrapperEmitter.HasMethodInResolvedAncestors(derivedClass, derivedFoo));
    }

    [Fact]
    public void OverrideMethod_BaseOverloadEmitted_AncestorCheckReturnsTrue()
    {
        // Complementary test: when the matching overload IS emitted, the guard returns true.
        var baseClass = CreateClassDecl("Base");

        // foo(Swift.String) — emitted, with the slot the marker gives an overridden member
        var baseFooString = CreateMethodDeclWithParam("foo", "Swift.String", "value");
        baseFooString.ParentDecl = baseClass;
        baseFooString.WasEmitted = true;
        baseFooString.IsOverriddenInModule = true;
        baseClass.Methods.Add(baseFooString);

        // foo(Swift.Int) — also emitted (different overload)
        var baseFooInt = CreateMethodDeclWithParam("foo", "Swift.Int", "value");
        baseFooInt.ParentDecl = baseClass;
        baseFooInt.WasEmitted = true;
        baseClass.Methods.Add(baseFooInt);

        var derivedClass = CreateClassDecl("Derived");
        derivedClass.ResolvedSuperclass = baseClass;

        // Derived overrides foo(Swift.String) — base's foo(Swift.String) was emitted
        var derivedFoo = CreateMethodDeclWithParam("foo", "Swift.String", "value");
        derivedFoo.IsOverride = true;

        Assert.True(WrapperEmitter.HasMethodInResolvedAncestors(derivedClass, derivedFoo));
    }

    [Fact]
    public void CrossModuleOverride_ParentRecord_HasMatchingEmittedMethod_ReturnsTrue()
    {
        // The cross-module immediate-parent path (WrapperEmitter.Signature.cs:366) must
        // verify against the parent module's persisted EmittedClassMethods rather than
        // blindly trusting Swift's IsOverride bit. Happy path: parent emitted describe(),
        // child overrides it → emit C# override.
        var derivedClass = CreateClassDecl("LocalChildEntity", moduleName: "ChildModule");
        derivedClass.SuperclassNames = new List<string> { "ParentModule.DependencyBaseEntity" };
        derivedClass.CrossModuleSuperclassRecord = new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ParentModule", "DependencyBaseEntity"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("ParentModule.DependencyBaseEntity"),
            MetadataAccessor = string.Empty,
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class,
            EmittedClassMethods = new List<EmittedClassMethod>
            {
                new("describe", "Describe", Array.Empty<string>()),
                new("tag", "Tag", Array.Empty<string>()),
            },
        };
        derivedClass.CrossModuleSuperclassCSharpName = "ParentModule.DependencyBaseEntity";

        var derivedDescribe = CreateVoidMethodDecl("describe", isOverride: true);
        derivedDescribe.ParentDecl = derivedClass;

        Assert.True(WrapperEmitter.HasMethodInResolvedAncestors(derivedClass, derivedDescribe));
    }

    [Fact]
    public void CrossModuleOverride_ParentRecord_MissingMethod_ReturnsFalse()
    {
        // Defensive case: the parent's binding generation skipped describe() (e.g. validation
        // gate dropped it because of an unsupported parameter type), so EmittedClassMethods
        // does NOT contain it. Without the verifier the emitter would trust
        // Swift's IsOverride bit and write `override`, producing CS0115 in the child's C# build.
        // The verifier returns false so the caller falls back to `virtual` instead.
        var derivedClass = CreateClassDecl("LocalChildEntity", moduleName: "ChildModule");
        derivedClass.SuperclassNames = new List<string> { "ParentModule.DependencyBaseEntity" };
        derivedClass.CrossModuleSuperclassRecord = new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ParentModule", "DependencyBaseEntity"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("ParentModule.DependencyBaseEntity"),
            MetadataAccessor = string.Empty,
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class,
            // Parent's binding emitted only `tag()` — describe() was skipped.
            EmittedClassMethods = new List<EmittedClassMethod>
            {
                new("tag", "Tag", Array.Empty<string>()),
            },
        };
        derivedClass.CrossModuleSuperclassCSharpName = "ParentModule.DependencyBaseEntity";

        var derivedDescribe = CreateVoidMethodDecl("describe", isOverride: true);
        derivedDescribe.ParentDecl = derivedClass;

        Assert.False(WrapperEmitter.HasMethodInResolvedAncestors(derivedClass, derivedDescribe));
    }

    [Fact]
    public void CrossModuleOverride_ParentMethodWithoutVirtualSlot_ReturnsFalse()
    {
        // The parent's pass emitted describe() without a virtual slot (a public, non-open member it
        // saw no override of). A C# `override` against it would be CS0506, so the verifier refuses it.
        var derivedClass = CreateClassDecl("LocalChildEntity", moduleName: "ChildModule");
        derivedClass.SuperclassNames = new List<string> { "ParentModule.DependencyBaseEntity" };
        derivedClass.CrossModuleSuperclassRecord = new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ParentModule", "DependencyBaseEntity"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("ParentModule.DependencyBaseEntity"),
            MetadataAccessor = string.Empty,
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class,
            EmittedClassMethods = new List<EmittedClassMethod>
            {
                new("describe", "Describe", Array.Empty<string>(), HasVirtualSlot: false),
                new("tag", "Tag", Array.Empty<string>()),
            },
        };
        derivedClass.CrossModuleSuperclassCSharpName = "ParentModule.DependencyBaseEntity";

        var derivedDescribe = CreateVoidMethodDecl("describe", isOverride: true);
        derivedDescribe.ParentDecl = derivedClass;
        var derivedTag = CreateVoidMethodDecl("tag", isOverride: true);
        derivedTag.ParentDecl = derivedClass;

        Assert.False(WrapperEmitter.HasMethodInResolvedAncestors(derivedClass, derivedDescribe));
        Assert.True(WrapperEmitter.HasMethodInResolvedAncestors(derivedClass, derivedTag));
    }

    [Fact]
    public void CrossModuleOverride_SlotlessParentShadowsSlottedGrandparent_ReturnsFalse()
    {
        // C# binds the derived `override` to the nearest matching member, the parent's. That one has
        // no slot, so a slot on the grandparent cannot authorize the override (CS0506/CS0239).
        var typeDatabase = new TypeDatabase();
        var grandparentName = SwiftTypeName.FromModuleQualifiedName("ParentModule.DependencyBaseEntity");
        var parentName = SwiftTypeName.FromModuleQualifiedName("ParentModule.DependencyMidEntity");
        var grandparentRecord = new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ParentModule", "DependencyBaseEntity"),
            SwiftTypeName = grandparentName,
            MetadataAccessor = string.Empty,
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class,
            EmittedClassMethods = new List<EmittedClassMethod> { new("describe", "Describe", Array.Empty<string>()) },
        };
        var parentRecord = new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ParentModule", "DependencyMidEntity"),
            SwiftTypeName = parentName,
            MetadataAccessor = string.Empty,
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class,
            SuperclassTypeName = grandparentName,
            EmittedClassMethods = new List<EmittedClassMethod>
            {
                new("describe", "Describe", Array.Empty<string>(), HasVirtualSlot: false),
            },
        };
        var parentModule = new ModuleTypeDatabase("ParentModule", "/fake/ParentModule.dylib");
        parentModule.RegisterType(grandparentName, grandparentRecord);
        parentModule.RegisterType(parentName, parentRecord);
        typeDatabase.AddModuleDatabase(parentModule);

        var derivedClass = CreateClassDecl("LocalChildEntity", moduleName: "ChildModule");
        derivedClass.SuperclassNames = new List<string> { "ParentModule.DependencyMidEntity" };
        derivedClass.CrossModuleSuperclassRecord = parentRecord;
        derivedClass.CrossModuleSuperclassCSharpName = "ParentModule.DependencyMidEntity";
        var derivedDescribe = CreateVoidMethodDecl("describe", isOverride: true);
        derivedDescribe.ParentDecl = derivedClass;

        Assert.False(WrapperEmitter.HasMethodInResolvedAncestors(
            derivedClass, derivedDescribe, derivedCSharpName: null, typeDatabase: typeDatabase));
    }

    [Fact]
    public void Populator_RecordsWhetherTheEmittedMethodHasAVirtualSlot()
    {
        var animal = CreateClassDecl("Animal");
        animal.IsOpen = true;
        var open = CreateVoidMethodDecl("open");
        open.IsOpen = true;
        animal.Methods.Add(open);
        animal.Methods.Add(CreateVoidMethodDecl("closed"));

        EmitClassHierarchyMulti(new[] { animal });

        Assert.True(open.EmittedWithVirtualSlot);
        Assert.False(animal.Methods.Single(m => m.Name == "closed").EmittedWithVirtualSlot);

        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        module.Types.Add(animal);
        var typeDatabase = new TypeDatabase();
        var moduleDatabase = new ModuleTypeDatabase("TestModule", "/fake/TestModule.dylib");
        moduleDatabase.RegisterType(animal.SwiftTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Animal"),
            SwiftTypeName = animal.SwiftTypeName,
            MetadataAccessor = string.Empty,
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class,
        });
        typeDatabase.AddModuleDatabase(moduleDatabase);

        ClassHandler.PopulateEmittedClassMethods(module, typeDatabase);

        Assert.True(typeDatabase.TryGetTypeRecord(animal.SwiftTypeName, out var record));
        Assert.True(record!.EmittedClassMethods!.Single(m => m.SwiftName == "open").HasVirtualSlot);
        Assert.False(record.EmittedClassMethods!.Single(m => m.SwiftName == "closed").HasVirtualSlot);
    }

    [Fact]
    public void CrossModuleOverride_MethodOnGrandparent_WalksRecordChain()
    {
        // Swift `override` binds to whichever ancestor first declared the virtual slot. If the
        // immediate cross-module parent doesn't redeclare describe() but its grandparent does,
        // the verifier must walk up via TypeRecord.SuperclassTypeName and find the slot on the
        // grandparent's record — otherwise it would falsely reject a perfectly valid override.
        var typeDatabase = new TypeDatabase();
        var grandparentName = SwiftTypeName.FromModuleQualifiedName("ParentModule.DependencyBaseEntity");
        var parentName = SwiftTypeName.FromModuleQualifiedName("ParentModule.DependencyMidEntity");

        var grandparentRecord = new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ParentModule", "DependencyBaseEntity"),
            SwiftTypeName = grandparentName,
            MetadataAccessor = string.Empty,
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class,
            EmittedClassMethods = new List<EmittedClassMethod>
            {
                new("describe", "Describe", Array.Empty<string>()),
            },
        };
        var parentRecord = new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ParentModule", "DependencyMidEntity"),
            SwiftTypeName = parentName,
            MetadataAccessor = string.Empty,
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class,
            SuperclassTypeName = grandparentName,
            // Parent does NOT redeclare describe() — the slot lives on the grandparent.
            EmittedClassMethods = new List<EmittedClassMethod>(),
        };
        var parentModule = new ModuleTypeDatabase("ParentModule", "/fake/ParentModule.dylib");
        parentModule.RegisterType(grandparentName, grandparentRecord);
        parentModule.RegisterType(parentName, parentRecord);
        typeDatabase.AddModuleDatabase(parentModule);

        var derivedClass = CreateClassDecl("LocalChildEntity", moduleName: "ChildModule");
        derivedClass.SuperclassNames = new List<string> { "ParentModule.DependencyMidEntity" };
        derivedClass.CrossModuleSuperclassRecord = parentRecord;
        derivedClass.CrossModuleSuperclassCSharpName = "ParentModule.DependencyMidEntity";

        var derivedDescribe = CreateVoidMethodDecl("describe", isOverride: true);
        derivedDescribe.ParentDecl = derivedClass;

        Assert.True(WrapperEmitter.HasMethodInResolvedAncestors(
            derivedClass, derivedDescribe, derivedCSharpName: null, typeDatabase: typeDatabase));
    }

    [Fact]
    public void CrossModuleOverride_ParentRecord_LegacyNullList_ReturnsTrue()
    {
        // Backward compatibility: parent module XML databases generated before the
        // EmittedClassMethods field existed leave the property null. The verifier must NOT
        // fail-closed in this case — that would break already-published parent NuGets when a
        // child upgrades to a new generator. Treat null as "unverifiable", trust the Swift
        // IsOverride bit, and preserve the v0.8.x behavior. Newly generated parents (with
        // a populated list) get the strict verification path.
        var derivedClass = CreateClassDecl("LocalChildEntity", moduleName: "ChildModule");
        derivedClass.SuperclassNames = new List<string> { "ParentModule.DependencyBaseEntity" };
        derivedClass.CrossModuleSuperclassRecord = new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ParentModule", "DependencyBaseEntity"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("ParentModule.DependencyBaseEntity"),
            MetadataAccessor = string.Empty,
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class,
            EmittedClassMethods = null,
        };
        derivedClass.CrossModuleSuperclassCSharpName = "ParentModule.DependencyBaseEntity";

        var derivedDescribe = CreateVoidMethodDecl("describe", isOverride: true);
        derivedDescribe.ParentDecl = derivedClass;

        Assert.True(WrapperEmitter.HasMethodInResolvedAncestors(derivedClass, derivedDescribe));
    }

    [Fact]
    public void CrossModuleOverride_ParentRecord_CSharpNameMismatch_ReturnsFalse()
    {
        // NameProvider can rename methods in the parent binding due to property/nested-type
        // collisions or self-returning builder rules — `tag()` returning Self in a class with
        // a `tag` property becomes `WithTag()`, while in a class without that property it
        // stays `Tag()`. Swift name + parameter types alone are NOT sufficient to verify the
        // override target; the verifier must compare the persisted C# name with the derived
        // class's C# name. Here the parent emitted `WithTag()` (because of a builder-pattern
        // rename) but the derived class emits the unqualified `Tag()` — these are different
        // C# methods, and the verifier must reject the override (otherwise CS0115 in the
        // child's C# build).
        var derivedClass = CreateClassDecl("LocalChildEntity", moduleName: "ChildModule");
        derivedClass.SuperclassNames = new List<string> { "ParentModule.DependencyBaseEntity" };
        derivedClass.CrossModuleSuperclassRecord = new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ParentModule", "DependencyBaseEntity"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("ParentModule.DependencyBaseEntity"),
            MetadataAccessor = string.Empty,
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class,
            EmittedClassMethods = new List<EmittedClassMethod>
            {
                new("tag", "WithTag", Array.Empty<string>()),
            },
        };
        derivedClass.CrossModuleSuperclassCSharpName = "ParentModule.DependencyBaseEntity";

        var derivedTag = CreateVoidMethodDecl("tag", isOverride: true);
        derivedTag.ParentDecl = derivedClass;

        // derivedCSharpName "Tag" disagrees with the parent's persisted "WithTag" — reject.
        Assert.False(WrapperEmitter.HasMethodInResolvedAncestors(
            derivedClass, derivedTag, derivedCSharpName: "Tag"));
    }

    [Fact]
    public void CrossModuleOverride_ParentRecord_LegacyEmptyCSharpName_SkipsNameCheck()
    {
        // Backward compat: a parent module XML database generated before EmittedClassMethod
        // gained the CSharpName field deserializes with CSharpName = "" (the missing-attribute
        // default in TypeDatabase.ReadVersion1_0). The verifier must NOT compare against an
        // empty C# name — that would falsely reject every override on legacy records. Empty
        // means "skip the C# name check, fall back to Swift-name-and-params parity".
        var derivedClass = CreateClassDecl("LocalChildEntity", moduleName: "ChildModule");
        derivedClass.SuperclassNames = new List<string> { "ParentModule.DependencyBaseEntity" };
        derivedClass.CrossModuleSuperclassRecord = new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ParentModule", "DependencyBaseEntity"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("ParentModule.DependencyBaseEntity"),
            MetadataAccessor = string.Empty,
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class,
            // Legacy: list is populated but CSharpName missing → empty string
            EmittedClassMethods = new List<EmittedClassMethod>
            {
                new("describe", string.Empty, Array.Empty<string>()),
            },
        };
        derivedClass.CrossModuleSuperclassCSharpName = "ParentModule.DependencyBaseEntity";

        var derivedDescribe = CreateVoidMethodDecl("describe", isOverride: true);
        derivedDescribe.ParentDecl = derivedClass;

        // Even with derivedCSharpName supplied, the empty persisted CSharpName must not
        // cause a false-negative — match by Swift name + params and accept.
        Assert.True(WrapperEmitter.HasMethodInResolvedAncestors(
            derivedClass, derivedDescribe, derivedCSharpName: "Describe"));
    }

    [Fact]
    public void Populator_PreservesEmittedCSharpName_WhenDisambiguated()
    {
        // When two Swift overloads project to the same C# signature, IHandler.HandleBaseDecl
        // resolves each one's name from its own labels/types — a bare `process()` and a
        // `process(value:)` become `Process` and `ProcessValue`. The conductor stamps the
        // resolved name on MethodDecl.EmittedCSharpName. The populator must read THAT value,
        // not recompute via NameProvider (which sees only one method at a time and would
        // produce `Process` for both, corrupting the cross-module override contract).
        var classDecl = CreateClassDecl("Worker", moduleName: "TestModule");
        var first = CreateVoidMethodDecl("process");
        first.WasEmitted = true;
        first.EmittedCSharpName = "Process";
        first.ParentDecl = classDecl;
        var second = CreateMethodDeclWithParam("process", "Swift.Int", "value");
        second.WasEmitted = true;
        second.EmittedCSharpName = "ProcessValue"; // Disambiguated name from emission
        second.ParentDecl = classDecl;
        classDecl.Methods.Add(first);
        classDecl.Methods.Add(second);

        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        module.Types.Add(classDecl);

        var typeDatabase = new TypeDatabase();
        var moduleDatabase = new ModuleTypeDatabase("TestModule", "/fake/TestModule.dylib");
        moduleDatabase.RegisterType(classDecl.SwiftTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Worker"),
            SwiftTypeName = classDecl.SwiftTypeName,
            MetadataAccessor = string.Empty,
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class,
        });
        typeDatabase.AddModuleDatabase(moduleDatabase);

        ClassHandler.PopulateEmittedClassMethods(module, typeDatabase);

        Assert.True(typeDatabase.TryGetTypeRecord(classDecl.SwiftTypeName, out var record));
        Assert.NotNull(record!.EmittedClassMethods);
        Assert.Equal(2, record!.EmittedClassMethods!.Count);

        // First overload: no collision, stamped as "Process".
        var firstEntry = record.EmittedClassMethods!.Single(m => m.ParameterSwiftTypes.Count == 0);
        Assert.Equal("Process", firstEntry.CSharpName);

        // Second overload: disambiguated name preserved as "ProcessValue", NOT recomputed to "Process".
        var secondEntry = record.EmittedClassMethods!.Single(m => m.ParameterSwiftTypes.Count == 1);
        Assert.Equal("ProcessValue", secondEntry.CSharpName);
    }

    [Fact]
    public void Populator_FallsBackToComputed_WhenEmittedCSharpNameIsNull()
    {
        // Synthesized methods (e.g., ConcreteProtocolSpecializationEmitter outputs) bypass the
        // IHandler conductor that stamps EmittedCSharpName. They do NOT participate in
        // projected-signature collision tracking, so collisionIndex would be 0 for them anyway —
        // recomputing via NameProvider is safe and matches the actual emitted name. The
        // populator must accept the null-stamp case and produce a sensible CSharpName.
        var classDecl = CreateClassDecl("Worker", moduleName: "TestModule");
        var method = CreateVoidMethodDecl("describe");
        method.WasEmitted = true;
        method.EmittedCSharpName = null; // Synthesized path didn't stamp
        method.ParentDecl = classDecl;
        classDecl.Methods.Add(method);

        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        module.Types.Add(classDecl);

        var typeDatabase = new TypeDatabase();
        var moduleDatabase = new ModuleTypeDatabase("TestModule", "/fake/TestModule.dylib");
        moduleDatabase.RegisterType(classDecl.SwiftTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Worker"),
            SwiftTypeName = classDecl.SwiftTypeName,
            MetadataAccessor = string.Empty,
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class,
        });
        typeDatabase.AddModuleDatabase(moduleDatabase);

        ClassHandler.PopulateEmittedClassMethods(module, typeDatabase);

        Assert.True(typeDatabase.TryGetTypeRecord(classDecl.SwiftTypeName, out var record));
        Assert.NotNull(record!.EmittedClassMethods);
        var entry = Assert.Single(record!.EmittedClassMethods!);
        // Recomputed via NameProvider: void no-arg "describe" → "Describe".
        Assert.Equal("Describe", entry.CSharpName);
    }

    #endregion

    #region Protocol Conformance Inheritance (Session I5)

    [Fact]
    public void DerivedInheritsConformanceDictionaryEntriesFromBase()
    {
        // Base has Equatable conformance with a symbol. Derived has no own conformances.
        // The derived class's conformance dictionary should include the base's Equatable entry.
        var baseClass = CreateClassDecl("Base");
        baseClass.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Base"),
            SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
            "$s10TestModule4BaseVSQAAMc"));

        var derived = CreateClassDecl("Derived");
        derived.Conformances = new List<TypeConformance>();

        var output = EmitClassHierarchy(baseClass, derived);
        var derivedBody = GetClassBody(output, "Derived");

        // Derived should have Equatable in its conformance dictionary (inherited from Base)
        Assert.Contains("$s10TestModule4BaseVSQAAMc", derivedBody);
    }

    [Fact]
    public void OwnConformanceWithEmptySymbol_ResolvesFromBaseSymbol()
    {
        // Derived has Equatable conformance with empty symbol (TBD lookup failed).
        // Base has the same conformance with a valid symbol.
        // Derived's dictionary entry should use the base's symbol.
        var baseClass = CreateClassDecl("Base");
        baseClass.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Base"),
            SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
            "$s10TestModule4BaseVSQAAMc"));

        var derived = CreateClassDecl("Derived");
        derived.Conformances = new List<TypeConformance>
        {
            new TypeConformance(
                SwiftTypeName.FromModuleQualifiedName("TestModule.Derived"),
                SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
                "") // Empty symbol — should be resolved from base
        };

        var output = EmitClassHierarchy(baseClass, derived);
        var derivedBody = GetClassBody(output, "Derived");

        // Should contain the base's symbol, not empty
        Assert.Contains("$s10TestModule4BaseVSQAAMc", derivedBody);
        Assert.DoesNotContain("\"\"", derivedBody);
    }

    [Fact]
    public void OwnAndInheritedConformancesMergedCorrectly()
    {
        // Base: Equatable. Derived: Hashable. Both should appear in derived's dictionary.
        var baseClass = CreateClassDecl("Base");
        baseClass.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Base"),
            SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
            "$s10TestModule4BaseVSQAAMc"));

        var derived = CreateClassDecl("Derived");
        derived.Conformances = new List<TypeConformance>
        {
            new TypeConformance(
                SwiftTypeName.FromModuleQualifiedName("TestModule.Derived"),
                SwiftTypeName.FromModuleQualifiedName("Swift.Hashable"),
                "$s10TestModule7DerivedVSHAAMc")
        };

        var output = EmitClassHierarchy(baseClass, derived);
        var derivedBody = GetClassBody(output, "Derived");

        Assert.Contains("$s10TestModule7DerivedVSHAAMc", derivedBody); // Own Hashable
        Assert.Contains("$s10TestModule4BaseVSQAAMc", derivedBody);    // Inherited Equatable
    }

    [Fact]
    public void EmptySymbolWithNoAncestorResolution_OmittedFromDictionary()
    {
        // Derived has conformance with empty symbol, and base has no matching conformance.
        // The empty symbol should be filtered out (Step 1 safety net).
        var baseClass = CreateClassDecl("Base");

        var derived = CreateClassDecl("Derived");
        derived.Conformances = new List<TypeConformance>
        {
            new TypeConformance(
                SwiftTypeName.FromModuleQualifiedName("TestModule.Derived"),
                SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
                "") // Empty, no ancestor to resolve from
        };

        var output = EmitClassHierarchy(baseClass, derived);
        var derivedBody = GetClassBody(output, "Derived");

        // Should NOT contain an empty string entry
        Assert.DoesNotContain("IEquatable", derivedBody);
    }

    [Fact]
    public void OwnNonEmptySymbol_TakesPriorityOverBase()
    {
        // Both base and derived have Equatable with valid symbols. Derived's own symbol wins.
        var baseClass = CreateClassDecl("Base");
        baseClass.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Base"),
            SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
            "$sBase_EQ_Symbol"));

        var derived = CreateClassDecl("Derived");
        derived.Conformances = new List<TypeConformance>
        {
            new TypeConformance(
                SwiftTypeName.FromModuleQualifiedName("TestModule.Derived"),
                SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
                "$sDerived_EQ_Symbol")
        };

        var output = EmitClassHierarchy(baseClass, derived);
        var derivedBody = GetClassBody(output, "Derived");

        Assert.Contains("$sDerived_EQ_Symbol", derivedBody);
        // Base's symbol should NOT appear (dedup by protocol name)
        Assert.DoesNotContain("$sBase_EQ_Symbol", derivedBody);
    }

    [Fact]
    public void SkippedBase_NoAncestorConformancesInDictionary()
    {
        // Base class has unsupported generic constraints → effectively not derived.
        // Derived's dictionary should NOT include base's conformances.
        var baseClass = CreateClassDecl("GenericBase");
        baseClass.GenericParameters = new List<GenericArgumentDecl>
        {
            new GenericArgumentDecl(
                TypeName: "T",
                SugaredTypeName: "T",
                GenericConformances: new List<GenericParameterConformance>
                {
                    new GenericParameterConformance(
                        Path: new[] { "T" },
                        ConformanceTarget: SwiftTypeName.FromModuleQualifiedName("SwiftUI.View"),
                        Kind: ConformanceKind.Protocol)
                },
                AssosiatedTypeConformances: new List<GenericParameterConformance>())
        };
        baseClass.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName("TestModule.GenericBase"),
            SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
            "$sGenericBase_EQ"));

        var derived = CreateClassDecl("Derived");
        derived.ResolvedSuperclass = baseClass;
        derived.Conformances = new List<TypeConformance>();

        // Emit just the derived class (base is skipped)
        var output = EmitSingleClass(derived);
        var derivedBody = GetClassBody(output, "Derived");

        // Base is non-emittable, so _isDerived is false — no ancestor conformances
        Assert.DoesNotContain("$sGenericBase_EQ", derivedBody);
    }

    #endregion

    #region Helper Methods

    /// <summary>
    /// Invokes the protected TopologicallySortTypes method via a test-accessible wrapper.
    /// </summary>
    private static List<BaseDecl> InvokeTopologicalSort(List<BaseDecl> decls)
    {
        // TopologicallySortTypes is protected static on BaseHandler.
        // Use reflection to test it directly.
        var method = typeof(BaseHandler).GetMethod(
            "TopologicallySortTypes",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        Assert.NotNull(method);
        return (List<BaseDecl>)method!.Invoke(null, new object[] { decls })!;
    }

    /// <summary>
    /// Emits a two-class hierarchy and returns the C# output.
    /// </summary>
    private static string EmitClassHierarchy(ClassDecl baseClass, ClassDecl derived, TypeDatabase typeDatabase = null)
    {
        derived.ResolvedSuperclass = baseClass;
        return EmitClassHierarchyMulti(new[] { baseClass, derived }, typeDatabase);
    }

    /// <summary>
    /// Emits multiple classes (with hierarchy links already set) and returns the C# output.
    /// </summary>
    private static string EmitClassHierarchyMulti(ClassDecl[] classes, TypeDatabase typeDatabase = null)
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");

        foreach (var cls in classes)
        {
            cls.ModuleDecl = moduleDecl;
            // Set ParentDecl and ModuleDecl on all child methods and properties
            foreach (var method in cls.Methods)
            {
                method.ParentDecl = cls;
                method.ModuleDecl = moduleDecl;
            }
            foreach (var prop in cls.Properties)
            {
                prop.ParentDecl = cls;
                prop.ModuleDecl = moduleDecl;
                foreach (var accessor in prop.Accessors)
                {
                    accessor.Method.ParentDecl = cls;
                    accessor.Method.ModuleDecl = moduleDecl;
                }
            }
            testModule.RegisterType(
                cls.SwiftTypeName,
                new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", cls.Name),
                    SwiftTypeName = cls.SwiftTypeName,
                    MetadataAccessor = $"{cls.MangledName}Ma",
                    Kind = TypeRecordKind.Class,
                    Flags = TypeRecordFlags.None
                });
        }

        var db = typeDatabase ?? new TypeDatabase();
        // If a fresh database, add Swift module
        if (typeDatabase == null)
        {
            db.AddModuleDatabase(new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib"));
        }
        // Merge the test module registrations
        try { db.AddModuleDatabase(testModule); } catch { /* Already added in custom typeDatabase */ }

        var csStringWriter = new StringWriter();
        var csWriter = new CSharpWriter(csStringWriter);
        var swiftWriter = new SwiftWriter(new StringWriter());

        var handler = new ClassHandler(NullLogger<ClassHandler>.Instance);
        var conductor = new Conductor(NullLoggerFactory.Instance);

        foreach (var cls in classes)
        {
            var env = handler.Marshal(cls, db);
            handler.Emit(csWriter, swiftWriter, env, conductor, TypeHandlerContext.Empty);
        }

        return csStringWriter.ToString();
    }

    /// <summary>
    /// Emits a single class and returns the C# output.
    /// </summary>
    private static string EmitSingleClass(ClassDecl classDecl)
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");

        classDecl.ModuleDecl = moduleDecl;
        // Set ParentDecl and ModuleDecl on all child methods and properties
        foreach (var method in classDecl.Methods)
        {
            method.ParentDecl = classDecl;
            method.ModuleDecl = moduleDecl;
        }
        foreach (var prop in classDecl.Properties)
        {
            prop.ParentDecl = classDecl;
            prop.ModuleDecl = moduleDecl;
            foreach (var accessor in prop.Accessors)
            {
                accessor.Method.ParentDecl = classDecl;
                accessor.Method.ModuleDecl = moduleDecl;
            }
        }
        testModule.RegisterType(
            classDecl.SwiftTypeName,
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", classDecl.Name),
                SwiftTypeName = classDecl.SwiftTypeName,
                MetadataAccessor = $"{classDecl.MangledName}Ma",
                Kind = TypeRecordKind.Class,
                Flags = TypeRecordFlags.None
            });

        var db = new TypeDatabase();
        db.AddModuleDatabase(new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib"));
        db.AddModuleDatabase(testModule);

        var csStringWriter = new StringWriter();
        var csWriter = new CSharpWriter(csStringWriter);
        var swiftWriter = new SwiftWriter(new StringWriter());

        var handler = new ClassHandler(NullLogger<ClassHandler>.Instance);
        var conductor = new Conductor(NullLoggerFactory.Instance);

        var env = handler.Marshal(classDecl, db);
        handler.Emit(csWriter, swiftWriter, env, conductor, TypeHandlerContext.Empty);

        return csStringWriter.ToString();
    }

    private static string GetClassDeclarationLine(string output, string className)
    {
        var lines = output.Split('\n');
        foreach (var line in lines)
        {
            if (line.Contains($"class {className}") && line.Contains(":"))
                return line;
        }
        return string.Empty;
    }

    /// <summary>
    /// Gets the full section for a class from its XML doc comments through the closing brace.
    /// </summary>
    private static string GetFullClassSection(string output, string className)
    {
        var lines = output.Split('\n');
        int start = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Contains($"class {className}") && lines[i].Contains(":"))
            {
                // Walk back to find the start of XML doc comments
                start = i;
                while (start > 0 && lines[start - 1].TrimStart().StartsWith("///"))
                    start--;
                break;
            }
        }
        if (start < 0) return string.Empty;

        // Find the matching closing brace
        int braceCount = 0;
        int end = start;
        for (int i = start; i < lines.Length; i++)
        {
            braceCount += lines[i].Count(c => c == '{');
            braceCount -= lines[i].Count(c => c == '}');
            if (braceCount <= 0 && i > start)
            {
                end = i;
                break;
            }
        }

        return string.Join('\n', lines[start..(end + 1)]);
    }

    /// <summary>
    /// Gets the body content (inside the braces) of a class by name.
    /// </summary>
    private static string GetClassBody(string output, string className)
    {
        var lines = output.Split('\n');
        int classLineIdx = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Contains($"class {className}") && lines[i].Contains(":"))
            {
                classLineIdx = i;
                break;
            }
        }
        if (classLineIdx < 0) return string.Empty;

        // Find opening brace
        int start = classLineIdx;
        while (start < lines.Length && !lines[start].Contains("{"))
            start++;
        start++; // Skip the opening brace line

        // Find matching closing brace
        int braceCount = 1;
        int end = start;
        for (int i = start; i < lines.Length; i++)
        {
            braceCount += lines[i].Count(c => c == '{');
            braceCount -= lines[i].Count(c => c == '}');
            if (braceCount <= 0)
            {
                end = i;
                break;
            }
        }

        return string.Join('\n', lines[start..end]);
    }

    private static ClassDecl CreateClassDecl(string name, string moduleName = "TestModule")
    {
        return new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{name}"),
            MangledName = $"$s{moduleName.Length}{moduleName}{name.Length}{name}CN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    private static StructDecl CreateStructDecl(string name, string moduleName = "TestModule")
    {
        return new StructDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{name}"),
            MangledName = $"$s{moduleName.Length}{moduleName}{name.Length}{name}VN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsFrozen = true,
            MetadataAccessor = ""
        };
    }

    private static EnumDecl CreateEnumDecl(string name, string moduleName = "TestModule")
    {
        return new EnumDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{name}"),
            MangledName = $"$s{moduleName.Length}{moduleName}{name.Length}{name}ON",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            Cases = new List<EnumCaseDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsFrozen = false,
            MetadataAccessor = ""
        };
    }

    /// <summary>
    /// Creates a void-returning, no-parameter method on a class and emits it via MethodHandler.
    /// Returns the C# and Swift output.
    /// </summary>
    private static (string csOutput, string swiftOutput) EmitMethodOnClass(
        string name,
        bool classIsFinal = false,
        bool methodIsOverride = false,
        bool methodIsFinal = false,
        bool isStatic = false,
        bool isAccessor = false,
        bool hasResolvedBase = false,
        bool classIsOpen = false,
        bool methodIsOpen = false,
        bool methodIsOverriddenInModule = false,
        bool methodIsFromExtension = false)
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var classDecl = CreateClassDecl("TestClass");
        classDecl.IsFinal = classIsFinal;
        classDecl.IsOpen = classIsOpen;
        classDecl.ParentDecl = moduleDecl;
        classDecl.ModuleDecl = moduleDecl;

        if (hasResolvedBase)
        {
            var baseClass = CreateClassDecl("BaseClass");
            baseClass.ParentDecl = moduleDecl;
            baseClass.ModuleDecl = moduleDecl;
            // Add the matching emitted method to the base class so override resolution finds it
            var baseMethod = CreateVoidMethodDecl(name);
            baseMethod.IsOverriddenInModule = true;
            baseMethod.ParentDecl = baseClass;
            baseMethod.ModuleDecl = moduleDecl;
            baseMethod.WasEmitted = true;
            baseClass.Methods.Add(baseMethod);
            classDecl.ResolvedSuperclass = baseClass;
        }

        var method = CreateVoidMethodDecl(name,
            isOverride: methodIsOverride, isFinal: methodIsFinal,
            isStatic: isStatic, isAccessor: isAccessor);
        method.IsOpen = methodIsOpen;
        method.IsOverriddenInModule = methodIsOverriddenInModule;
        method.IsExtensionMethod = methodIsFromExtension;
        method.ParentDecl = classDecl;
        method.ModuleDecl = moduleDecl;
        classDecl.Methods.Add(method);

        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        typeDatabase.AddModuleDatabase(swiftModule);
        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            classDecl.SwiftTypeName,
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", classDecl.Name),
                SwiftTypeName = classDecl.SwiftTypeName,
                MetadataAccessor = $"{classDecl.MangledName}Ma",
                Kind = TypeRecordKind.Class,
                Flags = TypeRecordFlags.None
            });
        typeDatabase.AddModuleDatabase(testModule);

        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftWriter = new SwiftWriter(swiftOutput);

        var handler = new MethodHandler(NullLogger<MethodHandler>.Instance);
        var env = new MethodEnvironment(method, typeDatabase);
        var conductor = new Conductor(NullLoggerFactory.Instance);
        handler.Emit(csWriter, swiftWriter, env, conductor, TypeHandlerContext.Empty);

        return (csOutput.ToString(), swiftOutput.ToString());
    }

    /// <summary>
    /// Emits a property on a class via PropertyHandler and returns the C# output.
    /// </summary>
    private static string EmitPropertyOnClass(PropertyDecl propertyDecl, ClassDecl classDecl)
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        classDecl.ParentDecl = moduleDecl;
        classDecl.ModuleDecl = moduleDecl;
        propertyDecl.ModuleDecl = moduleDecl;
        foreach (var accessor in propertyDecl.Accessors)
        {
            accessor.Method.ParentDecl = classDecl;
            accessor.Method.ModuleDecl = moduleDecl;
        }

        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.String"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "String"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                MetadataAccessor = "$sSSMa",
                Kind = TypeRecordKind.Struct,
                Flags = TypeRecordFlags.Frozen
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            classDecl.SwiftTypeName,
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", classDecl.Name),
                SwiftTypeName = classDecl.SwiftTypeName,
                MetadataAccessor = $"{classDecl.MangledName}Ma",
                Kind = TypeRecordKind.Class,
                Flags = TypeRecordFlags.None
            });
        typeDatabase.AddModuleDatabase(testModule);

        var csOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftWriter = new SwiftWriter(new StringWriter());

        var handler = new PropertyHandler(NullLogger<PropertyHandler>.Instance);
        var env = handler.Marshal(propertyDecl, typeDatabase);
        var conductor = new Conductor(NullLoggerFactory.Instance);
        handler.Emit(csWriter, swiftWriter, env, conductor, TypeHandlerContext.Empty);

        return csOutput.ToString();
    }

    /// <summary>
    /// Creates a void-returning, no-parameter MethodDecl for testing.
    /// </summary>
    private static MethodDecl CreateVoidMethodDecl(
        string name,
        bool isOverride = false,
        bool isFinal = false,
        bool isStatic = false,
        bool isAccessor = false)
    {
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule{name.Length}{name}yyF",
            MethodType = isStatic ? MethodType.Static : MethodType.Instance,
            IsConstructor = false,
            IsAccessor = isAccessor,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = "",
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
            IsSynthesizedAccessor = false,
            IsOverride = isOverride,
            IsFinal = isFinal,
        };
    }

    /// <summary>
    /// Creates a void-returning MethodDecl with one parameter of the given Swift type.
    /// Used for testing overload-aware override resolution.
    /// </summary>
    private static MethodDecl CreateMethodDeclWithParam(string name, string swiftParamType, string paramName)
    {
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule{name.Length}{name}yyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            IsAccessor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec(swiftParamType),
                    Name = paramName,
                    PrivateName = paramName,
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
            IsSynthesizedAccessor = false,
        };
    }

    /// <summary>
    /// Creates a simple string-returning, no-parameter property for testing dispatch modifiers.
    /// </summary>
    private static PropertyDecl CreateSimplePropertyDecl(
        string name,
        bool isOverride = false,
        bool isFinal = false,
        bool isStatic = false)
    {
        return new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
            IsStatic = isStatic,
            HasStorage = false,
            IsOverride = isOverride,
            IsFinal = isFinal,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl
                {
                    Method = new MethodDecl
                    {
                        Name = $"{name}_Get",
                        MangledName = $"$s10TestModule{name.Length}{name}Ssvg",
                        MethodType = isStatic ? MethodType.Static : MethodType.Instance,
                        IsConstructor = false,
                        IsAccessor = true,
                        CSSignature = new List<ArgumentDecl>
                        {
                            new ArgumentDecl
                            {
                                SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
                                Name = "",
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
                        IsSynthesizedAccessor = true
                    }
                }
            },
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    private static TypeDatabase CreateTypeDatabaseWithProtocol(
        string protocolModuleQualifiedName, string csNamespace, string csName,
        string metadataAccessor, TypeRecordKind kind, TypeRecordFlags flags,
        int emittedMemberCount = 0)
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        typeDatabase.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName(protocolModuleQualifiedName),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(csNamespace, csName),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(protocolModuleQualifiedName),
                MetadataAccessor = metadataAccessor,
                Kind = kind,
                Flags = flags,
                EmittedMemberCount = emittedMemberCount
            });
        typeDatabase.AddModuleDatabase(testModule);
        return typeDatabase;
    }

    #endregion
}
