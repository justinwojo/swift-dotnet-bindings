// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

public partial class ProtocolProxyEmitter
{
    /// <summary>
    /// Whether the emitted C# interface actually declares the requirement identified by
    /// <paramref name="methodKey"/> — the single fact every site that emits a proxy member
    /// referencing that requirement must derive from.
    ///
    /// <para>
    /// The skip sets are populated by the interface emitter and mean different things, which is
    /// why membership cannot be read off either one alone. A key in <c>_skippedMethodKeys</c> was
    /// dropped from the interface, EXCEPT when it is also in <c>_closureSkippedMethodKeys</c>:
    /// those requirements ARE declared, and the proxy owes them a NotSupported stub. Reading only
    /// "was it skipped?" therefore drops declared members (CS0535); assuming every requirement is
    /// declared emits references to members that never existed (CS1061). Both failures are the
    /// same defect — a proxy member set derived from something other than what the interface
    /// actually declared.
    /// </para>
    ///
    /// <para>
    /// An <c>@objc optional</c> requirement is the third shape, and it is why this takes the decl
    /// rather than just the key: the interface emitter adds its key to <c>_skippedMethodKeys</c>
    /// (it emits no witness dispatch) while still declaring it as a no-op default interface
    /// method, and never records it in <c>_closureSkippedMethodKeys</c>. Keyed off the sets alone
    /// it reads as undeclared, which is the opposite of the truth. Callers happen to pre-skip
    /// <c>IsObjCOptional</c> today, so answering from the decl changes nothing now — but a helper
    /// whose whole purpose is being the one oracle must not owe its correctness to every caller
    /// remembering a case it doesn't handle.
    /// </para>
    /// </summary>
    private bool InterfaceDeclaresMethod(MethodDecl method, string methodKey)
        => method.IsObjCOptional
            || !_skippedMethodKeys.Contains(methodKey)
            || _closureSkippedMethodKeys.Contains(methodKey);

    private void EmitInterfaceImplementation(CSharpWriter writer, ProtocolDecl protocolDecl, string interfaceName, WitnessDispatchEmitter dispatchEmitter)
    {
        writer.WriteLine("#region Interface Implementation");
        writer.WriteLine();

        // Track emitted members to avoid duplicates
        var emittedMembers = new HashSet<string>();

        // Properties (skip static properties - they're not part of the interface)
        foreach (var property in protocolDecl.Properties)
        {
            if (property.IsStatic)
                continue;
            // Each requirement's implementation is attributed to the requirement, as its interface
            // member is, so a C# diagnostic here withdraws that requirement rather than the module.
            using var propertyScope = writer.BeginFragment(FragmentOwners.ForDecl(property));
            if (emittedMembers.Add($"property:{property.Name}"))
            {
                if (_skippedPropertyNames.Contains(property.Name))
                {
                    // Closure-skipped properties are now in the interface — emit NotSupported stub
                    if (_closureSkippedPropertyNames.Contains(property.Name))
                        EmitNotSupportedPropertyStub(writer, property);
                    continue;
                }
                EmitPropertyImplementation(writer, property, protocolDecl, dispatchEmitter);
            }
        }

        // Subscripts (as indexers) - skip static subscripts
        int subscriptIndex = 0;
        foreach (var subscript in protocolDecl.Subscripts)
        {
            if (subscript.IsStatic)
                continue;
            using var subscriptScope = writer.BeginFragment(FragmentOwners.ForDecl(subscript));
            var key = $"subscript:{subscriptIndex}";
            if (emittedMembers.Add(key))
            {
                // Skip subscripts that the interface skipped due to AnyType generic args
                if (_skippedSubscriptIndices.Contains(subscriptIndex))
                {
                    subscriptIndex++;
                    continue;
                }
                EmitSubscriptImplementation(writer, subscript, protocolDecl, subscriptIndex);
            }
            subscriptIndex++;
        }

        // Collect emitted C# property names for method/property collision detection.
        // Use the canonical cached set populated by ProtocolHandler / InterfacePropertyNamePrecomputer
        // so the proxy's view matches what the interface actually emits. The canonical set
        // includes BOTH instance properties (closure-stub or otherwise) AND static abstract
        // property names — both produce real C# members on the proxy class (instance via the
        // interface contract, static via EmitStaticAbstractStubs below) and either can collide
        // with an instance method's projected name (e.g., a `static var Foo` plus instance
        // `func foo(...)` forces the method to emit as `FooMethod`).
        var protoQualifiedName = protocolDecl.SwiftTypeName?.ModuleQualifiedName
                               ?? $"{protocolDecl.ModuleDecl?.Name ?? "Unknown"}.{protocolDecl.Name}";
        var canonicalPropertyNames = _emissionContext.GetInterfacePropertyNames(protoQualifiedName);
        HashSet<string> emittedCSharpPropertyNames;
        if (canonicalPropertyNames != null)
        {
            emittedCSharpPropertyNames = new HashSet<string>(canonicalPropertyNames);
        }
        else
        {
            // Defensive fallback: the prepass populates the cache for every protocol in the
            // module, so this branch should not trigger in practice. Mirror the canonical
            // construction (instance + static), not the previous instance-only approximation.
            emittedCSharpPropertyNames = new HashSet<string>();
            foreach (var property in protocolDecl.Properties)
            {
                if (property.IsStatic)
                {
                    if (_staticAbstractPropertyNames.Contains(property.Name))
                        emittedCSharpPropertyNames.Add(NameProvider.GetPropertyName(property));
                }
                else if (!_skippedPropertyNames.Contains(property.Name) || _closureSkippedPropertyNames.Contains(property.Name))
                {
                    emittedCSharpPropertyNames.Add(NameProvider.GetPropertyName(property));
                }
            }
        }

        // Methods - track by signature to handle overloads.
        // Value carries the originally-emitted MethodDecl so the inherited-walk pass can
        // compare projected return types and emit a covariant-return forwarder when a child
        // protocol refines a base protocol's return type (CS0738 fix).
        int methodIndex = 0;
        var methodIndices = new Dictionary<string, int>();
        // Member-emission dedup, keyed on the PROJECTED requirement key (GetMethodSignatureKey).
        // SEPARATE from methodIndices (keyed on the raw slotKey): the index must advance per raw
        // requirement to stay in producer lockstep, but the C# member must collapse AnyType-
        // degrading overloads to one emission. See the note at the dedup site below.
        var emittedMethodSignatureKeys = new HashSet<string>();
        var emittedCSharpKeys = new Dictionary<string, MethodDecl>();
        foreach (var method in protocolDecl.Methods)
        {
            using var methodScope = writer.BeginFragment(FragmentOwners.ForDecl(method));
            // EffectiveRawKey: a label-only-overload sibling keys on its label-INCLUSIVE slot key (so both
            // siblings emit their interface impl and the skip-set lookup matches ProtocolHandler), every
            // other method on the unchanged label-erased signature key (AnyType-collapse preserved).
            // Computed once, above the eligibility fork, so every "did this requirement survive into the
            // interface?" lookup in this loop reads the same key and no path can derive its own.
            var methodKey = ProtocolMethodDisambiguator.EffectiveRawKey(method, protocolDecl, _typeDatabase);

            // Shared eligibility predicate — must mirror the Swift wrapper and the P/Invoke decl
            // walk so the index threaded into EmitMethodImplementation (and thus the SBW call
            // site) matches the symbol the wrapper actually exported. @objc-optional methods
            // consume no index; the interface satisfies them via a default no-op.
            if (!WitnessDispatchEmitter.IsMethodWitnessDispatchEligible(method, protocolDecl))
            {
                // A mixed-generic protocol's witness dispatch is suppressed wholesale at the
                // ModuleHandler level — no SBW_ accessor is exported for ANY member — so the
                // producer walk never runs and there is no index to keep in lockstep here. When
                // the C# interface DOES declare this instance method, dropping it would leave
                // the proxy unimplemented (CS0535), so degrade it to an SB0003 NotSupported
                // stub, mirroring the property path's throwing-body fallthrough. Other
                // ineligible members keep dropping through: @objc-optional methods are DIM
                // no-ops on the interface, and static methods get their throwing stub from
                // EmitStaticAbstractStubs below.
                //
                // InterfaceDeclaresMethod is load-bearing, not belt-and-braces: witness-dispatch
                // ineligibility is decided for the protocol as a WHOLE (every member of a mixed
                // generic protocol lands here), whereas interface membership is decided PER
                // MEMBER by the requirement gate. A member the gate dropped for its own,
                // unrelated reason — an unresolved method-generic argument collapsing to
                // AnyType, say — is absent from the interface, so stubbing it here would emit a
                // body referencing a member that was never declared (CS1061). Deriving both the
                // stub decision and the implementation decision below from this one predicate is
                // what keeps the proxy's member set equal to the interface's.
                if (!method.IsConstructor
                    && method.MethodType != MethodType.Static
                    && !method.IsObjCOptional
                    && InterfaceDeclaresMethod(method, methodKey)
                    && EveryProtocolEmitter.IsMixedGenericProtocol(protocolDecl))
                {
                    var mixedGenericKey = ProtocolMethodDisambiguator.EffectiveProjectedKey(method, protocolDecl, _typeDatabase, emittedCSharpPropertyNames);
                    if (emittedCSharpKeys.TryAdd(mixedGenericKey, method))
                    {
                        const string mixedGenericReason =
                            "this protocol mixes generic and non-generic requirements and cannot be dispatched through a protocol proxy";
                        EmitNotSupportedMethodStub(writer, method, protocolDecl, mixedGenericReason, emittedCSharpPropertyNames);
                        // Same degradation as the non-dispatchable path below: declared on the
                        // interface, unusable through the proxy. Recorded here rather than inside
                        // the stub emitter because the other caller's degradation is already
                        // recorded upstream, where the closure-specific reason is in scope.
                        ReportCollector.RecordMemberDegraded(
                            method, protocolDecl, SkipReason.ProtocolWitnessNotDispatchable, mixedGenericReason);
                    }
                }
                continue;
            }
            // @objc optional methods are no-op DIM defaults on the interface (ProtocolHandler),
            // so the proxy needn't implement them and they get no witness accessor. The producer
            // (WitnessDispatchEmitter) skips them BEFORE the index increment; mirror that here so
            // a following required method keeps the producer's accessor index.
            if (method.IsObjCOptional)
                continue;

            // Two distinct keys, intentionally: the SBW slot index is allocated on the SWIFT-domain
            // requirement key (slotKey) so it tracks the producer walk and the P/Invoke decl walk —
            // an AnyType-collapsed overload pair stays two indices, not one, and a disambiguated
            // label-only pair is SPLIT into two indices via EffectiveWitnessSlotKey (matching the other
            // two forward walks). The skip-set lookups below use the projected C# key (methodKey),
            // because ProtocolHandler populates _skippedMethodKeys / _closureSkippedMethodKeys with
            // ProtocolSignatureHelper.GetMethodSignatureKey.
            var slotKey = ProtocolMethodDisambiguator.EffectiveWitnessSlotKey(method, protocolDecl, _typeDatabase);
            if (methodIndices.ContainsKey(slotKey))
                continue;
            var idx = methodIndex++;
            methodIndices[slotKey] = idx;
            // Member-emission collapse on the PROJECTED requirement key (GetMethodSignatureKey):
            // two overloads whose distinct Swift params both degrade to Swift.AnyType (e.g. a
            // closure param and an array param) emit the SAME C# member signature, so only the
            // first emits — the rest would be CS0111 duplicates. The index above was still advanced
            // per raw requirement (slotKey) so the SBW symbol indices, and every later method's
            // index, stay in lockstep with the producer (WitnessDispatchEmitter.GetMethodKey).
            // GetProjectedCSharpMethodKey can't be the collapse key: it keeps the closure as Action
            // and the array as IReadOnlyList, so it would let both emit (the regression this fixes).
            if (!emittedMethodSignatureKeys.Add(methodKey))
                continue;
            // Absent from the interface entirely — emit nothing at all, or the proxy would
            // reference a member that was never declared.
            if (!InterfaceDeclaresMethod(method, methodKey))
                continue;
            // A closure method can remain in the reverse-dispatch skip set while being safe in
            // the Swift-vended forward direction. The dedicated witness carrier therefore gets
            // a real implementation; all other skipped requirements retain their SB0003 stub.
            var skippedDispatchKind = dispatchEmitter.ClassifyMethodDispatch(method);
            if (_skippedMethodKeys.Contains(methodKey)
                && skippedDispatchKind != MethodDispatchKind.ClosureParameters)
            {
                // Pass the proxy's own propertyNames so the dedup key reflects the
                // collision-aware C# member name (Foo -> FooMethod when this protocol
                // has a property Foo). Without it, two methods that emit under
                // different C# names can falsely share a dedup key, dropping one
                // emission entirely.
                var projectedKeySkipped = ProtocolMethodDisambiguator.EffectiveProjectedKey(method, protocolDecl, _typeDatabase, emittedCSharpPropertyNames);
                if (emittedCSharpKeys.ContainsKey(projectedKeySkipped))
                    continue;
                emittedCSharpKeys[projectedKeySkipped] = method;
                EmitNotSupportedMethodStub(writer, method, protocolDecl, "closure parameters cannot be marshalled", emittedCSharpPropertyNames);
                continue;
            }
            var projectedKey = ProtocolMethodDisambiguator.EffectiveProjectedKey(method, protocolDecl, _typeDatabase, emittedCSharpPropertyNames);
            if (emittedCSharpKeys.ContainsKey(projectedKey))
                continue;
            emittedCSharpKeys[projectedKey] = method;
            EmitMethodImplementation(writer, method, protocolDecl, dispatchEmitter, idx, emittedCSharpPropertyNames);
        }

        // Static virtual members: emit NotSupportedException stubs to satisfy the interface contract.
        // Proxy types can't dispatch static protocol requirements to Swift (no existential container
        // for statics). NOTE: When EveryProtocol conformance is skipped for static method protocols,
        // the proxy's SetVtable/WitnessTable P/Invoke symbols don't exist — this is a pre-existing
        // latent issue (see ProtocolHandler.cs TODO). The static stubs here don't make it worse;
        // the proxy was already emitted and runtime-broken for these protocols. Full fix requires
        // co-gating proxy emission with EveryProtocol conformance.
        EmitStaticAbstractStubs(writer, protocolDecl);

        // Emit implementations for inherited protocol interface members.
        // When the C# interface uses inheritance (IDrawable : IDescribable), the proxy must
        // also implement the parent interface members to avoid CS0535.
        EmitInheritedInterfaceImplementations(writer, protocolDecl, dispatchEmitter, emittedMembers, emittedCSharpKeys, emittedCSharpPropertyNames);

        writer.WriteLine("#endregion");
        writer.WriteLine();
    }

    /// <summary>
    /// Emits the compile-time diagnostics that precede an always-throwing proxy stub: a non-error
    /// <c>[Obsolete]</c> so a call site gets a deprecation warning instead of only a runtime throw,
    /// and <c>[EditorBrowsable(Never)]</c> so the unusable member is hidden from IntelliSense. Only
    /// for stubs whose body unconditionally throws (no managed-impl fallback) — the conditionally
    /// dispatching closure stubs keep their visible [Obsolete]-only signal.
    /// </summary>
    private const string StaticAbstractStubMessage =
        "Static protocol members cannot be dispatched through a protocol proxy; call this member on a concrete conforming type instead.";

    /// <summary>The ancestor proxy's own SB0003 message for an async requirement (see <c>WitnessDispatchEmitter</c>).</summary>
    private const string InheritedAsyncForwarderMessage =
        "This member cannot be called on protocol-typed values: async methods require Swift concurrency runtime. Use a concrete type instead (SB0003).";

    private const string InheritedStubMessage =
        "This inherited protocol member must be dispatched through the parent protocol proxy; it always throws on this type.";

    private const string InheritedStubThrowText = "Inherited protocol member — dispatch via parent protocol proxy.";

    private static void EmitAlwaysThrowingStubDiagnostics(CSharpWriter writer, string message)
    {
        writer.WriteLine($"[Obsolete(\"{UnsupportedSwiftTypeSupport.EscapeStringLiteral(message)}\")]");
        writer.WriteLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
    }

    private void EmitStaticAbstractStubs(CSharpWriter writer, ProtocolDecl protocolDecl)
    {
        if (_staticAbstractPropertyNames.Count == 0 && _staticAbstractMethodKeys.Count == 0)
            return;

        writer.WriteLine();
        writer.WriteLine("// Static abstract member stubs (protocol proxy cannot dispatch static requirements)");

        // Static property stubs (dedup by name — protocols can have duplicate entries in ABI JSON)
        var emittedStaticPropertyNames = new HashSet<string>();
        foreach (var property in protocolDecl.Properties)
        {
            if (!property.IsStatic || !_staticAbstractPropertyNames.Contains(property.Name))
                continue;
            if (!emittedStaticPropertyNames.Add(property.Name))
                continue;
            using var staticPropertyScope = writer.BeginFragment(FragmentOwners.ForDecl(property));

            var csharpTypeName = GetInterfaceCompatiblePropertyTypeName(property);
            var propertyName = NameProvider.GetPropertyName(property);
            var hasGetter = property.Accessors.OfType<GetAccessorDecl>().Any();
            var hasSetter = property.Accessors.OfType<SetAccessorDecl>().Any();

            if (hasGetter && hasSetter)
            {
                EmitAlwaysThrowingStubDiagnostics(writer, StaticAbstractStubMessage);
                writer.WriteLine($"public static {csharpTypeName} {propertyName}");
                writer.WriteLine("{");
                writer.Indent++;
                writer.WriteLine("get => throw new NotSupportedException(\"Static protocol members cannot be dispatched through protocol proxy types.\");");
                writer.WriteLine("set => throw new NotSupportedException(\"Static protocol members cannot be dispatched through protocol proxy types.\");");
                writer.Indent--;
                writer.WriteLine("}");
            }
            else if (hasSetter)
            {
                EmitAlwaysThrowingStubDiagnostics(writer, StaticAbstractStubMessage);
                writer.WriteLine($"public static {csharpTypeName} {propertyName}");
                writer.WriteLine("{");
                writer.Indent++;
                writer.WriteLine("set => throw new NotSupportedException(\"Static protocol members cannot be dispatched through protocol proxy types.\");");
                writer.Indent--;
                writer.WriteLine("}");
            }
            else
            {
                EmitAlwaysThrowingStubDiagnostics(writer, StaticAbstractStubMessage);
                writer.WriteLine($"public static {csharpTypeName} {propertyName} => throw new NotSupportedException(\"Static protocol members cannot be dispatched through protocol proxy types.\");");
            }
        }

        // Collect property names for method/property collision detection on the static
        // method stub path. Source from the canonical cached set (ProtocolHandler /
        // InterfacePropertyNamePrecomputer) so the dedup key at the projection-key site below
        // and the methodName resolution use the same set the interface itself used. The
        // canonical set includes static-property names that pass duplicate detection regardless
        // of gate result (mirroring ProtocolHandler.Emit's emittedCSharpPropertyNames), so a
        // gate-skipped static `Foo` plus static `foo(...)` correctly forces the interface to
        // emit `FooMethod(...)` AND the proxy stub to emit `FooMethod(...)`.
        var staticStubsProtoQualifiedName = protocolDecl.SwiftTypeName?.ModuleQualifiedName
                                          ?? $"{protocolDecl.ModuleDecl?.Name ?? "Unknown"}.{protocolDecl.Name}";
        var staticStubsCanonicalNames = _emissionContext.GetInterfacePropertyNames(staticStubsProtoQualifiedName);
        HashSet<string> staticPropertyNames;
        if (staticStubsCanonicalNames != null)
        {
            staticPropertyNames = new HashSet<string>(staticStubsCanonicalNames);
        }
        else
        {
            // Defensive fallback: prepass populates the cache for every protocol in the
            // module, so this branch should not trigger in practice.
            staticPropertyNames = new HashSet<string>();
            foreach (var property in protocolDecl.Properties)
            {
                if (property.IsStatic && _staticAbstractPropertyNames.Contains(property.Name))
                    staticPropertyNames.Add(NameProvider.GetPropertyName(property));
            }
            foreach (var property in protocolDecl.Properties)
            {
                if (!property.IsStatic &&
                    (!_skippedPropertyNames.Contains(property.Name) || _closureSkippedPropertyNames.Contains(property.Name)))
                    staticPropertyNames.Add(NameProvider.GetPropertyName(property));
            }
        }

        // Static method stubs
        var emittedStaticMethodCSharpKeys = new HashSet<string>();
        foreach (var method in protocolDecl.Methods)
        {
            if (method.MethodType != MethodType.Static)
                continue;
            var methodKey = ProtocolSignatureHelper.GetMethodSignatureKey(method, _typeDatabase, protocolDecl);
            if (!_staticAbstractMethodKeys.Contains(methodKey))
                continue;

            // Pass staticPropertyNames so the dedup key reflects the same collision-aware
            // C# member name resolution used at the methodName site below (line 226). Without
            // it, two static methods that emit under different C# names (e.g., `Foo` -> `FooMethod`
            // because of a static `var Foo` collision) can falsely share a dedup key, dropping
            // one stub entirely.
            var projectedKey = ProtocolSignatureHelper.GetProjectedCSharpMethodKey(method, _typeDatabase, protocolDecl, staticPropertyNames);
            if (!emittedStaticMethodCSharpKeys.Add(projectedKey))
                continue;
            using var staticMethodScope = writer.BeginFragment(FragmentOwners.ForDecl(method));

            var returnType = method.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
            var hasReturn = returnType != null && !returnType.IsEmptyTuple;
            var returnTypeName = hasReturn ? GetCSharpTypeName(returnType!, isParameter: false) : "void";

            if (method.IsAsync)
                returnTypeName = returnTypeName == "void" ? "Task" : $"Task<{returnTypeName}>";

            var parameters = new List<string>();
            foreach (var param in method.CSSignature.Skip(1))
            {
                if (DefaultParameterOverloadEmitter.IsDebugParameter(param))
                    continue;
                if (param.SwiftTypeSpec.IsEmptyTuple)
                    continue;
                // Match the interface slot's `ref` on inout params (CS0535).
                var inoutModifier = param.IsInOut ? "ref " : "";
                var paramTypeName = GetCSharpTypeName(param.SwiftTypeSpec, isParameter: true);
                var paramName = NameProvider.GetCSharpParameterName(param);
                parameters.Add($"{inoutModifier}{paramTypeName} {paramName}");
            }
            if (method.IsAsync)
                parameters.Add($"global::System.Threading.CancellationToken {NameProvider.ResolveCancellationTokenName(method)} = default");

            var isSelfReturning = MethodEnvironment.IsSelfReturningMethod(method);
            var methodName = NameProvider.GetPublicMethodName(method.Name, method.IsAsync, hasReturn,
                propertyNames: staticPropertyNames,
                isSelfReturning: isSelfReturning,
                parameterCount: method.CSSignature.Skip(1).Count(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !a.SwiftTypeSpec.IsEmptyTuple),
                isMutating: method.IsMutating);

            EmitAlwaysThrowingStubDiagnostics(writer, StaticAbstractStubMessage);
            writer.WriteLine($"public static {returnTypeName} {methodName}({string.Join(", ", parameters)}) => throw new NotSupportedException(\"Static protocol members cannot be dispatched through protocol proxy types.\");");
        }
    }

    /// <summary>
    /// Emits the inherited protocol interface members a child proxy must implement (CS0535) when
    /// its C# interface inherits the parent's (IDrawable : IDescribable). Each member forwards to
    /// the ancestor's proxy over this value (see <see cref="TryEmitInheritedView"/>), whose
    /// NativeMethods declare the ancestor's witness accessors; an ancestor with no proxy to forward
    /// through keeps NotSupportedException stubs.
    /// </summary>
    private void EmitInheritedInterfaceImplementations(
        CSharpWriter writer, ProtocolDecl protocolDecl, WitnessDispatchEmitter dispatchEmitter,
        HashSet<string> emittedMembers, Dictionary<string, MethodDecl> emittedCSharpKeys,
        HashSet<string> emittedCSharpPropertyNames)
    {
        if (protocolDecl.InheritedProtocols.Count == 0)
            return;

        var moduleDecl = protocolDecl.ModuleDecl;
        if (moduleDecl == null)
            return;

        // Collect all inherited protocols that would be emitted as C# interface parents.
        // Must match the filtering logic in ProtocolHandler.GetInheritedInterfaceList.
        var inheritedProtocolDecls = new List<ProtocolDecl>();
        foreach (var inherited in protocolDecl.InheritedProtocols)
        {
            if (inherited.Name is "Swift.AnyObject" or "AnyObject")
                continue;
            if (inherited.NameWithoutModule is "Sendable" or "Escapable" or "Copyable" or "SendableMetatype")
                continue;

            var swiftTypeName = SwiftTypeName.FromTypeSpec(inherited);
            if (!_typeDatabase.TryGetTypeRecord(swiftTypeName, out var inheritedRecord))
                continue;
            if (inheritedRecord.Kind != TypeRecordKind.Protocol)
                continue;
            if (inheritedRecord.Flags.HasFlag(TypeRecordFlags.HasAssociatedTypes) ||
                inheritedRecord.Flags.HasFlag(TypeRecordFlags.HasSelfRequirement))
                continue;

            // Skip underscore-suppressed protocols — their interfaces aren't emitted
            if (swiftTypeName != null && _emissionContext.IsUnderscoreSuppressed(swiftTypeName.ToString()))
                continue;

            // Resolve the ProtocolDecl: same-module from moduleDecl.Protocols, cross-module
            // from moduleDecl.DependencyProtocols (populated when --framework-dependency
            // ABI was parsed). Cross-module parents are emitted as interface parents by
            // ProtocolHandler.GetInheritedInterfaceList — without their stubs the proxy
            // fails CS0535 on the inherited interface contract. Required for
            // justinwojo/swift-dotnet-bindings#40 cross-module variant.
            ProtocolDecl? parentProtoDecl = ResolveInheritedProtocolDecl(inherited, moduleDecl);
            if (parentProtoDecl != null)
                inheritedProtocolDecls.Add(parentProtoDecl);
        }

        if (inheritedProtocolDecls.Count == 0)
            return;

        writer.WriteLine();
        writer.WriteLine("// Inherited protocol interface implementations (forwarded through the declaring protocol's proxy)");

        EmitAncestorMemberImplementations(writer, inheritedProtocolDecls, moduleDecl, protocolDecl,
            (ancestor, index) => TryEmitInheritedView(writer, protocolDecl, ancestor, index),
            emittedMembers, emittedCSharpKeys, emittedCSharpPropertyNames);
    }

    /// <summary>
    /// Emits the members of <paramref name="directParents"/> and of every protocol they inherit,
    /// each forwarded through the view <paramref name="tryEmitView"/> emits for its declaring
    /// protocol, or a throwing stub when it emits none. Shared by a child proxy (whose C# interface
    /// inherits its parents') and a composition proxy (whose interface inherits every member's).
    /// <paramref name="proxiedProto"/> is the protocol the class proxies, or null for a composition,
    /// whose forwarders take the declaring protocol's availability.
    /// </summary>
    private void EmitAncestorMemberImplementations(
        CSharpWriter writer, IReadOnlyList<ProtocolDecl> directParents, ModuleDecl moduleDecl, ProtocolDecl? proxiedProto,
        Func<ProtocolDecl, int, InheritedView?> tryEmitView,
        HashSet<string> emittedMembers, Dictionary<string, MethodDecl> emittedCSharpKeys,
        HashSet<string> emittedCSharpPropertyNames,
        string stubMessage = InheritedStubMessage, string stubThrowText = InheritedStubThrowText)
    {

        // Tracks already-emitted explicit-interface impls so the covariant-return forwarder
        // doesn't double-write the same `Interface.Method(params)` line. Multiple inheritance
        // paths from the proxy class to the same base interface (common in WCDB's overlapping
        // refinement protocols) walk the same method via different parents and would otherwise
        // produce duplicate explicit impls — CS8646 ("explicitly implemented more than once")
        // and CS0111. The C# slot is satisfied by the first emission; later paths must skip.
        var emittedExplicitImplSignatures = new HashSet<string>(StringComparer.Ordinal);

        // Recursively collect inherited protocols (walk the chain)
        var allInherited = new List<ProtocolDecl>();
        var visited = new HashSet<string>();
        var queue = new Queue<ProtocolDecl>(directParents);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            var currentKey = current.SwiftTypeName?.ModuleQualifiedName ?? current.Name;
            if (!visited.Add(currentKey))
                continue;
            allInherited.Add(current);

            // Walk further up the chain (same filtering as GetInheritedInterfaceList)
            foreach (var grandparent in current.InheritedProtocols)
            {
                if (grandparent.Name is "Swift.AnyObject" or "AnyObject")
                    continue;
                if (grandparent.NameWithoutModule is "Sendable" or "Escapable" or "Copyable" or "SendableMetatype")
                    continue;

                // Skip PAT/Self protocols — their interfaces aren't inherited
                var gpSwiftName = SwiftTypeName.FromTypeSpec(grandparent);
                if (_typeDatabase.TryGetTypeRecord(gpSwiftName, out var gpRecord))
                {
                    if (gpRecord.Flags.HasFlag(TypeRecordFlags.HasAssociatedTypes) ||
                        gpRecord.Flags.HasFlag(TypeRecordFlags.HasSelfRequirement))
                        continue;
                }

                // Skip underscore-suppressed protocols
                if (gpSwiftName != null && _emissionContext.IsUnderscoreSuppressed(gpSwiftName.ToString()))
                    continue;

                // Same lookup policy as the direct-parent collection above: resolve from
                // local or dependency module, so cross-module ancestor chains are walked.
                var gpDecl = ResolveInheritedProtocolDecl(grandparent, moduleDecl);
                if (gpDecl != null)
                    queue.Enqueue(gpDecl);
            }
        }

        // Inherited stubs exist only to satisfy the inherited C# interface contract (CS0535).
        // A member the ancestor's OWN interface withheld (hard gate skip — e.g. an
        // associated-type-typed `id: Self.ID`) has no interface slot, and stubbing it emits a
        // member whose type references an undeclared generic parameter name (`public TID Id`)
        // — CS0246. Apply the same MemberGateEvaluator the interface emitter applied, against
        // the DECLARING protocol, so stub membership matches interface membership by
        // construction. Soft (InterfaceOnly) results still emit in the interface, so they
        // still get stubs here.
        var inheritedGateEvaluator = new MemberGateEvaluator(_typeDatabase);
        var inheritedViewIndex = 0;
        // The ancestor whose member first claimed each projected key in this walk. A key the walk
        // finds already claimed but not here is one of the proxied protocol's own members.
        var keyOwners = new Dictionary<string, ProtocolDecl>(StringComparer.Ordinal);

        foreach (var inheritedProto in allInherited)
        {
            // The ancestor's own proxy answers its members; null keeps the throwing stubs.
            var view = tryEmitView(inheritedProto, inheritedViewIndex);
            if (view != null)
                inheritedViewIndex++;
            var forwardingProto = proxiedProto ?? inheritedProto;

            // Emit inherited property stubs
            foreach (var property in inheritedProto.Properties)
            {
                if (property.IsStatic)
                    continue;
                if (inheritedGateEvaluator.EvaluateProperty(property, inheritedProto.ModuleDecl, inheritedProto).IsSkipped)
                    continue;
                if (!emittedMembers.Add($"property:{property.Name}"))
                    continue;
                if (view != null)
                    EmitInheritedPropertyForwarder(writer, property, forwardingProto, view);
                else
                    EmitInheritedPropertyStub(writer, property, stubMessage, stubThrowText);
                // Track inherited property names so inherited methods with the same name
                // get renamed (e.g., RichText property + RichText(range) method collision).
                emittedCSharpPropertyNames.Add(NameProvider.GetPropertyName(property));
            }

            // Resolve the inherited protocol's own emitted property-name set (cache hit
            // when the interface emitter already ran for it; fallback derives from the declared
            // properties otherwise). The ancestor's projection key must be computed with the
            // ancestor's own collision set so a `Foo` method that the ancestor emitted as
            // `FooMethod` doesn't mismatch against the proxy's `Foo` key. The fallback applies
            // the same hard gate as the stub loops: a gate-skipped property never made the
            // ancestor's interface, so it must not occupy a name in the key computation either —
            // otherwise the key says `FooMethod` while the stub (whose collision set the gate
            // already filtered) emits `Foo`, and the key/name divergence breaks dedup.
            var inheritedProtoQualifiedName = inheritedProto.SwiftTypeName?.ModuleQualifiedName
                                           ?? $"{inheritedProto.ModuleDecl?.Name ?? "Unknown"}.{inheritedProto.Name}";
            var inheritedOwnPropertyNames = _emissionContext.GetInterfacePropertyNames(inheritedProtoQualifiedName)
                ?? new HashSet<string>(inheritedProto.Properties
                    .Where(p => !inheritedGateEvaluator.EvaluateProperty(p, inheritedProto.ModuleDecl, inheritedProto).IsSkipped)
                    .Select(p => NameProvider.GetPropertyName(p)));

            // The signature keys this ancestor's own interface reserved, in declaration order. Its
            // interface keeps the first requirement of each raw signature (return left out) and of
            // each projected C# signature, and drops every later one as a duplicate, so a later
            // requirement overloaded by return alone (`metric() -> Int32` beside `metric()`) has no
            // slot here, whatever C# name it would project to. A forwarder for it would call a
            // member the interface never declared.
            var interfaceRawKeys = new HashSet<string>(StringComparer.Ordinal);
            var interfaceProjectedKeys = new HashSet<string>(StringComparer.Ordinal);

            // Emit inherited method stubs
            foreach (var method in inheritedProto.Methods)
            {
                if (method.IsConstructor)
                    continue;
                if (method.MethodType == MethodType.Static)
                {
                    // A static requirement reserves its keys in the interface like any other, and
                    // like any other reserves no projected key once its raw key is a duplicate —
                    // unless an instance twin takes its signature, in which case the interface
                    // withheld it before reserving anything.
                    if (ProtocolSignatureHelper.HasInstanceTwinRequirement(method, inheritedProto, _typeDatabase))
                        continue;
                    if (interfaceRawKeys.Add(ProtocolSignatureHelper.GetMethodSignatureKey(method, _typeDatabase, inheritedProto)))
                        interfaceProjectedKeys.Add(ProtocolSignatureHelper.GetProjectedCSharpMethodKey(method, _typeDatabase, inheritedProto));
                    continue;
                }
                if (!interfaceRawKeys.Add(ProtocolMethodDisambiguator.EffectiveRawKey(method, inheritedProto, _typeDatabase))
                    || !interfaceProjectedKeys.Add(ProtocolMethodDisambiguator.EffectiveProjectedKey(method, inheritedProto, _typeDatabase, propertyNames: null)))
                    continue;
                // Same membership mirror as the property loop above: a hard-gate-skipped method
                // never made the ancestor's interface, so it must not be stubbed here. The interface
                // reserves the method's keys before it applies the gate, and so does this walk.
                if (inheritedGateEvaluator.EvaluateMethod(method, inheritedProto.ModuleDecl, inheritedProto).IsSkipped)
                    continue;

                // Disambiguator context is the DECLARING (inherited) protocol: a label-only-overload pair
                // inherited from an ancestor must reproduce the same label-derived names the ancestor's own
                // interface emitted, or the inherited stub won't satisfy the base interface (CS0535).
                var projectedKey = ProtocolMethodDisambiguator.EffectiveProjectedKey(method, inheritedProto, _typeDatabase, inheritedOwnPropertyNames);
                if (emittedCSharpKeys.TryGetValue(projectedKey, out var existingMethod))
                {
                    // A different Swift requirement (another name or labels) that projects to the
                    // same C# signature: the public member answers the first one, so this ancestor's
                    // interface slot gets its own explicit forwarder to this requirement's witness,
                    // declaring this requirement's own return type.
                    if (view != null
                        && EveryProtocolEmitter.GetMethodKey(existingMethod) != EveryProtocolEmitter.GetMethodKey(method))
                    {
                        if (emittedExplicitImplSignatures.Add($"{view.InterfaceType}.{projectedKey}"))
                            EmitInheritedMethodStub(writer, method, inheritedProto, inheritedOwnPropertyNames, forwardingProto, view, explicitInterface: true);
                        continue;
                    }
                    // The same requirement shape with another return type, declared by another
                    // protocol (a refinement that redeclares it, or an independent parent or
                    // composition member that declares it too): this ancestor's slot needs its own
                    // member. When a refinement of this ancestor redeclares it with a return that
                    // up-casts to this one, the cast forwarder below answers it through the refined
                    // member. Otherwise it used to throw; the view reaches this requirement through
                    // this ancestor's own witness table, which has exactly one entry for it whatever
                    // the other protocol declares. Between independent protocols the cast would run
                    // the other protocol's witness, which a conformer may implement apart from this
                    // one, so the view answers even when the returns up-cast.
                    var returnsDiffer = ProjectedReturnTypeName(existingMethod) != ProjectedReturnTypeName(method);
                    var claimedByRefinement = returnsDiffer
                        && (keyOwners.TryGetValue(projectedKey, out var keyOwner)
                            ? ProtocolRefines(keyOwner, inheritedProto, moduleDecl)
                            : proxiedProto != null);
                    if (view != null && returnsDiffer
                        && !(claimedByRefinement && CovariantReturnCasts(method, existingMethod)))
                    {
                        if (emittedExplicitImplSignatures.Add($"{view.InterfaceType}.{projectedKey}"))
                            EmitInheritedMethodStub(writer, method, inheritedProto, inheritedOwnPropertyNames, forwardingProto, view, explicitInterface: true);
                        continue;
                    }
                    // Same C# overload key already emitted. If the inherited base method's projected
                    // return type differs from the already-emitted (refined) one, this is a
                    // covariant-return shadowing case (CS0738). Emit an explicit interface
                    // implementation forwarder so the base interface contract is satisfied: a cast
                    // through a refinement's member, or a stub. Equal return projections are
                    // legitimate dedup — skip silently.
                    TryEmitCovariantReturnForwarder(writer, inheritedProto, method, existingMethod, emittedExplicitImplSignatures, emittedCSharpPropertyNames,
                        castThroughRefinement: !returnsDiffer || claimedByRefinement);
                    continue;
                }
                emittedCSharpKeys[projectedKey] = method;
                keyOwners[projectedKey] = inheritedProto;
                EmitInheritedMethodStub(writer, method, inheritedProto, emittedCSharpPropertyNames, forwardingProto, view,
                    stubMessage: stubMessage, stubThrowText: stubThrowText);
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="refined"/> inherits <paramref name="ancestor"/>, directly or through
    /// its own parents.
    /// </summary>
    private static bool ProtocolRefines(ProtocolDecl refined, ProtocolDecl ancestor, ModuleDecl moduleDecl)
    {
        static string KeyOf(ProtocolDecl p) => p.SwiftTypeName?.ModuleQualifiedName ?? p.Name;
        var target = KeyOf(ancestor);
        var visited = new HashSet<string>(StringComparer.Ordinal) { KeyOf(refined) };
        var queue = new Queue<ProtocolDecl>();
        queue.Enqueue(refined);
        while (queue.Count > 0)
        {
            foreach (var inherited in queue.Dequeue().InheritedProtocols)
            {
                if (ResolveInheritedProtocolDecl(inherited, moduleDecl) is not { } parent || !visited.Add(KeyOf(parent)))
                    continue;
                if (KeyOf(parent) == target)
                    return true;
                queue.Enqueue(parent);
            }
        }
        return false;
    }

    /// <summary>
    /// Resolves an inherited <see cref="NamedTypeSpec"/> reference to its <see cref="ProtocolDecl"/>,
    /// checking the local module first and falling back to dependency modules
    /// (populated when <c>--framework-dependency</c> was supplied at parse time).
    /// Returns <c>null</c> when no matching protocol is found in either source.
    /// </summary>
    private static ProtocolDecl? ResolveInheritedProtocolDecl(NamedTypeSpec inherited, ModuleDecl moduleDecl)
    {
        var inheritedModule = inherited.Module;
        var currentModule = moduleDecl.Name;
        if (string.IsNullOrEmpty(inheritedModule) || inheritedModule == currentModule)
        {
            return moduleDecl.Protocols.FirstOrDefault(p => p.Name == inherited.NameWithoutModule);
        }
        if (moduleDecl.DependencyProtocols.TryGetValue(inheritedModule, out var depProtos))
        {
            return depProtos.FirstOrDefault(p => p.Name == inherited.NameWithoutModule);
        }
        return null;
    }

    /// <summary>
    /// How a child proxy reaches one ancestor's members: <see cref="ViewMethod"/> returns the
    /// ancestor-typed object that answers them (the C# implementation, or the ancestor's proxy over
    /// this value retargeted to the ancestor's witness table); <see cref="MutableViewMethod"/> and
    /// <see cref="WriteBackMethod"/>, when set, give a member that can mutate the value a view over
    /// its own copy and take the result back; <see cref="InterfaceType"/> is the ancestor's C#
    /// interface.
    /// </summary>
    private sealed record InheritedView(string ViewMethod, string? MutableViewMethod, string? WriteBackMethod, string InterfaceType);

    /// <summary>
    /// Takes a view back out of the ambient <c>SwiftDisposeScope</c> its constructor registered it
    /// with. A view lives for one member call (a mutable view's write-back disposes it), so a scope
    /// holding it would only grow by one dead proxy per call until the scope exits.
    /// </summary>
    private const string DetachViewLine = "global::Swift.Runtime.SwiftDisposeScope.Detach(view);";

    /// <summary>
    /// Emits the members a child proxy uses to forward an ancestor protocol's members, or returns
    /// null when the ancestor has no proxy to forward through (its members then keep the throwing
    /// stubs). A Swift-vended <c>any Child</c> conforms to the ancestor, but its container holds the
    /// child's witness table, and the ancestor's witness accessors are declared on the ancestor's
    /// proxy. So the child builds a short-lived, non-owning ancestor proxy over the same value with
    /// the ancestor's witness table (<c>SwiftProtocolRegistry.Retarget</c>, which refuses rather than
    /// pass a wrong table), and the member behaves exactly as on a Swift-vended <c>any Ancestor</c>.
    /// The view borrows this proxy's value. A member of an opaque ancestor that can mutate it (a
    /// setter or a mutating method) runs on a view that owns a copy instead, since the witness
    /// stores the new value over the old one and so releases it, and this proxy's value may be
    /// borrowed. The result is copied back: the payload words of an opaque child, or the instance of
    /// a class-bound child (whose value the ancestor's opaque layout holds inline, and which a
    /// witness that assigns <c>self</c> can replace with another instance of its type). A
    /// class-bound ancestor has no mutating requirement and never stores back.
    /// </summary>
    private InheritedView? TryEmitInheritedView(CSharpWriter writer, ProtocolDecl proxiedProto, ProtocolDecl ancestor, int index)
    {
        // An Objective-C-rooted proxy holds the object, not a Swift witness table to retarget.
        if (_useObjCBase || ancestor.AssociatedTypes.Count > 0 || ancestor.SwiftTypeName == null)
            return null;

        var existentialHandler = new ExistentialHandler(_typeDatabase) { CurrentModuleName = _moduleName };
        var ancestorList = new ProtocolListTypeSpec(new[] { new NamedTypeSpec(ancestor.SwiftTypeName.ModuleQualifiedName) });
        if (existentialHandler.IsObjCProtocolExistential(ancestorList)
            || existentialHandler.IsStdlibCodingExistential(ancestorList)
            || existentialHandler.IsProxyReferenceUnavailable(ancestorList, _emissionContext)
            || !existentialHandler.TryGetFilteredProxyClassName(ancestorList, out var proxyClassName))
            return null;
        // A same-module ancestor routed through the Objective-C carrier has the class-bound layout
        // under a different registration; keep the stubs rather than guess its container.
        var ancestorModule = ancestor.ModuleDecl?.Name ?? ancestor.SwiftTypeName.Module;
        if (string.Equals(ancestorModule, _moduleName, StringComparison.Ordinal)
            && !_emissionContext.IsImplicitFallback
            && _emissionContext.UsesObjCBase(ancestor.SwiftTypeName.ModuleQualifiedName))
            return null;

        proxyClassName = existentialHandler.QualifyProxyClassName(proxyClassName, ancestorList);
        var interfaceType = existentialHandler.GetPublicExistentialType(ancestorList);
        if (interfaceType == "object" || interfaceType == TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName)
            return null;

        var viewMethod = $"__SwiftInheritedView{index}";
        var canMutate = !IsProtocolClassBound(ancestor)
            && (ancestor.Properties.Any(p => !p.IsStatic && p.Accessors.OfType<SetAccessorDecl>().Any())
                || ancestor.Methods.Any(m => m.IsMutating && m.MethodType != MethodType.Static));
        var mutableViewMethod = canMutate ? $"__SwiftInheritedMutableView{index}" : null;
        var writeBackMethod = canMutate ? $"__SwiftInheritedWriteBack{index}" : null;

        writer.WriteLine();
        writer.WriteLines($$"""
            // {{ancestor.Name}}'s members, answered by its proxy over this value.
            private {{interfaceType}} {{viewMethod}}()
            {
                if (_disposed) throw new global::System.ObjectDisposedException(GetType().Name);
                var impl = _csharpImpl;
                if (impl != null)
                    return impl;
                var view = new {{proxyClassName}}(global::Swift.Runtime.SwiftProtocolRegistry.Retarget<{{interfaceType}}>(this, _swiftContainer));
                {{DetachViewLine}}
                return view;
            }
            """);
        if (mutableViewMethod == null || writeBackMethod == null)
            return new InheritedView(viewMethod, null, null, interfaceType);

        // A mutation runs on a view that owns its own copy of the value, so whatever the
        // ancestor's witness stores back releases only the view's copy, never the value this
        // proxy holds (which may be borrowed). The write-back then takes a copy of the result
        // and releases the old value only if this proxy owned it.
        var opaqueChild = UsesOpaqueContainerLayout(proxiedProto);
        writer.WriteLines($$"""
            private {{interfaceType}} {{mutableViewMethod}}()
            {
                if (_disposed) throw new global::System.ObjectDisposedException(GetType().Name);
                var impl = _csharpImpl;
                if (impl != null)
                    return impl;
                var borrowed = global::Swift.Runtime.SwiftProtocolRegistry.Retarget<{{interfaceType}}>(this, _swiftContainer);
                ExistentialContainer1 owned = default;
                global::Swift.Runtime.InteropServices.SwiftMarshal.CopyWireBufferRetains((IntPtr)(&owned), (IntPtr)(&borrowed),
                    global::Swift.Runtime.TypeMetadata.GetExistentialTypeMetadata(1));
                var view = new {{proxyClassName}}(owned, ownsContainer: true);
                {{DetachViewLine}}
                return view;
            }
            private void {{writeBackMethod}}({{interfaceType}} view)
            {
                if (_csharpImpl != null || view is not {{proxyClassName}} proxy)
                    return;
                try
                {
                    // A callback during the call may have disposed this proxy, releasing its value.
                    if (_disposed)
                        return;
                    var updated = ((global::Swift.Runtime.ISwiftExistentialConvertible<global::Swift.Runtime.ExistentialContainer1>)proxy).GetExistentialContainer();
            """);
        writer.Indent += 2;
        if (opaqueChild)
        {
            writer.WriteLines("""
                var metadata = global::Swift.Runtime.TypeMetadata.GetExistentialTypeMetadata(1);
                ExistentialContainer1 owned = default;
                global::Swift.Runtime.InteropServices.SwiftMarshal.CopyWireBufferRetains((IntPtr)(&owned), (IntPtr)(&updated), metadata);
                // Hold the new value before releasing the old one: the release can run a deinit that
                // calls back into C# and disposes this proxy, and that Dispose must release the value
                // this proxy holds now, not the old one a second time.
                var previous = _swiftContainer;
                var ownedPrevious = _ownsContainer;
                _swiftContainer.Payload0 = owned.Payload0;
                _swiftContainer.Payload1 = owned.Payload1;
                _swiftContainer.Payload2 = owned.Payload2;
                if (!ownedPrevious)
                {
                    _ownsContainer = true;
                    GC.ReRegisterForFinalize(this);
                }
                else
                {
                    global::Swift.Runtime.InteropServices.SwiftMarshal.DestroyWireBufferRetains((IntPtr)(&previous), metadata);
                }
                """);
        }
        else
        {
            // A class-bound child: the ancestor's opaque layout holds the instance inline, and a
            // witness that assigns self can replace it with another instance of its type.
            writer.WriteLines("""
                if (updated.Payload0 != _swiftContainer.Payload0)
                {
                    global::Swift.Runtime.Arc.UnknownObjectRetain(updated.Payload0);
                    var previous = _swiftContainer.Payload0;
                    _swiftContainer.Payload0 = updated.Payload0;
                    if (_ownsContainer)
                    {
                        global::Swift.Runtime.Arc.UnknownObjectRelease(previous);
                    }
                    else
                    {
                        _ownsContainer = true;
                        GC.ReRegisterForFinalize(this);
                    }
                }
                """);
        }
        writer.Indent -= 2;
        writer.WriteLines("""
                }
                finally
                {
                    proxy.Dispose();
                }
            }
            """);
        return new InheritedView(viewMethod, mutableViewMethod, writeBackMethod, interfaceType);
    }

    /// <summary>
    /// Whether this proxy holds its value in the opaque five-word layout, which a mutation stores
    /// back over, rather than the class-bound or Objective-C <c>[instance][witness table]</c> one.
    /// </summary>
    private bool UsesOpaqueContainerLayout(ProtocolDecl protocolDecl) =>
        !IsProtocolClassBound(protocolDecl) && !_useObjCBase;

    /// <summary>
    /// The C# return type an inherited method's member declares (a task for an async method).
    /// </summary>
    private string ProjectedReturnTypeName(MethodDecl method)
    {
        var returnType = method.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
        var returnTypeName = returnType != null && !returnType.IsEmptyTuple
            ? GetCSharpTypeName(returnType, isParameter: false)
            : "void";
        if (method.IsAsync)
            returnTypeName = returnTypeName == "void" ? "Task" : $"Task<{returnTypeName}>";
        return returnTypeName;
    }

    /// <summary>
    /// The name of the forwarder's local holding the view: one no parameter of the member takes.
    /// </summary>
    private static string InheritedViewLocal(IEnumerable<string> parameterNames)
    {
        var taken = new HashSet<string>(parameterNames.Select(n => n.TrimStart('@')), StringComparer.Ordinal);
        var local = "__view";
        while (taken.Contains(local))
            local += "_";
        return local;
    }

    /// <summary>
    /// Emits an inherited property that forwards to the ancestor's proxy (see <see cref="TryEmitInheritedView"/>).
    /// </summary>
    private void EmitInheritedPropertyForwarder(CSharpWriter writer, PropertyDecl property, ProtocolDecl proxiedProto, InheritedView view)
    {
        var csharpTypeName = GetInterfaceCompatiblePropertyTypeName(property);
        var propertyName = NameProvider.GetPropertyName(property);
        var hasGetter = property.Accessors.OfType<GetAccessorDecl>().Any();
        var hasSetter = property.Accessors.OfType<SetAccessorDecl>().Any();
        var mutates = view.MutableViewMethod != null && view.WriteBackMethod != null;
        var setterView = mutates ? view.MutableViewMethod : view.ViewMethod;
        var writeBack = mutates ? $"this.{view.WriteBackMethod}(__view); " : "";

        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(writer, property, proxiedProto, emitObsolete: true);
        writer.WriteLine($"public {csharpTypeName} {propertyName}");
        writer.WriteLine("{");
        writer.Indent++;
        if (hasGetter)
            writer.WriteLine($"get {{ var __view = this.{view.ViewMethod}(); try {{ return __view.{propertyName}; }} finally {{ global::System.GC.KeepAlive(this); }} }}");
        if (hasSetter)
            writer.WriteLine($"set {{ var __view = this.{setterView}(); try {{ __view.{propertyName} = value; }} finally {{ {writeBack}global::System.GC.KeepAlive(this); }} }}");
        writer.Indent--;
        writer.WriteLine("}");
    }

    /// <summary>
    /// Emits an inherited method that forwards to the ancestor's proxy (see <see cref="TryEmitInheritedView"/>).
    /// An async method returns the ancestor's task: the ancestor's proxy cannot call an async
    /// requirement on a Swift value (it throws SB0003, as on a value typed as the ancestor), so the
    /// forwarder carries the same marker and reaches only a C# implementation, which needs neither
    /// this value kept alive nor a mutation copied back. (The proxy class is <c>unsafe</c>, where an
    /// <c>await</c> does not compile.) With <paramref name="explicitInterface"/> set the forwarder
    /// implements that interface's member explicitly (see <see cref="EmitInheritedInterfaceImplementations"/>).
    /// </summary>
    private void EmitInheritedMethodForwarder(CSharpWriter writer, MethodDecl method, ProtocolDecl proxiedProto,
        InheritedView view, string returnTypeName, string methodName, List<string> parameters, List<string> arguments,
        List<string> parameterNames, bool hasReturn, string? explicitInterface = null)
    {
        var local = InheritedViewLocal(parameterNames);
        var call = $"{local}.{methodName}({string.Join(", ", arguments)})";
        var mutates = method.IsMutating && view.MutableViewMethod != null && view.WriteBackMethod != null;
        var writeBack = mutates ? $"this.{view.WriteBackMethod}({local}); " : "";
        var finallyBlock = $"finally {{ {writeBack}global::System.GC.KeepAlive(this); }}";
        var declaration = explicitInterface != null
            ? $"{returnTypeName} {explicitInterface}.{methodName}({string.Join(", ", parameters)})"
            : $"public {returnTypeName} {methodName}({string.Join(", ", parameters)})";

        if (method.IsAsync)
        {
            if (explicitInterface == null)
            {
                foreach (var line in ForwardStubObsoleteLines(InheritedAsyncForwarderMessage))
                    writer.WriteLine(line);
                AvailabilityAttributeEmitter.EmitAvailabilityAttributes(writer, method, proxiedProto, emitObsolete: false);
            }
            writer.WriteLine($"{declaration} {{ var {local} = this.{view.ViewMethod}(); return {call}; }}");
            return;
        }
        if (explicitInterface == null)
            AvailabilityAttributeEmitter.EmitAvailabilityAttributes(writer, method, proxiedProto, emitObsolete: true);
        var body = hasReturn ? $"return {call};" : $"{call};";
        writer.WriteLine(declaration);
        writer.WriteLine("{");
        writer.Indent++;
        writer.WriteLine($"var {local} = this.{(mutates ? view.MutableViewMethod : view.ViewMethod)}();");
        writer.WriteLine($"try {{ {body} }}");
        writer.WriteLine(finallyBlock);
        writer.Indent--;
        writer.WriteLine("}");
    }

    /// <summary>
    /// Emits a NotSupportedException stub for an inherited protocol property.
    /// </summary>
    private void EmitInheritedPropertyStub(CSharpWriter writer, PropertyDecl property,
        string stubMessage = InheritedStubMessage, string stubThrowText = InheritedStubThrowText)
    {
        var csharpTypeName = GetInterfaceCompatiblePropertyTypeName(property);
        var propertyName = NameProvider.GetPropertyName(property);
        var hasGetter = property.Accessors.OfType<GetAccessorDecl>().Any();
        var hasSetter = property.Accessors.OfType<SetAccessorDecl>().Any();
        var throwText = UnsupportedSwiftTypeSupport.EscapeStringLiteral(stubThrowText);

        EmitAlwaysThrowingStubDiagnostics(writer, stubMessage);
        writer.WriteLine($"public {csharpTypeName} {propertyName}");
        writer.WriteLine("{");
        writer.Indent++;
        if (hasGetter)
            writer.WriteLine($"get => throw new NotSupportedException(\"{throwText}\");");
        if (hasSetter)
            writer.WriteLine($"set => throw new NotSupportedException(\"{throwText}\");");
        writer.Indent--;
        writer.WriteLine("}");
    }

    /// <summary>
    /// Emits a NotSupportedException stub for an inherited protocol method.
    /// </summary>
    private void EmitInheritedMethodStub(CSharpWriter writer, MethodDecl method,
        ProtocolDecl declaringProto, IReadOnlySet<string>? propertyNames = null,
        ProtocolDecl? proxiedProto = null, InheritedView? view = null, bool explicitInterface = false,
        string stubMessage = InheritedStubMessage, string stubThrowText = InheritedStubThrowText)
    {
        var returnType = method.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
        var hasReturn = returnType != null && !returnType.IsEmptyTuple;
        var returnTypeName = ProjectedReturnTypeName(method);

        var parameters = new List<string>();
        var arguments = new List<string>();
        var parameterNames = new List<string>();
        foreach (var param in method.CSSignature.Skip(1))
        {
            if (DefaultParameterOverloadEmitter.IsDebugParameter(param))
                continue;
            if (param.SwiftTypeSpec.IsEmptyTuple)
                continue;
            // Match the inherited interface's `ref` on inout params so this explicit stub
            // satisfies the C# interface slot (CS0535).
            var inoutModifier = param.IsInOut ? "ref " : "";
            var paramTypeName = GetCSharpTypeName(param.SwiftTypeSpec, isParameter: true);
            var paramName = NameProvider.GetCSharpParameterName(param);
            parameters.Add($"{inoutModifier}{paramTypeName} {paramName}");
            arguments.Add($"{inoutModifier}{paramName}");
            parameterNames.Add(paramName);
        }
        if (method.IsAsync)
        {
            var tokenName = NameProvider.ResolveCancellationTokenName(method);
            // An explicit implementation takes no default (CS1066); the interface's applies.
            parameters.Add(explicitInterface
                ? $"global::System.Threading.CancellationToken {tokenName}"
                : $"global::System.Threading.CancellationToken {tokenName} = default");
            arguments.Add(tokenName);
            parameterNames.Add(tokenName);
        }

        var isSelfReturning = MethodEnvironment.IsSelfReturningMethod(method);
        var methodName = NameProvider.GetPublicMethodName(ProtocolMethodDisambiguator.EffectiveNameInput(method, declaringProto, _typeDatabase), method.IsAsync, hasReturn,
            propertyNames: propertyNames,
            isSelfReturning: isSelfReturning,
            parameterCount: method.CSSignature.Skip(1).Count(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !a.SwiftTypeSpec.IsEmptyTuple),
            isMutating: method.IsMutating);

        if (view != null)
        {
            EmitInheritedMethodForwarder(writer, method, proxiedProto ?? declaringProto, view,
                returnTypeName, methodName, parameters, arguments, parameterNames, hasReturn,
                explicitInterface ? view.InterfaceType : null);
            return;
        }

        EmitAlwaysThrowingStubDiagnostics(writer, stubMessage);
        writer.WriteLine($"public {returnTypeName} {methodName}({string.Join(", ", parameters)}) => throw new NotSupportedException(\"{UnsupportedSwiftTypeSupport.EscapeStringLiteral(stubThrowText)}\");");
    }

    /// <summary>
    /// Whether <see cref="TryEmitCovariantReturnForwarder"/> answers <paramref name="inheritedMethod"/>'s
    /// slot through <paramref name="refinedMethod"/> with a static up-cast (both synchronous, both
    /// returning, the refined return a subclass of the inherited one), rather than with a stub.
    /// </summary>
    private bool CovariantReturnCasts(MethodDecl inheritedMethod, MethodDecl refinedMethod)
    {
        var inheritedReturnSpec = inheritedMethod.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
        var refinedReturnSpec = refinedMethod.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
        return inheritedReturnSpec is { IsEmptyTuple: false } && refinedReturnSpec is { IsEmptyTuple: false }
            && !inheritedMethod.IsAsync && !refinedMethod.IsAsync
            && IsSwiftClassAssignableTo(refinedReturnSpec, inheritedReturnSpec);
    }

    /// <summary>
    /// Emits an explicit interface implementation for an inherited base protocol method
    /// that shares a C# overload key with an already-emitted (refined-return) method on
    /// the proxy class. Without this, C# rejects the proxy with CS0738 because the base
    /// interface contract <c>Column _in(string)</c> is unimplemented — the refined
    /// <c>Property _in(string)</c> shadows but does not satisfy it.
    ///
    /// Pattern (Swift):
    /// <code>
    /// protocol Base { func in(_:String) -> Column }
    /// protocol Refined: Base { func in(_:String) -> Property }
    /// </code>
    /// Pattern (emitted C#):
    /// <code>
    /// public Property _in(string table) { /* refined body */ }
    /// Column IBase._in(string table) =&gt; (Column)this._in(table);   // when Property : Column
    /// Column IBase._in(string table) =&gt; throw new NotSupportedException(...);  // otherwise
    /// </code>
    ///
    /// Behavior:
    /// <list type="bullet">
    /// <item>Returns silently when return projections agree — legitimate dedup, no covariance.</item>
    /// <item>When the refined Swift type IS class-assignable to the base type via the
    ///   <see cref="ITypeDatabase"/> superclass chain, emits a cast forwarder so callers
    ///   through the base interface get up-cast results from the refined dispatch path.</item>
    /// <item>When the cast is NOT statically safe (e.g. WCDB's <c>Property</c> and <c>Column</c>
    ///   are sibling classes despite the protocol-level refinement), emits an explicit-interface
    ///   <c>NotSupportedException</c> stub. This satisfies the C# interface contract (no CS0738)
    ///   and gives consumers a clear runtime error directing them to the refined dispatch path.
    ///   Recorded to the binding report as <see cref="SkipReason.CovariantReturnNotRepresentable"/>
    ///   so the missing real implementation is auditable.</item>
    /// </list>
    /// </summary>
    private void TryEmitCovariantReturnForwarder(
        CSharpWriter writer,
        ProtocolDecl inheritedProto,
        MethodDecl inheritedMethod,
        MethodDecl refinedMethod,
        HashSet<string> emittedExplicitImplSignatures,
        IReadOnlySet<string> propertyNames,
        bool castThroughRefinement)
    {
        // No covariant return when method projections agree — silent dedup.
        var inheritedReturnSpec = inheritedMethod.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
        var refinedReturnSpec = refinedMethod.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
        bool inheritedHasReturn = inheritedReturnSpec != null && !inheritedReturnSpec.IsEmptyTuple;
        bool refinedHasReturn = refinedReturnSpec != null && !refinedReturnSpec.IsEmptyTuple;
        if (!inheritedHasReturn || !refinedHasReturn)
            return;

        var inheritedReturnCsRaw = GetCSharpTypeName(inheritedReturnSpec!, isParameter: false);
        var refinedReturnCsRaw = GetCSharpTypeName(refinedReturnSpec!, isParameter: false);
        if (inheritedReturnCsRaw == refinedReturnCsRaw && inheritedMethod.IsAsync == refinedMethod.IsAsync)
            return;

        // Wrap async returns in Task<>/Task so the explicit-impl signature matches the
        // inherited interface slot exactly. The cast-forwarder body further down only runs
        // for the sync subclass case; async always falls through to the throwing stub
        // because Task<T> is invariant in C# (no static `Task<Refined> -> Task<Base>` cast).
        var inheritedReturnCs = inheritedMethod.IsAsync
            ? $"Task<{inheritedReturnCsRaw}>"
            : inheritedReturnCsRaw;
        var refinedReturnCs = refinedMethod.IsAsync
            ? $"Task<{refinedReturnCsRaw}>"
            : refinedReturnCsRaw;
        bool isAsyncCovariant = inheritedMethod.IsAsync || refinedMethod.IsAsync;

        // Build the explicit-interface signature from the *inherited* method. The slot we
        // satisfy (`IBase.Foo(...)`) is whatever the inherited interface emitted, and that
        // signature is dictated by the inherited method's projection — not the refined one.
        // Since AF05 the projected key includes CancellationToken for async members, so the
        // matched-key lookup above (InterfaceImpl.cs:456) only pairs methods of the SAME
        // async-ness; a sync-inherited / async-refined cross-collision (e.g. sync `fooAsync()`
        // vs async `foo()`) no longer collapses and instead emits a normal inherited stub.
        // This forwarder therefore handles same-async covariant returns; building the signature
        // from the inherited method keeps its CT presence/absence matching the inherited slot.
        var parameters = new List<string>();
        var argNames = new List<string>();
        foreach (var param in inheritedMethod.CSSignature.Skip(1))
        {
            if (DefaultParameterOverloadEmitter.IsDebugParameter(param))
                continue;
            if (param.SwiftTypeSpec.IsEmptyTuple)
                continue;
            // inout → `ref` on both the explicit-impl signature and the forward to the refined
            // method (which is also `ref`); argNames is only consumed by that forwarder call below.
            var inoutModifier = param.IsInOut ? "ref " : "";
            var paramTypeName = GetCSharpTypeName(param.SwiftTypeSpec, isParameter: true);
            var paramName = NameProvider.GetCSharpParameterName(param);
            parameters.Add($"{inoutModifier}{paramTypeName} {paramName}");
            argNames.Add($"{inoutModifier}{paramName}");
        }
        if (inheritedMethod.IsAsync)
            parameters.Add($"global::System.Threading.CancellationToken {NameProvider.ResolveCancellationTokenName(inheritedMethod)} = default");

        var inheritedInterfaceName = NameProvider.GetInterfaceName(
            inheritedProto.Name, moduleName: inheritedProto.ModuleDecl?.Name ?? "");
        // Compute the inherited slot name using the inherited interface's own emitted
        // property-name set. Using the proxy's accumulated set would over-include
        // properties from sibling interfaces and from the refined protocol, predicting
        // a `Foo` -> `FooMethod` rename for a slot the inherited interface emitted as
        // plain `Foo` (CS0539/CS0535).
        //
        // First-choice source: the canonical set published by ProtocolHandler when it
        // emitted the inherited interface (matches the gate-evaluated set exactly).
        // Fallback: project from inheritedProto.Properties when the cache hasn't been
        // populated (cross-module inheritance, where the inherited interface's emission
        // ran in a different module). The fallback over-includes gate-skipped properties,
        // but cross-module inheritance is already filtered out at the caller's BFS.
        var inheritedProtoQualifiedName = inheritedProto.SwiftTypeName?.ModuleQualifiedName
                                       ?? $"{inheritedProto.ModuleDecl?.Name ?? "Unknown"}.{inheritedProto.Name}";
        var inheritedInterfacePropertyNames = _emissionContext.GetInterfacePropertyNames(inheritedProtoQualifiedName)
            ?? new HashSet<string>(inheritedProto.Properties.Select(p => NameProvider.GetPropertyName(p)));
        var inheritedMethodName = NameProvider.GetPublicMethodName(
            ProtocolMethodDisambiguator.EffectiveNameInput(inheritedMethod, inheritedProto, _typeDatabase), inheritedMethod.IsAsync, inheritedHasReturn,
            propertyNames: inheritedInterfacePropertyNames,
            isSelfReturning: MethodEnvironment.IsSelfReturningMethod(inheritedMethod),
            parameterCount: inheritedMethod.CSSignature.Skip(1)
                .Count(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !a.SwiftTypeSpec.IsEmptyTuple),
            isMutating: inheritedMethod.IsMutating);

        var paramsString = string.Join(", ", parameters);

        // Dedupe by the explicit-impl C# slot signature. Multiple inheritance paths from the
        // proxy class to the same base interface (e.g. WCDB's PropertyConvertible reaches
        // ColumnConvertible through both ExpressionInOperable and a direct base) re-enter this
        // method with the same `Interface.Method(params)` shape. C# allows a single explicit
        // impl per slot — emit once per (interface, method, params) tuple.
        var explicitImplKey = $"{inheritedInterfaceName}.{inheritedMethodName}({paramsString})";
        if (!emittedExplicitImplSignatures.Add(explicitImplKey))
            return;

        // Verify the C# class hierarchy mirrors the Swift refinement. When it does, the
        // refined dispatch path can satisfy the base contract via a static up-cast. When it
        // doesn't (sibling classes coincidentally exposed through a refined protocol pair —
        // common in WCDB), no safe cast exists, so emit a NotSupportedException stub that
        // satisfies the C# interface contract while signaling the limitation at runtime.
        // Async covariant cases also fall through to the stub: Task<T> is invariant in C#
        // so no synchronous cast forwarder exists, and emitting an async cast wrapper would
        // change the public method's signature in ways the existing pipeline doesn't support.
        // Only a refinement of the inherited protocol answers its slot through its own member: an
        // independent protocol's witness is a different requirement a conformer may implement apart.
        if (castThroughRefinement && !isAsyncCovariant && IsSwiftClassAssignableTo(refinedReturnSpec!, inheritedReturnSpec!))
        {
            var refinedIsSelfReturning = MethodEnvironment.IsSelfReturningMethod(refinedMethod);
            var refinedParameterCount = refinedMethod.CSSignature.Skip(1)
                .Count(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !a.SwiftTypeSpec.IsEmptyTuple);
            var refinedMethodName = NameProvider.GetPublicMethodName(
                ProtocolMethodDisambiguator.EffectiveNameInput(refinedMethod, refinedMethod.ParentDecl as ProtocolDecl, _typeDatabase), refinedMethod.IsAsync, refinedHasReturn,
                propertyNames: propertyNames,
                isSelfReturning: refinedIsSelfReturning,
                parameterCount: refinedParameterCount,
                isMutating: refinedMethod.IsMutating);
            var argsString = string.Join(", ", argNames);
            writer.WriteLine(
                $"{inheritedReturnCs} {inheritedInterfaceName}.{inheritedMethodName}({paramsString}) => " +
                $"({inheritedReturnCs})this.{refinedMethodName}({argsString});");
            return;
        }

        // Sibling-class case: emit a throwing explicit-interface stub. Satisfies CS0738.
        // The message names the refined interface so consumers can switch dispatch paths.
        var refinedInterfaceName = NameProvider.GetInterfaceName(
            refinedMethod.ParentDecl is ProtocolDecl refinedParent ? refinedParent.Name : "",
            moduleName: (refinedMethod.ParentDecl as ProtocolDecl)?.ModuleDecl?.Name ?? "");
        var redirectHint = string.IsNullOrEmpty(refinedInterfaceName)
            ? "Use the refined protocol's dispatch path."
            : $"Use {refinedInterfaceName} (the refined protocol) instead.";
        var stubMessage = castThroughRefinement
            ? $"Refined return type ('{refinedReturnCs}') is not assignable to '{inheritedReturnCs}'. {redirectHint}"
            : $"{inheritedInterfaceName}'s own witness for this member is not reachable on this proxy, and '{refinedReturnCs}' is another protocol's.";
        writer.WriteLine(
            $"{inheritedReturnCs} {inheritedInterfaceName}.{inheritedMethodName}({paramsString}) => " +
            $"throw new NotSupportedException(\"{stubMessage}\");");
        var stubReason = isAsyncCovariant
            ? $"async covariant return '{refinedReturnCs}' is not Task<>-castable to base '{inheritedReturnCs}' "
            : !castThroughRefinement
                ? $"'{refinedReturnCs}' is the return of another protocol's requirement, which does not refine {inheritedProto.Name}, so a cast would run that protocol's witness instead of this one's "
                : $"refined return '{refinedReturnCs}' is not assignable to base '{inheritedReturnCs}' ";
        ReportCollector.RecordMemberSkipped(
            inheritedMethod,
            SkipReason.CovariantReturnNotRepresentable,
            stubReason +
            $"(inherited from {inheritedProto.Name}), and {inheritedProto.Name} has no proxy to forward " +
            $"the call to its own witness; emitted explicit-interface stub that throws " +
            $"NotSupportedException to satisfy CS0738");
    }

    /// <summary>
    /// Returns true when the Swift type <paramref name="refined"/> is the same as, or a
    /// subclass of, <paramref name="base"/> as declared in the type database. Walks the
    /// resolved <see cref="TypeRecord.SuperclassTypeName"/> chain for class types; protocols,
    /// structs, and unresolved types are treated as non-assignable (no class-hierarchy
    /// relationship to walk). Used by the covariant-return forwarder to verify a static
    /// cast from the refined return type to the base return type would succeed.
    /// </summary>
    internal bool IsSwiftClassAssignableTo(TypeSpec refined, TypeSpec @base)
    {
        // Only NamedTypeSpec carries class identity. Closures, tuples, and protocol
        // compositions can't satisfy a class-hierarchy assignment.
        if (refined is not NamedTypeSpec refinedNamed || @base is not NamedTypeSpec baseNamed)
            return false;
        var refinedName = SwiftTypeName.FromTypeSpec(refinedNamed);
        var baseName = SwiftTypeName.FromTypeSpec(baseNamed);
        if (refinedName == null || baseName == null)
            return false;
        if (refinedName.ModuleQualifiedName == baseName.ModuleQualifiedName)
            return true;

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var current = refinedName;
        while (current != null && visited.Add(current.ModuleQualifiedName))
        {
            if (!_typeDatabase.TryGetTypeRecord(current, out var record))
                return false;
            // Only class hierarchies have superclass relationships in C#. Structs and protocols
            // can't satisfy a covariant cast through inheritance.
            if (record.Kind != TypeRecordKind.Class)
                return false;
            if (record.SuperclassTypeName == null)
                return false;
            if (record.SuperclassTypeName.ModuleQualifiedName == baseName.ModuleQualifiedName)
                return true;
            current = record.SuperclassTypeName;
        }
        return false;
    }

    private void EmitPropertyImplementation(CSharpWriter writer, PropertyDecl property, ProtocolDecl protocolDecl, WitnessDispatchEmitter dispatchEmitter)
    {
        var hasGetter = property.Accessors.OfType<GetAccessorDecl>().Any();
        var hasSetter = property.Accessors.OfType<SetAccessorDecl>().Any();
        var csharpTypeName = GetInterfaceCompatiblePropertyTypeName(property);
        var propertyName = NameProvider.GetPropertyName(property);
        var isGetterDispatchable = hasGetter && dispatchEmitter.IsPropertyGetterDispatchable(property);
        var isSetterDispatchable = hasSetter && dispatchEmitter.IsPropertySetterDispatchable(property);
        var isStringProperty = WitnessDispatchEmitter.IsStringDispatchType(property.SwiftTypeSpec);
        var isClassReturnGetter = hasGetter && !isGetterDispatchable && dispatchEmitter.IsPropertyClassReturn(property);
        var isStructReturnGetter = hasGetter && !isGetterDispatchable && !isClassReturnGetter && dispatchEmitter.IsPropertyStructReturn(property);
        var isCollectionReturnGetter = false;

        // Validate that the projected C# property type matches the dispatch strategy.
        // IsPropertyGetterDispatchable checks Swift-side dispatchability, but if the
        // projected type diverges (e.g. Swift.AnyType from incomplete TypeDatabase),
        // the generated return statement would be type-incompatible. Disable dispatch.
        // For blittable types: projected type must be a blittable primitive.
        // For String types: projected type must be SwiftString (not AnyType).
        if (isGetterDispatchable)
        {
            if (isStringProperty)
            {
                if (!IsSwiftStringProjectedType(csharpTypeName))
                    isGetterDispatchable = false;
            }
            else if (dispatchEmitter.IsSwiftClassType(property.SwiftTypeSpec) ||
                     dispatchEmitter.IsIndirectStructType(property.SwiftTypeSpec))
            {
                // Class/struct properties use ClassReturn/StructReturn getter path,
                // not the blittable dispatch path. Force off so they fall through
                // to isClassReturnGetter/isStructReturnGetter (computed above with !isGetterDispatchable).
                isGetterDispatchable = false;
            }
            else if (!WitnessDispatchEmitter.IsBlittablePrimitive(csharpTypeName))
            {
                isGetterDispatchable = false;
            }
        }
        // Re-evaluate ClassReturn/StructReturn now that class/struct types are forced off the blittable path
        if (!isGetterDispatchable && !isClassReturnGetter && !isStructReturnGetter)
        {
            isClassReturnGetter = hasGetter && dispatchEmitter.IsPropertyClassReturn(property);
            isStructReturnGetter = hasGetter && !isClassReturnGetter && dispatchEmitter.IsPropertyStructReturn(property);
        }
        if (isSetterDispatchable)
        {
            if (isStringProperty)
            {
                if (!IsSwiftStringProjectedType(csharpTypeName))
                    isSetterDispatchable = false;
            }
            else if (dispatchEmitter.IsSwiftClassType(property.SwiftTypeSpec) ||
                     dispatchEmitter.IsIndirectStructType(property.SwiftTypeSpec))
            {
                // No setter dispatch for class/struct types yet — defer
                isSetterDispatchable = false;
            }
            else if (!WitnessDispatchEmitter.IsBlittablePrimitive(csharpTypeName))
            {
                isSetterDispatchable = false;
            }
        }
        // Secondary validation for ClassReturn/StructReturn getters: reject if projected type is AnyType
        if (isClassReturnGetter || isStructReturnGetter)
        {
            if (csharpTypeName == "object" ||
                csharpTypeName == TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName)
            {
                isClassReturnGetter = false;
                isStructReturnGetter = false;
            }
        }
        // Collection return getter: check after other paths are excluded
        if (hasGetter && !isGetterDispatchable && !isClassReturnGetter && !isStructReturnGetter
            && dispatchEmitter.IsPropertyCollectionReturn(property))
        {
            isCollectionReturnGetter = true;
        }

        // Optional<class> return getter: nullable direct-pointer (ClassReturn + nil guard).
        var isOptionalClassReturnGetter = false;
        if (hasGetter && !isGetterDispatchable && !isClassReturnGetter && !isStructReturnGetter
            && !isCollectionReturnGetter && dispatchEmitter.IsPropertyOptionalClassReturn(property)
            && csharpTypeName != "object"
            && csharpTypeName != TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName)
        {
            isOptionalClassReturnGetter = true;
        }

        // Existential (any P / (any P)?) return getter: heap-cell carrier + proxy construction.
        var isExistentialReturnGetter = false;
        if (hasGetter && !isGetterDispatchable && !isClassReturnGetter && !isStructReturnGetter
            && !isCollectionReturnGetter && !isOptionalClassReturnGetter
            && dispatchEmitter.IsPropertyExistentialReturn(property))
        {
            isExistentialReturnGetter = true;
        }

        // @objc-optional and custom-actor-isolated (non-@MainActor) properties are NOT witness
        // dispatched: the Swift wrapper walk (and the C# P/Invoke decl walk) skip them via the
        // shared eligibility predicate, so NO SBW accessor symbol exists for them. Force every
        // dispatch path off here — after all the strategy re-evaluations above — so the accessor
        // bodies below fall through to the SB0003 NotSupportedException fallback (which still
        // satisfies the interface) instead of calling a symbol the binary never exported.
        if (!WitnessDispatchEmitter.IsPropertyWitnessDispatchEligible(property, protocolDecl))
        {
            isGetterDispatchable = false;
            isSetterDispatchable = false;
            isClassReturnGetter = false;
            isStructReturnGetter = false;
            isCollectionReturnGetter = false;
            isOptionalClassReturnGetter = false;
            isExistentialReturnGetter = false;
        }

        bool isGetterDispatched = isGetterDispatchable || isClassReturnGetter || isStructReturnGetter
            || isCollectionReturnGetter || isOptionalClassReturnGetter || isExistentialReturnGetter;
        bool isAnyAccessorNonDispatchable =
            (hasGetter && !isGetterDispatched) || (hasSetter && !isSetterDispatchable);
        if (isAnyAccessorNonDispatchable)
        {
            var propReason = dispatchEmitter.GetPropertyNonDispatchReason(property);
            // The property is declared and still usable on a concrete instance — only the
            // protocol-typed path is gone — so this is a degradation row, not a skip.
            ReportCollector.RecordMemberDegraded(
                property, protocolDecl, SkipReason.ProtocolWitnessNotDispatchable,
                propReason ?? "property accessor is not dispatchable via witness table");
            var reasonSuffix = propReason != null
                ? $": {propReason}. Use"
                : ". Use";
            WriteForwardStubObsolete(writer, property, $"This member cannot be called on protocol-typed values{reasonSuffix} a concrete type instead (SB0003).");
        }

        // Mirror the Swift forwarder's merged availability: a requirement newer than its
        // protocol is reachable only above the member's own floor, so the C# member that
        // calls that forwarder must carry the same floor. The emitter drops any platform
        // and version the proxy class already declares.
        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(writer, property, protocolDecl, emitObsolete: false);

        // [SupportedOSPlatform] is compile-time only (CA1416), so nothing stops a consumer who
        // suppresses the diagnostic from calling below the member's floor. What that call meets
        // depends on where the forwarder's callee lives. Over an OS framework the symbol behind
        // the forwarder is weak-linked and resolves to null on an older OS, so the call lands on
        // a null function pointer and faults natively, where no managed catch can reach it. Over
        // a library that ships inside the app the forwarder and its witness are both defined, so
        // the call would have gone through — but Swift's own rule is that a requirement
        // introduced after its protocol is callable only above its own floor, and the witness
        // body is free to touch APIs from that same OS version. We apply the floor uniformly and
        // accept the cost: on an in-app library a below-floor call that happened to work now
        // throws instead. Guard at the same merged floor the attributes advertise, and only where
        // the member raises the floor above the proxy class's own — a member that adds nothing is
        // already covered by the class-level gate. The prefix carries the accessor bodies'
        // relative indent so it can lead the first statement of a raw-string body.
        const string accessorBodyIndent = "    ";
        var getterGuardPrefix = AvailabilityAttributeEmitter.BuildStricterFloorGuardPrefix(
            property.AvailabilityAnnotations, protocolDecl,
            $"{protocolDecl.Name}.{propertyName}", accessorBodyIndent);
        var setterAvailability = AvailabilityHelpers.SelectSetterAnnotations(property);
        var setterGuardPrefix = AvailabilityAttributeEmitter.BuildStricterFloorGuardPrefix(
            setterAvailability, protocolDecl,
            $"{protocolDecl.Name}.{propertyName} setter", accessorBodyIndent);

        writer.WriteLine($"public {csharpTypeName} {propertyName}");
        writer.WriteLine("{");
        writer.Indent++;

        if (hasGetter)
        {
            var accessorSymbol = WitnessDispatchEmitter.GetAccessorSymbol(protocolDecl.Name, "get", property.Name, 0);
            var freeSymbol = WitnessDispatchEmitter.GetFreeSymbol(protocolDecl.Name, "get", property.Name, 0);

            if (isGetterDispatchable && isStringProperty)
            {
                // String getter: decode SBW_Utf8Slice → string (or SwiftString if interface uses that)
                var returnExpr = csharpTypeName == "string" ? "str" : "new Swift.SwiftString(str)";
                writer.WriteLines($$"""
                    get
                    {
                        if (_disposed) throw new ObjectDisposedException(GetType().Name);
                        {{getterGuardPrefix}}if (_csharpImpl != null)
                            return _csharpImpl.{{propertyName}};
                        fixed (ExistentialContainer1* containerPtr = &_swiftContainer)
                        {
                            IntPtr resultPtr = NativeMethods.{{accessorSymbol}}((IntPtr)containerPtr);
                            try
                            {
                                var slice = *(Utf8Slice*)resultPtr;
                                var str = slice.Len > 0
                                    ? global::System.Text.Encoding.UTF8.GetString((byte*)slice.Ptr, (int)slice.Len)
                                    : string.Empty;
                                return {{returnExpr}};
                            }
                            finally { NativeMethods.{{freeSymbol}}(resultPtr); }
                        }
                    }
                    """);
            }
            else if (isGetterDispatchable)
            {
                // Blittable getter: existing MarshalFromSwift path
                // Use the dispatch emitter's canonical blittable type for marshalling,
                // not the interface-projected type which may differ (e.g. Swift.AnyType)
                var marshalType = dispatchEmitter.GetBlittableCSharpType(property.SwiftTypeSpec) ?? csharpTypeName;
                // F1: If property type is narrowed (int/uint), MarshalFromSwift returns nint/nuint — convert.
                // A native-int narrowing goes through the reporting conversion, matching what a
                // concrete type's own property does; any other marshal/interface type mismatch
                // (Swift.AnyType and friends) keeps the plain cast it always had.
                var marshalCall = $"MarshalFromSwift<{marshalType}>(resultPtr)";
                string returnExpr;
                if (marshalType == csharpTypeName)
                {
                    returnExpr = marshalCall;
                }
                else
                {
                    returnExpr = NativeIntOverloadEmitter.TryGetNarrowedType(property.SwiftTypeSpec, out var narrowedPropType)
                        && narrowedPropType == csharpTypeName
                        ? NativeIntOverloadEmitter.BuildCheckedNarrowingExpression(
                            csharpTypeName, marshalCall, propertyName, nativeMemberName: null) ?? $"({csharpTypeName}){marshalCall}"
                        : $"({csharpTypeName}){marshalCall}";
                }

                writer.WriteLines($$"""
                    get
                    {
                        if (_disposed) throw new ObjectDisposedException(GetType().Name);
                        {{getterGuardPrefix}}if (_csharpImpl != null)
                            return _csharpImpl.{{propertyName}};
                        fixed (ExistentialContainer1* containerPtr = &_swiftContainer)
                        {
                            IntPtr resultPtr = NativeMethods.{{accessorSymbol}}((IntPtr)containerPtr);
                            try { return {{returnExpr}}; }
                            finally { NativeMethods.{{freeSymbol}}(resultPtr); }
                        }
                    }
                    """);
            }
            else if (isClassReturnGetter)
            {
                // Non-optional class-return getter: Swift returns a +1 instance (Unmanaged.passRetained),
                // C# adopts via MarshalFromSwift<T>. Safe here ONLY because the gate (IsClassReturn →
                // IsSwiftClassType) excludes ObjC module types and native-remapped types (URL→NSUrl), so
                // the inner is always a pure-Swift ISwiftObject class — for which MarshalFromSwift does
                // NOT dereference the pointer (it routes through the ISwiftObject factory). An ObjC
                // reference (NSObject subclass) would crash here exactly as the optional path did before
                // it was converged onto the projection-driven read; if IsClassReturn is ever widened to
                // admit ObjC inners (as IsOptionalClassReturn already was, via UsesNullablePointerAbi),
                // this branch must move to the same GetINativeObject<T>(ptr, true) read.
                writer.WriteLines($$"""
                    get
                    {
                        if (_disposed) throw new ObjectDisposedException(GetType().Name);
                        {{getterGuardPrefix}}if (_csharpImpl != null)
                            return _csharpImpl.{{propertyName}};
                        fixed (ExistentialContainer1* containerPtr = &_swiftContainer)
                        {
                            IntPtr resultPtr = NativeMethods.{{accessorSymbol}}((IntPtr)containerPtr);
                            try
                            {
                                return ({{csharpTypeName}})Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwift<{{csharpTypeName}}>(resultPtr);
                            }
                            catch { global::Swift.Runtime.Arc.Release(resultPtr); throw; }
                        }
                    }
                    """);
            }
            else if (isStructReturnGetter)
            {
                // StructReturn getter: pre-allocate buffer, Swift writes into it
                // Frozen+RefFields structs: NewFromPayload copies to a new buffer, so original must be freed on success
                bool isFrozenRefFields = dispatchEmitter.IsFrozenStructWithRefFields(property.SwiftTypeSpec);
                var cleanupKeyword = isFrozenRefFields ? "finally" : "catch";
                writer.WriteLines($$"""
                    get
                    {
                        if (_disposed) throw new ObjectDisposedException(GetType().Name);
                        {{getterGuardPrefix}}if (_csharpImpl != null)
                            return _csharpImpl.{{propertyName}};
                        fixed (ExistentialContainer1* containerPtr = &_swiftContainer)
                        {
                            unsafe
                            {
                                var metadata = SwiftObjectHelper<{{csharpTypeName}}>.GetTypeMetadata();
                                IntPtr buffer = (IntPtr)NativeMemory.Alloc(metadata.Size);
                                try
                                {
                                    NativeMethods.{{accessorSymbol}}((IntPtr)containerPtr, buffer);
                                    return ({{csharpTypeName}})Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwift<{{csharpTypeName}}>(buffer);
                                }
                                {{cleanupKeyword}} { NativeMemory.Free((void*)buffer);{{(isFrozenRefFields ? "" : " throw;")}} }
                            }
                        }
                    }
                    """);
            }
            else if (isCollectionReturnGetter)
            {
                // Collection return getter: heap-allocated pointer + typed free
                try
                {
                    // GetCollectionMarshalExpression projects each existential element through the
                    // PRODUCE container conversion; if an element's proxy was suppressed (its
                    // EveryProtocol conformance was not emitted) it throws here, during pure string
                    // projection — before any getter body is written.
                    var marshalExpr = GetCollectionMarshalExpression(property.SwiftTypeSpec, "resultPtr", csharpTypeName);
                    // ObjC-bridgeable containers return a +1 NS* collection pointer with no free
                    // function; the bridge read (GetINativeObject owns: true) adopts the +1, so the
                    // getter reads it directly with no finally-free — same shape as the class-return
                    // getter and the tested concrete container path.
                    if (CdeclParamMapper.IsObjCBridgeableContainer(property.SwiftTypeSpec, _typeDatabase))
                    {
                        writer.WriteLines($$"""
                            get
                            {
                                if (_disposed) throw new ObjectDisposedException(GetType().Name);
                                {{getterGuardPrefix}}if (_csharpImpl != null)
                                    return _csharpImpl.{{propertyName}};
                                fixed (ExistentialContainer1* containerPtr = &_swiftContainer)
                                {
                                    IntPtr resultPtr = NativeMethods.{{accessorSymbol}}((IntPtr)containerPtr);
                                    return {{marshalExpr}};
                                }
                            }
                            """);
                    }
                    else
                    {
                        writer.WriteLines($$"""
                            get
                            {
                                if (_disposed) throw new ObjectDisposedException(GetType().Name);
                                {{getterGuardPrefix}}if (_csharpImpl != null)
                                    return _csharpImpl.{{propertyName}};
                                fixed (ExistentialContainer1* containerPtr = &_swiftContainer)
                                {
                                    IntPtr resultPtr = NativeMethods.{{accessorSymbol}}((IntPtr)containerPtr);
                                    try
                                    {
                                        return {{marshalExpr}};
                                    }
                                    finally { NativeMethods.{{freeSymbol}}(resultPtr); }
                                }
                            }
                            """);
                    }
                }
                catch (SuppressedProxyReferenceException)
                {
                    // A collection element's existential proxy was suppressed. Keep the interface member
                    // present with a throwing getter — matching the scalar existential-return gate
                    // (EmitExistentialReturnPropertyGetterBody) and the retired CoGater's public-member
                    // rewrite. The throw fired during string projection with no body written, so this is
                    // a clean check-via-catch with nothing to roll back (Hazard D).
                    writer.WriteLines($$"""
                        get
                        {
                            throw new NotSupportedException("{{WrapperEmitter.ProxySuppressedMessage}}");
                        }
                        """);
                }
            }
            else if (isOptionalClassReturnGetter)
            {
                // Optional<reference> getter. The witness accessor returns the nullable direct-pointer
                // ABI: nil → IntPtr.Zero, non-nil → a +1 retained instance pointer. Read it through the
                // SAME projection-driven conversion the concrete impl getter uses (the shared
                // AccessorGetterConversionVisitor → OptionalAccessorGetterVisitor), so the read matches
                // the inner's actual reference kind: an ObjC-bridged / -bridgeable / -rooted inner
                // (an NSObject subclass) adopts the +1 via GetINativeObject<T>(ptr, ownsReference: true)
                // and a pure-Swift-class / KeyPath inner adopts it via MarshalFromSwiftObject<T>.
                // Routing an ObjC reference through MarshalFromSwift<T> instead dereferences the object
                // pointer (MarshalFromSwiftCore does Marshal.ReadIntPtr, reading the isa word as if it
                // were the instance) → GetNSObject on garbage → objc_msgSend SIGSEGV. The conversion
                // bakes in the nil guard, so no separate IntPtr.Zero check is needed.
                var innerClassType = csharpTypeName.EndsWith("?", StringComparison.Ordinal)
                    ? csharpTypeName[..^1]
                    : csharpTypeName;
                var optionalProjection = s_projectionFactory.Project(property.SwiftTypeSpec,
                    new ProjectionContext
                    {
                        TypeDatabase = _typeDatabase,
                        IsParameter = false,
                        CurrentModuleName = _moduleName,
                        EmissionContext = _emissionContext,
                    });
                var (optionalReadExpr, _) = optionalProjection is not null
                    ? optionalProjection.Accept(new AccessorGetterConversionVisitor("resultPtr"))
                    : ((string?)null, false);
                // Fallback only when the inner type can't be projected (e.g. an incomplete type
                // database). This is unreachable for any getter that reaches this branch: the
                // isOptionalClassReturnGetter gate ran UsesNullablePointerAbi on the same spec, and
                // the projection factory always resolves Optional<T>. Emit a loud, attributable
                // throw rather than a direct MarshalFromSwift read — that read is the exact
                // dereference-an-ObjC-object-pointer shape that SIGSEGVs for the ObjC-bridged/
                // bridgeable inners UsesNullablePointerAbi admits, so leaving it as the fallback
                // would turn a generator invariant violation into an undebuggable native crash
                // instead of a managed exception.
                optionalReadExpr ??= $"resultPtr == IntPtr.Zero ? ({innerClassType})null : throw new global::System.NotSupportedException(\"Optional reference inner '{innerClassType}' could not be projected for proxy getter '{propertyName}'.\")";
                writer.WriteLines($$"""
                    get
                    {
                        if (_disposed) throw new ObjectDisposedException(GetType().Name);
                        {{getterGuardPrefix}}if (_csharpImpl != null)
                            return _csharpImpl.{{propertyName}};
                        fixed (ExistentialContainer1* containerPtr = &_swiftContainer)
                        {
                            IntPtr resultPtr = NativeMethods.{{accessorSymbol}}((IntPtr)containerPtr);
                            return {{optionalReadExpr}};
                        }
                    }
                    """);
            }
            else if (isExistentialReturnGetter)
            {
                EmitExistentialReturnPropertyGetterBody(writer, property, propertyName, csharpTypeName, accessorSymbol, freeSymbol,
                    AvailabilityAttributeEmitter.BuildStricterFloorGuardStatement(
                        property.AvailabilityAnnotations, protocolDecl, $"{protocolDecl.Name}.{propertyName}"));
            }
            else
            {
                writer.WriteLines($$"""
                    get
                    {
                        if (_disposed) throw new ObjectDisposedException(GetType().Name);
                        if (_csharpImpl != null)
                            return _csharpImpl.{{propertyName}};
                        throw new NotSupportedException(
                            "Cannot get property '{{propertyName}}' on a Swift-backed existential container. " +
                            "Protocol member access is only supported when wrapping a C# implementation.");
                    }
                    """);
            }
        }

        if (hasSetter)
        {
            var setterSymbol = WitnessDispatchEmitter.GetAccessorSymbol(protocolDecl.Name, "set", property.Name, 0);

            // A setter introduced after its property is exported at the later floor, so the `set`
            // accessor carries that floor while the property attribute above keeps the getter's.
            // Same source of truth as the Swift setter forwarder and the setter P/Invoke.
            bool setterAccessorGated = AvailabilityAttributeEmitter.EmitSetterAccessorAvailability(
                writer, property.AvailabilityAnnotations, setterAvailability);
            var ownForMutation = UsesOpaqueContainerLayout(protocolDecl) ? "using var __swiftMutation = this.__SwiftBeginMutation();\n" + accessorBodyIndent : "";

            if (isSetterDispatchable && isStringProperty)
            {
                // String setter: encode to UTF-8, pass SBW_Utf8Slice to Swift
                writer.WriteLines($$"""
                    set
                    {
                        if (_disposed) throw new ObjectDisposedException(GetType().Name);
                        {{setterGuardPrefix}}if (_csharpImpl != null)
                        {
                            _csharpImpl.{{propertyName}} = value;
                            return;
                        }
                        {{ownForMutation}}fixed (ExistentialContainer1* containerPtr = &_swiftContainer)
                        {
                            var str = value?.ToString() ?? string.Empty;
                            var utf8Bytes = global::System.Text.Encoding.UTF8.GetBytes(str);
                            fixed (byte* utf8Ptr = utf8Bytes)
                            {
                                var slice = new Utf8Slice { Ptr = (IntPtr)utf8Ptr, Len = (nint)utf8Bytes.Length };
                                NativeMethods.{{setterSymbol}}((IntPtr)containerPtr, (IntPtr)(&slice));
                            }
                        }
                    }
                    """);
            }
            else if (isSetterDispatchable)
            {
                // Blittable setter: pass value by pointer
                var marshalType = dispatchEmitter.GetBlittableCSharpType(property.SwiftTypeSpec) ?? csharpTypeName;

                writer.WriteLines($$"""
                    set
                    {
                        if (_disposed) throw new ObjectDisposedException(GetType().Name);
                        {{setterGuardPrefix}}if (_csharpImpl != null)
                        {
                            _csharpImpl.{{propertyName}} = value;
                            return;
                        }
                        {{ownForMutation}}fixed (ExistentialContainer1* containerPtr = &_swiftContainer)
                        {
                            var valueCopy = ({{marshalType}})value;
                            NativeMethods.{{setterSymbol}}((IntPtr)containerPtr, (IntPtr)(&valueCopy));
                        }
                    }
                    """);
            }
            else
            {
                writer.WriteLines($$"""
                    set
                    {
                        if (_disposed) throw new ObjectDisposedException(GetType().Name);
                        if (_csharpImpl != null)
                        {
                            _csharpImpl.{{propertyName}} = value;
                            return;
                        }
                        throw new NotSupportedException(
                            "Cannot set property '{{propertyName}}' on a Swift-backed existential container. " +
                            "Protocol member access is only supported when wrapping a C# implementation.");
                    }
                    """);
            }

            if (setterAccessorGated)
                AvailabilityAttributeEmitter.EmitSetterAccessorAvailabilityEpilogue(writer);
        }

        writer.Indent--;
        writer.WriteLine("}");
        writer.WriteLine();
    }

    private void EmitSubscriptImplementation(CSharpWriter writer, SubscriptDecl subscript, ProtocolDecl protocolDecl, int index)
    {
        var returnTypeName = GetCSharpTypeName(subscript.ReturnTypeSpec, isParameter: false);

        // Build parameter list
        var parameters = new List<string>();
        for (int i = 0; i < subscript.IndexParameters.Count; i++)
        {
            var param = subscript.IndexParameters[i];
            var paramTypeName = GetCSharpTypeName(param.SwiftTypeSpec, isParameter: true);
            var paramName = NameProvider.GetCSharpParameterName(param);
            parameters.Add($"{paramTypeName} {paramName}");
        }
        var parametersString = string.Join(", ", parameters);

        var argNames = subscript.IndexParameters.Select(p =>
            NameProvider.GetCSharpParameterName(p)).ToList();
        var argsString = string.Join(", ", argNames);

        // Unconditional: no subscript reverse-dispatches today, so every proxy subscript is a
        // declared-but-degraded member.
        ReportCollector.RecordMemberDegraded(
            subscript, protocolDecl, SkipReason.ProtocolWitnessNotDispatchable,
            "subscript dispatch through a witness table is not yet supported");

        WriteForwardStubObsolete(writer, subscript, "This member cannot be called on protocol-typed values: subscript dispatch is not yet supported. Use a concrete type instead (SB0003).");

        // Same floor the property and method paths carry: a subscript introduced after the
        // protocol that declares it is reachable only above its own floor, and the indexer below
        // forwards to the interface's, which carries that floor. Without this the proxy's indexer
        // is declared at the class's floor and its own forwarding call is CA1416 against the
        // interface member it implements. emitObsolete: false — the SB0003 [Obsolete] above is
        // unconditional, and a second one is CS0579 rather than a warning. A subscript setter
        // cannot carry availability separately from the subscript through the parse path, so both
        // accessors take the subscript's own floor.
        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(writer, subscript, protocolDecl, emitObsolete: false);

        // [SupportedOSPlatform] is compile-time only, so mirror the property path's runtime guard
        // for a consumer who suppresses CA1416 and calls below the floor.
        const string accessorBodyIndent = "    ";
        var subscriptGuardPrefix = AvailabilityAttributeEmitter.BuildStricterFloorGuardPrefix(
            subscript.AvailabilityAnnotations, protocolDecl,
            $"{protocolDecl.Name} subscript", accessorBodyIndent);

        writer.WriteLine($"public {returnTypeName} this[{parametersString}]");
        writer.WriteLine("{");
        writer.Indent++;

        if (subscript.HasGetter)
        {
            writer.WriteLines($$"""
                get
                {
                    {{subscriptGuardPrefix}}if (_disposed) throw new ObjectDisposedException(GetType().Name);
                    if (_csharpImpl != null)
                        return _csharpImpl[{{argsString}}];
                    throw new NotSupportedException(
                        "Cannot get subscript on a Swift-backed existential container. " +
                        "Protocol member access is only supported when wrapping a C# implementation.");
                }
                """);
        }

        if (subscript.HasSetter)
        {
            writer.WriteLines($$"""
                set
                {
                    {{subscriptGuardPrefix}}if (_disposed) throw new ObjectDisposedException(GetType().Name);
                    if (_csharpImpl != null)
                    {
                        _csharpImpl[{{argsString}}] = value;
                        return;
                    }
                    throw new NotSupportedException(
                        "Cannot set subscript on a Swift-backed existential container. " +
                        "Protocol member access is only supported when wrapping a C# implementation.");
                }
                """);
        }

        writer.Indent--;
        writer.WriteLine("}");
        writer.WriteLine();
    }

    private void EmitMethodImplementation(CSharpWriter writer, MethodDecl method, ProtocolDecl protocolDecl, WitnessDispatchEmitter dispatchEmitter, int methodIndex, IReadOnlySet<string>? propertyNames = null)
    {
        var returnType = method.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
        var hasReturn = returnType != null && !returnType.IsEmptyTuple;
        var isStringReturn = hasReturn && WitnessDispatchEmitter.IsStringDispatchType(returnType!);
        var returnTypeName = hasReturn ? GetCSharpTypeName(returnType!, isParameter: false) : "void";

        // Wrap return type for async methods to match interface declaration
        if (method.IsAsync)
        {
            if (returnTypeName == "void")
                returnTypeName = "Task";
            else
                returnTypeName = $"Task<{returnTypeName}>";
        }

        // Build parameter list
        var parameters = new List<string>();
        var argNames = new List<string>();
        // Delegation args for the `_csharpImpl.{method}(...)` fast path. inout params project to
        // `ref` on the interface method, so the delegation must pass `ref name`; the native
        // marshalling path below uses the raw `argNames` instead (it builds arg{i}Slice locals),
        // so the two lists deliberately diverge for inout.
        var csharpImplArgs = new List<string>();
        var projectedParamTypes = new List<string>();
        var paramSwiftTypeSpecs = new List<TypeSpec?>();
        int argIndex = 0;
        foreach (var param in method.CSSignature.Skip(1))
        {
            // Skip debug params and empty tuple () params (zero-sized Void)
            if (DefaultParameterOverloadEmitter.IsDebugParameter(param))
                continue;
            if (param.SwiftTypeSpec.IsEmptyTuple)
                continue;
            var inoutModifier = param.IsInOut ? "ref " : "";
            var paramTypeName = GetCSharpTypeName(param.SwiftTypeSpec, isParameter: true);
            var paramName = NameProvider.GetCSharpParameterName(param);
            parameters.Add($"{inoutModifier}{paramTypeName} {paramName}");
            argNames.Add(paramName);
            csharpImplArgs.Add($"{inoutModifier}{paramName}");
            projectedParamTypes.Add(paramTypeName);
            paramSwiftTypeSpecs.Add(param.SwiftTypeSpec);
            argIndex++;
        }
        // Add CancellationToken to async proxy methods (matches interface + WrapperEmitter emission)
        if (method.IsAsync)
        {
            var ctName = NameProvider.ResolveCancellationTokenName(method);
            parameters.Add($"global::System.Threading.CancellationToken {ctName} = default");
            argNames.Add(ctName);
            csharpImplArgs.Add(ctName);
        }

        var parametersString = string.Join(", ", parameters);
        // argsString feeds the `_csharpImpl.{method}(argsString)` delegations exclusively (the native
        // dispatch path uses argNames), so it carries the `ref` modifier for inout params.
        var argsString = string.Join(", ", csharpImplArgs);

        // This member keeps the requirement's projected parameter names on its public signature, so
        // every local the dispatch body declares lands in the same scope as them. Minting them all
        // through one scope moves a generated local aside when a parameter is spelled like it — the
        // public parameter never moves. Nothing moves when nothing collides, so the overwhelmingly
        // common member emits byte-identical text.
        var bodyScope = new SyntheticNameScope(argNames);
        var containerPtrName = bodyScope.Mint("containerPtr");

        var isSelfReturning = MethodEnvironment.IsSelfReturningMethod(method);
        var methodName = NameProvider.GetPublicMethodName(ProtocolMethodDisambiguator.EffectiveNameInput(method, protocolDecl, _typeDatabase), method.IsAsync, hasReturn,
            propertyNames: propertyNames, isSelfReturning: isSelfReturning,
            parameterCount: method.CSSignature.Skip(1).Count(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !a.SwiftTypeSpec.IsEmptyTuple),
            isMutating: method.IsMutating);
        var dispatchClassification = dispatchEmitter.ClassifyMethodDispatchWithReason(method);
        var dispatchKind = dispatchClassification.Kind;
        var dispatchReason = dispatchClassification.Reason;

        // Secondary C#-side validation for ExistentialReturn — verify proxy class exists
        // and projected return type is a valid interface (not "object" or "AnyType")
        if (dispatchKind == MethodDispatchKind.ExistentialReturn && hasReturn)
        {
            var existentialHandler = new ExistentialHandler(_typeDatabase) { CurrentModuleName = _moduleName };
            // Handle Optional<any Protocol> — unwrap before resolving protocol list
            bool isOptionalExistential = existentialHandler.IsOptionalExistential(returnType!);
            var protocolList = isOptionalExistential
                ? existentialHandler.UnwrapOptionalExistential(returnType!)
                : existentialHandler.ToProtocolListTypeSpec(returnType!);
            if (!CanReadExistentialReturn(existentialHandler, protocolList) ||
                returnTypeName == "object" ||
                returnTypeName == TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName)
            {
                dispatchKind = MethodDispatchKind.NotDispatchable;
                dispatchReason ??= $"projected return type '{returnTypeName}' has no proxy class";
            }
        }

        // Validate projected types for BlittableOrString dispatch
        if (dispatchKind == MethodDispatchKind.BlittableOrString)
        {
            if (hasReturn)
            {
                if (isStringReturn)
                {
                    if (!IsIdiomaticStringType(returnTypeName))
                    {
                        dispatchKind = MethodDispatchKind.NotDispatchable;
                        dispatchReason ??= $"projected return type '{returnTypeName}' is not an idiomatic string type";
                    }
                }
                else if (!WitnessDispatchEmitter.IsBlittablePrimitive(returnTypeName))
                {
                    dispatchKind = MethodDispatchKind.NotDispatchable;
                    dispatchReason ??= $"projected return type '{returnTypeName}' is not a blittable primitive";
                }
            }

            if (dispatchKind == MethodDispatchKind.BlittableOrString)
            {
                if (!ValidateParamProjections(projectedParamTypes, paramSwiftTypeSpecs, dispatchEmitter))
                {
                    dispatchKind = MethodDispatchKind.NotDispatchable;
                    dispatchReason ??= "projected parameter type is not dispatchable";
                }
            }
        }

        // Validate projected types for ThrowingBlittableOrString dispatch (same return + param checks)
        if (dispatchKind == MethodDispatchKind.ThrowingBlittableOrString)
        {
            if (hasReturn)
            {
                if (isStringReturn)
                {
                    if (!IsIdiomaticStringType(returnTypeName))
                    {
                        dispatchKind = MethodDispatchKind.NotDispatchable;
                        dispatchReason ??= $"projected return type '{returnTypeName}' is not an idiomatic string type";
                    }
                }
                else if (!WitnessDispatchEmitter.IsBlittablePrimitive(returnTypeName))
                {
                    dispatchKind = MethodDispatchKind.NotDispatchable;
                    dispatchReason ??= $"projected return type '{returnTypeName}' is not a blittable primitive";
                }
            }

            if (dispatchKind == MethodDispatchKind.ThrowingBlittableOrString)
            {
                if (!ValidateParamProjections(projectedParamTypes, paramSwiftTypeSpecs, dispatchEmitter))
                {
                    dispatchKind = MethodDispatchKind.NotDispatchable;
                    dispatchReason ??= "projected parameter type is not dispatchable";
                }
            }
        }

        // Validate params for ExistentialReturn dispatch (same param validation)
        if (dispatchKind == MethodDispatchKind.ExistentialReturn)
        {
            if (!ValidateParamProjections(projectedParamTypes, paramSwiftTypeSpecs, dispatchEmitter))
            {
                dispatchKind = MethodDispatchKind.NotDispatchable;
                dispatchReason ??= "projected parameter type is not dispatchable";
            }
        }

        // ClosureParameters may also return a non-optional existential. Validate the proxy
        // independently of the closure projections, which deliberately are not ordinary
        // witness-dispatch value parameters.
        if (dispatchKind == MethodDispatchKind.ClosureParameters && hasReturn)
        {
            var existentialHandler = new ExistentialHandler(_typeDatabase) { CurrentModuleName = _moduleName };
            var protocolList = existentialHandler.ToProtocolListTypeSpec(returnType!);
            if (!CanReadExistentialReturn(existentialHandler, protocolList) ||
                returnTypeName == "object" ||
                returnTypeName == TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName)
            {
                dispatchKind = MethodDispatchKind.NotDispatchable;
                dispatchReason ??= $"projected return type '{returnTypeName}' has no proxy class";
            }
        }

        // Secondary C#-side validation for ClassReturn, StructReturn, and BoundGenericReturn:
        // Reject if projected return type is "object" or "AnyType" (TypeDatabase degradation)
        if (dispatchKind is MethodDispatchKind.ClassReturn or MethodDispatchKind.StructReturn or MethodDispatchKind.BoundGenericReturn)
        {
            if (returnTypeName == "object" ||
                returnTypeName == TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName)
            {
                dispatchKind = MethodDispatchKind.NotDispatchable;
                dispatchReason ??= $"projected return type '{returnTypeName}' degraded to AnyType (incomplete type database)";
            }

            // Validate params
            if (dispatchKind is MethodDispatchKind.ClassReturn or MethodDispatchKind.StructReturn or MethodDispatchKind.BoundGenericReturn)
            {
                if (!ValidateParamProjections(projectedParamTypes, paramSwiftTypeSpecs, dispatchEmitter))
                {
                    dispatchKind = MethodDispatchKind.NotDispatchable;
                    dispatchReason ??= "projected parameter type is not dispatchable";
                }
            }
        }

        var isDispatchable = dispatchKind != MethodDispatchKind.NotDispatchable;

        if (!isDispatchable)
        {
            ReportCollector.RecordMemberDegraded(
                method, protocolDecl, SkipReason.ProtocolWitnessNotDispatchable,
                dispatchReason ?? "method is not dispatchable via witness table");
            var reasonSuffix = dispatchReason != null
                ? $": {dispatchReason}. Use"
                : ". Use";
            // An async requirement whose shape keeps it off the real asynchronous witness is called on
            // a C# implementation synchronously; say so where the implementer reads the member.
            var blockingReason = EveryProtocolEmitter.GetBlockingAsyncWitnessReason(method, _typeDatabase);
            var blockingSuffix = "";
            if (blockingReason != null)
            {
                ReportCollector.RecordMemberDegraded(
                    method, protocolDecl, SkipReason.AsyncRequirementCalledSynchronously, blockingReason);
                blockingSuffix = $" Swift calls a C# implementation of this requirement synchronously, blocking its thread until the task completes, because {blockingReason}; an exception or cancellation from that implementation ends the process.";
            }
            WriteForwardStubObsolete(writer, method, $"This member cannot be called on protocol-typed values{reasonSuffix} a concrete type instead (SB0003).{blockingSuffix}");
        }

        // Mirror the Swift forwarder's merged availability — see EmitPropertyImplementation.
        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(writer, method, protocolDecl, emitObsolete: false);
        writer.WriteLine($"public {returnTypeName} {methodName}({parametersString})");
        writer.WriteLine("{");
        writer.Indent++;

        writer.WriteLine("if (_disposed) throw new ObjectDisposedException(GetType().Name);");

        // Same runtime floor check the property accessors carry, for the same reason:
        // [SupportedOSPlatform] is a compile-time analyzer hint, so below the member's floor a
        // consumer who suppresses it would otherwise reach a witness forwarder that is either
        // weak-linked to null (over an OS framework) or defined but calling a witness free to
        // touch APIs from its own OS version (over a library shipped in the app). Refuse the call
        // in both shapes. One guard at body entry covers every dispatch shape this method can take.
        var methodGuard = AvailabilityAttributeEmitter.BuildStricterFloorGuardStatement(
            method.AvailabilityAnnotations, protocolDecl, $"{protocolDecl.Name}.{methodName}");
        if (methodGuard != null)
            writer.WriteLine(methodGuard);

        // A mutating requirement stores the new value back over the container; a borrowed
        // container must be this proxy's own copy first, and a Dispose before the store must wait
        // for it (see __SwiftBeginMutation).
        if (method.IsMutating && dispatchKind != MethodDispatchKind.NotDispatchable && UsesOpaqueContainerLayout(protocolDecl))
            writer.WriteLine($"using var {bodyScope.Mint("__swiftMutation")} = this.__SwiftBeginMutation();");

        if (dispatchKind == MethodDispatchKind.ExistentialReturn)
        {
            EmitExistentialReturnMethodBody(writer, method, protocolDecl, dispatchEmitter, methodIndex, methodName, argsString, argNames, paramSwiftTypeSpecs, bodyScope, returnType!, returnTypeName);
        }
        else if (dispatchKind == MethodDispatchKind.ClosureParameters)
        {
            EmitClosureParameterWitnessMethodBody(
                writer, method, protocolDecl, methodIndex, methodName, argsString, argNames,
                bodyScope, containerPtrName);
        }
        else if (dispatchKind == MethodDispatchKind.BlittableOrString)
        {
            var accessorSymbol = WitnessDispatchEmitter.GetAccessorSymbol(protocolDecl.Name, "method", method.Name, methodIndex);

            if (hasReturn)
            {
                var freeSymbol = WitnessDispatchEmitter.GetFreeSymbol(protocolDecl.Name, "method", method.Name, methodIndex);

                writer.WriteLines($$"""
                    if (_csharpImpl != null)
                        return _csharpImpl.{{methodName}}({{argsString}});
                    fixed (ExistentialContainer1* {{containerPtrName}} = &_swiftContainer)
                    {
                    """);
                writer.Indent++;

                // Declare pin handles before try for exception-safe cleanup
                var pinHandles = EmitPinHandleDeclarations(writer, argNames, paramSwiftTypeSpecs, bodyScope, method: method, dispatchEmitter: dispatchEmitter);
                bool needsOuterTry = pinHandles.Count > 0;

                if (needsOuterTry)
                {
                    writer.WriteLine("try");
                    writer.WriteLine("{");
                    writer.Indent++;
                }

                // Marshal each parameter — String via GCHandle-pinned Utf8Slice, blittable via copy
                EmitMethodParameterMarshalling(writer, argNames, paramSwiftTypeSpecs, bodyScope, dispatchEmitter, method: method);

                // Build P/Invoke call
                var pInvokeArgs = new List<string> { $"(IntPtr){containerPtrName}" };
                pInvokeArgs.AddRange(SliceArguments(argNames.Count, bodyScope));
                var pInvokeArgsString = string.Join(", ", pInvokeArgs);

                var resultPtrName = bodyScope.Mint("resultPtr");
                var sliceName = bodyScope.Mint("slice");

                if (isStringReturn)
                {
                    // String return: decode SBW_Utf8Slice → string
                    writer.WriteLines($$"""
                        IntPtr {{resultPtrName}} = NativeMethods.{{accessorSymbol}}({{pInvokeArgsString}});
                        try
                        {
                            var {{sliceName}} = *(Utf8Slice*){{resultPtrName}};
                            return {{sliceName}}.Len > 0
                                ? global::System.Text.Encoding.UTF8.GetString((byte*){{sliceName}}.Ptr, (int){{sliceName}}.Len)
                                : string.Empty;
                        }
                        finally
                        {
                            NativeMethods.{{freeSymbol}}({{resultPtrName}});
                        }
                        """);
                }
                else
                {
                    // Blittable return: existing MarshalFromSwift path
                    var marshalReturnType = dispatchEmitter.GetBlittableCSharpType(returnType!) ?? GetCSharpTypeName(returnType!);

                    writer.WriteLines($$"""
                        IntPtr {{resultPtrName}} = NativeMethods.{{accessorSymbol}}({{pInvokeArgsString}});
                        try { return MarshalFromSwift<{{marshalReturnType}}>({{resultPtrName}}); }
                        finally
                        {
                            NativeMethods.{{freeSymbol}}({{resultPtrName}});
                        }
                        """);
                }

                if (needsOuterTry)
                {
                    writer.Indent--;
                    writer.WriteLine("}");
                    writer.WriteLine("finally");
                    writer.WriteLine("{");
                    writer.Indent++;
                    EmitPinHandleCleanup(writer, pinHandles);
                    writer.Indent--;
                    writer.WriteLine("}");
                }

                writer.Indent--;
                writer.WriteLine("}");
            }
            else
            {
                if (method.IsAsync)
                {
                    writer.WriteLines($$"""
                        if (_csharpImpl != null)
                            return _csharpImpl.{{methodName}}({{argsString}});
                        fixed (ExistentialContainer1* {{containerPtrName}} = &_swiftContainer)
                        {
                        """);
                }
                else
                {
                    writer.WriteLines($$"""
                        if (_csharpImpl != null)
                        {
                            _csharpImpl.{{methodName}}({{argsString}});
                            return;
                        }
                        fixed (ExistentialContainer1* {{containerPtrName}} = &_swiftContainer)
                        {
                        """);
                }
                writer.Indent++;

                // Declare pin handles before try for exception-safe cleanup
                var pinHandles = EmitPinHandleDeclarations(writer, argNames, paramSwiftTypeSpecs, bodyScope, method: method, dispatchEmitter: dispatchEmitter);
                bool needsOuterTry = pinHandles.Count > 0;

                if (needsOuterTry)
                {
                    writer.WriteLine("try");
                    writer.WriteLine("{");
                    writer.Indent++;
                }

                // Marshal each parameter — String via GCHandle-pinned Utf8Slice, blittable via copy
                EmitMethodParameterMarshalling(writer, argNames, paramSwiftTypeSpecs, bodyScope, dispatchEmitter, method: method);

                var pInvokeArgs = new List<string> { $"(IntPtr){containerPtrName}" };
                pInvokeArgs.AddRange(SliceArguments(argNames.Count, bodyScope));
                var pInvokeArgsString = string.Join(", ", pInvokeArgs);

                writer.WriteLine($"NativeMethods.{accessorSymbol}({pInvokeArgsString});");

                if (needsOuterTry)
                {
                    writer.Indent--;
                    writer.WriteLine("}");
                    writer.WriteLine("finally");
                    writer.WriteLine("{");
                    writer.Indent++;
                    EmitPinHandleCleanup(writer, pinHandles);
                    writer.Indent--;
                    writer.WriteLine("}");
                }

                writer.Indent--;
                writer.WriteLine("}");
            }
        }
        else if (dispatchKind == MethodDispatchKind.ThrowingBlittableOrString)
        {
            EmitThrowingBlittableMethodBody(writer, method, protocolDecl, dispatchEmitter, methodIndex, methodName, argsString, argNames, paramSwiftTypeSpecs, bodyScope, returnType, returnTypeName, hasReturn, isStringReturn);
        }
        else if (dispatchKind == MethodDispatchKind.ClassReturn)
        {
            EmitClassReturnMethodBody(writer, method, protocolDecl, dispatchEmitter, methodIndex, methodName, argsString, argNames, paramSwiftTypeSpecs, bodyScope, returnType!, returnTypeName);
        }
        else if (dispatchKind == MethodDispatchKind.StructReturn)
        {
            EmitStructReturnMethodBody(writer, method, protocolDecl, dispatchEmitter, methodIndex, methodName, argsString, argNames, paramSwiftTypeSpecs, bodyScope, returnType!, returnTypeName);
        }
        else if (dispatchKind == MethodDispatchKind.BoundGenericReturn)
        {
            EmitCollectionReturnMethodBody(writer, method, protocolDecl, dispatchEmitter, methodIndex, methodName, argsString, argNames, paramSwiftTypeSpecs, bodyScope, returnType!, returnTypeName);
        }
        else
        {
            // Non-dispatchable: keep NotSupportedException
            if (hasReturn)
            {
                writer.WriteLines($$"""
                    if (_csharpImpl != null)
                        return _csharpImpl.{{methodName}}({{argsString}});
                    throw new NotSupportedException(
                        "Cannot call method '{{methodName}}' on a Swift-backed existential container. " +
                        "Protocol member access is only supported when wrapping a C# implementation.");
                    """);
            }
            else
            {
                if (method.IsAsync)
                {
                    writer.WriteLines($$"""
                        if (_csharpImpl != null)
                            return _csharpImpl.{{methodName}}({{argsString}});
                        throw new NotSupportedException(
                            "Cannot call method '{{methodName}}' on a Swift-backed existential container. " +
                            "Protocol member access is only supported when wrapping a C# implementation.");
                        """);
                }
                else
                {
                    writer.WriteLines($$"""
                        if (_csharpImpl != null)
                        {
                            _csharpImpl.{{methodName}}({{argsString}});
                            return;
                        }
                        throw new NotSupportedException(
                            "Cannot call method '{{methodName}}' on a Swift-backed existential container. " +
                            "Protocol member access is only supported when wrapping a C# implementation.");
                        """);
                }
            }
        }

        writer.Indent--;
        writer.WriteLine("}");
        writer.WriteLine();
    }

    /// <summary>
    /// Emits the managed half of Swift-vended existential multi-closure forwarding. Each
    /// public delegate is rooted independently until the Swift adapter's ARC box releases it.
    /// </summary>
    private void EmitClosureParameterWitnessMethodBody(
        CSharpWriter writer,
        MethodDecl method,
        ProtocolDecl protocolDecl,
        int methodIndex,
        string methodName,
        string argsString,
        IReadOnlyList<string> argNames,
        SyntheticNameScope bodyScope,
        string containerPtrName)
    {
        var parameters = method.CSSignature.Skip(1)
            .Where(p => !DefaultParameterOverloadEmitter.IsDebugParameter(p) && !p.SwiftTypeSpec.IsEmptyTuple)
            .ToList();
        var closureHandler = new ClosureHandler(_typeDatabase, _moduleName);
        var closureIndexes = Enumerable.Range(0, parameters.Count)
            .Where(i => closureHandler.IsClosure(parameters[i]))
            .ToList();
        var nonClosureIndexes = Enumerable.Range(0, parameters.Count)
            .Where(i => !closureHandler.IsClosure(parameters[i]))
            .ToHashSet();
        var handles = new Dictionary<int, string>();
        var callbacks = new Dictionary<int, string>();

        foreach (var i in closureIndexes)
        {
            var handleName = bodyScope.Mint($"closureHandle{i}");
            handles.Add(i, handleName);
            var parameterName = NameProvider.StripVerbatimPrefix(NameProvider.GetCSharpParameterName(parameters[i]));
            callbacks.Add(i, ClosureHandler.GetCallbackFunctionName(method.Name, parameterName, method.MangledName));
            writer.WriteLine($"global::Swift.Runtime.ClosureHandle {handleName} = default;");
        }

        // One dispatch emitter classifies the arguments for both the hold (declared here, with
        // the other cleanups) and the marshalling below, so every argument passed as the bare
        // pointer of an object the caller owns is held until the call has returned.
        var dispatchEmitter = new WitnessDispatchEmitter(_typeDatabase, _logger, _moduleName, _emissionContext);
        var pinHandles = EmitPinHandleDeclarations(
            writer, argNames.ToList(), parameters.Select(p => (TypeSpec?)p.SwiftTypeSpec).ToList(),
            bodyScope, nonClosureIndexes, dispatchEmitter: dispatchEmitter);

        var returnType = method.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
        var hasReturn = returnType != null && !returnType.IsEmptyTuple;

        if (hasReturn)
            writer.WriteLine($"if (_csharpImpl != null) return _csharpImpl.{methodName}({argsString});");
        else
            writer.WriteLines($$"""
                if (_csharpImpl != null)
                {
                    _csharpImpl.{{methodName}}({{argsString}});
                    return;
                }
                """);
        writer.WriteLine("try");
        writer.WriteLine("{");
        writer.Indent++;

        foreach (var i in closureIndexes)
        {
            writer.WriteLine($"{handles[i]} = new global::Swift.Runtime.ClosureHandle({argNames[i]}, global::Swift.Runtime.ClosureHandlePolicy.Escaping);");
        }

        EmitMethodParameterMarshalling(
            writer, argNames.ToList(), parameters.Select(p => (TypeSpec?)p.SwiftTypeSpec).ToList(),
            bodyScope, dispatchEmitter,
            nonClosureIndexes);

        var resultPtrName = bodyScope.Mint("resultPtr");
        if (hasReturn)
            writer.WriteLine($"IntPtr {resultPtrName} = IntPtr.Zero;");

        writer.WriteLine($"fixed (ExistentialContainer1* {containerPtrName} = &_swiftContainer)");
        writer.WriteLine("{");
        writer.Indent++;
        var pInvokeArgs = new List<string> { $"(IntPtr){containerPtrName}" };
        for (int i = 0; i < parameters.Count; i++)
        {
            if (handles.TryGetValue(i, out var handle))
            {
                pInvokeArgs.Add($"(IntPtr)s_{callbacks[i]}");
                pInvokeArgs.Add($"{handle}.Context");
            }
            else
            {
                pInvokeArgs.Add($"(IntPtr)(&{SliceLocal(bodyScope, i)})");
            }
        }
        var accessorSymbol = WitnessDispatchEmitter.GetAccessorSymbol(
            protocolDecl.Name, "method", method.Name, methodIndex);
        var invocation = $"NativeMethods.{accessorSymbol}({string.Join(", ", pInvokeArgs)})";
        if (hasReturn)
            writer.WriteLine($"{resultPtrName} = {invocation};");
        else
            writer.WriteLine($"{invocation};");
        writer.Indent--;
        writer.WriteLine("}");

        foreach (var handle in handles.Values)
            writer.WriteLine($"{handle}.MarkOwnershipTransferred();");

        if (hasReturn)
        {
            var existentialHandler = new ExistentialHandler(_typeDatabase) { CurrentModuleName = _moduleName };
            var protocolList = existentialHandler.ToProtocolListTypeSpec(returnType!);
            var containerType = existentialHandler.GetCSharpExistentialType(protocolList!);
            var isClassBound = existentialHandler.IsClassBoundArity1Existential(protocolList!);
            existentialHandler.TryGetFilteredProxyClassName(protocolList!, out var proxyClassName);
            proxyClassName = existentialHandler.QualifyProxyClassName(proxyClassName, protocolList!);
            var (preamble, expression) = BuildExistentialHeapCellReadAndConstruct(
                isClassBound, containerType, proxyClassName, bodyScope,
                GetObjCExistentialReturn(existentialHandler, protocolList!));
            var freeSymbol = WitnessDispatchEmitter.GetFreeSymbol(
                protocolDecl.Name, "method", method.Name, methodIndex);
            writer.WriteLine("try");
            writer.WriteLine("{");
            writer.Indent++;
            writer.WriteLines(preamble);
            writer.WriteLine($"return ({GetCSharpTypeName(returnType!, isParameter: false)}){expression};");
            writer.Indent--;
            writer.WriteLine("}");
            writer.WriteLine($"finally {{ NativeMethods.{freeSymbol}({resultPtrName}); }}");
        }

        writer.Indent--;
        writer.WriteLine("}");
        writer.WriteLine("finally");
        writer.WriteLine("{");
        writer.Indent++;
        EmitPinHandleCleanup(writer, pinHandles);
        foreach (var handle in handles.Values)
            writer.WriteLine($"{handle}.Dispose();");
        writer.Indent--;
        writer.WriteLine("}");
    }

    /// <summary>
    /// Emits the common C# dispatch body for methods that return heap-allocated pointer results
    /// (ExistentialReturn and BoundGenericReturn). Both use the same pattern:
    /// _csharpImpl delegation → fixed container → pin handles → marshal params → P/Invoke → error check → result.
    /// </summary>
    private void EmitHeapPointerMethodBody(
        CSharpWriter writer, MethodDecl method,
        WitnessDispatchEmitter dispatchEmitter,
        string methodName, string argsString,
        List<string> argNames, List<TypeSpec?> paramSwiftTypeSpecs,
        SyntheticNameScope bodyScope,
        string accessorSymbol, string freeSymbol,
        string resultExpression,
        string? resultPreamble = null,
        bool isOptionalReturn = false)
    {
        var containerPtrName = bodyScope.Mint("containerPtr");
        var resultPtrName = bodyScope.Mint("resultPtr");
        var errorOutName = bodyScope.Mint("errorOut");

        writer.WriteLines($$"""
            if (_csharpImpl != null)
                return _csharpImpl.{{methodName}}({{argsString}});
            fixed (ExistentialContainer1* {{containerPtrName}} = &_swiftContainer)
            {
            """);
        writer.Indent++;

        // Declare pin handles before try for exception-safe cleanup
        var pinHandles = EmitPinHandleDeclarations(writer, argNames, paramSwiftTypeSpecs, bodyScope, method: method, dispatchEmitter: dispatchEmitter);
        bool needsOuterTry = pinHandles.Count > 0;

        if (needsOuterTry)
        {
            writer.WriteLine("try");
            writer.WriteLine("{");
            writer.Indent++;
        }

        // Marshal each parameter
        EmitMethodParameterMarshalling(writer, argNames, paramSwiftTypeSpecs, bodyScope, dispatchEmitter, method: method);

        // Build P/Invoke call args
        var pInvokeArgs = new List<string> { $"(IntPtr){containerPtrName}" };
        pInvokeArgs.AddRange(SliceArguments(argNames.Count, bodyScope));

        if (method.Throws)
        {
            pInvokeArgs.Add($"(IntPtr)(&{errorOutName})");
            var pInvokeArgsString = string.Join(", ", pInvokeArgs);

            // Throwing pattern: error out-parameter, null result means error
            writer.WriteLines($$"""
                IntPtr {{errorOutName}} = IntPtr.Zero;
                IntPtr {{resultPtrName}} = NativeMethods.{{accessorSymbol}}({{pInvokeArgsString}});
                if ({{resultPtrName}} == IntPtr.Zero)
                {
                """);
            writer.Indent++;
            EmitSwiftErrorHandling(writer, errorOutName, method);
            writer.Indent--;
            if (resultPreamble != null)
            {
                writer.WriteLines($$"""
                    }
                    try
                    {
                        {{resultPreamble}}
                        return {{resultExpression}};
                    }
                    finally { NativeMethods.{{freeSymbol}}({{resultPtrName}}); }
                    """);
            }
            else
            {
                writer.WriteLines($$"""
                    }
                    try
                    {
                        return {{resultExpression}};
                    }
                    finally { NativeMethods.{{freeSymbol}}({{resultPtrName}}); }
                    """);
            }
        }
        else if (isOptionalReturn)
        {
            var pInvokeArgsString = string.Join(", ", pInvokeArgs);

            // Optional existential pattern: IntPtr.Zero → return null
            if (resultPreamble != null)
            {
                writer.WriteLines($$"""
                    IntPtr {{resultPtrName}} = NativeMethods.{{accessorSymbol}}({{pInvokeArgsString}});
                    if ({{resultPtrName}} == IntPtr.Zero) return null;
                    try
                    {
                        {{resultPreamble}}
                        return {{resultExpression}};
                    }
                    finally { NativeMethods.{{freeSymbol}}({{resultPtrName}}); }
                    """);
            }
            else
            {
                writer.WriteLines($$"""
                    IntPtr {{resultPtrName}} = NativeMethods.{{accessorSymbol}}({{pInvokeArgsString}});
                    if ({{resultPtrName}} == IntPtr.Zero) return null;
                    try
                    {
                        return {{resultExpression}};
                    }
                    finally { NativeMethods.{{freeSymbol}}({{resultPtrName}}); }
                    """);
            }
        }
        else
        {
            var pInvokeArgsString = string.Join(", ", pInvokeArgs);

            // Non-throwing, non-optional pattern: direct allocation
            if (resultPreamble != null)
            {
                writer.WriteLines($$"""
                    IntPtr {{resultPtrName}} = NativeMethods.{{accessorSymbol}}({{pInvokeArgsString}});
                    try
                    {
                        {{resultPreamble}}
                        return {{resultExpression}};
                    }
                    finally { NativeMethods.{{freeSymbol}}({{resultPtrName}}); }
                    """);
            }
            else
            {
                writer.WriteLines($$"""
                    IntPtr {{resultPtrName}} = NativeMethods.{{accessorSymbol}}({{pInvokeArgsString}});
                    try
                    {
                        return {{resultExpression}};
                    }
                    finally { NativeMethods.{{freeSymbol}}({{resultPtrName}}); }
                    """);
            }
        }

        if (needsOuterTry)
        {
            writer.Indent--;
            writer.WriteLine("}");
            writer.WriteLine("finally");
            writer.WriteLine("{");
            writer.Indent++;
            EmitPinHandleCleanup(writer, pinHandles);
            writer.Indent--;
            writer.WriteLine("}");
        }

        writer.Indent--;
        writer.WriteLine("}");
    }

    /// <summary>
    /// Emits the C# getter body for a property returning a protocol existential
    /// (<c>any P</c> or <c>(any P)?</c>). Mirrors <see cref="EmitExistentialReturnMethodBody"/>:
    /// the Swift accessor returns a heap cell holding the existential value; the C# side reads
    /// the container, constructs a proxy, and frees the cell. Class-bound (single
    /// superclass-/AnyObject-constrained) existentials read the 2-word
    /// <c>ClassExistentialContainer1</c> carrier and take an independent retain-on-read so the
    /// adopting proxy owns the class reference (released on the proxy's class-bound
    /// Dispose/finalize). Opaque existentials read the 5-word container and adopt the +1 with
    /// the same ownership shape as the method path.
    /// </summary>
    private void EmitExistentialReturnPropertyGetterBody(
        CSharpWriter writer, PropertyDecl property, string propertyName,
        string csharpTypeName, string accessorSymbol, string freeSymbol,
        string? availabilityGuard = null)
    {
        var existentialHandler = new ExistentialHandler(_typeDatabase) { CurrentModuleName = _moduleName };
        bool isOptional = existentialHandler.IsOptionalExistential(property.SwiftTypeSpec);
        var protocolList = isOptional
            ? existentialHandler.UnwrapOptionalExistential(property.SwiftTypeSpec)
            : existentialHandler.ToProtocolListTypeSpec(property.SwiftTypeSpec);
        bool isClassBound = existentialHandler.IsClassBoundArity1Existential(protocolList!);
        existentialHandler.TryGetFilteredProxyClassName(protocolList!, out var proxyClassName);
        proxyClassName = existentialHandler.QualifyProxyClassName(proxyClassName, protocolList!);
        var objCExistential = GetObjCExistentialReturn(existentialHandler, protocolList!);

        // Reverse-dispatch proxy property getter returning `any P` whose proxy class was suppressed
        // (its EveryProtocol conformance was not emitted) or is never emitted (a Self/AT protocol, or a
        // nested protocol whose simple name a top-level protocol's proxy takes) — mirrors
        // EmitExistentialReturnMethodBody.
        // Emit a self-contained throwing getter to keep the interface member present (retired-CoGater
        // public-member parity); local check-and-branch (no checkpoint here — Hazard D). A protocol
        // declared in Objective-C never constructs a proxy.
        if (objCExistential?.NativeInterface == null &&
            existentialHandler.IsProxyReferenceUnavailable(protocolList!, _emissionContext))
        {
            writer.WriteLines($$"""
                get
                {
                    throw new NotSupportedException("{{WrapperEmitter.ProxySuppressedMessage}}");
                }
                """);
            return;
        }
        var publicType = existentialHandler.GetPublicExistentialType(protocolList!);

        writer.WriteLine("get");
        writer.WriteLine("{");
        writer.Indent++;
        writer.WriteLine("if (_disposed) throw new ObjectDisposedException(GetType().Name);");
        if (availabilityGuard != null)
            writer.WriteLine(availabilityGuard);
        writer.WriteLine("if (_csharpImpl != null)");
        writer.Indent++;
        writer.WriteLine($"return _csharpImpl.{propertyName};");
        writer.Indent--;
        writer.WriteLine("fixed (ExistentialContainer1* containerPtr = &_swiftContainer)");
        writer.WriteLine("{");
        writer.Indent++;
        writer.WriteLine($"IntPtr resultPtr = NativeMethods.{accessorSymbol}((IntPtr)containerPtr);");
        if (isOptional)
            writer.WriteLine("if (resultPtr == IntPtr.Zero) return null;");
        writer.WriteLine("try");
        writer.WriteLine("{");
        writer.Indent++;
        // Same class-bound-aware read as the existential method-return path (shared helper):
        // class-bound cells read the 2-word ClassExistentialContainer1 + retain, opaque cells
        // read the full container. Only the surrounding try/finally scaffolding differs.
        var containerType = existentialHandler.GetCSharpExistentialType(protocolList!);
        // A property accessor body carries no user-chosen identifiers — the getter has no
        // parameters and a setter's only one is the compiler's `value` — so nothing here can be
        // shadowed and the scope stays empty, leaving the preferred spellings in place.
        var (preamble, expression) =
            BuildExistentialHeapCellReadAndConstruct(isClassBound, containerType, proxyClassName, new SyntheticNameScope(),
                objCExistential);
        writer.WriteLines(preamble);
        writer.WriteLine($"return ({publicType}){expression};");
        writer.Indent--;
        writer.WriteLine("}");
        writer.WriteLine($"finally {{ NativeMethods.{freeSymbol}(resultPtr); }}");
        writer.Indent--;
        writer.WriteLine("}");
        writer.Indent--;
        writer.WriteLine("}");
    }

    /// <summary>
    /// Emits the C# dispatch body for methods that return protocol existentials.
    /// Uses typed pointer allocation on the Swift side, Unsafe.Read on the C# side to
    /// recover the ExistentialContainer, and constructs a proxy class instance.
    /// Throwing methods use error out-parameter pattern matching GenericClosureBridgeEmitter.
    /// </summary>
    private void EmitExistentialReturnMethodBody(
        CSharpWriter writer, MethodDecl method, ProtocolDecl protocolDecl,
        WitnessDispatchEmitter dispatchEmitter,
        int methodIndex, string methodName, string argsString,
        List<string> argNames, List<TypeSpec?> paramSwiftTypeSpecs,
        SyntheticNameScope bodyScope,
        TypeSpec returnType, string returnTypeName)
    {
        var accessorSymbol = WitnessDispatchEmitter.GetAccessorSymbol(protocolDecl.Name, "method", method.Name, methodIndex);
        var freeSymbol = WitnessDispatchEmitter.GetFreeSymbol(protocolDecl.Name, "method", method.Name, methodIndex);

        // Resolve the existential container type and proxy class name
        var existentialHandler = new ExistentialHandler(_typeDatabase) { CurrentModuleName = _moduleName };
        bool isOptionalExistential = existentialHandler.IsOptionalExistential(returnType);
        var protocolList = isOptionalExistential
            ? existentialHandler.UnwrapOptionalExistential(returnType)
            : existentialHandler.ToProtocolListTypeSpec(returnType);
        var containerType = existentialHandler.GetCSharpExistentialType(protocolList!);
        bool isClassBound = existentialHandler.IsClassBoundArity1Existential(protocolList!);
        existentialHandler.TryGetFilteredProxyClassName(protocolList!, out var proxyClassName);
        proxyClassName = existentialHandler.QualifyProxyClassName(proxyClassName, protocolList!);
        var objCExistential = GetObjCExistentialReturn(existentialHandler, protocolList!);

        // Reverse-dispatch proxy member returning `any P` whose proxy class was suppressed (its
        // EveryProtocol conformance was not emitted) or is never emitted (a Self/AT protocol, or a
        // nested protocol whose simple name a top-level protocol's proxy takes): this proxy cannot
        // construct the existential
        // return value. The C# interface still declares the member, so emit a throwing body to keep
        // the member present — matching the retired CoGater's public-member rewrite. The caller has
        // already written the signature + opening brace + disposed check and closes the brace; this
        // is a local check-and-branch (no member-body checkpoint exists here — Hazard D). A protocol
        // declared in Objective-C never constructs a proxy.
        if (objCExistential?.NativeInterface == null &&
            existentialHandler.IsProxyReferenceUnavailable(protocolList!, _emissionContext))
        {
            writer.WriteLine($"throw new NotSupportedException(\"{WrapperEmitter.ProxySuppressedMessage}\");");
            return;
        }

        // The returned heap cell holds a class-bound (2-word) or opaque (5-word) existential.
        // Reading a class-bound cell as the 40-byte opaque container over-reads 24 bytes past
        // the 16-byte allocation, so the read width must follow class-boundedness — same shape
        // as the property getter.
        var (resultPreamble, resultExpression) =
            BuildExistentialHeapCellReadAndConstruct(isClassBound, containerType, proxyClassName, bodyScope, objCExistential);
        EmitHeapPointerMethodBody(writer, method, dispatchEmitter,
            methodName, argsString, argNames, paramSwiftTypeSpecs, bodyScope,
            accessorSymbol, freeSymbol, resultExpression, resultPreamble, isOptionalReturn: isOptionalExistential);
    }

    /// <summary>
    /// Builds the <c>(preamble, expression)</c> pair that reads a returned existential heap cell
    /// at <c>(void*)resultPtr</c> and constructs the proxy. Class-bound (single
    /// superclass-/<c>AnyObject</c>-constrained) existentials carry a 2-word
    /// <c>[classRef][witnessTable]</c> cell, so they read <c>ClassExistentialContainer1</c>
    /// (16 bytes) and take an independent retain on the class reference — reading the opaque
    /// 5-word <c>ExistentialContainer{N}</c> (40 bytes) over-reads 24 bytes past the heap
    /// allocation. Opaque existentials read the full container and adopt the returned +1.
    /// Single source of truth for the property-getter and method-return existential paths,
    /// which differ only in their surrounding try/finally scaffolding.
    /// <para>
    /// An <c>@objc</c> protocol existential (<paramref name="objCExistential"/>) is one object
    /// pointer, so its cell is one word: the read takes that word and its own +1 (the free releases
    /// the cell's), and resolves the object's existing peer before building a wrapper.
    /// </para>
    /// </summary>
    private static (string preamble, string expression) BuildExistentialHeapCellReadAndConstruct(
        bool isClassBound, string containerType, string proxyClassName, SyntheticNameScope bodyScope,
        ObjCExistentialReturn? objCExistential)
    {
        var resultPtr = bodyScope.Mint("resultPtr");
        var container = bodyScope.Mint("container");

        if (objCExistential is { } objc)
        {
            var objectPointer = bodyScope.Mint("objectPointer");
            var objcPreamble =
                $"var {objectPointer} = Unsafe.Read<IntPtr>((void*){resultPtr});\n"
                + $"global::Swift.Runtime.Arc.UnknownObjectRetain({objectPointer});";
            return (objcPreamble, ExistentialHandler.ObjCExistentialFromPointer(
                objc.PublicType, objc.NativeInterface == null ? proxyClassName : null,
                objc.NativeInterface, objectPointer, owned: true));
        }

        if (isClassBound)
        {
            // Read exactly two words, then take an independent +1 so the adopting proxy owns the
            // class reference for its lifetime (the heap-cell free releases the cell's own +1).
            // The implicit ClassExistentialContainer1 -> ExistentialContainer1 conversion repackages
            // [classRef][witnessTable] into the proxy's container fields. A class-bound `any P`
            // may carry an Objective-C object (a protocol refined by NSObjectProtocol / a UIKit
            // class), so the retain routes through the kind-dispatching unknown-object entry point
            // rather than swift_retain (native-only).
            var preamble =
                $"var {container} = Unsafe.Read<Swift.Runtime.ClassExistentialContainer1>((void*){resultPtr});\n"
                + $"global::Swift.Runtime.Arc.UnknownObjectRetain({container}.ClassRef);";
            return (preamble, $"new {proxyClassName}({container}, ownsContainer: true)");
        }

        // Opaque (5-word) existential. The dispatched Swift accessor returns the existential at +1
        // in a heap cell that the generated free function deinitializes + deallocates (which
        // Destroys the returned +1). A bare bitwise Unsafe.Read would make the adopting proxy share
        // that exact payload, so the heap-cell free AND the proxy's Dispose would each Destroy it —
        // a double-release → UAF/SIGSEGV. Take an INDEPENDENT +1 on read via the
        // existential value witness InitializeWithCopy (the opaque analogue of the class-bound
        // branch's Arc.UnknownObjectRetain above): the proxy then owns its own retained copy, the
        // cell free balances the returned +1, and the proxy's later Destroy balances this copy.
        // Gate the +1 on the SAME ownership predicate as ownsContainer:true — a non-owning proxy
        // must not take the extra retain (it never Destroys, so the +1 would leak).
        if (ExistentialHandler.IsOwnedExistentialContainerType(containerType))
        {
            var existentialMetadata = bodyScope.Mint("existentialMetadata");
            var ownedPreamble =
                $"var {container} = Unsafe.Read<{containerType}>((void*){resultPtr});\n"
                + $"var {existentialMetadata} = Swift.Runtime.TypeMetadata.GetExistentialTypeMetadata({container}.Count);\n"
                + "Swift.Runtime.InteropServices.SwiftMarshal.CopyWireBufferRetains("
                + $"(IntPtr)Unsafe.AsPointer(ref {container}), {resultPtr}, {existentialMetadata});";
            return (ownedPreamble, $"new {proxyClassName}({container}, ownsContainer: true)");
        }

        return ($"var {container} = Unsafe.Read<{containerType}>((void*){resultPtr});",
                $"new {proxyClassName}({container})");
    }

    /// <summary>The C# shape of an <c>@objc</c> protocol existential a witness-dispatched member returns.</summary>
    /// <summary>
    /// Whether a witness-dispatched return of <paramref name="protocolList"/> can be read back: through
    /// its proxy class, or, for a protocol declared in Objective-C, by resolving the object's peer.
    /// </summary>
    private static bool CanReadExistentialReturn(ExistentialHandler existentialHandler, ProtocolListTypeSpec? protocolList)
        => protocolList != null
            && ((existentialHandler.IsObjCProtocolExistential(protocolList)
                    && existentialHandler.GetObjCNativeInterface(protocolList) != null)
                || existentialHandler.TryGetFilteredProxyClassName(protocolList, out _));

    private readonly record struct ObjCExistentialReturn(string PublicType, string? NativeInterface);

    /// <summary>
    /// The <see cref="ObjCExistentialReturn"/> for <paramref name="protocolList"/>, or null when it is
    /// not an <c>@objc</c> protocol existential.
    /// </summary>
    private static ObjCExistentialReturn? GetObjCExistentialReturn(ExistentialHandler existentialHandler, ProtocolListTypeSpec protocolList)
        => existentialHandler.IsObjCProtocolExistential(protocolList)
            ? new ObjCExistentialReturn(
                existentialHandler.GetPublicExistentialType(protocolList),
                existentialHandler.GetObjCNativeInterface(protocolList))
            : null;

    /// <summary>
    /// Emits the C# dispatch body for throwing methods that return blittable/String/void types.
    /// Value-returning: resultPtr == IntPtr.Zero means error; otherwise MarshalFromSwift/Utf8Decode.
    /// Void: errorOut != IntPtr.Zero means error.
    /// </summary>
    private void EmitThrowingBlittableMethodBody(
        CSharpWriter writer, MethodDecl method, ProtocolDecl protocolDecl,
        WitnessDispatchEmitter dispatchEmitter,
        int methodIndex, string methodName, string argsString,
        List<string> argNames, List<TypeSpec?> paramSwiftTypeSpecs,
        SyntheticNameScope bodyScope,
        TypeSpec? returnType, string returnTypeName, bool hasReturn, bool isStringReturn)
    {
        var accessorSymbol = WitnessDispatchEmitter.GetAccessorSymbol(protocolDecl.Name, "method", method.Name, methodIndex);
        var containerPtrName = bodyScope.Mint("containerPtr");
        var resultPtrName = bodyScope.Mint("resultPtr");
        var errorOutName = bodyScope.Mint("errorOut");

        if (hasReturn)
        {
            var freeSymbol = WitnessDispatchEmitter.GetFreeSymbol(protocolDecl.Name, "method", method.Name, methodIndex);

            writer.WriteLines($$"""
                if (_csharpImpl != null)
                    return _csharpImpl.{{methodName}}({{argsString}});
                fixed (ExistentialContainer1* {{containerPtrName}} = &_swiftContainer)
                {
                """);
            writer.Indent++;

            // Declare pin handles before try for exception-safe cleanup
            var pinHandles = EmitPinHandleDeclarations(writer, argNames, paramSwiftTypeSpecs, bodyScope, method: method, dispatchEmitter: dispatchEmitter);
            bool needsOuterTry = pinHandles.Count > 0;

            if (needsOuterTry)
            {
                writer.WriteLine("try");
                writer.WriteLine("{");
                writer.Indent++;
            }

            // Marshal each parameter
            EmitMethodParameterMarshalling(writer, argNames, paramSwiftTypeSpecs, bodyScope, dispatchEmitter, method: method);

            // Build P/Invoke call args
            var pInvokeArgs = new List<string> { $"(IntPtr){containerPtrName}" };
            pInvokeArgs.AddRange(SliceArguments(argNames.Count, bodyScope));
            pInvokeArgs.Add($"(IntPtr)(&{errorOutName})");
            var pInvokeArgsString = string.Join(", ", pInvokeArgs);

            if (isStringReturn)
            {
                var sliceName = bodyScope.Mint("slice");

                // String return with error check: resultPtr == IntPtr.Zero means error
                writer.WriteLines($$"""
                    IntPtr {{errorOutName}} = IntPtr.Zero;
                    IntPtr {{resultPtrName}} = NativeMethods.{{accessorSymbol}}({{pInvokeArgsString}});
                    if ({{resultPtrName}} == IntPtr.Zero)
                    {
                    """);
                writer.Indent++;
                EmitSwiftErrorHandling(writer, errorOutName, method);
                writer.Indent--;
                writer.WriteLines($$"""
                    }
                    try
                    {
                        var {{sliceName}} = *(Utf8Slice*){{resultPtrName}};
                        return {{sliceName}}.Len > 0
                            ? global::System.Text.Encoding.UTF8.GetString((byte*){{sliceName}}.Ptr, (int){{sliceName}}.Len)
                            : string.Empty;
                    }
                    finally
                    {
                        NativeMethods.{{freeSymbol}}({{resultPtrName}});
                    }
                    """);
            }
            else
            {
                // Blittable return with error check
                var marshalReturnType = dispatchEmitter.GetBlittableCSharpType(returnType!) ?? GetCSharpTypeName(returnType!);

                writer.WriteLines($$"""
                    IntPtr {{errorOutName}} = IntPtr.Zero;
                    IntPtr {{resultPtrName}} = NativeMethods.{{accessorSymbol}}({{pInvokeArgsString}});
                    if ({{resultPtrName}} == IntPtr.Zero)
                    {
                    """);
                writer.Indent++;
                EmitSwiftErrorHandling(writer, errorOutName, method);
                writer.Indent--;
                writer.WriteLines($$"""
                    }
                    try { return MarshalFromSwift<{{marshalReturnType}}>({{resultPtrName}}); }
                    finally
                    {
                        NativeMethods.{{freeSymbol}}({{resultPtrName}});
                    }
                    """);
            }

            if (needsOuterTry)
            {
                writer.Indent--;
                writer.WriteLine("}");
                writer.WriteLine("finally");
                writer.WriteLine("{");
                writer.Indent++;
                EmitPinHandleCleanup(writer, pinHandles);
                writer.Indent--;
                writer.WriteLine("}");
            }

            writer.Indent--;
            writer.WriteLine("}");
        }
        else
        {
            // Void throwing: check errorOut after call
            writer.WriteLines($$"""
                if (_csharpImpl != null)
                {
                    _csharpImpl.{{methodName}}({{argsString}});
                    return;
                }
                fixed (ExistentialContainer1* {{containerPtrName}} = &_swiftContainer)
                {
                """);
            writer.Indent++;

            // Declare pin handles before try for exception-safe cleanup
            var pinHandles = EmitPinHandleDeclarations(writer, argNames, paramSwiftTypeSpecs, bodyScope, method: method, dispatchEmitter: dispatchEmitter);
            bool needsOuterTry = pinHandles.Count > 0;

            if (needsOuterTry)
            {
                writer.WriteLine("try");
                writer.WriteLine("{");
                writer.Indent++;
            }

            EmitMethodParameterMarshalling(writer, argNames, paramSwiftTypeSpecs, bodyScope, dispatchEmitter, method: method);

            var pInvokeArgs = new List<string> { $"(IntPtr){containerPtrName}" };
            pInvokeArgs.AddRange(SliceArguments(argNames.Count, bodyScope));
            pInvokeArgs.Add($"(IntPtr)(&{errorOutName})");
            var pInvokeArgsString = string.Join(", ", pInvokeArgs);

            writer.WriteLines($$"""
                IntPtr {{errorOutName}} = IntPtr.Zero;
                NativeMethods.{{accessorSymbol}}({{pInvokeArgsString}});
                if ({{errorOutName}} != IntPtr.Zero)
                {
                """);
            writer.Indent++;
            EmitSwiftErrorHandling(writer, errorOutName, method);
            writer.Indent--;
            writer.WriteLines("""
                }
                """);

            if (needsOuterTry)
            {
                writer.Indent--;
                writer.WriteLine("}");
                writer.WriteLine("finally");
                writer.WriteLine("{");
                writer.Indent++;
                EmitPinHandleCleanup(writer, pinHandles);
                writer.Indent--;
                writer.WriteLine("}");
            }

            writer.Indent--;
            writer.WriteLine("}");
        }
    }

    /// <summary>
    /// Emits the C# dispatch body for methods that return a Swift class.
    /// Uses Unmanaged.passRetained on Swift side; C# wraps IntPtr in NativeMemory + SwiftMarshal.
    /// Matches ExtensionMarshallingHelper.SwiftClass pattern (try/catch, not try/finally).
    /// Throwing: resultPtr == IntPtr.Zero means error (same as ExistentialReturn throwing).
    /// </summary>
    private void EmitClassReturnMethodBody(
        CSharpWriter writer, MethodDecl method, ProtocolDecl protocolDecl,
        WitnessDispatchEmitter dispatchEmitter,
        int methodIndex, string methodName, string argsString,
        List<string> argNames, List<TypeSpec?> paramSwiftTypeSpecs,
        SyntheticNameScope bodyScope,
        TypeSpec returnType, string returnTypeName)
    {
        var accessorSymbol = WitnessDispatchEmitter.GetAccessorSymbol(protocolDecl.Name, "method", method.Name, methodIndex);
        var containerPtrName = bodyScope.Mint("containerPtr");
        var resultPtrName = bodyScope.Mint("resultPtr");
        var errorOutName = bodyScope.Mint("errorOut");

        writer.WriteLines($$"""
            if (_csharpImpl != null)
                return _csharpImpl.{{methodName}}({{argsString}});
            fixed (ExistentialContainer1* {{containerPtrName}} = &_swiftContainer)
            {
            """);
        writer.Indent++;

        // Declare pin handles before try for exception-safe cleanup
        var pinHandles = EmitPinHandleDeclarations(writer, argNames, paramSwiftTypeSpecs, bodyScope, method: method, dispatchEmitter: dispatchEmitter);
        bool needsOuterTry = pinHandles.Count > 0;

        if (needsOuterTry)
        {
            writer.WriteLine("try");
            writer.WriteLine("{");
            writer.Indent++;
        }

        // Marshal each parameter
        EmitMethodParameterMarshalling(writer, argNames, paramSwiftTypeSpecs, bodyScope, dispatchEmitter, method: method);

        // Build P/Invoke call args
        var pInvokeArgs = new List<string> { $"(IntPtr){containerPtrName}" };
        pInvokeArgs.AddRange(SliceArguments(argNames.Count, bodyScope));

        if (method.Throws)
        {
            pInvokeArgs.Add($"(IntPtr)(&{errorOutName})");
            var pInvokeArgsString = string.Join(", ", pInvokeArgs);

            // Throwing: error out-parameter, null result means error
            writer.WriteLines($$"""
                IntPtr {{errorOutName}} = IntPtr.Zero;
                IntPtr {{resultPtrName}} = NativeMethods.{{accessorSymbol}}({{pInvokeArgsString}});
                if ({{resultPtrName}} == IntPtr.Zero)
                {
                """);
            writer.Indent++;
            EmitSwiftErrorHandling(writer, errorOutName, method);
            writer.Indent--;
            writer.WriteLines($$"""
                }
                try
                {
                    return ({{returnTypeName}})Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwift<{{returnTypeName}}>({{resultPtrName}});
                }
                catch { global::Swift.Runtime.Arc.Release({{resultPtrName}}); throw; }
                """);
        }
        else
        {
            var pInvokeArgsString = string.Join(", ", pInvokeArgs);

            // Non-throwing: direct class return
            writer.WriteLines($$"""
                IntPtr {{resultPtrName}} = NativeMethods.{{accessorSymbol}}({{pInvokeArgsString}});
                try
                {
                    return ({{returnTypeName}})Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwift<{{returnTypeName}}>({{resultPtrName}});
                }
                catch { global::Swift.Runtime.Arc.Release({{resultPtrName}}); throw; }
                """);
        }

        if (needsOuterTry)
        {
            writer.Indent--;
            writer.WriteLine("}");
            writer.WriteLine("finally");
            writer.WriteLine("{");
            writer.Indent++;
            EmitPinHandleCleanup(writer, pinHandles);
            writer.Indent--;
            writer.WriteLine("}");
        }

        writer.Indent--;
        writer.WriteLine("}");
    }

    /// <summary>
    /// Emits the C# dispatch body for methods that return a non-frozen struct.
    /// C# pre-allocates buffer via NativeMemory.Alloc(metadata.Size), passes as resultBuf.
    /// Swift writes into buffer. SafeHandle takes ownership via SwiftMarshal.MarshalFromSwift.
    /// Non-frozen structs: try/catch (SafeHandle takes buffer ownership on success).
    /// Frozen+RefFields structs: try/finally (NewFromPayload copies to new buffer, original must be freed).
    /// Throwing: errorOut != IntPtr.Zero means error (same as void throwing pattern).
    /// </summary>
    private void EmitStructReturnMethodBody(
        CSharpWriter writer, MethodDecl method, ProtocolDecl protocolDecl,
        WitnessDispatchEmitter dispatchEmitter,
        int methodIndex, string methodName, string argsString,
        List<string> argNames, List<TypeSpec?> paramSwiftTypeSpecs,
        SyntheticNameScope bodyScope,
        TypeSpec returnType, string returnTypeName)
    {
        var accessorSymbol = WitnessDispatchEmitter.GetAccessorSymbol(protocolDecl.Name, "method", method.Name, methodIndex);
        bool isFrozenRefFields = dispatchEmitter.IsFrozenStructWithRefFields(returnType);
        var cleanupKeyword = isFrozenRefFields ? "finally" : "catch";
        var containerPtrName = bodyScope.Mint("containerPtr");
        var metadataName = bodyScope.Mint("metadata");
        var bufferName = bodyScope.Mint("buffer");
        var indirectResultName = bodyScope.Mint("indirectResult");
        var errorOutName = bodyScope.Mint("errorOut");

        writer.WriteLines($$"""
            if (_csharpImpl != null)
                return _csharpImpl.{{methodName}}({{argsString}});
            fixed (ExistentialContainer1* {{containerPtrName}} = &_swiftContainer)
            {
            """);
        writer.Indent++;

        // Declare pin handles before try for exception-safe cleanup
        var pinHandles = EmitPinHandleDeclarations(writer, argNames, paramSwiftTypeSpecs, bodyScope, method: method, dispatchEmitter: dispatchEmitter);
        bool needsOuterTry = pinHandles.Count > 0;

        if (needsOuterTry)
        {
            writer.WriteLine("try");
            writer.WriteLine("{");
            writer.Indent++;
        }

        // Marshal each parameter
        EmitMethodParameterMarshalling(writer, argNames, paramSwiftTypeSpecs, bodyScope, dispatchEmitter, method: method);

        // Build P/Invoke call args: containerPtr + resultBuf + params + errorOut
        // resultBuf inserted below after buffer allocation
        var argPInvokeList = SliceArguments(argNames.Count, bodyScope).ToList();

        if (method.Throws)
        {
            // Throwing struct return: errorOut check, void P/Invoke
            writer.WriteLines($$"""
                unsafe
                {
                    var {{metadataName}} = SwiftObjectHelper<{{returnTypeName}}>.GetTypeMetadata();
                    IntPtr {{bufferName}} = (IntPtr)NativeMemory.Alloc({{metadataName}}.Size);
                    try
                    {
                        var {{indirectResultName}} = new SwiftIndirectResult((void*){{bufferName}});
                        IntPtr {{errorOutName}} = IntPtr.Zero;
                """);
            writer.Indent += 2;

            var throwingPInvokeArgs = new List<string> { $"(IntPtr){containerPtrName}", $"(IntPtr){indirectResultName}.Value" };
            throwingPInvokeArgs.AddRange(argPInvokeList);
            throwingPInvokeArgs.Add($"(IntPtr)(&{errorOutName})");
            var throwingPInvokeArgsString = string.Join(", ", throwingPInvokeArgs);

            writer.WriteLines($$"""
                        NativeMethods.{{accessorSymbol}}({{throwingPInvokeArgsString}});
                        if ({{errorOutName}} != IntPtr.Zero)
                        {
                """);
            writer.Indent += 3;
            EmitSwiftErrorHandling(writer, errorOutName, method);
            writer.Indent -= 3;
            writer.WriteLines($$"""
                        }
                        return ({{returnTypeName}})Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwift<{{returnTypeName}}>({{bufferName}});
                    }
                    {{cleanupKeyword}} { NativeMemory.Free((void*){{bufferName}});{{(isFrozenRefFields ? "" : " throw;")}} }
                }
                """);
            writer.Indent -= 2;
        }
        else
        {
            // Non-throwing struct return
            var nonThrowingPInvokeArgs = new List<string> { $"(IntPtr){containerPtrName}", $"(IntPtr){indirectResultName}.Value" };
            nonThrowingPInvokeArgs.AddRange(argPInvokeList);
            var nonThrowingPInvokeArgsString = string.Join(", ", nonThrowingPInvokeArgs);

            writer.WriteLines($$"""
                unsafe
                {
                    var {{metadataName}} = SwiftObjectHelper<{{returnTypeName}}>.GetTypeMetadata();
                    IntPtr {{bufferName}} = (IntPtr)NativeMemory.Alloc({{metadataName}}.Size);
                    try
                    {
                        var {{indirectResultName}} = new SwiftIndirectResult((void*){{bufferName}});
                        NativeMethods.{{accessorSymbol}}({{nonThrowingPInvokeArgsString}});
                        return ({{returnTypeName}})Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwift<{{returnTypeName}}>({{bufferName}});
                    }
                    {{cleanupKeyword}} { NativeMemory.Free((void*){{bufferName}});{{(isFrozenRefFields ? "" : " throw;")}} }
                }
                """);
        }

        if (needsOuterTry)
        {
            writer.Indent--;
            writer.WriteLine("}");
            writer.WriteLine("finally");
            writer.WriteLine("{");
            writer.Indent++;
            EmitPinHandleCleanup(writer, pinHandles);
            writer.Indent--;
            writer.WriteLine("}");
        }

        writer.Indent--;
        writer.WriteLine("}");
    }

    /// <summary>
    /// Emits parameter marshalling for dispatched methods.
    /// String params: encode to UTF-8 bytes, pin via GCHandle, wrap in Utf8Slice.
    /// Class/struct params: extract SafeHandle payload pointer via Payload.DangerousGetHandle().
    /// Blittable params: simple copy.
    /// All params end up as arg{i}Slice for uniform pointer passing.
    /// Handle variables must be pre-declared by EmitPinHandleDeclarations before the enclosing try block.
    /// </summary>
    private static void EmitMethodParameterMarshalling(CSharpWriter writer, List<string> argNames, List<TypeSpec?> paramSwiftTypeSpecs, SyntheticNameScope bodyScope, WitnessDispatchEmitter? dispatchEmitter = null, IReadOnlySet<int>? includedIndexes = null, MethodDecl? method = null)
    {
        var inOutIndexes = InOutSlotIndexes(method, dispatchEmitter, paramSwiftTypeSpecs);
        for (int i = 0; i < argNames.Count; i++)
        {
            if (includedIndexes != null && !includedIndexes.Contains(i))
                continue;
            if (inOutIndexes.Contains(i))
                continue;
            var sliceName = SliceLocal(bodyScope, i);
            if (WitnessDispatchEmitter.IsStringDispatchType(paramSwiftTypeSpecs[i]))
            {
                // String parameter: encode to UTF-8, pin via GCHandle, wrap in Utf8Slice
                var handleName = bodyScope.Mint($"arg{i}Handle");
                var bytesName = bodyScope.Mint($"arg{i}Bytes");
                writer.WriteLine($"var {bytesName} = global::System.Text.Encoding.UTF8.GetBytes({argNames[i]} ?? string.Empty);");
                writer.WriteLine($"{handleName} = GCHandle.Alloc({bytesName}, GCHandleType.Pinned);");
                writer.WriteLine($"var {sliceName} = new Utf8Slice {{ Ptr = {handleName}.AddrOfPinnedObject(), Len = (nint){bytesName}.Length }};");
            }
            else if (ReadsObjectPointer(dispatchEmitter, paramSwiftTypeSpecs[i]))
            {
                // ObjC-backed classes use .Handle (ObjC/CF pointer), pure Swift classes use .Payload.
                // The .Handle set is the full union of ObjC-rooted (NSObject subclass), ObjC-bridged
                // (native-remapped .NET binding like CoreGraphics.CGContext, which carries objcBridged
                // but is not NSObject-rooted), and ObjC-bridgeable — none of which expose a .Payload.
                if (dispatchEmitter.UsesHandleAccessor(paramSwiftTypeSpecs[i]))
                    writer.WriteLine($"var {sliceName} = {argNames[i]}.Handle;");
                else
                    writer.WriteLine($"var {sliceName} = {argNames[i]}.Payload.DangerousGetHandle();");
            }
            else
            {
                // Blittable parameter: simple copy
                writer.WriteLine($"var {sliceName} = {argNames[i]};");
            }
        }
    }

    /// <summary>
    /// The per-parameter wire-slice local for index <paramref name="index"/>, minted through the
    /// member's body scope so it stays distinct from a parameter spelled the same way.
    /// </summary>
    private static string SliceLocal(SyntheticNameScope bodyScope, int index)
        => bodyScope.Mint($"arg{index}Slice");

    /// <summary>
    /// Builds the <c>(IntPtr)(&amp;arg{i}Slice)</c> P/Invoke arguments for every dispatched
    /// parameter, reading the same slice locals <see cref="EmitMethodParameterMarshalling"/> declares.
    /// </summary>
    private static IEnumerable<string> SliceArguments(int count, SyntheticNameScope bodyScope)
    {
        for (int i = 0; i < count; i++)
            yield return $"(IntPtr)(&{SliceLocal(bodyScope, i)})";
    }

    /// <summary>
    /// Emits the cleanup statements <see cref="EmitPinHandleDeclarations"/> collected: GCHandle frees
    /// for pinned string parameters, and the read-back of every <c>inout</c> slot into its <c>ref</c>
    /// parameter.
    /// </summary>
    private static void EmitPinHandleCleanup(CSharpWriter writer, List<string> cleanupStatements)
    {
        foreach (var statement in cleanupStatements)
        {
            writer.WriteLine(statement);
        }
    }

    /// <summary>
    /// Indexes of the dispatched parameters of <paramref name="method"/> that are <c>inout</c> and lent
    /// to Swift as a slot declared ahead of the dispatch try block. An indirect struct is not among them:
    /// its payload pointer already addresses storage Swift mutates in place, so it marshals like a
    /// by-value struct and needs no read-back.
    /// </summary>
    private static HashSet<int> InOutSlotIndexes(MethodDecl? method, WitnessDispatchEmitter? dispatchEmitter, List<TypeSpec?> paramSwiftTypeSpecs)
    {
        var indexes = new HashSet<int>();
        if (method is null || dispatchEmitter is null)
            return indexes;
        var dispatched = method.CSSignature.Skip(1)
            .Where(p => !DefaultParameterOverloadEmitter.IsDebugParameter(p) && !p.SwiftTypeSpec.IsEmptyTuple)
            .ToList();
        for (int i = 0; i < dispatched.Count && i < paramSwiftTypeSpecs.Count; i++)
        {
            if (!dispatched[i].IsInOut)
                continue;
            // String is checked first, as the Swift accessor does: it lowers to a String cell,
            // never to the indirect-struct payload it would otherwise classify as.
            if (WitnessDispatchEmitter.IsStringDispatchType(paramSwiftTypeSpecs[i])
                || !dispatchEmitter.IsIndirectStructType(paramSwiftTypeSpecs[i]))
                indexes.Add(i);
        }
        return indexes;
    }

    /// <summary>
    /// True when <see cref="EmitMethodParameterMarshalling"/> passes a (non-string, non-inout)
    /// dispatched argument as the pointer read off its wrapper (<c>.Handle</c> or the payload).
    /// <see cref="EmitPinHandleDeclarations"/> holds each such argument until the call returns.
    /// </summary>
    private static bool ReadsObjectPointer(
        [global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] WitnessDispatchEmitter? dispatchEmitter, TypeSpec? swiftType)
        => dispatchEmitter != null
           && (dispatchEmitter.UsesHandleAccessor(swiftType)
               || dispatchEmitter.IsSwiftClassType(swiftType)
               || dispatchEmitter.IsIndirectStructType(swiftType));

    /// <summary>
    /// Emits GCHandle variable declarations initialized to default before try blocks.
    /// This ensures handles can be safely checked with IsAllocated in finally blocks
    /// even if an exception occurs during allocation of subsequent handles.
    /// </summary>
    private static List<string> EmitPinHandleDeclarations(CSharpWriter writer, List<string> argNames, List<TypeSpec?> paramSwiftTypeSpecs, SyntheticNameScope bodyScope, IReadOnlySet<int>? includedIndexes = null, MethodDecl? method = null, WitnessDispatchEmitter? dispatchEmitter = null)
    {
        var cleanupStatements = new List<string>();
        var inOutIndexes = InOutSlotIndexes(method, dispatchEmitter, paramSwiftTypeSpecs);
        for (int i = 0; i < argNames.Count; i++)
        {
            if (includedIndexes != null && !includedIndexes.Contains(i))
                continue;
            if (inOutIndexes.Contains(i))
            {
                // Swift mutates an inout slot in place and leaves it holding the value it last
                // assigned whether the requirement returns or throws, so the read-back sits in the
                // finally. Declaring the slot here, ahead of the try, keeps it in scope there.
                var sliceName = SliceLocal(bodyScope, i);
                var arg = argNames[i];
                if (WitnessDispatchEmitter.IsStringDispatchType(paramSwiftTypeSpecs[i]))
                {
                    writer.WriteLine($"var {sliceName} = global::Swift.Runtime.InteropServices.SwiftMarshal.AllocateInOutStringCell({arg});");
                    cleanupStatements.Add($"{arg} = global::Swift.Runtime.InteropServices.SwiftMarshal.TakeInOutStringCell({sliceName});");
                }
                else if (dispatchEmitter!.IsSwiftClassType(paramSwiftTypeSpecs[i]))
                {
                    // The slot owns a +1 of its own: Swift releases it when assigning a new instance,
                    // and the read-back adopts whichever +1 the slot holds afterwards.
                    writer.WriteLine($"var {sliceName} = {arg}.Payload.DangerousGetHandle();");
                    writer.WriteLine($"global::Swift.Runtime.Arc.UnknownObjectRetain({sliceName});");
                    cleanupStatements.Add($"global::Swift.Runtime.InteropServices.SwiftMarshal.AdoptInOutClassReference(ref {arg}, {sliceName});");
                }
                else
                {
                    writer.WriteLine($"var {sliceName} = {arg};");
                    cleanupStatements.Add($"{arg} = {sliceName};");
                }
                continue;
            }
            if (WitnessDispatchEmitter.IsStringDispatchType(paramSwiftTypeSpecs[i]))
            {
                var handleName = bodyScope.Mint($"arg{i}Handle");
                writer.WriteLine($"var {handleName} = default(GCHandle);");
                cleanupStatements.Add($"if ({handleName}.IsAllocated) {handleName}.Free();");
            }
            else if (ReadsObjectPointer(dispatchEmitter, paramSwiftTypeSpecs[i]))
            {
                // EmitMethodParameterMarshalling passes this argument as the bare pointer of an object
                // the caller owns; reading it is the wrapper's last use, so it is held until the
                // dispatch call has returned or thrown.
                cleanupStatements.Add(LiveHandleExpressions.ArgumentKeepAlive(argNames[i]));
            }
        }
        return cleanupStatements;
    }

    /// <summary>
    /// Validates that all param projections are compatible with witness dispatch.
    /// Returns false if any param has an incompatible projection.
    /// </summary>
    private static bool ValidateParamProjections(List<string> projectedParamTypes, List<TypeSpec?> paramSwiftTypeSpecs, WitnessDispatchEmitter dispatchEmitter)
    {
        for (int i = 0; i < projectedParamTypes.Count; i++)
        {
            if (!IsParamProjectionValid(paramSwiftTypeSpecs[i], projectedParamTypes[i], dispatchEmitter))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Checks if a single param's projected C# type is valid for witness dispatch.
    /// String: must be idiomatic string type. Class/struct: must not be degraded to "object" or AnyType.
    /// Otherwise: must be blittable primitive.
    /// </summary>
    private static bool IsParamProjectionValid(TypeSpec? swiftType, string projectedType, WitnessDispatchEmitter dispatchEmitter)
    {
        if (WitnessDispatchEmitter.IsStringDispatchType(swiftType))
            return IsIdiomaticStringType(projectedType);

        if (dispatchEmitter.IsSwiftClassType(swiftType) || dispatchEmitter.IsIndirectStructType(swiftType))
        {
            // Class/struct param: reject if projected type degraded to "object" or AnyType
            return projectedType != "object" &&
                   projectedType != TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName;
        }

        return WitnessDispatchEmitter.IsBlittablePrimitive(projectedType);
    }

    /// <summary>
    /// Gets the C# marshal expression for a collection return type using the TypeProjectionFactory:
    /// MarshalFromSwift&lt;ContainerType&gt;(ptr), read through the projection's container conversion.
    /// A collection with no projection (one of bound generic Swift classes, <c>Set&lt;Box&lt;String&gt;&gt;</c>)
    /// is public as its raw container type, <paramref name="rawTypeName"/>, which is what is read.
    /// </summary>
    private string GetCollectionMarshalExpression(TypeSpec returnTypeSpec, string ptrVar, string rawTypeName)
    {
        var factory = new TypeProjectionFactory();
        var projection = factory.Project(returnTypeSpec, new ProjectionContext
        {
            TypeDatabase = _typeDatabase,
            IsParameter = false,
            GenericContext = GenericContext.Empty,
            // A proxy method returning a collection of existentials (e.g. [any Boxable]) projects each
            // element through ExistentialProjection's PRODUCE container conversion. Thread CurrentModuleName
            // (cross-module proxy qualification) and EmissionContext (the change-8 suppression gate) so a
            // suppressed element proxy throws/stubs here instead of leaking `new {Proxy}(` into the body.
            CurrentModuleName = _moduleName,
            EmissionContext = _emissionContext
        });
        if (projection == null)
            return $"Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwift<{rawTypeName}>({ptrVar})";

        // ObjC-bridgeable containers cross the boundary as a whole NS* collection pointer (the Swift
        // wrapper returns Unmanaged.passRetained(result as AnyObject).toOpaque()), NOT a native Swift
        // container box. GetReturnContainerConversion returns a self-contained expression that reads
        // the pointer via GetINativeObject<NS*>(ptr, owns: true) — adopting the +1 — so it is used
        // directly on the real pointer, never composed after a native-container MarshalFromSwift read.
        if (projection.UsesObjCContainerBridge)
        {
            var bridgeConversion = projection.GetReturnContainerConversion(ptrVar);
            if (bridgeConversion != null)
                return bridgeConversion;
        }

        // The conversion wraps the read container (a Set's ToHashSet, a Dictionary's AsProjected), so it
        // is given the whole read expression rather than composed as a suffix.
        var read = $"Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwift<{projection.ContainerTypeName}>({ptrVar})";
        return projection.GetReturnContainerConversion(read) ?? read;
    }

    /// <summary>
    /// Emits the C# dispatch body for methods that return collection types (Array, Dictionary, Set).
    /// Uses the same heap-allocated pointer + free function pattern as ExistentialReturn,
    /// but uses TypeProjectionFactory for the return conversion.
    /// </summary>
    private void EmitCollectionReturnMethodBody(
        CSharpWriter writer, MethodDecl method, ProtocolDecl protocolDecl,
        WitnessDispatchEmitter dispatchEmitter,
        int methodIndex, string methodName, string argsString,
        List<string> argNames, List<TypeSpec?> paramSwiftTypeSpecs,
        SyntheticNameScope bodyScope,
        TypeSpec returnType, string returnTypeName)
    {
        var accessorSymbol = WitnessDispatchEmitter.GetAccessorSymbol(protocolDecl.Name, "method", method.Name, methodIndex);
        var freeSymbol = WitnessDispatchEmitter.GetFreeSymbol(protocolDecl.Name, "method", method.Name, methodIndex);

        string resultExpression;
        try
        {
            // GetCollectionMarshalExpression projects each existential element through the PRODUCE
            // container conversion; if an element's proxy was suppressed (its EveryProtocol conformance
            // was not emitted) it throws here, during pure string projection — before EmitHeapPointerMethodBody
            // writes any body.
            resultExpression = GetCollectionMarshalExpression(returnType, bodyScope.Mint("resultPtr"), returnTypeName);
        }
        catch (SuppressedProxyReferenceException)
        {
            // A collection element's existential proxy was suppressed. The dispatcher already wrote the
            // signature + opening brace + disposed check and closes the brace; emit a throwing body to
            // keep the member present — matching the scalar existential-return gate
            // (EmitExistentialReturnMethodBody) and the retired CoGater's public-member rewrite. The throw
            // fired during string projection with no body written, so nothing needs rolling back (Hazard D).
            writer.WriteLine($"throw new NotSupportedException(\"{WrapperEmitter.ProxySuppressedMessage}\");");
            return;
        }

        // ObjC-bridgeable containers return a +1 NS* collection pointer with no free function; the
        // bridge read (GetINativeObject owns: true, baked into resultExpression) adopts the +1, so the
        // body reads it directly with no finally-free — the whole-container "design b" the concrete
        // and property-getter paths already use. Native Swift container boxes keep the free pattern.
        if (CdeclParamMapper.IsObjCBridgeableContainer(returnType, _typeDatabase))
        {
            EmitObjCBridgedContainerReturnMethodBody(writer, method, dispatchEmitter,
                methodName, argsString, argNames, paramSwiftTypeSpecs, bodyScope,
                accessorSymbol, resultExpression);
            return;
        }

        EmitHeapPointerMethodBody(writer, method, dispatchEmitter,
            methodName, argsString, argNames, paramSwiftTypeSpecs, bodyScope,
            accessorSymbol, freeSymbol, resultExpression);
    }

    /// <summary>
    /// Emits the C# dispatch body for methods returning an ObjC-bridgeable whole container
    /// (Set/Array/Dictionary of an _ObjectiveCBridgeable element). The Swift accessor returns a +1
    /// retained NS* collection pointer (Unmanaged.passRetained(result as AnyObject)); the C# read
    /// (<paramref name="resultExpression"/>) adopts the +1 via GetINativeObject(..., owns: true).
    /// No free function and no ARC-release catch: the bridge read owns the pointer, so releasing it
    /// again would over-release. Mirrors the no-free property-getter and concrete container paths.
    /// </summary>
    private void EmitObjCBridgedContainerReturnMethodBody(
        CSharpWriter writer, MethodDecl method,
        WitnessDispatchEmitter dispatchEmitter,
        string methodName, string argsString,
        List<string> argNames, List<TypeSpec?> paramSwiftTypeSpecs,
        SyntheticNameScope bodyScope,
        string accessorSymbol, string resultExpression)
    {
        var containerPtrName = bodyScope.Mint("containerPtr");
        var resultPtrName = bodyScope.Mint("resultPtr");
        var errorOutName = bodyScope.Mint("errorOut");

        writer.WriteLines($$"""
            if (_csharpImpl != null)
                return _csharpImpl.{{methodName}}({{argsString}});
            fixed (ExistentialContainer1* {{containerPtrName}} = &_swiftContainer)
            {
            """);
        writer.Indent++;

        // Declare pin handles before try for exception-safe cleanup
        var pinHandles = EmitPinHandleDeclarations(writer, argNames, paramSwiftTypeSpecs, bodyScope, method: method, dispatchEmitter: dispatchEmitter);
        bool needsOuterTry = pinHandles.Count > 0;

        if (needsOuterTry)
        {
            writer.WriteLine("try");
            writer.WriteLine("{");
            writer.Indent++;
        }

        // Marshal each parameter
        EmitMethodParameterMarshalling(writer, argNames, paramSwiftTypeSpecs, bodyScope, dispatchEmitter, method: method);

        // Build P/Invoke call args
        var pInvokeArgs = new List<string> { $"(IntPtr){containerPtrName}" };
        pInvokeArgs.AddRange(SliceArguments(argNames.Count, bodyScope));

        if (method.Throws)
        {
            pInvokeArgs.Add($"(IntPtr)(&{errorOutName})");
            var pInvokeArgsString = string.Join(", ", pInvokeArgs);

            // Throwing: nil result pointer means error (Swift wrapper returns nil on the catch path).
            writer.WriteLines($$"""
                IntPtr {{errorOutName}} = IntPtr.Zero;
                IntPtr {{resultPtrName}} = NativeMethods.{{accessorSymbol}}({{pInvokeArgsString}});
                if ({{resultPtrName}} == IntPtr.Zero)
                {
                """);
            writer.Indent++;
            EmitSwiftErrorHandling(writer, errorOutName, method);
            writer.Indent--;
            writer.WriteLines($$"""
                }
                return {{resultExpression}};
                """);
        }
        else
        {
            var pInvokeArgsString = string.Join(", ", pInvokeArgs);
            writer.WriteLines($$"""
                IntPtr {{resultPtrName}} = NativeMethods.{{accessorSymbol}}({{pInvokeArgsString}});
                return {{resultExpression}};
                """);
        }

        if (needsOuterTry)
        {
            writer.Indent--;
            writer.WriteLine("}");
            writer.WriteLine("finally");
            writer.WriteLine("{");
            writer.Indent++;
            EmitPinHandleCleanup(writer, pinHandles);
            writer.Indent--;
            writer.WriteLine("}");
        }

        writer.Indent--;
        writer.WriteLine("}");
    }

    /// <summary>
    /// Emits the standard Swift error handling block that converts an error pointer
    /// to a SwiftException. Used by all throwing witness dispatch paths.
    /// Caller must set writer.Indent to the correct level (typically inside an if-error block).
    /// </summary>
    /// <param name="member">The protocol requirement whose throw this is. Its module decides
    /// whether the throw can be classified against a registered error registry.</param>
    private void EmitSwiftErrorHandling(CSharpWriter writer, string errorOutName, MethodDecl member)
    {
        // A plain `throws` requirement carries no static error type, but the module may still have
        // Error-conforming types registered. When it does, route the raw error box through the
        // module's registry helper: it classifies the box against the registered types and returns
        // SwiftException<TError> with the marshalled payload, or the untyped SwiftException when
        // nothing matched — the same shape the member routes surface, so a consumer sees one typed
        // exception for a given Swift error regardless of which route reached it. Either shape owns
        // the box and releases it once, on finalization, and the classification runs before the
        // exception exists, so the throw itself still performs no P/Invoke.
        //
        // Without a registry the block keeps the untyped single source (SwiftMarshal.ThrowSwiftError),
        // whose thrown SwiftException still carries the live error box on .ErrorHandle rather than
        // eagerly releasing it and throwing a message-only, identity-lossy exception.
        var registryRef = ErrorRegistryHelperEmitter.GetSyncDispatchHelperReference(
            member.ModuleDecl?.Name, _emissionContext);
        if (registryRef != null)
        {
            writer.WriteLines($$"""
                throw {{registryRef}}.CreateSyncException({{errorOutName}}, NativeMethods.SBW_GetErrorDescription({{errorOutName}}), NativeMethods.SBW_ReleaseError);
                """);
            return;
        }

        writer.WriteLines($$"""
            global::Swift.Runtime.InteropServices.SwiftMarshal.ThrowSwiftError({{errorOutName}}, NativeMethods.SBW_GetErrorDescription({{errorOutName}}), NativeMethods.SBW_ReleaseError);
            """);
    }

    /// <summary>
    /// Emits a NotSupportedException stub for a closure property that is in the interface
    /// but can't be dispatched by the proxy (closure marshalling not supported).
    /// </summary>
    private void EmitNotSupportedPropertyStub(CSharpWriter writer, PropertyDecl property)
    {
        var csharpTypeName = GetInterfaceCompatiblePropertyTypeName(property);
        var propertyName = NameProvider.GetPropertyName(property);
        var hasGetter = property.Accessors.OfType<GetAccessorDecl>().Any();
        var hasSetter = property.Accessors.OfType<SetAccessorDecl>().Any();

        WriteForwardStubObsolete(writer, property, "This member cannot be called on protocol-typed values: closure parameters cannot be marshalled. Use a concrete type instead (SB0003).");
        writer.WriteLine($"public {csharpTypeName} {propertyName}");
        writer.WriteLine("{");
        writer.Indent++;

        if (hasGetter)
        {
            writer.WriteLines($$"""
                get
                {
                    if (_disposed) throw new ObjectDisposedException(GetType().Name);
                    if (_csharpImpl != null)
                        return _csharpImpl.{{propertyName}};
                    throw new NotSupportedException(
                        "Cannot get property '{{propertyName}}' on a Swift-backed existential container. " +
                        "Closure-typed properties cannot be marshalled in protocol proxy.");
                }
                """);
        }

        if (hasSetter)
        {
            writer.WriteLines($$"""
                set
                {
                    if (_disposed) throw new ObjectDisposedException(GetType().Name);
                    if (_csharpImpl != null)
                    {
                        _csharpImpl.{{propertyName}} = value;
                        return;
                    }
                    throw new NotSupportedException(
                        "Cannot set property '{{propertyName}}' on a Swift-backed existential container. " +
                        "Closure-typed properties cannot be marshalled in protocol proxy.");
                }
                """);
        }

        writer.Indent--;
        writer.WriteLine("}");
        writer.WriteLine();
    }

    /// <summary>
    /// Emits a NotSupportedException stub for a method that is in the interface
    /// but can't be dispatched by the proxy (e.g. closure or existential parameter marshalling).
    /// </summary>
    private void EmitNotSupportedMethodStub(CSharpWriter writer, MethodDecl method, ProtocolDecl protocolDecl, string reason, IReadOnlySet<string>? propertyNames = null)
    {
        var returnType = method.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
        var hasReturn = returnType != null && !returnType.IsEmptyTuple;
        var returnTypeName = hasReturn ? GetCSharpTypeName(returnType!, isParameter: false) : "void";

        if (method.IsAsync)
        {
            returnTypeName = returnTypeName == "void" ? "Task" : $"Task<{returnTypeName}>";
        }

        var parameters = new List<string>();
        var argNames = new List<string>();
        foreach (var param in method.CSSignature.Skip(1))
        {
            // Skip debug params and empty tuple () params (zero-sized Void)
            if (DefaultParameterOverloadEmitter.IsDebugParameter(param))
                continue;
            if (param.SwiftTypeSpec.IsEmptyTuple)
                continue;
            var paramTypeName = GetCSharpTypeName(param.SwiftTypeSpec, isParameter: true);
            var paramName = NameProvider.GetCSharpParameterName(param);
            // The interface declares inout params with `ref`; this stub must match that signature
            // to satisfy the interface slot (else CS0535). argNames here feeds ONLY the managed
            // `_csharpImpl.{method}(...)` delegation below — there is no native marshalling path
            // in this NotSupported stub — so `ref` belongs on the delegation args too.
            var inoutModifier = param.IsInOut ? "ref " : "";
            parameters.Add($"{inoutModifier}{paramTypeName} {paramName}");
            argNames.Add($"{inoutModifier}{paramName}");
        }
        if (method.IsAsync)
        {
            var ctName = NameProvider.ResolveCancellationTokenName(method);
            parameters.Add($"global::System.Threading.CancellationToken {ctName} = default");
            argNames.Add(ctName);
        }

        var parametersString = string.Join(", ", parameters);
        var argsString = string.Join(", ", argNames);

        var isSelfReturning = MethodEnvironment.IsSelfReturningMethod(method);
        var methodName = NameProvider.GetPublicMethodName(ProtocolMethodDisambiguator.EffectiveNameInput(method, protocolDecl, _typeDatabase), method.IsAsync, hasReturn,
            propertyNames: propertyNames, isSelfReturning: isSelfReturning,
            parameterCount: method.CSSignature.Skip(1).Count(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !a.SwiftTypeSpec.IsEmptyTuple),
            isMutating: method.IsMutating);

        WriteForwardStubObsolete(writer, method, $"This member cannot be called on protocol-typed values: {reason}. Use a concrete type instead (SB0003).");
        writer.WriteLine($"public {returnTypeName} {methodName}({parametersString})");
        writer.WriteLine("{");
        writer.Indent++;

        writer.WriteLine("if (_disposed) throw new ObjectDisposedException(GetType().Name);");

        if (hasReturn || method.IsAsync)
        {
            writer.WriteLines($$"""
                if (_csharpImpl != null)
                    return _csharpImpl.{{methodName}}({{argsString}});
                throw new NotSupportedException(
                    "Cannot call method '{{methodName}}' on a Swift-backed existential container. " +
                    "{{reason}}");
                """);
        }
        else
        {
            writer.WriteLines($$"""
                if (_csharpImpl != null)
                {
                    _csharpImpl.{{methodName}}({{argsString}});
                    return;
                }
                throw new NotSupportedException(
                    "Cannot call method '{{methodName}}' on a Swift-backed existential container. " +
                    "{{reason}}");
                """);
        }

        writer.Indent--;
        writer.WriteLine("}");
        writer.WriteLine();
    }
}
