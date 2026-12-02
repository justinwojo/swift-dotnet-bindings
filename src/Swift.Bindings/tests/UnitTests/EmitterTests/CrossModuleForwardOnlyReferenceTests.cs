// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable
using System.Collections.Generic;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// A member consuming another module's forward-only protocol carries the consume-degrade marker
/// (SB0008). When that module's database does not record the protocol, the decision is read from
/// the dependency's parsed declarations, and it must reach the protocols its own module saw: one
/// nested in a type, and one refining a third module's factory protocol.
/// </summary>
public class CrossModuleForwardOnlyReferenceTests
{
    private const string CurrentModule = "Main";

    [Theory]
    [InlineData("Dep.Outer.Tracker", true)]   // nested in a type, with an initializer requirement
    [InlineData("Dep.Child", true)]           // refines Root.Factory, a static requirement in another dependency
    [InlineData("Dep.Plain", false)]          // instance members only: a C# conformer reaches Swift
    public void DependencyProtocolWithoutADatabaseRecord_IsReadFromItsDeclaration(string protocol, bool forwardOnly)
    {
        var typeDatabase = BuildTypeDatabase();
        var handler = new ExistentialHandler(typeDatabase) { CurrentModuleName = CurrentModule };
        var reference = new ProtocolListTypeSpec(new[] { new NamedTypeSpec(protocol) });

        Assert.Equal(forwardOnly, handler.IsForwardOnlyProxyReference(reference, new ModuleEmissionContext()));
    }

    private static TypeDatabase BuildTypeDatabase()
    {
        var root = Module("Root");
        var factory = Protocol(root, "Root.Factory");
        factory.Methods.Add(Method("make", MethodType.Static, isConstructor: false));
        factory.Methods.Add(Method("describe", MethodType.Instance, isConstructor: false));
        root.Protocols.Add(factory);
        root.Types.Add(factory);

        var dep = Module("Dep");
        var outer = new ClassDecl
        {
            Name = "Outer",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Dep.Outer"),
            MangledName = "$s3Dep5OuterCN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = dep,
            ModuleDecl = dep
        };
        var tracker = Protocol(dep, "Dep.Outer.Tracker");
        tracker.Methods.Add(Method("init", MethodType.Instance, isConstructor: true));
        tracker.Methods.Add(Method("tag", MethodType.Instance, isConstructor: false));
        tracker.ParentDecl = outer;
        outer.Types.Add(tracker);
        dep.Types.Add(outer);

        var child = Protocol(dep, "Dep.Child");
        child.Methods.Add(Method("value", MethodType.Instance, isConstructor: false));
        child.InheritedProtocols.Add(new NamedTypeSpec("Root.Factory"));
        var plain = Protocol(dep, "Dep.Plain");
        plain.Methods.Add(Method("value", MethodType.Instance, isConstructor: false));
        foreach (var p in new[] { child, plain })
        {
            dep.Protocols.Add(p);
            dep.Types.Add(p);
        }

        var typeDatabase = new TypeDatabase();
        typeDatabase.AddModuleDatabase(Records("Root", "Root.Factory"));
        typeDatabase.AddModuleDatabase(Records("Dep", "Dep.Outer.Tracker", "Dep.Child", "Dep.Plain"));
        typeDatabase.AddDependencyModuleDecl(root);
        typeDatabase.AddDependencyModuleDecl(dep);
        return typeDatabase;
    }

    private static ModuleTypeDatabase Records(string module, params string[] protocols)
    {
        var records = new ModuleTypeDatabase(module, "/fake/path");
        foreach (var protocol in protocols)
        {
            var name = SwiftTypeName.FromModuleQualifiedName(protocol);
            records.RegisterType(name, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(module, "I" + protocol[(protocol.LastIndexOf('.') + 1)..]),
                SwiftTypeName = name,
                MetadataAccessor = "$s" + protocol.Replace(".", "") + "Mp",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Protocol
            });
        }
        return records;
    }

    private static ModuleDecl Module(string name) => new()
    {
        Name = name,
        Dependencies = new List<string>(),
        Types = new List<TypeDecl>(),
        Methods = new List<MethodDecl>(),
        Properties = new List<PropertyDecl>(),
        Protocols = new List<ProtocolDecl>(),
        ParentDecl = null,
        ModuleDecl = null
    };

    private static ProtocolDecl Protocol(ModuleDecl module, string qualifiedName) => new()
    {
        Name = qualifiedName[(qualifiedName.LastIndexOf('.') + 1)..],
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(qualifiedName),
        MangledName = "$s" + qualifiedName.Replace(".", "") + "P",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = new List<TypeDecl>(),
        Operators = new List<OperatorDecl>(),
        Subscripts = new List<SubscriptDecl>(),
        AssociatedTypes = new List<AssociatedTypeDecl>(),
        InheritedProtocols = new List<NamedTypeSpec>(),
        HasSelfRequirement = false,
        IsClassBound = false,
        ParentDecl = module,
        ModuleDecl = module
    };

    private static MethodDecl Method(string name, MethodType methodType, bool isConstructor) => new()
    {
        Name = name,
        MangledName = "$s" + name,
        MethodType = methodType,
        IsConstructor = isConstructor,
        CSSignature = new List<ArgumentDecl>
        {
            new()
            {
                Name = "",
                SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                PrivateName = "",
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = null
            }
        },
        GenericParameters = new List<GenericArgumentDecl>(),
        ParentDecl = null,
        ModuleDecl = null,
        Throws = false,
        IsAsync = false,
        IsSynthesizedAccessor = false
    };
}
