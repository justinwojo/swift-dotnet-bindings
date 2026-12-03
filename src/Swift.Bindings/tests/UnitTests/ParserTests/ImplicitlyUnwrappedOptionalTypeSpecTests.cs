// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for SwiftABIParser.CreateTypeSpec implicitly-unwrapped-optional handling.
///
/// swift-api-digester renders an IUO member's type with a `?` and gives it Optional's USR
/// ("s:Sq"), so neither printedName nor the USR distinguishes `T!` from `T?`. The ONLY surviving
/// signal is the type node's structural name, which is literally "ImplicitlyUnwrappedOptional".
///
/// The distinction is not cosmetic. Swift's conformance checker rejects a `T?` witness for a `T!`
/// requirement — "candidate has non-matching type" — so a synthesized EveryProtocol stub for a
/// protocol declaring `var backgroundView: UIView! { get }` fails to compile if the witness renders
/// as `UIView?`. Observed against three real-world UI libraries (BackgroundViewable.backgroundView, a
/// transition preprocessor's property and a form row's base cell).
///
/// The spec keeps its Swift.Optional identity — IUO and Optional are the same type with the same
/// layout and the same C# projection — and carries the spelling as a marker flag, mirroring how
/// IsVariadic marks an otherwise ordinary Swift.Array.
/// </summary>
public class ImplicitlyUnwrappedOptionalTypeSpecTests
{
    [Fact]
    public void PlainOptional_Node_IsNotMarked()
    {
        // Guard the far more common path: a real `T?` must not start rendering as `T!`.
        var parser = CreateMinimalParser();
        var node = CreateOptionalNode("Optional", "UIKit.UIView?");

        var result = parser.CreateTypeSpec(node);

        var named = Assert.IsType<NamedTypeSpec>(result);
        Assert.Equal("Swift.Optional", named.Name);
        Assert.False(named.IsImplicitlyUnwrappedOptional);
    }

    [Theory]
    [InlineData(true, "(UIKit.UIView)!")]
    [InlineData(false, "(UIKit.UIView)?")]
    public void OnlyDeclarationRendering_UsesTheOptionalMarker(bool iuo, string declaration)
    {
        var optional = BuildOptional(iuo);
        var label = iuo ? "implicitly unwrapped optional" : "plain optional";
        Assert.Equal((label, declaration), (label, SwiftTypeNameHelper.GetSwiftTypeNameForDeclaration(optional)));
        // General rendering is used in generic arguments and deduplication keys.
        Assert.Equal((label, "(UIKit.UIView)?"), (label, SwiftTypeNameHelper.GetSwiftTypeName(optional)));
        // A metatype such as (UIKit.UIView)!.self does not compile.
        Assert.Equal((label, "(UIKit.UIView)?"), (label, SwiftTypeNameHelper.GetSwiftTypeNameForMetatype(optional)));
    }

    [Fact]
    public void ImplicitlyUnwrappedOptional_SurvivesParseToSwiftDeclarationRendering()
    {
        // End-to-end over the two hops that matter: the parser marks the spec from the ABI node,
        // and the declaration renderer turns the marker back into the `!` the protocol declared.
        // These are the only two places the spelling exists — the C# side never sees it.
        var parser = CreateMinimalParser();
        var node = CreateOptionalNode("ImplicitlyUnwrappedOptional", "UIKit.UIView?");

        var optional = Assert.IsType<NamedTypeSpec>(parser.CreateTypeSpec(node));
        Assert.Equal("Swift.Optional", optional.Name);
        Assert.True(optional.IsImplicitlyUnwrappedOptional);
        Assert.Equal("(UIKit.UIView)!", SwiftTypeNameHelper.GetSwiftTypeNameForDeclaration(optional));
    }

    [Fact]
    public void DeclarationRendering_LeavesNonOptionalsAlone()
    {
        Assert.Equal("UIKit.UIView", SwiftTypeNameHelper.GetSwiftTypeNameForDeclaration(new NamedTypeSpec("UIKit.UIView")));
    }

    private static NamedTypeSpec BuildOptional(bool iuo)
    {
        var optional = new NamedTypeSpec("Swift.Optional");
        optional.GenericParameters.Add(new NamedTypeSpec("UIKit.UIView"));
        optional.IsImplicitlyUnwrappedOptional = iuo;
        return optional;
    }

    #region Helpers

    // Mirrors swift-api-digester's emission for an optional-typed member. For an IUO the `name`
    // field reads "ImplicitlyUnwrappedOptional" while printedName still renders with `?` and the
    // USR is Optional's — verbatim shape observed in a real-world library's abi.json for
    // BackgroundViewable.backgroundView.
    private static Node CreateOptionalNode(string nodeName, string printedName)
    {
        var innerPrinted = printedName.TrimEnd('?');
        return new Node
        {
            Kind = "TypeNominal",
            DeclKind = "",
            Name = nodeName,
            MangledName = "",
            PrintedName = printedName,
            ModuleName = "",
            DeclAttributes = Array.Empty<string>(),
            @static = null,
            IsInternal = null,
            GenericSig = null,
            sugared_genericSig = null,
            throwing = null,
            AccessorKind = null,
            EnumRawTypeName = null,
            paramValueOwnership = null,
            hasDefaultArg = null,
            Children = new[]
            {
                new Node
                {
                    Kind = "TypeNominal",
                    DeclKind = "",
                    Name = innerPrinted.Contains('.') ? innerPrinted.Split('.').Last() : innerPrinted,
                    MangledName = "",
                    PrintedName = innerPrinted,
                    ModuleName = "",
                    DeclAttributes = Array.Empty<string>(),
                    @static = null,
                    IsInternal = null,
                    GenericSig = null,
                    sugared_genericSig = null,
                    throwing = null,
                    AccessorKind = null,
                    EnumRawTypeName = null,
                    paramValueOwnership = null,
                    hasDefaultArg = null,
                    Children = Enumerable.Empty<Node>(),
                    Conformances = Enumerable.Empty<Node>(),
                    Accessors = Enumerable.Empty<Node>()
                }
            },
            Conformances = Enumerable.Empty<Node>(),
            Accessors = Enumerable.Empty<Node>()
        };
    }

    private static SwiftABIParser CreateMinimalParser()
    {
        var abiJson = JsonConvert.SerializeObject(new
        {
            ABIRoot = new
            {
                Kind = "Root",
                Name = "Root",
                PrintedName = "Root",
                Children = new object[]
                {
                    new
                    {
                        Kind = "TypeDecl",
                        DeclKind = "Module",
                        Name = "TestModule",
                        MangledName = "",
                        PrintedName = "TestModule",
                        ModuleName = "TestModule",
                        DeclAttributes = new string[0],
                        @static = false,
                        IsInternal = false,
                        GenericSig = "",
                        sugared_genericSig = "",
                        throwing = false,
                        AccessorKind = "",
                        EnumRawTypeName = "",
                        paramValueOwnership = "",
                        hasDefaultArg = false,
                        Children = new object[0],
                        Conformances = new object[0],
                        Accessors = new object[0]
                    }
                }
            }
        });

        var filePath = Path.GetTempFileName();
        File.WriteAllText(filePath, abiJson);

        var parser = new SwiftABIParser(
            filePath,
            new TypeDatabase(),
            CreateEmptyDemanglingResults(),
            NullLogger.Instance,
            SwiftInterfaceFacts.Empty);

        File.Delete(filePath);

        return parser;
    }

    private static BindingsGeneration.Demangling.DemanglingResults CreateEmptyDemanglingResults()
    {
        var ctor = typeof(BindingsGeneration.Demangling.DemanglingResults).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            new[] { typeof(BindingsGeneration.Demangling.IReduction[]), typeof(HashSet<string>) },
            modifiers: null);
        if (ctor == null)
            throw new InvalidOperationException("Could not find DemanglingResults constructor");
        return (BindingsGeneration.Demangling.DemanglingResults)ctor.Invoke(
            new object[] { Array.Empty<BindingsGeneration.Demangling.IReduction>(), new HashSet<string>() });
    }

    #endregion
}
