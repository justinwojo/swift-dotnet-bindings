// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using Xunit;

namespace BindingsGeneration.Tests;

public class ModuleValueTypeIndexTests
{
    private static StructDecl Struct(string qualified, params TypeDecl[] nested) => new()
    {
        Name = qualified[(qualified.LastIndexOf('.') + 1)..],
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(qualified),
        MangledName = "",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = new List<TypeDecl>(nested),
        Operators = new List<OperatorDecl>(),
        Subscripts = new List<SubscriptDecl>(),
        GenericParameters = new List<GenericArgumentDecl>(),
        Conformances = new List<TypeConformance>(),
        ParentDecl = null,
        ModuleDecl = null,
        IsFrozen = false,
        MetadataAccessor = "",
    };

    private static EnumDecl Enum(string qualified) => new()
    {
        Name = qualified[(qualified.LastIndexOf('.') + 1)..],
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(qualified),
        MangledName = "",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = new List<TypeDecl>(),
        Operators = new List<OperatorDecl>(),
        Subscripts = new List<SubscriptDecl>(),
        GenericParameters = new List<GenericArgumentDecl>(),
        Conformances = new List<TypeConformance>(),
        ParentDecl = null,
        ModuleDecl = null,
        IsFrozen = false,
        MetadataAccessor = "",
    };

    private static ClassDecl Class(string qualified, params TypeDecl[] nested) => new()
    {
        Name = qualified[(qualified.LastIndexOf('.') + 1)..],
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(qualified),
        MangledName = "",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = new List<TypeDecl>(nested),
        Operators = new List<OperatorDecl>(),
        Subscripts = new List<SubscriptDecl>(),
        GenericParameters = new List<GenericArgumentDecl>(),
        Conformances = new List<TypeConformance>(),
        ParentDecl = null,
        ModuleDecl = null,
    };

    // The walk the index replaces, kept here as the oracle.
    private static TypeDecl? Walk(IEnumerable<TypeDecl> types, string name)
    {
        foreach (var t in types)
        {
            if (t is StructDecl or EnumDecl && t.SwiftTypeName.ModuleQualifiedName == name)
                return t;
            if (Walk(t.Types, name) is { } nested)
                return nested;
        }
        return null;
    }

    [Fact]
    public void Find_AnswersExactlyAsThePreOrderWalk()
    {
        // A nested declaration spelled like a later top-level one: pre-order meets the nested one first.
        var nestedTwin = Struct("M.Twin");
        var topTwin = Struct("M.Twin");
        var classNamedLikeAStruct = Class("M.Shadowed", Struct("M.Shadowed.Inner"));
        var laterShadowed = Enum("M.Shadowed");
        var types = new List<TypeDecl>
        {
            Struct("M.Outer", nestedTwin, Enum("M.Outer.Kind")),
            topTwin,
            classNamedLikeAStruct,
            laterShadowed,
        };

        foreach (var name in new[] { "M.Outer", "M.Outer.Kind", "M.Twin", "M.Shadowed", "M.Shadowed.Inner", "M.Missing" })
            Assert.Same(Walk(types, name), ModuleValueTypeIndex.Find(types, name));

        Assert.Same(nestedTwin, ModuleValueTypeIndex.Find(types, "M.Twin"));
        // A class never answers, even when it carries the name; the enum after it does.
        Assert.Same(laterShadowed, ModuleValueTypeIndex.Find(types, "M.Shadowed"));
        Assert.Null(ModuleValueTypeIndex.Find(types, "M.Missing"));
    }

    [Fact]
    public void Find_SeesADeclarationAppendedToTheModuleList()
    {
        var types = new List<TypeDecl> { Struct("M.A") };
        Assert.Null(ModuleValueTypeIndex.Find(types, "M.B"));

        var added = Enum("M.B");
        types.Add(added);

        Assert.Same(added, ModuleValueTypeIndex.Find(types, "M.B"));
    }

    [Fact]
    public void Find_DropsADeclarationRemovedFromTheModuleList()
    {
        var a = Struct("M.A");
        var types = new List<TypeDecl> { a, Struct("M.B") };
        Assert.Same(a, ModuleValueTypeIndex.Find(types, "M.A"));

        types.Remove(a);

        Assert.Null(ModuleValueTypeIndex.Find(types, "M.A"));
    }

    [Fact]
    public void Find_AnswersEachListForItself()
    {
        // A module whose list is replaced asks with the new list, which has its own index.
        var first = new List<TypeDecl> { Struct("M.A") };
        var second = new List<TypeDecl> { Struct("M.B") };

        Assert.NotNull(ModuleValueTypeIndex.Find(first, "M.A"));
        Assert.Null(ModuleValueTypeIndex.Find(second, "M.A"));
        Assert.NotNull(ModuleValueTypeIndex.Find(second, "M.B"));
        Assert.Null(ModuleValueTypeIndex.Find(first, "M.B"));
    }
}
