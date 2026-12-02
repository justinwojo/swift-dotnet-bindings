// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Which protocols a module offers C# for implementation through the EveryProtocol conformance.
/// </summary>
public class EveryProtocolCandidateTests
{
    [Fact]
    public void NestedProtocolWithAUniqueName_IsACandidate()
    {
        // `Host.Observer` is a protocol like any other: a C# class must be able to implement it, or
        // every member taking one is unreachable from C#.
        var observer = TestDecls.Protocol("Observer");
        var module = Module(
            topLevel: new[] { TestDecls.Protocol("Worker") },
            types: new[] { Class("Host", observer) });

        var candidates = ModuleHandler.CollectEveryProtocolCandidates(module, out var colliding);

        Assert.Equal(new[] { "Worker", "Observer" }, candidates.Select(p => p.Name));
        Assert.Empty(colliding);
    }

    [Fact]
    public void NestedProtocolDeclaredDeeper_IsACandidate()
    {
        var listener = TestDecls.Protocol("Listener");
        var module = Module(
            topLevel: Array.Empty<ProtocolDecl>(),
            types: new[] { Class("Outer", Class("Inner", listener)) });

        var candidates = ModuleHandler.CollectEveryProtocolCandidates(module, out var colliding);

        Assert.Same(listener, Assert.Single(candidates));
        Assert.Empty(colliding);
    }

    [Fact]
    public void NestedProtocolSharingItsSimpleName_IsReportedNotOffered()
    {
        // The proxy, vtable and registration artifacts are named by the simple protocol name, so a
        // nested `Twin.Delegate` beside a top-level `Delegate` (or a second nested `Delegate`) would
        // collide with it. The top-level protocol keeps its conformance; the nested ones are returned
        // for the caller to report.
        var topLevelDelegate = TestDecls.Protocol("Delegate");
        var nestedA = TestDecls.Protocol("Delegate");
        var nestedB = TestDecls.Protocol("Delegate");
        var module = Module(
            topLevel: new[] { topLevelDelegate },
            types: new[] { Class("TwinA", nestedA), Class("TwinB", nestedB) });

        var candidates = ModuleHandler.CollectEveryProtocolCandidates(module, out var colliding);

        Assert.Same(topLevelDelegate, Assert.Single(candidates));
        Assert.Equal(new[] { nestedA, nestedB }, colliding);
    }

    [Fact]
    public void ModuleWithoutNestedProtocols_OffersItsTopLevelProtocols()
    {
        var worker = TestDecls.Protocol("Worker");
        var module = Module(topLevel: new[] { worker }, types: new[] { Class("Plain") });

        var candidates = ModuleHandler.CollectEveryProtocolCandidates(module, out var colliding);

        Assert.Same(worker, Assert.Single(candidates));
        Assert.Empty(colliding);
    }

    private static ModuleDecl Module(IEnumerable<ProtocolDecl> topLevel, IEnumerable<TypeDecl> types) => new()
    {
        Name = TestDecls.DefaultModule,
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = types.ToList(),
        Dependencies = new List<string>(),
        Protocols = topLevel.ToList(),
        ParentDecl = null,
        ModuleDecl = null,
    };

    private static ClassDecl Class(string name, params TypeDecl[] nested) => new()
    {
        Name = name,
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{TestDecls.DefaultModule}.{name}"),
        MangledName = $"$s{TestDecls.DefaultModule.Length}{TestDecls.DefaultModule}{name.Length}{name}C",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = nested.ToList(),
        Operators = new List<OperatorDecl>(),
        Subscripts = new List<SubscriptDecl>(),
        GenericParameters = new List<GenericArgumentDecl>(),
        Conformances = new List<TypeConformance>(),
        ParentDecl = null,
        ModuleDecl = null,
    };
}
