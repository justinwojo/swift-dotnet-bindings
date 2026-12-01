// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for <see cref="InternalTypeReferenceWalker"/>. The walker is the canonical
/// "does this signature reach a name in InternalTypeNames" predicate used by
/// <see cref="MemberValidationPipeline"/> to suppress emission for members whose
/// Swift wrapper would have to expose <c>@usableFromInline internal</c> types.
///
/// Critical case to cover: a public type in a different module whose short name
/// collides with an internal name in the current module must NOT be matched. This is
/// the trap the prior 4-library-regression attempt fell into.
/// </summary>
public class InternalTypeReferenceWalkerTests
{
    private const string Module = "TargetModule";

    private static IReadOnlySet<string> Internals(params string[] names) =>
        new HashSet<string>(names);

    private static MethodDecl Method(TypeSpec returnType, params TypeSpec[] paramTypes)
    {
        var sig = new List<ArgumentDecl>
        {
            new ArgumentDecl
            {
                SwiftTypeSpec = returnType,
                Name = string.Empty,
                PrivateName = string.Empty,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = null,
            },
        };
        for (int i = 0; i < paramTypes.Length; i++)
        {
            sig.Add(new ArgumentDecl
            {
                SwiftTypeSpec = paramTypes[i],
                Name = $"p{i}",
                PrivateName = $"p{i}",
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = null,
            });
        }
        return new MethodDecl
        {
            Name = "fn",
            MangledName = "$sFakeMangled",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = sig,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
        };
    }

    private static NamedTypeSpec NamedWithInner(string outerQualified, string inner) =>
        new NamedTypeSpec(outerQualified) { InnerType = new NamedTypeSpec(inner) };

    [Fact]
    public void EmptyInternalSet_ReturnsFalse()
    {
        var method = Method(new NamedTypeSpec($"{Module}.Internal"));
        Assert.False(InternalTypeReferenceWalker.SignatureReachesInternalType(
            method, new HashSet<string>(), Module));
    }


    [Theory]
    [InlineData("Internal", new[] { "Internal" })]
    [InlineData(Module + ".Internal", new[] { Module + ".Internal", "Internal" })]
    public void NominalReference_MatchesItsInternalKey(string name, string[] keys)
    {
        var method = Method(new NamedTypeSpec(name));
        Assert.True(InternalTypeReferenceWalker.SignatureReachesInternalType(method, Internals(keys), Module));
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GenericArgument_ReachesInternalAtEitherDepth(bool nested)
    {
        var internalType = new NamedTypeSpec($"{Module}.Internal");
        var resultType = nested
            ? new NamedTypeSpec("Swift.Dictionary",
                new NamedTypeSpec("Swift.String"), new NamedTypeSpec("Swift.Optional", internalType))
            : new NamedTypeSpec("Swift.Array", internalType);

        Assert.True(InternalTypeReferenceWalker.SignatureReachesInternalType(
            Method(resultType), Internals($"{Module}.Internal"), Module));
    }

    [Fact]
    public void OptionalWrapper_ReachesInternal()
    {
        // Swift.Optional<Internal>
        var method = Method(TupleTypeSpec.Empty,
            new NamedTypeSpec("Swift.Optional",
                new NamedTypeSpec($"{Module}.Internal")));
        Assert.True(InternalTypeReferenceWalker.SignatureReachesInternalType(
            method, Internals($"{Module}.Internal"), Module));
    }

    [Fact]
    public void TupleElement_ReachesInternal()
    {
        var tuple = new TupleTypeSpec(new[]
        {
            (TypeSpec)new NamedTypeSpec("Swift.Int"),
            new NamedTypeSpec($"{Module}.Internal"),
        });
        var method = Method(tuple);
        Assert.True(InternalTypeReferenceWalker.SignatureReachesInternalType(
            method, Internals($"{Module}.Internal"), Module));
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Closure_ReachesInternalThroughParameterOrResult(bool inReturn)
    {
        var reference = new NamedTypeSpec($"{Module}.Internal");
        var closure = inReturn
            ? new ClosureTypeSpec(TupleTypeSpec.Empty, reference)
            : new ClosureTypeSpec(reference, TupleTypeSpec.Empty);
        var method = Method(TupleTypeSpec.Empty, closure);

        Assert.True(InternalTypeReferenceWalker.SignatureReachesInternalType(
            method, Internals($"{Module}.Internal"), Module));
    }

    [Fact]
    public void GenericConstraint_ReachesInternal()
    {
        // <T : Internal>
        var generic = new GenericArgumentDecl(
            TypeName: "T",
            SugaredTypeName: "T",
            GenericConformances: new List<GenericParameterConformance>
            {
                new GenericParameterConformance(
                    Path: new[] { "T" },
                    ConformanceTarget: SwiftTypeName.FromModuleQualifiedName($"{Module}.Internal"),
                    Kind: ConformanceKind.Protocol),
            },
            AssosiatedTypeConformances: new List<GenericParameterConformance>());
        var method = Method(TupleTypeSpec.Empty);
        method.GenericParameters.Add(generic);
        Assert.True(InternalTypeReferenceWalker.SignatureReachesInternalType(
            method, Internals($"{Module}.Internal"), Module));
    }


    [Theory]
    [InlineData(Module + ".Outer", new[] { "Internal" }, true)]
    [InlineData("OtherModule.Outer", new[] { Module + ".Internal", "Internal" }, false)]
    [InlineData("OtherModule.Outer", new[] { "OtherModule.Outer.Internal" }, true)]
    [InlineData(Module + ".Outer", new[] { Module + ".Outer.Internal" }, true)]
    [InlineData("Outer", new[] { "Internal" }, true)]
    public void NestedInnerType_CarriesTheOuterModuleWhenMatching(string outer, string[] keys, bool expected)
    {
        // A short-name match is restricted to locally rooted chains. A fully qualified
        // key can still match a foreign chain, even though its inner link is unqualified.
        var method = Method(NamedWithInner(outer, "Internal"));
        Assert.Equal(expected,
            InternalTypeReferenceWalker.SignatureReachesInternalType(method, Internals(keys), Module));
    }

    [Fact]
    public void AssociatedTypeReference_DoesNotMatch()
    {
        // Self.Element / T.Element are projection paths over generic params, not
        // nominal types — they must never be matched against InternalTypeNames.
        var method = Method(new AssociatedTypeReferenceSpec("Self", "Internal"),
            new AssociatedTypeReferenceSpec("T", "Element"));
        Assert.False(InternalTypeReferenceWalker.SignatureReachesInternalType(
            method, Internals("Internal", "Element"), Module));
    }

    [Fact]
    public void NoInternalReached_ReturnsFalse()
    {
        // Negative case: signature exposes only public types.
        var method = Method(new NamedTypeSpec("Swift.Int"),
            new NamedTypeSpec("Swift.String"),
            new NamedTypeSpec($"{Module}.PublicType"));
        Assert.False(InternalTypeReferenceWalker.SignatureReachesInternalType(
            method, Internals($"{Module}.Internal", "Internal"), Module));
    }

    [Fact]
    public void CrossModuleShortNameCollision_DoesNotMatch()
    {
        // Critical trap case: a public type qualified to a DIFFERENT module
        // (OtherModule.Internal) has the same short name as the current module's
        // internal type. The walker must NOT match it — short-name fallback only
        // applies to current-module / unqualified references.
        var method = Method(new NamedTypeSpec("OtherModule.Internal"));
        Assert.False(InternalTypeReferenceWalker.SignatureReachesInternalType(
            method, Internals($"{Module}.Internal", "Internal"), Module));
    }

    [Fact]
    public void CrossModuleShortNameCollision_NestedInGeneric_DoesNotMatch()
    {
        // Same trap, but buried as a generic arg — walker must traverse without
        // accidentally short-name matching cross-module qualified names.
        var method = Method(TupleTypeSpec.Empty,
            new NamedTypeSpec("Swift.Array", new NamedTypeSpec("OtherModule.Internal")));
        Assert.False(InternalTypeReferenceWalker.SignatureReachesInternalType(
            method, Internals($"{Module}.Internal", "Internal"), Module));
    }

    [Fact]
    public void DeeplyNestedCombination_ReachesInternal()
    {
        // ((Optional<Internal>) -> Int)? buried inside a tuple inside a closure return.
        var optional = new NamedTypeSpec("Swift.Optional", new NamedTypeSpec($"{Module}.Internal"));
        var closure = new ClosureTypeSpec(
            new TupleTypeSpec(new[] { (TypeSpec)optional }),
            new NamedTypeSpec("Swift.Int"));
        var outer = new TupleTypeSpec(new[]
        {
            (TypeSpec)new NamedTypeSpec("Swift.String"),
            closure,
        });
        var method = Method(outer);
        Assert.True(InternalTypeReferenceWalker.SignatureReachesInternalType(
            method, Internals($"{Module}.Internal"), Module));
    }

    [Fact]
    public void PropertyDecl_ReachesInternal()
    {
        var property = new PropertyDecl
        {
            Name = "value",
            SwiftTypeSpec = new NamedTypeSpec($"{Module}.Internal"),
            IsStatic = false,
            HasStorage = true,
            Accessors = new List<AccessorDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
        };
        Assert.True(InternalTypeReferenceWalker.SignatureReachesInternalType(
            property, Internals($"{Module}.Internal"), Module));
    }

    [Fact]
    public void SubscriptDecl_ReachesInternalViaIndex()
    {
        var subscript = new SubscriptDecl
        {
            Name = "subscript",
            MangledName = "$sFake_subscript",
            IsStatic = false,
            ReturnTypeSpec = new NamedTypeSpec("Swift.Int"),
            IndexParameters = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec($"{Module}.Internal"),
                    Name = "key",
                    PrivateName = "key",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null,
                },
            },
            Accessors = new List<AccessorDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
        };
        Assert.True(InternalTypeReferenceWalker.SignatureReachesInternalType(
            subscript, Internals($"{Module}.Internal"), Module));
    }

    [Fact]
    public void SubscriptDecl_NoInternalReached_ReturnsFalse()
    {
        var subscript = new SubscriptDecl
        {
            Name = "subscript",
            MangledName = "$sFake_subscript",
            IsStatic = false,
            ReturnTypeSpec = new NamedTypeSpec("Swift.Int"),
            IndexParameters = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
                    Name = "key",
                    PrivateName = "key",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null,
                },
            },
            Accessors = new List<AccessorDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
        };
        Assert.False(InternalTypeReferenceWalker.SignatureReachesInternalType(
            subscript, Internals($"{Module}.Internal"), Module));
    }
}
