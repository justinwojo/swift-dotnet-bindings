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
/// Parser coverage for Swift's <c>@_alignment(N)</c> on a struct or an enum.
///
/// <para>
/// The ABI descriptor records the attribute's bare presence as a valueless <c>Alignment</c> entry
/// in <c>declAttributes</c> — N itself never appears anywhere in the dump. That makes such a
/// struct's inline layout underivable from its declaration: the raised alignment moves both its
/// interior padding and the offset it takes inside a container, so a field walk would confidently
/// produce a width smaller than the real one. The parser's job here is only to surface the fact;
/// the layout derivation reads it and declines.
/// </para>
/// </summary>
public class CustomAlignmentParserTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ParseModule_StructPreservesFactsWithAndWithoutAlignment(bool hasAlignment)
    {
        var type = CreateNode("TypeNominal", "", "Int64", "$ss5Int64V", [], "Swift", "Swift.Int64");
        var property = CreateNode("Var", "Var", "value", "$s10TestModule7AlignedV5values5Int64Vvp",
            ["HasStorage", "AccessControl"]) with { Children = [type] };
        var node = CreateNode("TypeDecl", "Struct", "Aligned", "$s10TestModule7AlignedVN",
            AlignmentAttributes(hasAlignment)) with { Children = [property] };

        var decl = Assert.IsType<StructDecl>(Assert.Single(ParseModule(node).Types));

        Assert.Equal(hasAlignment, decl.HasCustomAlignment);
        Assert.True(decl.IsFrozen);
        Assert.Equal("Aligned", decl.Name);
        Assert.Contains(decl.Properties, p => p.Name == "value");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ParseModule_EnumReadsAlignmentAttributePresence(bool hasAlignment)
    {
        var node = CreateNode("TypeDecl", "Enum", "AlignedEnum", "$s10TestModule11AlignedEnumON",
            AlignmentAttributes(hasAlignment));

        var decl = Assert.IsType<EnumDecl>(Assert.Single(ParseModule(node).Types));

        Assert.Equal(hasAlignment, decl.HasCustomAlignment);
    }

    private static string[] AlignmentAttributes(bool hasAlignment) =>
        hasAlignment ? ["Frozen", "AccessControl", "Alignment"] : ["Frozen", "AccessControl"];

    private static Node CreateNode(string kind, string declKind, string name, string mangledName,
        string[] attributes, string moduleName = "TestModule", string? printedName = null) => new()
    {
        Kind = kind,
        DeclKind = declKind,
        Name = name,
        PrintedName = printedName ?? name,
        ModuleName = moduleName,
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
            File.WriteAllText(path, JsonConvert.SerializeObject(root));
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
