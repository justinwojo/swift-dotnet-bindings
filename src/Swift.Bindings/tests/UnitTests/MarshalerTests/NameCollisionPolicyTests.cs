// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Pins the naming SSOT itself: the two token vocabularies, the precedence table, and each
/// scheme's resolver. These are the invariants a reader of a generated binding relies on — a
/// token tells you which SIDE of the collision moved — so they are asserted directly rather
/// than only through the emitters that consume them.
/// </summary>
public class NameCollisionPolicyTests
{
    [Fact]
    public void TokenVocabularies_AreDisjoint()
    {
        // The whole point of two vocabularies is that a token identifies the renamed side.
        // A token appearing in both would make `FooInfo` ambiguous between "the type moved"
        // and "the member moved".
        foreach (var typeToken in NameCollisionPolicy.TypeSideTokens)
            Assert.DoesNotContain(typeToken, NameCollisionPolicy.MemberSideTokens);
    }

    [Fact]
    public void Precedence_OrdersEachRenameSchemeAndIdentifiesItsTarget()
    {
        var expected = new[]
        {
            (NameCollisionScheme.NestedTypeKindSuffix, NameCollisionSide.Type),
            (NameCollisionScheme.CaseOnlyNamespaceCollision, NameCollisionSide.Type),
            (NameCollisionScheme.CaseOnlyMemberCollision, NameCollisionSide.Member),
            (NameCollisionScheme.StaticRequirementPrefix, NameCollisionSide.Member),
            (NameCollisionScheme.PropertyValueSuffix, NameCollisionSide.Member),
            (NameCollisionScheme.MethodGetPrefix, NameCollisionSide.Member),
            (NameCollisionScheme.MethodSuffix, NameCollisionSide.Member)
        };

        Assert.Equal(Enum.GetValues<NameCollisionScheme>().Length, expected.Length);
        Assert.Equal(expected, NameCollisionPolicy.Precedence.Select(scheme => (scheme, NameCollisionPolicy.SideOf(scheme))));
    }

    // ---- Type-side resolver -----------------------------------------------------------------

    [Fact]
    public void TypeSuffixFor_EnumIsKind_AggregateIsInfo()
    {
        var moduleDecl = MakeModule();
        Assert.Equal(NameCollisionPolicy.EnumTypeSuffix,
            NameCollisionPolicy.TypeSuffixFor(MakeEnum("Status", moduleDecl)));
        Assert.Equal(NameCollisionPolicy.AggregateTypeSuffix,
            NameCollisionPolicy.TypeSuffixFor(MakeStruct("Payload", moduleDecl)));
    }

    [Fact]
    public void ResolveTypeSideName_AppendsSuffixOnceAndEscalatesPastTakenNames()
    {
        Assert.Equal("StatusKind", NameCollisionPolicy.ResolveTypeSideName("Status", NameCollisionPolicy.EnumTypeSuffix, _ => false));
        Assert.Equal("TokenKind2", NameCollisionPolicy.ResolveTypeSideName("TokenKind", NameCollisionPolicy.EnumTypeSuffix, _ => false));
        Assert.Equal("Info2", NameCollisionPolicy.ResolveTypeSideName("Info", NameCollisionPolicy.AggregateTypeSuffix, _ => false));

        var taken = new HashSet<string> { "PayloadInfo", "PayloadInfo2" };
        Assert.Equal("PayloadInfo3", NameCollisionPolicy.ResolveTypeSideName("Payload", NameCollisionPolicy.AggregateTypeSuffix, taken.Contains));
    }

    // ---- Member-side resolvers --------------------------------------------------------------

    [Fact]
    public void ResolveMemberValueName_AppendsValueAndEscalatesPastTakenNames()
    {
        Assert.Equal("ColorValue", NameCollisionPolicy.ResolveMemberValueName("Color", _ => false));
        var taken = new HashSet<string> { "ColorValue" };
        Assert.Equal("ColorValue2", NameCollisionPolicy.ResolveMemberValueName("Color", taken.Contains));
    }

    [Theory]
    [InlineData(false, "ConfigureMethod")]
    [InlineData(true, "WithConfigure")]
    public void ResolveMethodCollisionName_KeepsBuilderMethodsFluent(bool isSelfReturning, string expected)
        => Assert.Equal(expected, NameCollisionPolicy.ResolveMethodCollisionName("Configure", isSelfReturning));

    [Fact]
    public void ResolveGetPrefixedName_PrefixesGet()
        => Assert.Equal("GetChecksum", NameCollisionPolicy.ResolveGetPrefixedName("Checksum"));

    [Fact]
    public void ResolveInheritedCollisionName_SuffixesSwift()
        => Assert.Equal("DisposeSwift", NameCollisionPolicy.ResolveInheritedCollisionName("Dispose"));

    [Fact]
    public void ResolveStaticRequirementName_PrefixesStaticAndEscalatesPastTakenNames()
    {
        Assert.Equal("StaticMode", NameCollisionPolicy.ResolveStaticRequirementName("Mode", _ => false));
        var taken = new HashSet<string> { "StaticMode", "StaticMode2" };
        Assert.Equal("StaticMode3", NameCollisionPolicy.ResolveStaticRequirementName("Mode", taken.Contains));
        Assert.Contains(NameCollisionPolicy.MemberStaticPrefix, NameCollisionPolicy.MemberSideTokens);
    }

    [Fact]
    public void ResolveCaseOnlyMemberName_PreservesTheWinnerAndEscalatesPastTakenNames()
    {
        Assert.Equal("Url", NameCollisionPolicy.ResolveCaseOnlyMemberName("Url", _ => false));
        var taken = new HashSet<string> { "Url", "Url2" };
        Assert.Equal("Url3", NameCollisionPolicy.ResolveCaseOnlyMemberName("Url", taken.Contains));
    }

    // ---- Delegation: NameProvider's scheme sites must produce the policy's tokens ------------

    [Fact]
    public void GetPropertyName_EnclosingTypeCollision_UsesTheMemberValueToken()
        => Assert.Equal($"Color{NameCollisionPolicy.MemberValueSuffix}",
            NameProvider.GetPropertyName("color", "Color"));

    [Fact]
    public void GetMethodName_PropertyCollision_UsesTheMemberMethodToken()
        => Assert.Equal($"Count{NameCollisionPolicy.MemberMethodSuffix}",
            NameProvider.GetMethodName("count", new HashSet<string> { "Count" }));

    private static ModuleDecl MakeModule() => new()
    {
        Name = "TestModule",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = new List<TypeDecl>(),
        Dependencies = new List<string>(),
        Protocols = new List<ProtocolDecl>(),
        ParentDecl = null,
        ModuleDecl = null,
    };

    private static StructDecl MakeStruct(string name, ModuleDecl moduleDecl) => new()
    {
        Name = name,
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
        MangledName = "$sN",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = new List<TypeDecl>(),
        Operators = new List<OperatorDecl>(),
        Subscripts = new List<SubscriptDecl>(),
        GenericParameters = new List<GenericArgumentDecl>(),
        Conformances = new List<TypeConformance>(),
        ParentDecl = moduleDecl,
        ModuleDecl = moduleDecl,
        IsFrozen = true,
        MetadataAccessor = "$sMa",
    };

    private static EnumDecl MakeEnum(string name, ModuleDecl moduleDecl) => new()
    {
        Name = name,
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
        MangledName = "$sN",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = new List<TypeDecl>(),
        Operators = new List<OperatorDecl>(),
        Subscripts = new List<SubscriptDecl>(),
        GenericParameters = new List<GenericArgumentDecl>(),
        Conformances = new List<TypeConformance>(),
        Cases = new List<EnumCaseDecl>(),
        ParentDecl = moduleDecl,
        ModuleDecl = moduleDecl,
        IsFrozen = true,
        MetadataAccessor = "$sMa",
    };
}
