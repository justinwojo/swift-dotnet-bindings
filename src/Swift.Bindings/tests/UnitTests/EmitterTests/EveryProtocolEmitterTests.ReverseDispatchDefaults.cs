#nullable enable
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Reverse dispatch of requirements Swift gives a protocol-extension default: the planner's
/// verdicts, and the Swift witness that asks C# before calling it and otherwise runs Swift's default
/// through a forwarding type, or does nothing for a void member whose default is out of reach.
/// </summary>
public partial class EveryProtocolEmitterTests
{
    private static ProtocolExtensionDefaultsIndex IndexFor(string protocolName, params ProtocolExtensionMethodDecl[] defaults)
    {
        var extensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>
        {
            [$"TestModule.{protocolName}"] = defaults.ToList(),
        };
        return new ProtocolExtensionDefaultsIndex(extensionMethods, new List<ProtocolDecl>());
    }

    private static ProtocolExtensionMethodDecl ExtensionDefault(string name, string printedName, string rawSignature,
        bool isStatic = false, List<string>? whereConstraints = null) => new()
    {
        ProtocolQualifiedName = "",
        MethodName = name,
        PrintedName = printedName,
        RawSignature = rawSignature,
        ReturnsSelf = false,
        IsMainActorIsolated = false,
        IsStatic = isStatic,
        IsProperty = false,
        HasSetter = false,
        IsDeprecated = false,
        IsMutating = false,
        WhereConstraints = whereConstraints ?? new List<string>(),
    };

    /// <summary>
    /// A delegate protocol with one required void callback, one defaulted void callback and one
    /// defaulted value-returning requirement.
    /// </summary>
    private static ProtocolDecl DelegateProtocol(string name)
    {
        var protocol = CreateSimpleProtocol(name);
        protocol.Methods.Add(CreateMethodDeclWithParam("began", "tag", "Swift.Int32"));
        protocol.Methods.Add(CreateMethodDeclWithParam("progressed", "value", "Swift.Int32"));
        protocol.Methods.Add(CreateMethodReturning("scale", "Swift.Int32"));
        return protocol;
    }

    private static ProtocolExtensionDefaultsIndex DelegateDefaults(string name) => IndexFor(name,
        ExtensionDefault("progressed", "progressed(value:)", "public func progressed(value: Swift.Int32)"),
        ExtensionDefault("scale", "scale()", "public func scale() -> Swift.Int32"));

    [Fact]
    public void Planner_DefaultedRequirementsOfAForwardableProtocol_AreBoxed()
    {
        var protocol = DelegateProtocol("Forwardable");

        var plan = ReverseDispatchDefaults.Build(protocol, _typeDatabase, DelegateDefaults("Forwardable"));

        Assert.Null(plan.ForwardingTypeRefusal);
        Assert.Collection(plan.Requirements,
            r => { Assert.Equal(0, r.Ordinal); Assert.Equal("progressed", r.Member.Name); Assert.Equal(DefaultedRequirementVerdict.Boxed, r.Verdict); },
            r => { Assert.Equal(1, r.Ordinal); Assert.Equal("scale", r.Member.Name); Assert.Equal(DefaultedRequirementVerdict.Boxed, r.Verdict); });
        // The required callback has no default and is not a candidate.
        Assert.Null(plan.Find(protocol.Methods[0]));
    }

    [Fact]
    public void Planner_RequirementsCarryingTheProtocolSelfParameter_AreStillForwardable()
    {
        // Every protocol requirement carries the protocol's Self parameter (depth 0) in its generic
        // signature; only a member that is generic in its own right (or spells Self in its
        // signature) keeps the forwarding type from being written.
        var protocol = DelegateProtocol("SelfParameter");
        foreach (var method in protocol.Methods)
            method.GenericParameters.Add(new GenericArgumentDecl("τ_0_0", "Self",
                new List<GenericParameterConformance>(), new List<GenericParameterConformance>()));

        var plan = ReverseDispatchDefaults.Build(protocol, _typeDatabase, DelegateDefaults("SelfParameter"));

        Assert.Null(plan.ForwardingTypeRefusal);
        Assert.All(plan.Requirements, r => Assert.Equal(DefaultedRequirementVerdict.Boxed, r.Verdict));
    }

    [Fact]
    public void Planner_KeywordLabel_MatchesTheExtensionDefaultAsSwiftSpellsIt()
    {
        // The parser escapes a keyword label (`for` arrives as `_for`); the interface reader keys the
        // extension member as Swift spells it, `label(for:)`.
        var protocol = CreateSimpleProtocol("KeywordLabel");
        var label = CreateMethodDeclWithParam("label", "_for", "Swift.Int32");
        label.CSSignature[1].OriginalSwiftName = "for";
        protocol.Methods.Add(label);
        var index = IndexFor("KeywordLabel", ExtensionDefault("label", "label(for:)", "public func label(for: Swift.Int32)"));
        // The interface emits the requirement as a default member through the phantom-default path
        // (a conformer in the module lacks it), which keys it by the escaped label; the planner must
        // still find the Swift default.
        var moduleDecl = ProtocolExtensionDefaultsIndexTests.CreateModuleDeclWithTypes("TestModule");
        moduleDecl.Protocols.Add(protocol);
        moduleDecl.Types.Add(ProtocolExtensionDefaultsIndexTests.CreateClassDeclWithConformance("Conformer", moduleDecl, "KeywordLabel"));
        index.DetectPhantomDefaults(moduleDecl, _typeDatabase);

        var plan = ReverseDispatchDefaults.Build(protocol, _typeDatabase, index);

        var requirement = Assert.Single(plan.Requirements);
        Assert.Equal(DefaultedRequirementVerdict.Boxed, requirement.Verdict);
    }

    [Theory]
    [InlineData("<τ_0_0 : ObjectiveC.NSObjectProtocol>", true, null)]
    [InlineData("<τ_0_0 : Foundation.NSCoding>", false, "NSCoding")]
    public void Planner_ObjectiveCRootInTheGenericSignature_DecidesTheForwardingTypeBase(
        string signature, bool expectNSObject, string? refusedRoot)
    {
        // `protocol P: NSObjectProtocol` parses with the root in the generic signature, not the
        // inherited-protocol list. NSObjectProtocol needs an NSObject base; any other root refuses.
        var protocol = DelegateProtocol("ObjCRooted");
        protocol.GenericSignature = signature;

        var plan = ReverseDispatchDefaults.Build(protocol, _typeDatabase, DelegateDefaults("ObjCRooted"));

        Assert.Equal(expectNSObject, plan.ForwardingTypeIsNSObject);
        if (refusedRoot == null)
            Assert.Null(plan.ForwardingTypeRefusal);
        else
            Assert.Contains(refusedRoot, plan.ForwardingTypeRefusal);
    }

    [Fact]
    public void Planner_ProtocolWithASubscript_RefusesTheForwardingType_VoidIsNoOpValueIsRefused()
    {
        var protocol = DelegateProtocol("WithSubscript");
        protocol.Subscripts.Add(IndexSubscript(protocol));

        var plan = ReverseDispatchDefaults.Build(protocol, _typeDatabase, DelegateDefaults("WithSubscript"));

        Assert.Contains("subscript", plan.ForwardingTypeRefusal);
        Assert.Collection(plan.Requirements,
            r => Assert.Equal(DefaultedRequirementVerdict.VoidNoOp, r.Verdict),
            r => Assert.Equal(DefaultedRequirementVerdict.RefusedValue, r.Verdict));
        Assert.All(plan.Requirements, r => Assert.NotNull(r.Reason));
    }

    [Fact]
    public void Planner_DefaultThatIsNotAnUnconstrainedInstanceMember_IsNotBoxed()
    {
        // A forwarding type that conforms to the protocol alone is only guaranteed to pick up a
        // default written in an unconstrained extension of the protocol itself.
        var protocol = DelegateProtocol("Constrained");
        var index = IndexFor("Constrained",
            ExtensionDefault("progressed", "progressed(value:)", "public func progressed(value: Swift.Int32)"),
            ExtensionDefault("scale", "scale()", "public func scale() -> Swift.Int32",
                whereConstraints: new List<string> { "Self : AnyObject" }));

        var plan = ReverseDispatchDefaults.Build(protocol, _typeDatabase, index);

        var scale = Assert.Single(plan.Requirements, r => r.Member.Name == "scale");
        Assert.Equal(DefaultedRequirementVerdict.RefusedValue, scale.Verdict);
        var progressed = Assert.Single(plan.Requirements, r => r.Member.Name == "progressed");
        Assert.Equal(DefaultedRequirementVerdict.Boxed, progressed.Verdict);
    }

    [Fact]
    public void Planner_StaticExtensionMember_IsNotTheDefaultOfAnInstanceRequirement()
    {
        // A static `scale()` in an extension cannot witness the instance requirement `scale()`: the
        // requirement has no default (the interface declares it abstract, as ProtocolHandler reads the
        // same index), so it is not a defaulted requirement of the plan at all.
        var protocol = DelegateProtocol("StaticOnly");
        var index = IndexFor("StaticOnly",
            ExtensionDefault("progressed", "progressed(value:)", "public func progressed(value: Swift.Int32)"),
            ExtensionDefault("scale", "scale()", "public func scale() -> Swift.Int32", isStatic: true));

        var plan = ReverseDispatchDefaults.Build(protocol, _typeDatabase, index);

        Assert.DoesNotContain(plan.Requirements, r => r.Member.Name == "scale");
        var progressed = Assert.Single(plan.Requirements, r => r.Member.Name == "progressed");
        Assert.Equal(DefaultedRequirementVerdict.Boxed, progressed.Verdict);
    }

    [Fact]
    public void Planner_ExtensionOverloadSharingOnlyNameAndLabels_IsNotTheDefault()
    {
        // The extension's scale() returns a different type: it is an overload, not the default, and a
        // forwarding type that relied on it would not conform. The index matches it by its return
        // type too, so scale() is not a defaulted requirement of the plan at all.
        var protocol = DelegateProtocol("Overloaded");
        var index = IndexFor("Overloaded",
            ExtensionDefault("progressed", "progressed(value:)", "public func progressed(value: Swift.Int32)"),
            ExtensionDefault("scale", "scale()", "public func scale() -> Swift.Int64"));

        var plan = ReverseDispatchDefaults.Build(protocol, _typeDatabase, index);

        Assert.DoesNotContain(plan.Requirements, r => r.Member.Name == "scale");
        Assert.Equal(DefaultedRequirementVerdict.Boxed,
            Assert.Single(plan.Requirements, r => r.Member.Name == "progressed").Verdict);
    }

    [Theory]
    [InlineData("public func scale() throws -> Swift.Int32", false)]
    [InlineData("public func scale() -> Swift.Int32", true)]
    public void Planner_ExtensionMemberWithAnEffectTheRequirementLacks_IsNotTheDefault(string signature, bool mutating)
    {
        // A throwing or mutating member cannot witness a requirement that neither throws nor mutates.
        var protocol = DelegateProtocol("Effectful");
        var member = ExtensionDefault("scale", "scale()", signature);
        member.IsMutating = mutating;
        var index = IndexFor("Effectful",
            ExtensionDefault("progressed", "progressed(value:)", "public func progressed(value: Swift.Int32)"),
            member);

        var plan = ReverseDispatchDefaults.Build(protocol, _typeDatabase, index);

        Assert.Equal(DefaultedRequirementVerdict.RefusedValue,
            Assert.Single(plan.Requirements, r => r.Member.Name == "scale").Verdict);
    }

    [Fact]
    public void Planner_DefaultedRequirementWhoseWitnessNeverReachesCSharp_IsRefused()
    {
        // A requirement taking a closure reverse dispatch cannot carry keeps its slot but gets no
        // callback, so its witness never asks C#. Its default is reported unreachable, not boxed.
        var protocol = DelegateProtocol("ClosureTaking");
        var handler = CreateMethodDeclWithParam("observe", "handler", "Swift.Int32");
        handler.CSSignature[1].SwiftTypeSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new List<TypeSpec> { new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty) }),
            TupleTypeSpec.Empty);
        protocol.Methods.Add(handler);
        var index = IndexFor("ClosureTaking",
            ExtensionDefault("observe", "observe(handler:)", "public func observe(handler: (() -> ()) -> ())"));

        var plan = ReverseDispatchDefaults.Build(protocol, _typeDatabase, index);

        var observe = Assert.Single(plan.Requirements, r => r.Member.Name == "observe");
        Assert.NotEqual(DefaultedRequirementVerdict.Boxed, observe.Verdict);
        Assert.Contains("closure", observe.Reason);
    }

    [Fact]
    public void Planner_ProtocolWithAssociatedTypes_HasNoPlan()
    {
        // Such a protocol gets no proxy, so nothing on the C# side could answer the witness's query.
        var protocol = DelegateProtocol("WithAssociatedType");
        protocol.AssociatedTypes.Add(new AssociatedTypeDecl { Name = "Element" });

        var plan = ReverseDispatchDefaults.Build(protocol, _typeDatabase, DelegateDefaults("WithAssociatedType"));

        Assert.True(plan.IsEmpty);
    }

    [Fact]
    public void Witness_BoxedRequirement_AsksCSharpAndRunsTheSwiftDefaultThroughAForwardingType()
    {
        var protocol = DelegateProtocol("Boxing");
        var context = new ModuleEmissionContext { ExtensionDefaultsIndex = DelegateDefaults("Boxing") };
        var emitter = new EveryProtocolEmitter(_typeDatabase, NullLogger.Instance, "TestModule", context);

        var output = Emit(emitter, protocol);

        // One forwarding type per defaulted requirement, conforming to the protocol and forwarding
        // every OTHER requirement to the C# conformer.
        Assert.Contains("fileprivate final class _SBDefault_TestModule_Boxing_0: TestModule.Boxing", output);
        Assert.Contains("fileprivate final class _SBDefault_TestModule_Boxing_1: TestModule.Boxing", output);
        var forwarder0 = Slice(output, "class _SBDefault_TestModule_Boxing_0", "class _SBDefault_TestModule_Boxing_1");
        Assert.Contains("_sbInner.began(", forwarder0);
        Assert.Contains("_sbInner.scale(", forwarder0);
        Assert.DoesNotContain("_sbInner.progressed(", forwarder0);

        // The witness asks the registered query before touching its vtable slot.
        var witness = Slice(output, "public func scale()", "}\n    \n");
        var ask = witness.IndexOf("__sbImplements(", StringComparison.Ordinal);
        var callCSharp = witness.IndexOf("func_scale", StringComparison.Ordinal);
        Assert.True(ask >= 0 && callCSharp > ask, witness);
        Assert.Contains("_SBDefault_TestModule_Boxing_1(self)", witness);

        // The required callback is called unconditionally, as before.
        var began = Slice(output, "public func began(", "}\n    \n");
        Assert.DoesNotContain("__sbImplements", began);

        // The query is registered through one C entry point, and both ordinals are recorded handled.
        Assert.Contains("@_cdecl(\"SBW_TestModule_Boxing_SetDefaultsQuery\")", output);
        Assert.Equal(new[] { 0, 1 }, context.GetReverseDispatchDefaultsHandled("TestModule.Boxing").OrderBy(i => i));
    }

    [Fact]
    public void ForwardingType_RequirementLiftedByTheProtocolsActor_ForwardsItSynchronously()
    {
        // A requirement of a global-actor protocol is synchronous as Swift declares it, and the
        // forwarding type shares the protocol's actor: an `async` witness would not witness it, and
        // `await _sbInner.began(tag)` could run a same-named async extension member instead.
        var protocol = DelegateProtocol("IsolatedBoxing");
        var began = protocol.Methods[0];
        began.IsAsync = true;
        began.IsAsyncByIsolation = true;
        var context = new ModuleEmissionContext { ExtensionDefaultsIndex = DelegateDefaults("IsolatedBoxing") };
        var emitter = new EveryProtocolEmitter(_typeDatabase, NullLogger.Instance, "TestModule", context);

        var output = Emit(emitter, protocol);

        var forwarder = Slice(output, "class _SBDefault_TestModule_IsolatedBoxing_0", "class _SBDefault_TestModule_IsolatedBoxing_1");
        var forwardedBegan = Slice(forwarder, "func began(", "}\n");
        Assert.DoesNotContain("async", forwardedBegan);
        Assert.DoesNotContain("await", forwardedBegan);
        Assert.Contains("_sbInner.began(", forwardedBegan);
    }

    [Fact]
    public void Witness_UnreachableDefault_VoidReturnsWhenNotImplemented_ValueIsNotHandled()
    {
        var protocol = DelegateProtocol("Unreachable");
        protocol.Subscripts.Add(IndexSubscript(protocol));
        var context = new ModuleEmissionContext { ExtensionDefaultsIndex = DelegateDefaults("Unreachable") };
        var emitter = new EveryProtocolEmitter(_typeDatabase, NullLogger.Instance, "TestModule", context);

        var output = Emit(emitter, protocol);

        Assert.DoesNotContain("_SBDefault_", output);
        var progressed = Slice(output, "public func progressed(", "}\n    \n");
        Assert.Contains("__sbImplements(", progressed);
        Assert.Contains("return", progressed);
        // The value-returning requirement is left to the C# side, which refuses an implementation that
        // omits it before Swift can call it.
        Assert.Equal(new[] { 0 }, context.GetReverseDispatchDefaultsHandled("TestModule.Unreachable"));
    }

    [Fact]
    public void Proxy_ChildOfAProtocolWithARefusedDefault_RunsTheAncestorsRefusalWhenWrapping()
    {
        // A C# implementation of the child interface implements the parent's too, and Swift calls
        // the parent's requirements through the parent's witnesses. Wrapping it through the child
        // proxy must run the parent's refusal, or an omitted value requirement reaches the
        // interface's throwing body from a Swift callback.
        var parent = DelegateProtocol("Parent");
        parent.Subscripts.Add(IndexSubscript(parent));
        var child = CreateSimpleProtocol("Child");
        child.Methods.Add(CreateMethodDeclWithParam("ended", "tag", "Swift.Int32"));
        child.InheritedProtocols.Add(new NamedTypeSpec("TestModule.Parent"));
        var moduleDecl = ProtocolExtensionDefaultsIndexTests.CreateModuleDeclWithTypes("TestModule");
        moduleDecl.Protocols.Add(parent);
        moduleDecl.Protocols.Add(child);
        parent.ModuleDecl = moduleDecl;
        child.ModuleDecl = moduleDecl;
        var context = new ModuleEmissionContext { ExtensionDefaultsIndex = DelegateDefaults("Parent") };
        context.MarkEveryProtocolCarrierEmitted();
        foreach (var key in new[] { "TestModule.Parent", "TestModule.Child" })
        {
            context.RecordConformanceDecision(key, emitted: true, skipReason: null);
            context.MarkSetVtableEmitted(key);
        }

        var childProxy = EmitProxy(child, context);
        var parentProxy = EmitProxy(parent, context);

        Assert.Contains("ParentProxy.__SBRefuseUnreachableDefaults(implementation);", childProxy);
        Assert.Contains("internal static void __SBRefuseUnreachableDefaults(IParent implementation)", parentProxy);
        // The child has no defaulted requirement of its own, so it declares no refusal.
        Assert.DoesNotContain("static void __SBRefuseUnreachableDefaults", childProxy);
    }

    [Fact]
    public void Proxy_ChildOfAProtocolFromAnotherModule_RunsTheParentsRegisteredRefusalWhenWrapping()
    {
        // The child's wrapper writes the parent's witnesses, and they call C# for every member, so
        // no omitted parent default can run. The parent's binding registers its refusal; the child
        // runs it for the parent interface before it hands the implementation to Swift.
        var dependency = ProtocolExtensionDefaultsIndexTests.CreateModuleDeclWithTypes("DepModule");
        var parent = DelegateProtocol("Parent");
        parent.ModuleDecl = dependency;
        dependency.Protocols.Add(parent);
        var moduleDecl = ProtocolExtensionDefaultsIndexTests.CreateModuleDeclWithTypes("TestModule");
        moduleDecl.DependencyProtocols["DepModule"] = new List<ProtocolDecl> { parent };
        var child = CreateSimpleProtocol("Child");
        child.Methods.Add(CreateMethodDeclWithParam("ended", "tag", "Swift.Int32"));
        child.InheritedProtocols.Add(new NamedTypeSpec("DepModule.Parent"));
        child.ModuleDecl = moduleDecl;
        moduleDecl.Protocols.Add(child);
        var childContext = new ModuleEmissionContext { ExtensionDefaultsIndex = IndexFor("Child") };
        childContext.MarkEveryProtocolCarrierEmitted();
        childContext.RecordConformanceDecision("TestModule.Child", emitted: true, skipReason: null);
        childContext.MarkSetVtableEmitted("TestModule.Child");
        var parentContext = new ModuleEmissionContext { ExtensionDefaultsIndex = DelegateDefaults("Parent") };
        parentContext.MarkEveryProtocolCarrierEmitted();
        parentContext.RecordConformanceDecision("TestModule.Parent", emitted: true, skipReason: null);
        parentContext.MarkSetVtableEmitted("TestModule.Parent");

        var childProxy = EmitProxy(child, childContext);
        // The interface emitted both defaulted requirements as default members.
        var parentProxy = EmitProxy(parent, parentContext, new Dictionary<BaseDecl, DefaultedMemberSignature>
        {
            [parent.Methods[1]] = new("void", "Progressed", "int value", IsProperty: false, HasGetter: false),
            [parent.Methods[2]] = new("int", "Scale", "", IsProperty: false, HasGetter: false),
        });

        Assert.Matches(@"global::Swift\.Runtime\.InheritedDefaultsRefusal\.Refuse<[\w.:]*IParent>\(implementation\);", childProxy);
        Assert.DoesNotContain("InheritedDefaultsRefusal.Register<", childProxy);
        Assert.Contains("global::Swift.Runtime.InheritedDefaultsRefusal.Register<IParent>(", parentProxy);
        Assert.Contains("s_sbDefaultedRequirements.ThrowIfAnyNotImplemented(implementation, s_sbDefaultedRequirementNames)", parentProxy);
    }

    [Fact]
    public void Proxy_GrandchildOfAProtocolFromAnotherModule_RunsTheParentsRegisteredRefusalWhenWrapping()
    {
        // Leaf : LocalChild : DepModule.Parent. Wrapping a Leaf implementation hands Swift the
        // dependency's requirements too, so the leaf runs the dependency's check even though the
        // other-module edge belongs to its local parent.
        var dependency = ProtocolExtensionDefaultsIndexTests.CreateModuleDeclWithTypes("DepModule");
        var parent = DelegateProtocol("Parent");
        parent.ModuleDecl = dependency;
        dependency.Protocols.Add(parent);
        var moduleDecl = ProtocolExtensionDefaultsIndexTests.CreateModuleDeclWithTypes("TestModule");
        moduleDecl.DependencyProtocols["DepModule"] = new List<ProtocolDecl> { parent };
        var localChild = CreateSimpleProtocol("LocalChild");
        localChild.Methods.Add(CreateMethodDeclWithParam("ended", "tag", "Swift.Int32"));
        localChild.InheritedProtocols.Add(new NamedTypeSpec("DepModule.Parent"));
        localChild.ModuleDecl = moduleDecl;
        var leaf = CreateSimpleProtocol("Leaf");
        leaf.Methods.Add(CreateMethodDeclWithParam("closed", "tag", "Swift.Int32"));
        leaf.InheritedProtocols.Add(new NamedTypeSpec("TestModule.LocalChild"));
        leaf.ModuleDecl = moduleDecl;
        moduleDecl.Protocols.Add(localChild);
        moduleDecl.Protocols.Add(leaf);
        var context = new ModuleEmissionContext { ExtensionDefaultsIndex = IndexFor("Leaf") };
        context.MarkEveryProtocolCarrierEmitted();
        foreach (var key in new[] { "TestModule.LocalChild", "TestModule.Leaf" })
        {
            context.RecordConformanceDecision(key, emitted: true, skipReason: null);
            context.MarkSetVtableEmitted(key);
        }

        var leafProxy = EmitProxy(leaf, context);

        Assert.Equal(1, EmitterTestHelpers.CountOccurrences(leafProxy, "InheritedDefaultsRefusal.Refuse<"));
        Assert.Matches(@"global::Swift\.Runtime\.InheritedDefaultsRefusal\.Refuse<[\w.:]*IParent>\(implementation\);", leafProxy);
    }

    private string EmitProxy(ProtocolDecl protocol, ModuleEmissionContext context,
        IReadOnlyDictionary<BaseDecl, DefaultedMemberSignature>? defaultedMembers = null)
    {
        var stringWriter = new StringWriter();
        new ProtocolProxyEmitter(_typeDatabase, NullLogger.Instance, "TestModule", context) { DefaultedMemberSignatures = defaultedMembers }
            .EmitProxyClass(new CSharpWriter(stringWriter), protocol);
        return stringWriter.ToString().Replace("\r\n", "\n");
    }

    private static SubscriptDecl IndexSubscript(ProtocolDecl protocol)
    {
        var getter = CreateMethodDeclWithParam("subscript_get", "slot", "Swift.Int32");
        getter.CSSignature[0].SwiftTypeSpec = new NamedTypeSpec("Swift.Int32");
        return new SubscriptDecl
        {
            Name = "subscript",
            ReturnTypeSpec = new NamedTypeSpec("Swift.Int32"),
            IndexParameters = new List<ArgumentDecl> { getter.CSSignature[1] },
            IsStatic = false,
            Accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getter } },
            MangledName = "$s10TestModule1PPys5Int32VAEcig",
            ParentDecl = protocol,
            ModuleDecl = null,
        };
    }

    private static string Emit(EveryProtocolEmitter emitter, ProtocolDecl protocol)
    {
        var stringWriter = new StringWriter();
        emitter.EmitProtocolExtension(new SwiftWriter(stringWriter), protocol);
        return stringWriter.ToString().Replace("\r\n", "\n");
    }

    private static string Slice(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"'{start}' not found in:\n{text}");
        var to = text.IndexOf(end, from + start.Length, StringComparison.Ordinal);
        return to < 0 ? text[from..] : text[from..to];
    }
}
