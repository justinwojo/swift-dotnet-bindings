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
/// Coverage for the parser-side TBD method-descriptor gate that drives
/// <see cref="ProtocolDecl.HasMissingTbdMethodDescriptors"/>.
///
/// The gate fires when the swiftinterface declares a protocol requirement whose
/// method-descriptor symbol (mangled name + <c>Tq</c>) is absent from the
/// framework's TBD on this slice — Apple's macCatalyst <c>ConversationManagerDelegate</c>
/// is the canonical example. Setting the flag tells the EveryProtocol emitter to
/// skip the conformance so the wrapper links instead of referencing an undefined
/// descriptor symbol.
///
/// Gate scope, all asserted below:
///   • methods only — properties and subscripts also have <c>Tq</c> descriptors,
///     but no Apple SDK in the validation corpus exhibits the missing-property
///     case, so they're explicitly out of scope until one surfaces;
///   • <c>@objc</c> protocols are exempt because their selector-based dispatch
///     never emits a Swift <c>Tq</c> descriptor in the first place — flagging
///     them would suppress every working ObjC proxy;
///   • <c>@objc optional</c> methods inside non-<c>@objc</c> protocols are
///     skipped per-method for the same reason;
///   • methods with no MangledName at all are skipped (no symbol to look up).
/// </summary>
public class ProtocolTbdDescriptorParserTests
{
    private const string DelegateSymbol = "$s10TestModule5DelegateP";
    private const string ActivationSymbol = DelegateSymbol + "11didActivateyyF";

    [Fact]
    public void Protocol_AllMethodDescriptorsPresentInTbd_FlagStaysFalse()
    {
        var method = CreateMethodNode("didActivate", ActivationSymbol, protocolReq: true);
        var decl = ParseDelegate(method, new HashSet<string> { ActivationSymbol + "Tq" });

        Assert.Single(decl.Methods, m => m.Name == "didActivate" && m.IsProtocolRequirement);
        Assert.False(decl.HasMissingTbdMethodDescriptors);
    }

    [Fact]
    public void Protocol_RequiredMethodDescriptorMissingFromTbd_FlagSetTrue()
    {
        // LiveCommunicationKit.ConversationManagerDelegate.didActivate is declared on Catalyst
        // without a TBD method descriptor. Synthesizing its witness would fail linking.
        var method = CreateMethodNode("didActivate", ActivationSymbol, protocolReq: true);
        var decl = ParseDelegate(method, []);

        Assert.Single(decl.Methods, m => m.Name == "didActivate" && m.IsProtocolRequirement);
        Assert.True(decl.HasMissingTbdMethodDescriptors);
    }

    [Theory]
    [InlineData("ping", "$s10TestModule6PingerP4pingyyF", "ObjC", false, true)]
    [InlineData("didActivate", ActivationSymbol, null, true, true)]
    [InlineData("describe", DelegateSymbol + "8describeyyF", null, false, false)]
    [InlineData("broken", "", null, false, true)]
    public void Protocol_TbdDescriptorGateSkipsMethodsWithoutAWitnessObligation(
        string name, string mangledName, string? protocolAttribute, bool isOptional, bool isRequirement)
    {
        var method = CreateMethodNode(name, mangledName, isRequirement) with
        {
            DeclAttributes = isOptional ? ["Optional"] : []
        };
        var node = protocolAttribute is null
            ? CreateProtocolNode("Delegate", DelegateSymbol, [method])
            : CreateProtocolNode("Pinger", "$s10TestModule6PingerP", [method]) with
              { DeclAttributes = [protocolAttribute] };

        var decl = Assert.IsType<ProtocolDecl>(Assert.Single(ParseModule([], node).Types));

        var parsed = Assert.Single(decl.Methods, m => m.Name == name);
        Assert.Equal(isRequirement, parsed.IsProtocolRequirement);
        Assert.Equal(isOptional, parsed.IsObjCOptional);
        Assert.Equal(mangledName, parsed.MangledName);
        Assert.False(decl.HasMissingTbdMethodDescriptors);
    }

    [Fact]
    public void Protocol_PropertyDescriptorMissing_GateDoesNotFire_DocumentsCurrentScope()
    {
        var property = CreateNode(kind: "Var", declKind: "Var", name: "isEnabled",
            mangledName: DelegateSymbol + "9isEnabledSbvp") with
        {
            protocolReq = true,
            Children = [CreateTypeNominalNode("Bool")]
        };

        var decl = ParseDelegate(property, []);

        Assert.Single(decl.Properties, p => p.Name == "isEnabled" && p.IsProtocolRequirement);
        Assert.False(decl.HasMissingTbdMethodDescriptors);
    }

    private static ProtocolDecl ParseDelegate(Node member, HashSet<string> symbols) =>
        Assert.IsType<ProtocolDecl>(Assert.Single(
            ParseModule(symbols, CreateProtocolNode("Delegate", DelegateSymbol, [member])).Types));

    #region Test Helpers

    /// <summary>
    /// Creates a Function node configured as a protocol requirement with the
    /// minimum fields needed for parser dispatch (PrintedName carries the empty
    /// argument list, a Void return-type child).
    /// </summary>
    private static Node CreateMethodNode(string name, string mangledName, bool protocolReq)
    {
        var node = CreateNode(kind: "Function", declKind: "Func", name: name, mangledName: mangledName);
        node.PrintedName = $"{name}()";
        node.protocolReq = protocolReq;
        node.Children = new[] { CreateTypeNominalNode("Void") };
        return node;
    }

    private static Node CreateProtocolNode(string name, string mangledName, IEnumerable<Node> children)
    {
        var node = CreateNode(kind: "TypeDecl", declKind: "Protocol", name: name, mangledName: mangledName);
        node.Children = children;
        return node;
    }

    private static Node CreateTypeNominalNode(string name)
        => CreateNode(kind: "TypeNominal", name: name);

    private static Node CreateNode(
        string kind,
        string declKind = "",
        string name = "",
        string moduleName = "TestModule",
        string mangledName = "$s")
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
            Children = [],
            Conformances = [],
            Accessors = [],
        };
    }

    private static ModuleDecl ParseModule(HashSet<string> symbols, Node node)
    {
        var root = new ABIRootNode
        {
            ABIRoot = new RootNode { Kind = "Root", Name = "Root", PrintedName = "Root", Children = [CreateNode(kind: "Import", name: "TestModule"), node] }
        };
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, JsonConvert.SerializeObject(root));
            var parser = new SwiftABIParser(path, new TypeDatabase(), CreateDemanglingResults(symbols),
                NullLogger<SwiftABIParser>.Instance, SwiftInterfaceFacts.Empty);
            return parser.ParseModule().ModuleDecl;
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static DemanglingResults CreateDemanglingResults(HashSet<string> allSymbols)
    {
        var ctor = typeof(DemanglingResults).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            [typeof(IReduction[]), typeof(HashSet<string>)],
            modifiers: null)!;

        return (DemanglingResults)ctor.Invoke([System.Array.Empty<IReduction>(), allSymbols]);
    }

    #endregion
}
