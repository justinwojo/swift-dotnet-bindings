// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for <c>SwiftABIParser.ObjCImportedTypeNames</c> — the authoritative rawObjCName → Swift-import-name
/// map harvested while parsing type references. Each ABI reference to an ObjC-imported nominal carries the
/// Swift-import name in <c>printedName</c> (e.g. <c>M.Greeter</c>) and the raw ObjC identity in its Clang
/// <c>usr</c> (e.g. <c>c:objc(cs)MGreeter</c>). This map is the only place the generator can recover an
/// <c>NS_SWIFT_NAME</c> / prefix-stripped rename, because Clang's JSON AST omits the <c>SwiftNameAttr</c>
/// argument; <c>ObjCBridgeRecordRekeyer</c> consumes it to key the mixed-bridge records correctly.
/// </summary>
public class ObjCImportedTypeNamesParserTests
{
    // The minimal parser's module is "TestModule" (see CreateMinimalParser), so this module's own
    // ObjC imports carry that module prefix in printedName (e.g. TestModule.Greeter) — the harvest
    // only records renames whose leading component names THIS module.

    [Fact]
    public void Captures_PureObjCClass_MapsRawNameToSwiftImportName()
    {
        // NS_SWIFT_NAME rename: raw ObjC class MGreeter imported into Swift as TestModule.Greeter.
        var parser = CreateMinimalParser();
        var node = Nominal(name: "Greeter", printedName: "TestModule.Greeter", usr: "c:objc(cs)MGreeter");

        parser.CreateTypeSpec(node);

        Assert.True(parser.ObjCImportedTypeNames.TryGetValue("MGreeter", out var swiftName));
        Assert.Equal("Greeter", swiftName);
    }

    [Theory]
    [InlineData("MLevel", "c:@EA@MLevel", "MLevel")]
    [InlineData("Behavior", "c:@E@MBehavior", "MBehavior")]
    [InlineData("Behavior", "c:@T@MBehavior", "MBehavior")]
    public void Captures_ObjCEnumAndBuiltinTypedefUsrs(string swiftName, string usr, string rawName)
    {
        var parser = CreateMinimalParser();
        parser.CreateTypeSpec(Nominal(name: swiftName, printedName: $"TestModule.{swiftName}", usr: usr));

        Assert.Equal(swiftName, Assert.Contains(rawName, parser.ObjCImportedTypeNames));
    }

    [Fact]
    public void Captures_ObjCTypedef_FromFileScopedTypedefUsr()
    {
        // NS_TYPED_ENUM (typedef NSString *Foo) imports as an 8-byte newtype struct. Its Clang identity
        // is a file-scoped typedef USR c:<file>@T@<RawName>; the NS_SWIFT_NAME rename lands only in
        // printedName. This is the exact real-world NS_TYPED_EXTENSIBLE_ENUM shape (`FXSDKLoginAuthType` here): raw FXSDKLoginAuthType
        // imported into Swift as LoginAuthType. The harvest must decode the @T@ segment and record the
        // rename so ObjCBridgeRecordRekeyer can re-key the mixed-bridge record off the raw name.
        var parser = CreateMinimalParser();
        var node = Nominal(
            name: "LoginAuthType",
            printedName: "TestModule.LoginAuthType",
            usr: "c:FXSDKLoginAuthType.h@T@FXSDKLoginAuthType");

        parser.CreateTypeSpec(node);

        Assert.True(parser.ObjCImportedTypeNames.TryGetValue("FXSDKLoginAuthType", out var swiftName));
        Assert.Equal("LoginAuthType", swiftName);
    }

    [Fact]
    public void Captures_ObjCTypedef_AnchorsOnTrailingIdentifier_WhenEarlierMarkerPresent()
    {
        // A compound/multi-segment USR can carry the "@T@" marker more than once (e.g. a file component
        // that itself contains it). The typedef name is the TRAILING C identifier, so the decode anchors
        // on the LAST "@T@": anchoring on the first would fold the intervening segment into the key
        // ("Path.h@T@LoginAuthType"), and the rekeyer would then never find the record under the true
        // raw name and the Swift member would degrade to AnyType.
        var parser = CreateMinimalParser();
        var node = Nominal(
            name: "LoginAuthType",
            printedName: "TestModule.LoginAuthType",
            usr: "c:Weird@T@Path.h@T@LoginAuthType");

        parser.CreateTypeSpec(node);

        Assert.True(parser.ObjCImportedTypeNames.TryGetValue("LoginAuthType", out var swiftName));
        Assert.Equal("LoginAuthType", swiftName);
    }

    [Theory]
    [InlineData("Bad", "TestModule.Bad", "c:foo.h@T@Bad@Suffix")] // Typedef USRs must end in a plain identifier.
    [InlineData("OtherType", "Dep.OtherType", "c:Dep.h@T@DepType")] // Typedef from a dependency.
    [InlineData("SwiftClass", "TestModule.SwiftClass", "c:@M@M@objc(cs)MSwiftClass")] // Swift-owned @objc class.
    [InlineData("OtherThing", "Dep.OtherThing", "c:objc(cs)DepThing")] // Class imported by a dependency.
    [InlineData("Mode", "TestModule.Parent.Mode", "c:@E@Mode")] // Nested NS_SWIFT_NAME.
    [InlineData("String", "Swift.String", "s:SS")] // Native Swift nominal.
    public void Ignores_UsrOutsideOwnFlatObjCImports(string name, string printedName, string usr)
    {
        var parser = CreateMinimalParser();
        parser.CreateTypeSpec(Nominal(name: name, printedName: printedName, usr: usr));

        Assert.Empty(parser.ObjCImportedTypeNames);
    }

    [Fact]
    public void Captures_NestedGenericArgument()
    {
        // The mapping must reach ObjC types in generic-argument position, e.g. Optional<TestModule.Greeter>,
        // since a Swift member can reference the renamed type only inside a container.
        var parser = CreateMinimalParser();
        var inner = Nominal(name: "Greeter", printedName: "TestModule.Greeter", usr: "c:objc(cs)MGreeter");
        var optional = Nominal(name: "Optional", printedName: "TestModule.Greeter?", usr: "s:Sq", children: new[] { inner });

        parser.CreateTypeSpec(optional);

        Assert.True(parser.ObjCImportedTypeNames.TryGetValue("MGreeter", out var swiftName));
        Assert.Equal("Greeter", swiftName);
    }

    #region Helpers

    private static Node Nominal(string name, string printedName, string usr, IEnumerable<Node>? children = null)
    {
        var node = NodeBase(kind: "TypeNominal", name: name, printedName: printedName, children ?? Array.Empty<Node>());
        node.usr = usr;
        return node;
    }

    private static Node NodeBase(string kind, string name, string printedName, IEnumerable<Node> children)
        => new()
        {
            Kind = kind,
            DeclKind = "",
            Name = name,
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
            Children = children,
            Conformances = Enumerable.Empty<Node>(),
            Accessors = Enumerable.Empty<Node>()
        };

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
