// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BindingsGeneration.Demangling;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Parser-layer regression coverage for the enum-case associated-value classification
/// in <c>CreateEnumCaseDecl</c>. swift-api-digester encodes an enum case's payload as the
/// second child of the inner function node:
/// <code>Var(EnumElement) → TypeFunc → [TypeFunc → [returnType, assocValuesNode], metatype]</code>
/// When that <c>assocValuesNode</c> is neither a <c>Tuple</c> nor a plain <c>TypeNominal</c> —
/// most commonly a <c>TypeFunc</c> (a function/closure payload such as
/// <c>case custom((String, Int) -&gt; String)</c>) — the parser must still record an associated
/// value. The earlier code matched only Tuple/TypeNominal, so a closure-payload case recorded
/// ZERO associated values, the enum was misclassified as a simple (Int32-backed) enum, the
/// parameter was marshalled as a 4-byte tag, and the Swift wrapper read the real multi-word
/// closure-carrying enum out of that undersized buffer — a real-world networking library's
/// SIGSEGV in a struct initializer taking a non-frozen enum whose cases carry bare closures.
/// These tests drive the ABI-node path via
/// <see cref="SwiftABIParser.ParseModule"/> (the routing decision lives there, not in
/// <c>CreateTypeSpec</c>, which the existing direct-call tests already cover).
/// </summary>
public class EnumCasePayloadParserTests
{
    [Fact]
    public void ParseModule_EnumCaseWithClosurePayload_RecordsAssociatedValue()
    {
        // case custom((Swift.String, Swift.Int) -> Swift.String)
        var enumNode = BuildPayloadEnum(
            BuildCaseWithPayload("custom", payloadKind: "TypeFunc",
                payloadPrintedName: "(Swift.String, Swift.Int) -> Swift.String"));

        using var fixture = CreateParserWithNodes(enumNode);
        var result = fixture.Parser.ParseModule();

        var enumDecl = Assert.IsType<EnumDecl>(result.ModuleDecl.Types.Single());
        var customCase = Assert.Single(enumDecl.Cases);

        // The load-bearing property: a non-tuple/non-nominal payload is NEVER demoted to a
        // simple Int32 enum. Without the fix this case carries zero associated values and the
        // enum reports HasAssociatedValueCases == false (the undersized-buffer crash shape).
        Assert.True(customCase.HasAssociatedValues);
        // The parsed payload must be a real ClosureTypeSpec.
        Assert.IsType<ClosureTypeSpec>(Assert.Single(customCase.AssociatedValues));
        Assert.True(enumDecl.HasAssociatedValueCases);
    }

    [Fact]
    public void ParseModule_SimpleEnumCase_HasNoAssociatedValues()
    {
        // Boundary contrast: a no-payload case (returnPart is the enum nominal directly, not a
        // nested function) must still record ZERO associated values — the fix must not
        // over-attribute payloads to plain cases.
        var caseNode = CreateNode(kind: "Var", declKind: "EnumElement", name: "plain",
            mangledName: "$s10TestModule11PayloadEnumO5plainyA2CmF");
        var outerFunc = CreateNode(kind: "TypeFunc");
        // returnPart is the enum nominal itself (no inner TypeFunc) → simple case.
        var returnNominal = CreateNode(kind: "TypeNominal", name: "PayloadEnum");
        returnNominal.PrintedName = "TestModule.PayloadEnum";
        var metatype = CreateNode(kind: "TypeNominal", name: "PayloadEnum.Type");
        metatype.PrintedName = "TestModule.PayloadEnum.Type";
        outerFunc.Children = new[] { returnNominal, metatype };
        caseNode.Children = new[] { outerFunc };

        var enumNode = BuildPayloadEnum(caseNode);

        using var fixture = CreateParserWithNodes(enumNode);
        var result = fixture.Parser.ParseModule();

        var enumDecl = Assert.IsType<EnumDecl>(result.ModuleDecl.Types.Single());
        var plainCase = Assert.Single(enumDecl.Cases);
        Assert.False(plainCase.HasAssociatedValues);
        Assert.Empty(plainCase.AssociatedValues);
    }

    [Fact]
    public void ParseModule_EnumCaseWithBridgedNSErrorPayload_ThreadsUsrOntoAssociatedValue()
    {
        // case failed(StoreKit.SKError) — the payload is a clang-imported NS_ERROR_ENUM that Swift
        // surfaces as a bridged NSError struct. Its ABI USR (c:@E@SKErrorCode) is the ONLY signal
        // that lets type resolution recognize the payload as unreconstructable and skip the case
        // rather than marshal it from a raw tag. The textual printedName parse loses the USR, so the
        // parser must thread it from the associated-value ABI node onto the parsed NamedTypeSpec.
        var enumNode = BuildPayloadEnum(
            BuildCaseWithPayload("failed", payloadKind: "TypeNominal",
                payloadPrintedName: "StoreKit.SKError", payloadUsr: "c:@E@SKErrorCode"));

        using var fixture = CreateParserWithNodes(enumNode);
        var result = fixture.Parser.ParseModule();

        var enumDecl = Assert.IsType<EnumDecl>(result.ModuleDecl.Types.Single());
        var payload = Assert.Single(Assert.Single(enumDecl.Cases).AssociatedValues);
        var named = Assert.IsType<NamedTypeSpec>(payload);
        Assert.Equal("c:@E@SKErrorCode", named.Usr);
    }

    [Fact]
    public void ParseModule_EnumCaseWithTuplePayload_ThreadsUsrOntoTupleElementsPositionally()
    {
        // case pair(StoreKit.SKError, Swift.Int) — a tuple payload. The USR marking the first
        // element as a bridged-NSError import lives on that element's ABI child node; the textual
        // tuple parse can't carry it, so threading must reach each tuple element positionally — and
        // ONLY the element whose node carries a USR, never bleeding onto its siblings.
        var caseNode = CreateNode(kind: "Var", declKind: "EnumElement", name: "pair",
            mangledName: "$s10TestModule11PayloadEnumO4pairyACcADmF");

        var errorChild = CreateNode(kind: "TypeNominal", name: "SKError");
        errorChild.PrintedName = "StoreKit.SKError";
        errorChild.usr = "c:@E@SKErrorCode";
        var intChild = CreateNode(kind: "TypeNominal", name: "Int");
        intChild.PrintedName = "Swift.Int";

        var tupleNode = CreateNode(kind: "Tuple");
        tupleNode.PrintedName = "(StoreKit.SKError, Swift.Int)";
        tupleNode.Children = new[] { errorChild, intChild };

        var enumReturn = CreateNode(kind: "TypeNominal", name: "PayloadEnum");
        enumReturn.PrintedName = "TestModule.PayloadEnum";
        var returnPart = CreateNode(kind: "TypeFunc");
        returnPart.PrintedName = "((StoreKit.SKError, Swift.Int)) -> TestModule.PayloadEnum";
        returnPart.Children = new[] { enumReturn, tupleNode };
        var metatype = CreateNode(kind: "TypeNominal", name: "PayloadEnum.Type");
        metatype.PrintedName = "TestModule.PayloadEnum.Type";
        var outerFunc = CreateNode(kind: "TypeFunc");
        outerFunc.Children = new[] { returnPart, metatype };
        caseNode.Children = new[] { outerFunc };

        var enumNode = BuildPayloadEnum(caseNode);
        using var fixture = CreateParserWithNodes(enumNode);
        var result = fixture.Parser.ParseModule();

        var enumDecl = Assert.IsType<EnumDecl>(result.ModuleDecl.Types.Single());
        var payloadCase = Assert.Single(enumDecl.Cases);
        Assert.Equal(2, payloadCase.AssociatedValues.Count);
        var first = Assert.IsType<NamedTypeSpec>(payloadCase.AssociatedValues[0]);
        Assert.Equal("c:@E@SKErrorCode", first.Usr);
        var second = Assert.IsType<NamedTypeSpec>(payloadCase.AssociatedValues[1]);
        Assert.Null(second.Usr);
    }

    [Fact]
    public void ParseModule_EnumCasePayloadSpelledThroughATypealias_ParsesToTheTypeTheAliasNames()
    {
        // `case many([Outer.P])` and `case pair(x: [Outer.P], y: OuterAlias.Nested)`, where
        // `Outer.P = Payload` and `OuterAlias = Outer`. A `-dump-sdk` dump prints the aliases as
        // written: the alias as a TypeNameAlias node whose child is the type it names, the nested
        // type under its aliased qualifier with the USR of its declaration. The payload must parse
        // to the types the aliases name, as the descriptor of a module compiled from source prints
        // them, or the case projects to a placeholder and is skipped.
        var many = BuildCaseWithPayloadNode("many", ArrayOfAliasP());

        var tuple = CreateNode(kind: "Tuple");
        tuple.PrintedName = "(x: [TestModule.Outer.P], y: TestModule.OuterAlias.Nested)";
        tuple.Children = new[] { ArrayOfAliasP(), NestedViaAlias() };
        var pair = BuildCaseWithPayloadNode("pair", tuple);

        using var fixture = CreateParserWithNodes(BuildPayloadEnum(many, pair));
        var enumDecl = Assert.IsType<EnumDecl>(fixture.Parser.ParseModule().ModuleDecl.Types.Single());

        var manyPayload = Assert.IsType<NamedTypeSpec>(Assert.Single(enumDecl.Cases.Single(c => c.Name == "many").AssociatedValues));
        Assert.Equal("Swift.Array", manyPayload.Name);
        Assert.Equal("TestModule.Payload", Assert.IsType<NamedTypeSpec>(Assert.Single(manyPayload.GenericParameters)).Name);

        var pairPayload = enumDecl.Cases.Single(c => c.Name == "pair").AssociatedValues;
        Assert.Equal(2, pairPayload.Count);
        var x = Assert.IsType<NamedTypeSpec>(pairPayload[0]);
        Assert.Equal(("x", "Swift.Array"), (x.TypeLabel, x.Name));
        Assert.Equal("TestModule.Payload", Assert.IsType<NamedTypeSpec>(Assert.Single(x.GenericParameters)).Name);
        var y = Assert.IsType<NamedTypeSpec>(pairPayload[1]);
        Assert.Equal(("y", "TestModule.Outer.Nested"), (y.TypeLabel, y.Name));

        static Node ArrayOfAliasP()
        {
            var payload = CreateNode(kind: "TypeNominal", name: "Payload");
            payload.PrintedName = "TestModule.Payload";
            payload.usr = "s:10TestModule7PayloadV";
            var alias = CreateNode(kind: "TypeNameAlias", name: "P");
            alias.PrintedName = "TestModule.Outer.P";
            alias.Children = new[] { payload };
            var array = CreateNode(kind: "TypeNominal", name: "Array");
            array.PrintedName = "[TestModule.Outer.P]";
            array.usr = "s:Sa";
            array.Children = new[] { alias };
            return array;
        }

        static Node NestedViaAlias()
        {
            var nested = CreateNode(kind: "TypeNominal", name: "Nested");
            nested.PrintedName = "TestModule.OuterAlias.Nested";
            nested.usr = "s:10TestModule5OuterV6NestedV";
            return nested;
        }
    }

    [Fact]
    public void ParseModule_EnumCasePayloadOfOneLabeledTuple_PairsEachElementWithItsOwnNode()
    {
        // `case wrong(x: ([Key: Bool], Int32))` and `case wrapped(x: ([Outer.P], Int32))`. The
        // payload node holds one child, the inner tuple, while its printedName parses to the inner
        // tuple's elements under the outer label. Each element must pair with its own node inside
        // that tuple: paired with the whole tuple, `[Key: Bool]` would read the tuple's second child
        // (Int32) as its value type.
        var wrong = BuildCaseWithPayloadNode("wrong", LabeledTuple(
            "(x: ([TestModule.Key : Swift.Bool], Swift.Int32))", DictionaryOfKeyToBool()));
        var wrapped = BuildCaseWithPayloadNode("wrapped", LabeledTuple(
            "(x: ([TestModule.Outer.P], Swift.Int32))", ArrayOfAliasP()));

        using var fixture = CreateParserWithNodes(BuildPayloadEnum(wrong, wrapped));
        var enumDecl = Assert.IsType<EnumDecl>(fixture.Parser.ParseModule().ModuleDecl.Types.Single());

        var wrongCase = enumDecl.Cases.Single(c => c.Name == "wrong");
        Assert.Equal("x", wrongCase.OuterTupleLabel);
        Assert.Equal(2, wrongCase.AssociatedValues.Count);
        var dictionary = Assert.IsType<NamedTypeSpec>(wrongCase.AssociatedValues[0]);
        Assert.Equal("Swift.Dictionary", dictionary.Name);
        Assert.Equal(new[] { "TestModule.Key", "Swift.Bool" },
            dictionary.GenericParameters.Select(p => Assert.IsType<NamedTypeSpec>(p).Name));
        Assert.Equal("s:SD", dictionary.Usr);
        Assert.Equal("Swift.Int32", Assert.IsType<NamedTypeSpec>(wrongCase.AssociatedValues[1]).Name);

        var wrappedCase = enumDecl.Cases.Single(c => c.Name == "wrapped");
        var array = Assert.IsType<NamedTypeSpec>(wrappedCase.AssociatedValues[0]);
        Assert.Equal("Swift.Array", array.Name);
        Assert.Equal("TestModule.Payload", Assert.IsType<NamedTypeSpec>(Assert.Single(array.GenericParameters)).Name);

        static Node LabeledTuple(string printedName, Node first)
        {
            var inner = CreateNode(kind: "Tuple");
            inner.PrintedName = printedName.Substring("(x: ".Length, printedName.Length - "(x: ".Length - 1);
            inner.Children = new[] { first, Nominal("Int32", "Swift.Int32", "s:s5Int32V") };
            var outer = CreateNode(kind: "Tuple");
            outer.PrintedName = printedName;
            outer.Children = new[] { inner };
            return outer;
        }

        static Node DictionaryOfKeyToBool()
        {
            var dictionary = Nominal("Dictionary", "[TestModule.Key : Swift.Bool]", "s:SD");
            dictionary.Children = new[]
            {
                Nominal("Key", "TestModule.Key", "s:10TestModule3KeyV"),
                Nominal("Bool", "Swift.Bool", "s:Sb"),
            };
            return dictionary;
        }

        static Node ArrayOfAliasP()
        {
            var alias = CreateNode(kind: "TypeNameAlias", name: "P");
            alias.PrintedName = "TestModule.Outer.P";
            alias.Children = new[] { Nominal("Payload", "TestModule.Payload", "s:10TestModule7PayloadV") };
            var array = Nominal("Array", "[TestModule.Outer.P]", "s:Sa");
            array.Children = new[] { alias };
            return array;
        }

        static Node Nominal(string name, string printedName, string usr)
        {
            var node = CreateNode(kind: "TypeNominal", name: name);
            node.PrintedName = printedName;
            node.usr = usr;
            return node;
        }
    }

    #region Test Helpers

    /// <summary>
    /// Wraps one or more enum-case nodes in a public EnumDecl node.
    /// </summary>
    private static Node BuildPayloadEnum(params Node[] caseNodes)
    {
        var enumNode = CreateNode(kind: "TypeDecl", declKind: "Enum", name: "PayloadEnum",
            mangledName: "$s10TestModule11PayloadEnumON");
        enumNode.Children = caseNodes;
        return enumNode;
    }

    /// <summary>
    /// Builds an enum-case node carrying a single associated value of the given kind/printedName.
    /// Mirrors the swift-api-digester shape:
    /// Var(EnumElement) → TypeFunc → [TypeFunc → [returnType, payload], metatype].
    /// </summary>
    private static Node BuildCaseWithPayload(
        string caseName, string payloadKind, string payloadPrintedName, string? payloadUsr = null)
    {
        var payloadNode = CreateNode(kind: payloadKind);
        payloadNode.PrintedName = payloadPrintedName;
        payloadNode.usr = payloadUsr;
        return BuildCaseWithPayloadNode(caseName, payloadNode);
    }

    private static Node BuildCaseWithPayloadNode(string caseName, Node payloadNode)
    {
        var payloadPrintedName = payloadNode.PrintedName;
        var caseNode = CreateNode(kind: "Var", declKind: "EnumElement", name: caseName,
            mangledName: $"$s10TestModule11PayloadEnumO{caseName.Length}{caseName}yACcADmF");

        var enumReturn = CreateNode(kind: "TypeNominal", name: "PayloadEnum");
        enumReturn.PrintedName = "TestModule.PayloadEnum";

        // Inner function: payload application clause -> enum, i.e. [returnType, payload].
        var returnPart = CreateNode(kind: "TypeFunc");
        returnPart.PrintedName = $"({payloadPrintedName}) -> TestModule.PayloadEnum";
        returnPart.Children = new[] { enumReturn, payloadNode };

        // Outer function: (PayloadEnum.Type) -> (payload) -> PayloadEnum, i.e. [returnPart, metatype].
        var metatype = CreateNode(kind: "TypeNominal", name: "PayloadEnum.Type");
        metatype.PrintedName = "TestModule.PayloadEnum.Type";
        var outerFunc = CreateNode(kind: "TypeFunc");
        outerFunc.Children = new[] { returnPart, metatype };

        caseNode.Children = new[] { outerFunc };
        return caseNode;
    }

    private static ParserFixture CreateParserWithNodes(params Node[] nodes)
    {
        var root = new ABIRootNode
        {
            ABIRoot = new RootNode
            {
                Kind = "Root",
                Name = "Root",
                PrintedName = "Root",
                Children = nodes
            }
        };

        var filePath = Path.GetTempFileName();
        File.WriteAllText(filePath, JsonConvert.SerializeObject(root));

        var parser = new SwiftABIParser(
            filePath,
            new TypeDatabase(),
            CreateEmptyDemanglingResults(),
            NullLogger.Instance,
            SwiftInterfaceFacts.Empty);

        return new ParserFixture(parser, filePath);
    }

    private static DemanglingResults CreateEmptyDemanglingResults()
    {
        var ctor = typeof(DemanglingResults).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            [typeof(IReduction[]), typeof(HashSet<string>)],
            modifiers: null)!;

        return (DemanglingResults)ctor.Invoke([System.Array.Empty<IReduction>(), null]);
    }

    private static Node CreateNode(
        string kind,
        string declKind = "",
        string name = "",
        string moduleName = "TestModule",
        string mangledName = "$s",
        IEnumerable<Node>? children = null)
    {
        return new Node
        {
            Kind = kind,
            DeclKind = declKind,
            Name = name,
            MangledName = mangledName,
            PrintedName = name,
            ModuleName = moduleName,
            DeclAttributes = [],
            @static = false,
            IsInternal = false,
            GenericSig = null,
            sugared_genericSig = null,
            throwing = false,
            AccessorKind = null,
            EnumRawTypeName = null,
            paramValueOwnership = null,
            hasDefaultArg = null,
            Children = children ?? [],
            Conformances = [],
            Accessors = []
        };
    }

    private sealed class ParserFixture : System.IDisposable
    {
        public ParserFixture(SwiftABIParser parser, string filePath)
        {
            Parser = parser;
            _filePath = filePath;
        }

        public SwiftABIParser Parser { get; }
        private readonly string _filePath;

        public void Dispose()
        {
            if (File.Exists(_filePath))
                File.Delete(_filePath);
        }
    }

    #endregion
}
