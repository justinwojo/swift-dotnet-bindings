// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BindingsGeneration.Demangling;
using BindingsGeneration.Producers;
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

        var memberKeys = new[] { "static Registry.count", "static Registry.register()" };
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

    /// <summary>
    /// Isolation is a fact about one declaration, and two kinds of namesake share a member's name
    /// and labels: a static and an instance member, and overloads that differ in their parameter
    /// types. The interface producer and the parser must tell them apart, or one member's isolation
    /// lifts its namesake (a plain static bound async, its setter dropped) or a sibling's
    /// <c>nonisolated</c> keeps an isolated overload synchronous, racing the actor. Runs the real
    /// interface producer against the interface text and the parser against matching ABI nodes.
    /// </summary>
    [SkippableFact]
    public void ParseModule_IsolationFacts_ReachOnlyTheirOwnDeclaration()
    {
        var binaryPath = SwiftSyntaxInterfaceFactsProducer.TryLocateBinary();
        Skip.IfNot(binaryPath is not null && File.Exists(binaryPath),
            "SwiftInterfaceParser binary not found. Run `nuke compile` (or set SWIFT_INTERFACE_PARSER_PATH).");
        var interfacePath = Path.Combine(Path.GetTempPath(), $"ActorIsolationKeys-{Guid.NewGuid()}.swiftinterface");
        File.WriteAllText(interfacePath, """
            // swift-module-flags: -module-name TestModule
            public class Registry {
              @TestModule.StorageActor public var level: Swift.Int32
              public static var level: Swift.Int32
              @TestModule.StorageActor public static var tally: Swift.Int32
              public var tally: Swift.Int32
              @TestModule.StorageActor public static func probe(_ marker: Swift.Bool) -> Swift.Int32
              nonisolated public static func probe(_ value: Swift.Int32) -> Swift.Int32
              @TestModule.StorageActor public func check(_ marker: Swift.Bool) -> Swift.Int32
              public func check(_ value: Swift.Int32) -> Swift.Int32
            }
            @TestModule.StorageActor public func freeProbe(_ marker: Swift.Bool) -> Swift.Int32
            public func freeProbe(_ value: Swift.Int32) -> Swift.Int32
            """);
        SwiftInterfaceFacts facts;
        try
        {
            var produced = new SwiftSyntaxInterfaceFactsProducer(binaryPath!).Produce(interfacePath, NullLogger.Instance).Facts;
            facts = SwiftInterfaceFacts.Empty with
            {
                ActorIsolatedMembers = produced.ActorIsolatedMembers!,
                MainActorIsolatedMembers = produced.MainActorIsolatedMembers!,
                NonisolatedMembers = produced.NonisolatedMembers!,
            };
        }
        finally
        {
            File.Delete(interfacePath);
        }

        var int32 = CreateNode(kind: "TypeNominal", name: "Int32", moduleName: "Swift", mangledName: "$ss5Int32V")
            with { PrintedName = "Swift.Int32" };
        var boolType = CreateNode(kind: "TypeNominal", name: "Bool", moduleName: "Swift", mangledName: "$sSb")
            with { PrintedName = "Swift.Bool" };
        Node Property(string name, bool isStatic)
        {
            var suffix = isStatic ? "Z" : "";
            var getter = CreateNode(kind: "Accessor", declKind: "Accessor", name: "_",
                mangledName: $"$s10TestModule8RegistryC{name.Length}{name}s5Int32Vvg{suffix}", children: [int32])
                with { AccessorKind = "get", @static = isStatic };
            return CreateNode(kind: "Var", declKind: "Var", name: name,
                mangledName: $"$s10TestModule8RegistryC{name.Length}{name}s5Int32Vvp{suffix}", children: [int32])
                with { Accessors = [getter], @static = isStatic };
        }
        Node Function(string name, Node parameter, bool isStatic, string mangledSuffix) =>
            CreateNode(kind: "Function", declKind: "Func", name: name,
                mangledName: $"$s10TestModule8RegistryC{name.Length}{name}{mangledSuffix}", children: [int32, parameter])
                with { PrintedName = $"{name}(_:)", @static = isStatic };

        var typeNode = CreateNode(kind: "TypeDecl", declKind: "Class", name: "Registry",
            mangledName: "$s10TestModule8RegistryCN", children: new[]
            {
                Property("level", isStatic: false), Property("level", isStatic: true),
                Property("tally", isStatic: true), Property("tally", isStatic: false),
                Function("probe", boolType, isStatic: true, "ySbFZ"), Function("probe", int32, isStatic: true, "ys5Int32VFZ"),
                Function("check", boolType, isStatic: false, "ySbF"), Function("check", int32, isStatic: false, "ys5Int32VF"),
            });
        var freeBool = CreateNode(kind: "Function", declKind: "Func", name: "freeProbe",
            mangledName: "$s10TestModule9freeProbeys5Int32VSbF", children: [int32, boolType]) with { PrintedName = "freeProbe(_:)" };
        var freeInt = CreateNode(kind: "Function", declKind: "Func", name: "freeProbe",
            mangledName: "$s10TestModule9freeProbeys5Int32VADF", children: [int32, int32]) with { PrintedName = "freeProbe(_:)" };

        var module = ParseModule([typeNode, freeBool, freeInt], facts);
        var cls = Assert.IsType<ClassDecl>(Assert.Single(module.Types));

        bool GetterLifted(string name, bool isStatic) =>
            Assert.Single(Assert.Single(cls.Properties, p => p.Name == name && p.IsStatic == isStatic)
                .Accessors.OfType<GetAccessorDecl>()).Method.IsAsyncByIsolation;
        MethodDecl Method(string name, bool isStatic, string parameterType) =>
            Assert.Single(cls.Methods, m => m.Name == name && (m.MethodType == MethodType.Static) == isStatic
                && m.CSSignature[1].SwiftTypeSpec.ToString().EndsWith(parameterType, StringComparison.Ordinal));

        Assert.True(GetterLifted("level", isStatic: false), "the isolated instance property must read through its actor");
        Assert.False(GetterLifted("level", isStatic: true), "a plain static must not take its instance namesake's isolation");
        Assert.True(GetterLifted("tally", isStatic: true), "the isolated static property must read through its actor");
        Assert.False(GetterLifted("tally", isStatic: false), "a plain instance property must not take its static namesake's isolation");

        var isolatedProbe = Method("probe", isStatic: true, "Bool");
        Assert.True(isolatedProbe.IsAsyncByIsolation, "a sibling's `nonisolated` must not keep the isolated overload synchronous");
        Assert.False(isolatedProbe.IsNonisolated);
        var nonisolatedProbe = Method("probe", isStatic: true, "Int32");
        Assert.True(nonisolatedProbe.IsNonisolated);
        Assert.False(nonisolatedProbe.IsAsync, "the nonisolated overload stays synchronous");

        Assert.True(Method("check", isStatic: false, "Bool").IsAsyncByIsolation, "the isolated instance overload awaits its actor");
        Assert.False(Method("check", isStatic: false, "Int32").IsAsync, "the plain instance overload must not take its sibling's isolation");

        var freeFunctions = module.Methods.Where(m => m.Name == "freeProbe").ToList();
        Assert.True(Assert.Single(freeFunctions, m => m.CSSignature[1].SwiftTypeSpec.ToString().EndsWith("Bool", StringComparison.Ordinal)).IsAsyncByIsolation,
            "the isolated free function awaits its actor");
        Assert.False(Assert.Single(freeFunctions, m => m.CSSignature[1].SwiftTypeSpec.ToString().EndsWith("Int32", StringComparison.Ordinal)).IsAsync,
            "the plain free-function overload must not take its sibling's isolation");
    }

    /// <summary>
    /// <c>nonisolated(unsafe)</c> opts a stored variable out of its type's isolation as
    /// <c>nonisolated</c> does: Swift lets any caller read and write it synchronously, so it is neither
    /// lifted to async on a global actor's type nor guarded to the main thread on a
    /// <c>@MainActor</c> type. Runs the real interface producer.
    /// </summary>
    [SkippableFact]
    public void IsolationFacts_NonisolatedUnsafeVariable_IsRecordedAsNonisolated()
    {
        var binaryPath = SwiftSyntaxInterfaceFactsProducer.TryLocateBinary();
        Skip.IfNot(binaryPath is not null && File.Exists(binaryPath),
            "SwiftInterfaceParser binary not found. Run `nuke compile` (or set SWIFT_INTERFACE_PARSER_PATH).");
        var interfacePath = Path.Combine(Path.GetTempPath(), $"NonisolatedUnsafe-{Guid.NewGuid()}.swiftinterface");
        File.WriteAllText(interfacePath, """
            // swift-module-flags: -module-name TestModule
            @TestModule.StorageActor public class Store {
              nonisolated(unsafe) public var hits: Swift.Int32
              public var depth: Swift.Int32
            }
            @_Concurrency.MainActor public class Panel {
              nonisolated(unsafe) public static var count: Swift.Int32
              nonisolated(unsafe) public static var `switch`: Swift.Int32
            }
            """);
        PartialSwiftInterfaceFacts produced;
        try
        {
            produced = new SwiftSyntaxInterfaceFactsProducer(binaryPath!).Produce(interfacePath, NullLogger.Instance).Facts;
        }
        finally
        {
            File.Delete(interfacePath);
        }

        Assert.True(SwiftABIParser.HasIsolationFact(produced.NonisolatedMembers!, "Store.hits", null, null, whenUnplaced: false));
        Assert.False(SwiftABIParser.HasIsolationFact(produced.ActorIsolatedMembers!, "Store.hits", null, null, whenUnplaced: false),
            "a nonisolated(unsafe) variable must not read through its type's actor");
        Assert.False(SwiftABIParser.HasIsolationFact(produced.NonisolatedMembers!, "Store.depth", null, null, whenUnplaced: false),
            "its sibling keeps the type's isolation");
        Assert.True(SwiftABIParser.HasIsolationFact(produced.NonisolatedMembers!, "static Panel.count", null, null, whenUnplaced: false),
            "a nonisolated(unsafe) static of a @MainActor type is nonisolated");
        Assert.True(SwiftABIParser.HasIsolationFact(produced.NonisolatedMembers!, "static Panel.switch", null, null, whenUnplaced: false),
            "a keyword-named member is keyed by its unescaped name, as the ABI prints it");
    }

    /// <summary>
    /// An overload family whose declarations disagree on their isolation is keyed per signature. A
    /// declaration whose signature the parser cannot place in the family (its ABI spelling normalizes
    /// to none the interface wrote, or two of the family's declarations share it) is taken as
    /// isolated: binding it async costs an <c>await</c>, while binding an isolated member synchronously
    /// races its actor.
    /// </summary>
    [Theory]
    [InlineData("Bool", true)]    // placed, isolated
    [InlineData("Int32", false)]  // placed, not isolated
    [InlineData("Double", true)]  // not placed: taken as isolated
    public void ParseModule_IsolationOfAnOverloadThatMissesItsFamilysKeys_DefaultsToIsolated(string parameterType, bool expectLifted)
    {
        var int32 = CreateNode(kind: "TypeNominal", name: "Int32", moduleName: "Swift", mangledName: "$ss5Int32V")
            with { PrintedName = "Swift.Int32" };
        var parameter = CreateNode(kind: "TypeNominal", name: parameterType, moduleName: "Swift", mangledName: "$s")
            with { PrintedName = $"Swift.{parameterType}" };
        var probe = CreateNode(kind: "Function", declKind: "Func", name: "probe",
            mangledName: "$s10TestModule8RegistryC5probeys5Int32VxFZ", children: [int32, parameter])
            with { PrintedName = "probe(_:)", @static = true };
        var typeNode = CreateNode(kind: "TypeDecl", declKind: "Class", name: "Registry",
            mangledName: "$s10TestModule8RegistryCN", children: new[] { probe });
        var facts = SwiftInterfaceFacts.Empty with
        {
            ActorIsolatedMembers = new HashSet<string>
            {
                "static Registry.probe(_:)|*", "static Registry.probe(_:)|Bool", "static Registry.probe(_:)|!Int32",
            },
        };

        var method = Assert.Single(ParseClass(typeNode, facts).Methods);
        Assert.Equal(expectLifted, method.IsAsyncByIsolation);
    }

    /// <summary>
    /// The plain parameter signature drops <c>inout</c> and the type qualifiers, so an isolated
    /// <c>bump(_: inout Int32)</c> beside a plain <c>bump(_: Int32)</c>, or an isolated
    /// <c>kind(_: Outer.Kind)</c> beside a plain <c>kind(_: Other.Kind)</c>, share one: before the
    /// qualified key, neither could be placed and the plain overload was lifted to async with its
    /// sibling. A free function is keyed the same way, and its <c>nonisolated</c> is recorded. Runs
    /// the real interface producer against the interface text and the parser against matching ABI
    /// nodes.
    /// </summary>
    [SkippableFact]
    public void ParseModule_QualifiedSignature_PlacesOverloadsThePlainSignatureCannot()
    {
        var facts = ProduceIsolationFacts("""
            // swift-module-flags: -module-name TestModule
            public class Counter {
              @TestModule.StorageActor public func bump(_ value: inout Swift.Int32) -> Swift.Int32
              public func bump(_ value: Swift.Int32) -> Swift.Int32
              @TestModule.StorageActor public func kind(_ k: TestModule.Outer.Kind) -> Swift.Int32
              public func kind(_ k: TestModule.Other.Kind) -> Swift.Int32
            }
            @TestModule.StorageActor public func freeBump(_ v: inout Swift.Int32) -> Swift.Int32
            nonisolated public func freeBump(_ v: Swift.Int32) -> Swift.Int32
            """);

        var int32 = CreateNode(kind: "TypeNominal", name: "Int32", moduleName: "Swift", mangledName: "$ss5Int32V")
            with { PrintedName = "Swift.Int32" };
        var inoutInt32 = int32 with { paramValueOwnership = "InOut" };
        Node Nominal(string path) => CreateNode(kind: "TypeNominal", name: path.Split('.').Last(), mangledName: "$s")
            with { PrintedName = path };
        Node Function(string name, Node parameter, string mangledSuffix) =>
            CreateNode(kind: "Function", declKind: "Func", name: name,
                mangledName: $"$s10TestModule7CounterC{name.Length}{name}{mangledSuffix}", children: [int32, parameter])
                with { PrintedName = $"{name}(_:)" };
        var typeNode = CreateNode(kind: "TypeDecl", declKind: "Class", name: "Counter",
            mangledName: "$s10TestModule7CounterCN", children: new[]
            {
                Function("bump", inoutInt32, "ys5Int32VADzF"), Function("bump", int32, "ys5Int32VADF"),
                Function("kind", Nominal("TestModule.Outer.Kind"), "yAA5OuterV4KindOF"),
                Function("kind", Nominal("TestModule.Other.Kind"), "yAA5OtherV4KindOF"),
            });
        var freeInout = CreateNode(kind: "Function", declKind: "Func", name: "freeBump",
            mangledName: "$s10TestModule8freeBumpys5Int32VADzF", children: [int32, inoutInt32]) with { PrintedName = "freeBump(_:)" };
        var freePlain = CreateNode(kind: "Function", declKind: "Func", name: "freeBump",
            mangledName: "$s10TestModule8freeBumpys5Int32VADF", children: [int32, int32]) with { PrintedName = "freeBump(_:)" };

        var module = ParseModule([typeNode, freeInout, freePlain], facts);
        var cls = Assert.IsType<ClassDecl>(Assert.Single(module.Types));

        var bumps = cls.Methods.Where(m => m.Name == "bump").ToList();
        Assert.True(Assert.Single(bumps, m => m.CSSignature[1].IsInOut).IsAsyncByIsolation, "the isolated inout overload awaits its actor");
        Assert.False(Assert.Single(bumps, m => !m.CSSignature[1].IsInOut).IsAsync, "the plain overload must not take its inout sibling's isolation");

        var kinds = cls.Methods.Where(m => m.Name == "kind").ToList();
        Assert.True(Assert.Single(kinds, m => m.CSSignature[1].SwiftTypeSpec.ToString().Contains("Outer")).IsAsyncByIsolation,
            "the isolated overload awaits its actor");
        Assert.False(Assert.Single(kinds, m => m.CSSignature[1].SwiftTypeSpec.ToString().Contains("Other")).IsAsync,
            "an overload differing only in its parameter type's qualifier keeps its own isolation");

        var frees = module.Methods.Where(m => m.Name == "freeBump").ToList();
        Assert.True(Assert.Single(frees, m => m.CSSignature[1].IsInOut).IsAsyncByIsolation);
        var nonisolatedFree = Assert.Single(frees, m => !m.CSSignature[1].IsInOut);
        Assert.False(nonisolatedFree.IsAsync, "a nonisolated free function stays synchronous beside an isolated namesake");
        Assert.True(nonisolatedFree.IsNonisolated);
    }

    /// <summary>
    /// A subscript is isolated like a property. One isolated to a global actor, and an actor's
    /// instance subscript, read through an <c>await</c> from outside, so its getter is lifted to
    /// async (and the indexer refused, since a C# indexer has no async form); a <c>@MainActor</c>
    /// subscript stays synchronous with its main-actor flag, and a <c>nonisolated</c> one stays
    /// synchronous. Before, the producer recorded nothing for a subscript and every one bound as a
    /// synchronous indexer. Module-level variables now carry their isolation too.
    /// </summary>
    [SkippableFact]
    public void ParseModule_SubscriptAndModuleVariableIsolation_IsRecorded()
    {
        var facts = ProduceIsolationFacts("""
            // swift-module-flags: -module-name TestModule
            public class Grid {
              @TestModule.StorageActor public subscript(index: Swift.Int32) -> Swift.Int32 { get }
              @_Concurrency.MainActor public subscript(row row: Swift.Int32) -> Swift.Int32 { get }
            }
            public actor Pool {
              public subscript(index: Swift.Int32) -> Swift.Int32 { get }
              nonisolated public subscript(key key: Swift.Int32) -> Swift.Int32 { get }
            }
            @TestModule.StorageActor public var sharedLevel: Swift.Int32
            public let plainSeed: Swift.Int32
            """);

        var int32 = CreateNode(kind: "TypeNominal", name: "Int32", moduleName: "Swift", mangledName: "$ss5Int32V")
            with { PrintedName = "Swift.Int32" };
        Node Subscript(string owner, string printedName, string mangled)
        {
            var getter = CreateNode(kind: "Function", declKind: "Accessor", name: "subscript", mangledName: mangled + "ig",
                children: [int32, int32]) with { AccessorKind = "get" };
            return CreateNode(kind: "Subscript", declKind: "Subscript", name: "subscript", mangledName: mangled + "ip",
                children: [int32, int32]) with { PrintedName = printedName, Accessors = [getter] };
        }
        var grid = CreateNode(kind: "TypeDecl", declKind: "Class", name: "Grid", mangledName: "$s10TestModule4GridCN",
            children: new[]
            {
                Subscript("Grid", "subscript(_:)", "$s10TestModule4GridCys5Int32VAEc"),
                Subscript("Grid", "subscript(row:)", "$s10TestModule4GridC3rows5Int32VAF_tc"),
            });
        var pool = CreateNode(kind: "TypeDecl", declKind: "Class", name: "Pool", mangledName: "$s10TestModule4PoolCN",
            children: new[]
            {
                Subscript("Pool", "subscript(_:)", "$s10TestModule4PoolCys5Int32VAEc"),
                Subscript("Pool", "subscript(key:)", "$s10TestModule4PoolC3keys5Int32VAF_tc"),
            }) with { Conformances = [CreateConformanceNode("Actor", "$sScA")] };
        Node ModuleVariable(string name) => CreateNode(kind: "Var", declKind: "Var", name: name,
            mangledName: $"$s10TestModule{name.Length}{name}s5Int32Vvp", children: [int32])
            with { Accessors = [CreateNode(kind: "Accessor", declKind: "Accessor", name: "_",
                mangledName: $"$s10TestModule{name.Length}{name}s5Int32Vvg", children: [int32]) with { AccessorKind = "get" }] };

        var module = ParseModule([grid, pool, ModuleVariable("sharedLevel"), ModuleVariable("plainSeed")], facts);
        MethodDecl Getter(string type, string printedName) =>
            Assert.Single(Assert.Single(Assert.Single(module.Types, t => t.Name == type).Subscripts, s => s.PrintedName == printedName)
                .Accessors.OfType<GetAccessorDecl>()).Method;

        Assert.True(Getter("Grid", "subscript(_:)").IsAsyncByIsolation, "a subscript isolated to a global actor reads through it");
        var mainActor = Getter("Grid", "subscript(row:)");
        Assert.False(mainActor.IsAsync, "a @MainActor subscript stays synchronous");
        Assert.True(mainActor.IsMainActorIsolated, "and carries the flag its Debug guard reads");
        Assert.True(Getter("Pool", "subscript(_:)").IsAsyncByIsolation, "an actor's instance subscript reads through the actor");
        var nonisolated = Getter("Pool", "subscript(key:)");
        Assert.False(nonisolated.IsAsync, "a nonisolated subscript stays synchronous");
        Assert.True(nonisolated.IsNonisolated);

        Assert.True(Assert.Single(module.Properties, p => p.Name == "sharedLevel").IsActorIsolated);
        Assert.False(Assert.Single(module.Properties, p => p.Name == "plainSeed").IsActorIsolated);
    }

    /// <summary>
    /// The ABI can print a labelled subscript with its label erased (<c>subscript(_:)</c> for
    /// <c>subscript(bitAt:)</c>); the interface keys the subscript's isolation by its label. When
    /// the labels are recovered from the interface, the isolation is read under the recovered key
    /// too, so a <c>@MainActor</c> subscript keeps its flag and one isolated to a global actor is
    /// not bound as a synchronous indexer.
    /// </summary>
    [SkippableFact]
    public void ParseModule_SubscriptWithAnErasedAbiLabel_ReadsItsIsolationUnderTheRecoveredLabel()
    {
        var facts = ProduceIsolationFacts("""
            // swift-module-flags: -module-name TestModule
            public class Bits {
              @_Concurrency.MainActor public subscript(bitAt index: Swift.Int32) -> Swift.Int32 { get }
            }
            public class Bytes {
              @TestModule.StorageActor public subscript(byteAt index: Swift.Int32) -> Swift.Int32 { get }
            }
            """);

        var int32 = CreateNode(kind: "TypeNominal", name: "Int32", moduleName: "Swift", mangledName: "$ss5Int32V")
            with { PrintedName = "Swift.Int32" };
        Node Owner(string name, string mangled)
        {
            var getter = CreateNode(kind: "Function", declKind: "Accessor", name: "subscript", mangledName: mangled + "ig",
                children: [int32, int32]) with { AccessorKind = "get" };
            var subscript = CreateNode(kind: "Subscript", declKind: "Subscript", name: "subscript", mangledName: mangled + "ip",
                children: [int32, int32]) with { PrintedName = "subscript(_:)", Accessors = [getter] };
            return CreateNode(kind: "TypeDecl", declKind: "Class", name: name, mangledName: $"$s10TestModule{name.Length}{name}CN",
                children: new[] { subscript });
        }

        var module = ParseModule([Owner("Bits", "$s10TestModule4BitsC5bitAts5Int32VAF_tc"),
            Owner("Bytes", "$s10TestModule5BytesC6byteAts5Int32VAF_tc")], facts);
        MethodDecl Getter(string type) =>
            Assert.Single(Assert.Single(Assert.Single(module.Types, t => t.Name == type).Subscripts)
                .Accessors.OfType<GetAccessorDecl>()).Method;

        var mainActor = Getter("Bits");
        Assert.True(mainActor.IsMainActorIsolated, "the @MainActor subscript carries the flag its Debug guard reads");
        Assert.False(mainActor.IsAsync);
        Assert.True(Getter("Bytes").IsAsyncByIsolation, "a subscript isolated to a global actor reads through it");
    }

    /// <summary>
    /// The OS floor of a subscript whose ABI name drops its label is read under the label the
    /// interface gives it, as its labels and isolation are: under the ABI's <c>subscript(_:)</c>
    /// the floor misses and the subscript binds with none.
    /// </summary>
    [Fact]
    public void ParseModule_SubscriptWithAnErasedAbiLabel_ReadsItsFloorUnderTheRecoveredLabel()
    {
        var facts = SwiftInterfaceFacts.Empty with
        {
            SubscriptLabels = new Dictionary<string, List<string>> { ["Bits.subscript(bitAt:)"] = ["bitAt"] },
            AvailabilityAnnotations = new Dictionary<string, List<AvailabilityAnnotation>>
            {
                ["Bits.subscript(bitAt:)"] = [new AvailabilityAnnotation("iOS", "17.0", null, null, false, false, null, null)],
            },
        };
        var int32 = CreateNode(kind: "TypeNominal", name: "Int32", moduleName: "Swift", mangledName: "$ss5Int32V")
            with { PrintedName = "Swift.Int32" };
        var getter = CreateNode(kind: "Function", declKind: "Accessor", name: "subscript", mangledName: "$s10TestModule4BitsC5bitAts5Int32VAF_tcig",
            children: [int32, int32]) with { AccessorKind = "get" };
        var subscript = CreateNode(kind: "Subscript", declKind: "Subscript", name: "subscript", mangledName: "$s10TestModule4BitsC5bitAts5Int32VAF_tcip",
            children: [int32, int32]) with { PrintedName = "subscript(_:)", Accessors = [getter] };
        var bits = CreateNode(kind: "TypeDecl", declKind: "Class", name: "Bits", mangledName: "$s10TestModule4BitsCN",
            children: new[] { subscript });

        var module = ParseModule([bits], facts);
        var parsed = Assert.Single(Assert.Single(module.Types, t => t.Name == "Bits").Subscripts);

        Assert.Equal("17.0", Assert.Single(parsed.AvailabilityAnnotations!).IntroducedVersion);
        Assert.Equal("bitAt", Assert.Single(parsed.IndexParameters).Name);
    }

    private static SwiftInterfaceFacts ProduceIsolationFacts(string interfaceText)
    {
        var binaryPath = SwiftSyntaxInterfaceFactsProducer.TryLocateBinary();
        Skip.IfNot(binaryPath is not null && File.Exists(binaryPath),
            "SwiftInterfaceParser binary not found. Run `nuke compile` (or set SWIFT_INTERFACE_PARSER_PATH).");
        var interfacePath = Path.Combine(Path.GetTempPath(), $"ActorIsolation-{Guid.NewGuid()}.swiftinterface");
        File.WriteAllText(interfacePath, interfaceText);
        try
        {
            var produced = new SwiftSyntaxInterfaceFactsProducer(binaryPath!).Produce(interfacePath, NullLogger.Instance).Facts;
            return SwiftInterfaceFacts.Empty with
            {
                ActorIsolatedMembers = produced.ActorIsolatedMembers!,
                MainActorIsolatedMembers = produced.MainActorIsolatedMembers!,
                NonisolatedMembers = produced.NonisolatedMembers!,
                SubscriptLabels = produced.SubscriptLabels!,
            };
        }
        finally
        {
            File.Delete(interfacePath);
        }
    }

    #region Test Helpers

    private static Node CreateConformanceNode(string protocolName, string mangledName) =>
        CreateNode(kind: "Conformance", name: protocolName, moduleName: "Swift", mangledName: mangledName);

    private static ClassDecl ParseClass(Node node, SwiftInterfaceFacts? facts = null) =>
        Assert.IsType<ClassDecl>(Assert.Single(ParseModule(node, facts).Types));

    private static ModuleDecl ParseModule(Node node, SwiftInterfaceFacts? facts = null) => ParseModule([node], facts);

    private static ModuleDecl ParseModule(Node[] nodes, SwiftInterfaceFacts? facts = null)
    {
        var root = new ABIRootNode
        {
            ABIRoot = new RootNode { Kind = "Root", Name = "Root", PrintedName = "Root", Children = nodes }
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
