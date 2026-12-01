// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BindingsGeneration.Demangling;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Parser coverage for the reference-ownership qualifier on a stored property —
/// <c>strong</c> (the default) versus the non-retaining <c>weak</c> / <c>unowned</c> /
/// <c>unowned(unsafe)</c> flavours.
///
/// <para>
/// The fact is load-bearing for marshalling: a non-retaining sink stores a value without
/// taking a strong reference, so nothing on the Swift side keeps a bridged conformer alive
/// once the setter returns. Mis-reading such a property as strong loses the managed rooting
/// the value needs, and the symptom is a delegate that silently stops firing.
/// </para>
///
/// <para>
/// Both ABI producers the repo consumes — <c>swift-frontend
/// -emit-abi-descriptor-path</c> (the BindingTests fixture producer) and
/// <c>swift-api-digester -dump-sdk</c> (the Apple-framework producer) — were dumped for the
/// same module and agree byte-for-byte on the encoding these tests pin: the raw integer in
/// <c>ownership</c> plus a <c>ReferenceOwnership</c> entry in <c>declAttributes</c>, with a
/// strong property emitting neither.
/// </para>
/// </summary>
public class ReferenceOwnershipParserTests
{
    [Theory]
    [InlineData(1, true, false, false, SwiftReferenceOwnership.Weak)]
    [InlineData(2, true, false, false, SwiftReferenceOwnership.Unowned)]
    [InlineData(3, true, false, false, SwiftReferenceOwnership.Unmanaged)]
    [InlineData(null, false, true, false, SwiftReferenceOwnership.Strong)]
    [InlineData(0, false, false, false, SwiftReferenceOwnership.Strong)]
    [InlineData(null, true, false, false, SwiftReferenceOwnership.Unowned)]
    [InlineData(99, true, false, false, SwiftReferenceOwnership.Unowned)]
    [InlineData(1, true, false, true, SwiftReferenceOwnership.Weak)]
    [InlineData(2, true, false, true, SwiftReferenceOwnership.Unowned)]
    [InlineData(null, false, false, true, SwiftReferenceOwnership.Strong)]
    public void ParseModule_ReadsExplicitOwnershipAndAppliesItToAccessors(
        int? ownership, bool hasAttribute, bool hasInitialValue, bool withAccessors, SwiftReferenceOwnership expected)
    {
        var attributes = new List<string> { "HasStorage", "AccessControl" };
        if (hasAttribute)
            attributes.Add("ReferenceOwnership");
        if (hasInitialValue)
            attributes.Add("HasInitialValue");

        var property = ParseSingleProperty(ownership, attributes.ToArray(), withAccessors);
        Assert.Equal(expected, property.ReferenceOwnership);
        Assert.Equal("delegate", property.Name);
        Assert.Equal("TestModule.SomeDelegate", Assert.IsType<NamedTypeSpec>(property.SwiftTypeSpec).Name);

        if (withAccessors)
        {
            var getter = Assert.Single(property.Accessors.OfType<GetAccessorDecl>());
            var setter = Assert.Single(property.Accessors.OfType<SetAccessorDecl>());
            Assert.Equal(expected, getter.Method.SinkReferenceOwnership);
            Assert.Equal(expected, setter.Method.SinkReferenceOwnership);
        }
    }

    private static PropertyDecl ParseSingleProperty(int? ownership, string[] attributes, bool withAccessors)
    {
        var type = CreateNode("TypeNominal", "", "SomeDelegate", "$s10TestModule12SomeDelegateP",
            [], printedName: "TestModule.SomeDelegate");
        var property = CreateNode("Var", "Var", "delegate", "$s10TestModule7HolderC8delegateAA04SomeC0_pSgvp",
            attributes) with
        {
            ownership = ownership,
            Children = [type],
            Accessors = withAccessors ? [CreateAccessorNode("get", type), CreateAccessorNode("set", type)] : []
        };
        var node = CreateNode("TypeDecl", "Class", "Holder", "$s10TestModule6HolderCN",
            ["AccessControl"]) with { Children = [property] };

        var decl = Assert.IsType<ClassDecl>(Assert.Single(ParseModule(node).Types));
        return Assert.Single(decl.Properties, p => p.Name == "delegate");
    }

    private static Node CreateAccessorNode(string kind, Node type) =>
        CreateNode("Function", "Accessor", kind, $"$s10TestModule6HolderC8delegateAA04SomeC0_pSgv{kind[0]}",
            ["AccessControl"], printedName: $"{kind}()") with { AccessorKind = kind, Children = [type, type] };

    private static Node CreateNode(string kind, string declKind, string name, string mangledName,
        string[] attributes, string? printedName = null) => new()
    {
        Kind = kind,
        DeclKind = declKind,
        Name = name,
        PrintedName = printedName ?? name,
        ModuleName = "TestModule",
        MangledName = mangledName,
        DeclAttributes = attributes,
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
        Accessors = []
    };

    private static ModuleDecl ParseModule(Node node)
    {
        var root = new ABIRootNode
        {
            ABIRoot = new RootNode { Kind = "Root", Name = "Root", PrintedName = "Root", Children = [node] }
        };
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, JsonConvert.SerializeObject(root, new JsonSerializerSettings
            {
                NullValueHandling = NullValueHandling.Ignore
            }));
            var parser = new SwiftABIParser(path, new TypeDatabase(), CreateEmptyDemanglingResults(),
                NullLogger.Instance, SwiftInterfaceFacts.Empty);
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

        return (DemanglingResults)ctor.Invoke([System.Array.Empty<IReduction>(), null]);
    }
}
