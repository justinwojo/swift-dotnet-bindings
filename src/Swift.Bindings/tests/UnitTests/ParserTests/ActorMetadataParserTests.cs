// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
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
/// Parser- and typedb-layer coverage for actor metadata reachability.
///
/// Custom global-actor-isolated types (i.e. a type whose global actor conformance is declared as a <c>global actor</c>)
/// list the four compile-time marker protocols — <c>Copyable</c>, <c>Escapable</c>,
/// <c>Sendable</c>, <c>SendableMetatype</c> — plus <c>_Concurrency.Actor</c> in their
/// ABI-JSON conformance arrays, and they declare an implicit <c>unownedExecutor</c>
/// accessor returning <c>_Concurrency.UnownedSerialExecutor</c>. Before the typedb
/// stubs landed, none of these protocols had TypeRecords and the executor return
/// type failed resolution — meaning the accessor was rejected by
/// <c>MemberEmissionValidator.CanEmitProperty</c> with <c>SkipReason.UnsupportedType</c>
/// and the actor-isolated thunk had no metadata to consume.
///
/// The fix lives in <c>SwiftDatabase.xml</c> (marker protocols) and the new
/// <c>_ConcurrencyDatabase.xml</c> (Actor / GlobalActor / UnownedSerialExecutor),
/// gated by <c>TypeDatabaseExtensions.IsWellKnownRuntimeProtocol</c> so the markers
/// stay metadata-only and never project to a C# interface.
/// </summary>
public class ActorMetadataParserTests
{
    [Fact]
    public void ParseModule_ActorClassWithMarkerConformances_AllSurfaceInClassDecl()
    {
        // A minimal `actor X` declaration. The Swift Actor protocol has the stable
        // mangled name $sScA and is what CreateClassDecl sniffs for to set IsActor.
        // The ABI digester expands to the same six conformances on every actor type:
        // Copyable / Escapable / Actor / Sendable / SendableMetatype, plus GlobalActor
        // for @globalActor declarations.
        var actorNode = CreateNode(kind: "TypeDecl", declKind: "Class", name: "MyActor",
            mangledName: "$s10TestModule7MyActorCN");
        actorNode.Conformances = new[]
        {
            CreateConformanceNode("Copyable", "$ss8CopyableP"),
            CreateConformanceNode("Escapable", "$ss9EscapableP"),
            CreateConformanceNode("Actor", "$sScA"),
            CreateConformanceNode("Sendable", "$ss8SendableP"),
            CreateConformanceNode("SendableMetatype", "$ss16SendableMetatypeP"),
        };

        var actor = ParseClass(actorNode);
        Assert.Equal("MyActor", actor.Name);
        Assert.True(actor.IsActor, "Actor protocol conformance ($sScA) must set ClassDecl.IsActor.");

        // Every conformance from the ABI JSON must round-trip through HandleConformance
        // into ClassDecl.Conformances — the marker protocols are NOT silently dropped
        // even though their TBD descriptor lookup fails (marker protocols have no real
        // witness table). This is the critical reachability invariant for the actor
        // metadata work: the actor type's conformance metadata must be enumerable.
        Assert.Equal(5, actor.Conformances.Count);
        var protocolNames = actor.Conformances
            .Select(c => c.Protocol.Name)
            .ToHashSet();
        Assert.Contains("Copyable", protocolNames);
        Assert.Contains("Escapable", protocolNames);
        Assert.Contains("Sendable", protocolNames);
        Assert.Contains("SendableMetatype", protocolNames);
        // Note: the _Concurrency.Actor conformance is recognized via IsActor (mangle-name
        // comparison on $sScA above). Its demangled protocol identity is a separate
        // concern: the in-tree Swift5 demangler does not yet recognize the two-letter
        // Sc* substitution family for _Concurrency types, so $sScA currently demangles
        // to Swift.UnicodeScalar. That is a demangler-table gap, not a parser bug, and
        // it does not impede actor identification because IsActor reads the raw mangled
        // name directly. Track separately if the demangled identity becomes load-bearing.
    }

    [Fact]
    public void ParseModule_NonActorClassWithMarkerConformances_StillSurfaceInClassDecl()
    {
        // Parity check: the marker conformances flow through CreateClassDecl identically
        // for non-actor classes. The bug was historically described as actor-specific,
        // but the underlying parser path is shared — this guards against a future
        // "fix actors only" regression that would forget non-actor classes that adopt
        // Sendable/Copyable/Escapable explicitly.
        var classNode = CreateNode(kind: "TypeDecl", declKind: "Class", name: "PlainClass",
            mangledName: "$s10TestModule10PlainClassCN");
        classNode.Conformances = new[]
        {
            CreateConformanceNode("Copyable", "$ss8CopyableP"),
            CreateConformanceNode("Sendable", "$ss8SendableP"),
        };

        var cls = ParseClass(classNode);
        Assert.False(cls.IsActor);
        var protocolNames = cls.Conformances
            .Select(c => c.Protocol.Name)
            .ToHashSet();
        Assert.Contains("Copyable", protocolNames);
        Assert.Contains("Sendable", protocolNames);
    }

    [Fact]
    public void ParseModule_ActorClassWithUnownedExecutor_PropertyAndReturnTypeReachable()
    {
        // The implicit `var unownedExecutor: UnownedSerialExecutor { get }` accessor that
        // every actor type carries. Before the typedb stub for UnownedSerialExecutor was
        // added, the return type failed TryGetTypeRecord and the property was dropped at
        // emission with SkipReason.UnsupportedType. This test asserts the parser-level
        // reachability invariant: the PropertyDecl exists in classDecl.Properties with
        // its return type set, regardless of whether the emitter chooses to project it.
        var executorReturn = CreateNode(kind: "TypeNominal", name: "UnownedSerialExecutor",
            moduleName: "_Concurrency", mangledName: "$sSce") with { PrintedName = "_Concurrency.UnownedSerialExecutor" };
        var unownedExecutorVar = CreateNode(kind: "Var", declKind: "Var", name: "unownedExecutor",
            mangledName: "$s10TestModule7MyActorC15unownedExecutorScevp", children: [executorReturn]);
        var actorNode = CreateNode(kind: "TypeDecl", declKind: "Class", name: "MyActor",
            mangledName: "$s10TestModule7MyActorCN", children: new[] { unownedExecutorVar });
        actorNode.Conformances = new[]
        {
            CreateConformanceNode("Actor", "$sScA"),
        };

        var actor = ParseClass(actorNode);
        Assert.True(actor.IsActor);
        var executorProp = Assert.Single(actor.Properties, p => p.Name == "unownedExecutor");

        // The return type must demangle/parse to _Concurrency.UnownedSerialExecutor —
        // not get short-circuited to AnyType or dropped entirely. The actor-isolated thunk
        // wires `assumeIsolated` against this accessor symbol.
        var typeSpec = Assert.IsType<NamedTypeSpec>(executorProp.SwiftTypeSpec);
        Assert.Equal("_Concurrency.UnownedSerialExecutor", typeSpec.Name);
    }

    [Theory]
    [InlineData(true, false, true)]   // an actor's instance property: read on the actor, so async
    [InlineData(true, true, false)]   // an actor's static property is not isolated to an instance
    [InlineData(false, false, false)] // a plain class's property stays synchronous
    public void ParseModule_ActorInstanceProperty_GetterIsAsyncByIsolation(bool isActor, bool isStatic, bool expectAsync)
    {
        // Reading an actor-isolated property from another module is an `await` in Swift, exactly like
        // calling an isolated method, so its getter is lifted to async (and its setter, which outside
        // code cannot call at all, stays synchronous for the async-property path to drop). A direct
        // synchronous read would race the actor's own writes.
        var int32 = CreateNode(kind: "TypeNominal", name: "Int32", moduleName: "Swift", mangledName: "$ss5Int32V")
            with { PrintedName = "Swift.Int32" };
        var getter = CreateNode(kind: "Accessor", declKind: "Accessor", name: "_",
            mangledName: "$s10TestModule7StepperC5countSivg", children: [int32]) with { AccessorKind = "get", @static = isStatic };
        var setter = CreateNode(kind: "Accessor", declKind: "Accessor", name: "_",
            mangledName: "$s10TestModule7StepperC5countSivs", children: [CreateNode(kind: "TypeNominal", name: "Void", moduleName: "Swift") with { PrintedName = "()" }, int32])
            with { AccessorKind = "set", @static = isStatic };
        var count = CreateNode(kind: "Var", declKind: "Var", name: "count",
            mangledName: "$s10TestModule7StepperC5countSivp", children: [int32]) with { Accessors = [getter, setter], @static = isStatic };
        var typeNode = CreateNode(kind: "TypeDecl", declKind: "Class", name: "Stepper",
            mangledName: "$s10TestModule7StepperCN", children: new[] { count });
        if (isActor)
            typeNode.Conformances = new[] { CreateConformanceNode("Actor", "$sScA") };

        var cls = ParseClass(typeNode);
        var property = Assert.Single(cls.Properties, p => p.Name == "count");
        var get = Assert.Single(property.Accessors.OfType<GetAccessorDecl>());
        Assert.Equal(expectAsync, get.Method.IsAsync);
        Assert.Equal(expectAsync, get.Method.IsAsyncByIsolation);
        Assert.All(property.Accessors.OfType<SetAccessorDecl>(), set => Assert.False(set.Method.IsAsync));
    }

    [Theory]
    [InlineData("global", false, true)]       // a static isolated to a global actor: read and called on the actor
    [InlineData("mainActor", false, false)]   // a @MainActor static binds synchronously, as @MainActor instance members do
    [InlineData("nonisolated", false, false)] // a nonisolated static opts out of the type's actor
    [InlineData("none", true, false)]         // an actor isolates its instances, not its type
    [InlineData("none", false, false)]        // a plain type's static
    public void ParseModule_StaticMember_IsAsyncByIsolationOnlyWhenIsolatedToAGlobalActor(
        string isolation, bool parentIsActor, bool expectAsync)
    {
        // A static property or method isolated to a global actor (the type's own isolation, or an
        // attribute on the member) takes an `await` from another module exactly as an isolated
        // instance member does, so its getter and the method are lifted to async. A static of an
        // `actor` type is not isolated (the actor is an instance), so the parent-is-actor fallback
        // that covers instance members must not reach statics.
        var int32 = CreateNode(kind: "TypeNominal", name: "Int32", moduleName: "Swift", mangledName: "$ss5Int32V")
            with { PrintedName = "Swift.Int32" };
        var getter = CreateNode(kind: "Accessor", declKind: "Accessor", name: "_",
            mangledName: "$s10TestModule8RegistryC5countSivgZ", children: [int32]) with { AccessorKind = "get", @static = true };
        var setter = CreateNode(kind: "Accessor", declKind: "Accessor", name: "_",
            mangledName: "$s10TestModule8RegistryC5countSivsZ", children: [CreateNode(kind: "TypeNominal", name: "Void", moduleName: "Swift") with { PrintedName = "()" }, int32])
            with { AccessorKind = "set", @static = true };
        var count = CreateNode(kind: "Var", declKind: "Var", name: "count",
            mangledName: "$s10TestModule8RegistryC5countSivpZ", children: [int32]) with { Accessors = [getter, setter], @static = true };
        var register = CreateNode(kind: "Function", declKind: "Func", name: "register",
            mangledName: "$s10TestModule8RegistryC8registers5Int32VyFZ", children: [int32]) with { PrintedName = "register()", @static = true };
        var typeNode = CreateNode(kind: "TypeDecl", declKind: "Class", name: "Registry",
            mangledName: "$s10TestModule8RegistryCN", children: new[] { count, register });
        if (parentIsActor)
            typeNode.Conformances = new[] { CreateConformanceNode("Actor", "$sScA") };

        var memberKeys = new[] { "Registry.count", "Registry.register()" };
        var facts = isolation switch
        {
            "global" => SwiftInterfaceFacts.Empty with { ActorIsolatedMembers = new HashSet<string>(memberKeys) },
            "mainActor" => SwiftInterfaceFacts.Empty with
            {
                ActorIsolatedMembers = new HashSet<string>(memberKeys),
                MainActorIsolatedMembers = new HashSet<string>(memberKeys),
            },
            "nonisolated" => SwiftInterfaceFacts.Empty with { NonisolatedMembers = new HashSet<string>(memberKeys) },
            _ => SwiftInterfaceFacts.Empty,
        };

        var cls = Assert.IsType<ClassDecl>(Assert.Single(ParseModule(typeNode, facts).Types));
        var property = Assert.Single(cls.Properties, p => p.Name == "count");
        Assert.True(property.IsStatic);
        var get = Assert.Single(property.Accessors.OfType<GetAccessorDecl>());
        Assert.Equal(expectAsync, get.Method.IsAsync);
        Assert.Equal(expectAsync, get.Method.IsAsyncByIsolation);
        Assert.All(property.Accessors.OfType<SetAccessorDecl>(), set => Assert.False(set.Method.IsAsync));

        var method = Assert.Single(cls.Methods, m => m.Name == "register");
        Assert.Equal(MethodType.Static, method.MethodType);
        Assert.Equal(expectAsync, method.IsAsync);
        Assert.Equal(expectAsync, method.IsAsyncByIsolation);
    }

    #region Test Helpers

    private static Node CreateConformanceNode(string protocolName, string mangledName) =>
        CreateNode(kind: "Conformance", name: protocolName, moduleName: "Swift", mangledName: mangledName);

    private static ClassDecl ParseClass(Node node) =>
        Assert.IsType<ClassDecl>(Assert.Single(ParseModule(node).Types));

    private static ModuleDecl ParseModule(Node node, SwiftInterfaceFacts? facts = null)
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
                NullLogger.Instance, facts ?? SwiftInterfaceFacts.Empty);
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

    #endregion
}
