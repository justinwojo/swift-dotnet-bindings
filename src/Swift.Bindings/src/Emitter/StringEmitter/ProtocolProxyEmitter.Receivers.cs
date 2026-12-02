// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

public partial class ProtocolProxyEmitter
{
    /// <param name="applyVtableMembershipFilter">When true, gate every member through
    /// <see cref="ProtocolVtableMembers"/> so receivers are emitted ONLY for members
    /// that have a corresponding Swift vtable slot. Used for cross-module parent
    /// scaffolding where the per-protocol skip sets (<c>_skippedPropertyNames</c> et al.)
    /// are not populated for the parent — without this filter, the receiver loop would
    /// emit, for example, a property-setter receiver for a non-dispatchable closure
    /// property that has no Swift vtable slot to feed it AND a C# interface type that
    /// doesn't accept the receiver's raw function-pointer value (CS0029).</param>
    private void EmitReceiverMethods(CSharpWriter writer, ProtocolDecl protocolDecl, string interfaceName, bool applyVtableMembershipFilter = false)
    {
        writer.WriteLine("#region Swift Callback Receivers");
        writer.WriteLine();

        // Track emitted receivers to avoid duplicates
        var emittedReceivers = new HashSet<string>();
        // Always needed: the method loop gates layout on ProtocolVtableMembers.IncludesMethod on
        // BOTH paths (matching the struct), and IncludesMethod needs a ClosureHandler. The
        // property/subscript loops below still gate on the flag (their same-module fillability is
        // the skip sets, not the layout predicate).
        var closureHandler = new ClosureHandler(_typeDatabase, _moduleName);

        // Property receivers (skip static properties - they're not part of the interface)
        foreach (var property in protocolDecl.Properties)
        {
            if (property.IsStatic)
                continue;
            // Skip receivers for properties that the interface skipped due to AnyType generic args
            if (_skippedPropertyNames.Contains(property.Name))
                continue;
            if (applyVtableMembershipFilter && !ProtocolVtableMembers.IncludesProperty(property, protocolDecl, closureHandler!))
                continue;
            // A property's suppression is decided PER ACCESSOR inside EmitPropertyReceivers: Swift can
            // introduce a setter after the property it belongs to, so the get and set trampolines can
            // sit at different floors and one bracket around both would be wrong in either direction.
            EmitPropertyReceivers(writer, property, protocolDecl, interfaceName, emittedReceivers);
        }

        // Subscript receivers (skip static subscripts - they're not part of the interface)
        int subscriptIndex = 0;
        foreach (var subscript in protocolDecl.Subscripts)
        {
            if (subscript.IsStatic)
                continue;
            // Skip receivers for subscripts that the interface skipped due to AnyType generic args
            if (_skippedSubscriptIndices.Contains(subscriptIndex))
            {
                subscriptIndex++;
                continue;
            }
            if (applyVtableMembershipFilter && !ProtocolVtableMembers.IncludesSubscript(subscript, protocolDecl, closureHandler))
            {
                subscriptIndex++;
                continue;
            }
            var subscriptSuppressed = EmitReceiverAvailabilitySuppressionPrologue(writer, subscript, protocolDecl);
            EmitSubscriptReceivers(writer, subscript, protocolDecl, interfaceName, subscriptIndex, emittedReceivers);
            EmitReceiverAvailabilitySuppressionEpilogue(writer, subscriptSuppressed);
            subscriptIndex++;
        }

        // Method receivers. Index allocation MUST match the vtable struct (Vtables.cs): RAW producer
        // key (EveryProtocolEmitter.GetMethodKey), index consumed for every distinct raw method, and
        // the layout predicate (IncludesMethod) applied UNCONDITIONALLY so a receiver is emitted only
        // for a method that actually has a Swift vtable slot. Three fillability filters then layer on
        // top — they leave a slot Swift KEEPS at null rather than shrinking the layout:
        //   • _skippedMethodKeys — an AnyType-unprojectable member has no C# surface to forward to.
        //   • the raw-signature collapse — the interface emits exactly ONE method per raw Swift
        //     signature key, so two overloads that collapse to one raw key but project to DISTINCT
        //     C# methods (add(any Expression)→Add(IExpression) / add(any Swift.Sendable)→Add(object))
        //     get a single receiver for the first (surviving) overload; the second's slot is left
        //     null. Without this the orphan receiver would dispatch to a non-existent C# overload.
        //   • the projected-C# collapse — two raw-distinct overloads projecting to one C# method
        //     (consume(any A)/consume(any B) → Consume(object)) share a single receiver; the
        //     collapsed-duplicate slot is left null (same fillability model as AnyType members and
        //     the inout-ObjC deferred slot — see EveryProtocolEmitter.EmitProtocolVtableStruct).
        //     A C# conformer therefore cannot today reverse-dispatch the SECOND collapsed overload;
        //     that is a known fillability limitation, not a layout defect — the struct is correctly
        //     sized and forward dispatch + the first overload work.
        // Slot INDEX comes from the shared VtableLayout model (the SAME ordered list the vtable struct
        // renders), so a receiver's index can never drift from its struct field (Bug #21). The three
        // fillability filters below — _skippedMethodKeys, the raw-signature collapse, the projected-C#
        // collapse — are UNCHANGED: they leave a Swift-kept slot null rather than re-deriving the index.
        var methodSlotIndices = new VtableLayoutBuilder(_typeDatabase).Build(protocolDecl).MethodSlotIndexByKey;
        var methodIndices = new Dictionary<string, int>();
        var emittedRawKeys = new HashSet<string>();
        var emittedCSharpKeys = new HashSet<string>();
        foreach (var method in protocolDecl.Methods)
        {
            if (method.IsConstructor || method.MethodType == MethodType.Static)
                continue;
            // @objc optional methods get no reverse-dispatch slot — the Swift producer skips
            // them BEFORE the index increment, so this receiver loop must not consume the slot
            // either, or the following required method's trampoline lands in the wrong field.
            if (method.IsObjCOptional)
                continue;

            var slotKey = EveryProtocolEmitter.GetMethodKey(method);
            if (!methodIndices.TryGetValue(slotKey, out var idx))
            {
                idx = methodSlotIndices[slotKey];
                methodIndices[slotKey] = idx;
                // LAYOUT: no Swift vtable slot (non-dispatchable closure / method-generic /
                // Self-typed / mixed-generic) → no receiver. Index already consumed.
                if (!ProtocolVtableMembers.IncludesMethod(method, protocolDecl, closureHandler))
                    continue;
                // FILLABILITY: skip-set membership is keyed on the projected/collapsing key.
                // EffectiveRawKey mirrors ProtocolHandler: a label-only-overload sibling keys on its
                // label-INCLUSIVE slot key here (so both siblings get a receiver), every other method on
                // the unchanged label-erased signature key — matching what populated _skippedMethodKeys.
                var collapsingKey = ProtocolMethodDisambiguator.EffectiveRawKey(method, protocolDecl, _typeDatabase);
                if (_skippedMethodKeys.Contains(collapsingKey))
                    continue;
                // RAW-SIGNATURE DEDUP: the interface emits exactly ONE method per raw Swift
                // signature key (ProtocolHandler dedups on GetMethodSignatureKey — e.g. an
                // `add(any Expression)` / `add(any Swift.Sendable)` overload pair both collapse to
                // one raw key and only the first survives as `Add(IExpression)`). Mirror that here:
                // the surviving interface method is the FIRST by declaration order, so keep its
                // receiver and skip later same-raw-key overloads. Without this, the second overload
                // — which projects to a DISTINCT C# key (`object`) and so slips past the
                // projected-key collapse below — would emit a receiver dispatching to a non-existent
                // `Add(object)` overload (CS1503). The vtable index is already consumed above, so the
                // skipped slot is correctly left null (the documented fillability model).
                if (!emittedRawKeys.Add(collapsingKey))
                    continue;
                var projectedKey = ProtocolMethodDisambiguator.EffectiveProjectedKey(method, protocolDecl, _typeDatabase, propertyNames: null);
                if (!emittedCSharpKeys.Add(projectedKey))
                    continue;
                // Only emit receiver for new methods
                var methodSuppressed = EmitReceiverAvailabilitySuppressionPrologue(writer, method, protocolDecl);
                EmitMethodReceiver(writer, method, protocolDecl, interfaceName, idx, emittedReceivers);
                EmitReceiverAvailabilitySuppressionEpilogue(writer, methodSuppressed);
            }
        }

        writer.WriteLine("#endregion");
        writer.WriteLine();
    }

    /// <summary>
    /// Opens a CA1416 suppression around the reverse-dispatch receiver(s) of a member whose
    /// availability floor is newer than the protocol's, and returns whether one was opened
    /// (pair with <see cref="EmitReceiverAvailabilitySuppressionEpilogue"/>).
    ///
    /// <para>A receiver is not a call site a consumer can reach: it is an
    /// <c>[UnmanagedCallersOnly]</c> trampoline whose address is stored in the EveryProtocol
    /// vtable and which only ever runs because Swift dispatched the requirement into it. Swift
    /// can only do that at or above the requirement's own availability floor, so the C#
    /// implementation call inside the body is unreachable below that floor even though the
    /// analyzer sees it as reachable from the proxy class's (older) floor.</para>
    ///
    /// <para>Carrying the floor as a <c>[SupportedOSPlatform]</c> on the receiver instead would
    /// be wrong: the vtable is populated unconditionally in the proxy's static initializer, at
    /// the protocol's floor, so gating the receiver just moves the same diagnostic onto the
    /// <c>&amp;Receive_*</c> address-of — and that one cannot be gated away, since the slot has
    /// to be filled on every OS the proxy loads on. Consumers still see the requirement's floor:
    /// it is on the interface member, the proxy's forwarding member, and its P/Invoke.</para>
    ///
    /// <para>The floor is passed in as an annotation LIST rather than read off the member,
    /// because a property's two trampolines can sit at different floors: Swift can introduce a
    /// setter after the property (a get-only requirement later made settable), and the interface
    /// member the set trampoline calls then carries that newer floor on its <c>set</c> accessor
    /// while the getter stays at the property's. Each accessor's receiver is therefore bracketed
    /// off the same list the rest of that accessor's chain is gated by — the property's own
    /// annotations for the getter, <see cref="AvailabilityHelpers.SelectSetterAnnotations"/> for
    /// the setter — so the pragma cannot disagree with the attribute it exists to answer. A member
    /// with a single floor (a method, a subscript) passes its own list through the decl overload
    /// below.</para>
    /// </summary>
    private static bool EmitReceiverAvailabilitySuppressionPrologue(
        CSharpWriter writer, IReadOnlyList<AvailabilityAnnotation>? memberAnnotations, ProtocolDecl protocolDecl)
    {
        if (!AvailabilityAttributeEmitter.DeclaresStricterFloorThanParent(memberAnnotations, protocolDecl))
            return false;

        writer.WriteLine("// This requirement was introduced after the protocol. The receiver below is a");
        writer.WriteLine("// Swift-invoked trampoline reached only through witness dispatch of that");
        writer.WriteLine("// requirement, which cannot happen below its floor, and its vtable slot must be");
        writer.WriteLine("// filled at the protocol's floor — so the implementation call is gated by Swift,");
        writer.WriteLine("// not by the analyzer's call-site model.");
        writer.WriteLine("#pragma warning disable CA1416");
        return true;
    }

    /// <summary>
    /// Declaration form of
    /// <see cref="EmitReceiverAvailabilitySuppressionPrologue(CSharpWriter, IReadOnlyList{AvailabilityAnnotation}, ProtocolDecl)"/>,
    /// for a member whose receivers are all gated at the one floor the declaration itself carries.
    /// </summary>
    private static bool EmitReceiverAvailabilitySuppressionPrologue(
        CSharpWriter writer, BaseDecl member, ProtocolDecl protocolDecl)
        => EmitReceiverAvailabilitySuppressionPrologue(writer, member.AvailabilityAnnotations, protocolDecl);

    /// <summary>
    /// Closes a CA1416 suppression opened by <see cref="EmitReceiverAvailabilitySuppressionPrologue"/>.
    /// No-op when the prologue emitted nothing.
    /// </summary>
    private static void EmitReceiverAvailabilitySuppressionEpilogue(CSharpWriter writer, bool suppressed)
    {
        if (suppressed)
            writer.WriteLine("#pragma warning restore CA1416");
    }

    /// <summary>
    /// Emits one reverse-dispatch receiver via <paramref name="emitBody"/>, falling back to a degraded
    /// fail-fast stub if the receiver's existential payload references a protocol proxy whose
    /// EveryProtocol conformance was suppressed (<see cref="SuppressedProxyReferenceException"/>) — the
    /// proxy class does not exist, so the value cannot be marshalled across the boundary. Uses the writer
    /// checkpoint primitive so a partially-written body is erased byte-for-byte before the stub replaces
    /// it (the canonical in-emission recovery — mirrors <c>WrapperEmitter</c>'s PRODUCE-path proxy gate).
    /// The stub keeps the receiver's <paramref name="receiverName"/> symbol and exact signature so the
    /// vtable static-init that address-takes <c>&amp;Receive_*</c> still resolves (a missing symbol is
    /// CS0103); only the body is replaced. Without this, a suppressed-proxy existential on ANY receiver
    /// channel propagated uncaught to <c>StringEmitter.EmitModule</c> and aborted the WHOLE module with
    /// no <c>.cs</c> produced.
    /// </summary>
    // internal (not private) so the degrade path can be exercised in isolation: a unit test injects an
    // emitBody that throws SuppressedProxyReferenceException and asserts the recorded report row names the
    // proxy carried on the exception — the regression lock for the catch → ex.ProxyClassName → RecordReceiver
    // wiring that an API-level RecordReceiver test cannot cover.
    /// <returns>
    /// <c>true</c> when the body threw (a PRODUCE arm hit a suppressed proxy) and was replaced by the
    /// fail-fast stub; <c>false</c> when the body emitted cleanly. Callers use this to decide whether to
    /// ALSO record the getter/return's CONSUME degrade: a member already fail-fast-stubbed must not be
    /// re-recorded as a consume-degrade (its return is never marshalled), so
    /// <see cref="RecordReceiverGetterConsumeDegrade"/> runs only on a <c>false</c> return.
    /// </returns>
    internal bool EmitReceiverOrDegrade(
        CSharpWriter writer, string returnType, string receiverName, string paramList,
        string memberDescriptor, Action emitBody)
    {
        var checkpoint = writer.Checkpoint();
        try
        {
            emitBody();
            return false;
        }
        catch (SuppressedProxyReferenceException ex)
        {
            writer.RollbackTo(checkpoint);
            EmitSuppressedProxyReceiverStub(writer, returnType, receiverName, paramList, memberDescriptor, ex.ProxyClassName);
            return true;
        }
    }

    /// <summary>
    /// Records a CONSUME degrade for a reverse-dispatch receiver GETTER/return whose existential value
    /// (or collection element) has no reverse carrier: its proxy is suppressed or forward-only. Unlike the
    /// setter/parameter receiver — which THROWS <see cref="SuppressedProxyReferenceException"/> and
    /// fail-fasts (recorded by <see cref="EmitSuppressedProxyReceiverStub"/>) — the getter marshals C#→Swift
    /// through the CONSUME arm (<c>GetOwnedParameterElementConversion</c> / <c>GetArrayElementCarrierConversion</c>):
    /// a Swift-vended conformer still round-trips, but a C#-authored one cannot be handed back (a suppressed
    /// proxy has no wrap fallback; a forward-only proxy's wrap constructor throws, which the receiver's
    /// guard turns into a fail-fast). The projection is rebuilt read-only here (<c>IsParameter: true</c>,
    /// matching the getter's C#→Swift direction) and the walk collects those leaves; it emits no C#.
    /// Call ONLY when the receiver did not already degrade to a fail-fast stub (see
    /// <see cref="EmitReceiverOrDegrade"/>'s return), so a member that fail-fasts on a suppressed PARAM is
    /// not also mis-recorded here.
    /// </summary>
    private void RecordReceiverGetterConsumeDegrade(string memberDescriptor, TypeSpec? valueTypeSpec)
    {
        if (valueTypeSpec == null)
            return;
        var projection = ProjectReceiverType(valueTypeSpec, isParameter: true);
        foreach (var proxyName in SuppressedProxyProjectionWalk.CollectConsumeDegradedProxyNames(projection))
            SuppressedProxyReporting.RecordReceiver(memberDescriptor, SuppressedProxyReporting.Site.ConsumeDegraded, proxyName);
    }

    /// <summary>
    /// Emits a degraded EveryProtocol reverse-dispatch receiver: the same
    /// <c>[UnmanagedCallersOnly]</c> signature the live path would emit, but a fail-fast body in place of
    /// the marshalling that could not be projected. Reached when a receiver's existential payload
    /// references a suppressed protocol proxy. Fail-fast — not a managed throw — because the receiver is
    /// the native <c>UnmanagedCallersOnly</c> entry (a managed exception cannot unwind across it) and
    /// fabricating a zero value would silently corrupt the boundary. Records the degradation so
    /// <c>EmissionReportEmitter.Emit</c> surfaces one SWIFTBIND061 warning per affected member.
    /// <para>The body routes through the same <see cref="EmitUcoGuardOpen"/>/<see cref="EmitUcoGuardCloseFailFast"/>
    /// envelope every live receiver uses, so this degraded stub carries the identical try/catch — the
    /// corpus invariant that no <c>[UnmanagedCallersOnly]</c> body lets a managed exception unwind across
    /// the Swift boundary (enforced by <c>CatchFreeUcoValidatorTests</c>). The member-named
    /// <c>FailFastSuppressedProxyReceiver</c> call is the real terminal (it <c>FailFast</c>s first); its
    /// <c>throw</c> only satisfies CS0161 for value-returning receivers and the guard's catch is likewise
    /// unreachable.</para>
    /// </summary>
    private void EmitSuppressedProxyReceiverStub(
        CSharpWriter writer, string returnType, string receiverName, string paramList, string memberDescriptor,
        string? proxyClassName)
    {
        _emissionContext.TryRecordDegradedReverseDispatchReceiver(memberDescriptor);
        // Promote the build-only SWIFTBIND061 warning to a durable, classified skip in the persisted
        // report — the receiver's reverse-dispatch surface is degraded (fail-fast), and a decline must
        // not live only as a log line. Report-layer identity dedup keeps distinct overloads distinct.
        // Pass the suppressed proxy's name (carried on the exception) so the row names the exact protocol,
        // matching every other Record* site and keeping the row greppable by protocol during triage.
        SuppressedProxyReporting.RecordReceiver(memberDescriptor, proxyClassName);
        writer.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
        writer.WriteLine($"private static {returnType} {receiverName}({paramList})");
        writer.WriteLine("{");
        writer.Indent++;
        EmitUcoGuardOpen(writer);
        writer.WriteLine($"throw global::Swift.Runtime.SwiftClosureMarshaller.FailFastSuppressedProxyReceiver(\"{memberDescriptor}\");");
        EmitUcoGuardCloseFailFast(writer);
        writer.Indent--;
        writer.WriteLine("}");
        writer.WriteLine();
    }

    /// <summary>
    /// Renders a parenthesised Swift parameter signature (<c>label: Type</c> per parameter) for a
    /// degraded-receiver descriptor over <paramref name="paramDecls"/>. Two overloaded methods — or two
    /// subscripts with different index sets — that BOTH degrade otherwise collide on a bare
    /// <c>"{Protocol}.{name}()"</c> / <c>"{Protocol} subscript getter"</c> descriptor, so the
    /// dedup set in <c>ModuleEmissionContext</c> folds them into one recorded slot and SWIFTBIND061
    /// under-counts the degraded receivers. Appending the labels AND types keeps each degraded slot a
    /// distinct entry (and the runtime fail-fast message names the exact overload). Argument labels are
    /// included — not just types — because Swift permits overloads that differ ONLY by label (e.g.
    /// <c>handle(foo: any P)</c> vs <c>handle(bar: any P)</c>), which a type-only descriptor would still
    /// fold together. Label rendering mirrors the canonical label-inclusive
    /// <c>EveryProtocolEmitter.GetMethodKey</c> via <c>GetSwiftName()</c>, except an unlabeled subscript
    /// index renders <c>_</c> off the authoritative <see cref="ArgumentDecl.IsUnlabeledSubscriptIndex"/>
    /// flag rather than its synthetic <c>index{i}</c> name (a real label could literally be <c>index0</c>).
    /// </summary>
    private static string RenderReceiverParamSignature(IEnumerable<ArgumentDecl> paramDecls)
    {
        return "(" + string.Join(", ", paramDecls.Select(p =>
        {
            var label = p.IsUnlabeledSubscriptIndex ? "_" : (p.GetSwiftName() ?? p.Name ?? "_");
            return label + ": " + (p.SwiftTypeSpec?.ToString() ?? "_");
        })) + ")";
    }

    private void EmitPropertyReceivers(CSharpWriter writer, PropertyDecl property, ProtocolDecl protocolDecl, string interfaceName, HashSet<string> emittedReceivers)
    {
        var hasGetter = property.Accessors.OfType<GetAccessorDecl>().Any();
        var hasSetter = property.Accessors.OfType<SetAccessorDecl>().Any();
        var proxyClassName = GetProxyClassName(protocolDecl);

        // Dispatchable closure properties take a dedicated receiver shape — setter
        // accepts (fnPtr, ctxPtr) IntPtr pair, getter returns a 16-byte buffer
        // containing (fnPtr, ctxPtr). Skip the value-shaped emission below.
        var closureHandlerForProp = new ClosureHandler(_typeDatabase, _moduleName);
        if (EveryProtocolEmitter.IsDispatchableClosureProperty(property, closureHandlerForProp))
        {
            EmitDispatchableClosurePropertyReceivers(writer, property, protocolDecl, proxyClassName, interfaceName, closureHandlerForProp, emittedReceivers);
            return;
        }

        // P0: Use ABI type for MarshalFromSwift (setter reads Swift memory layout),
        // not the idiomatic type used for signatures.
        var abiTypeName = GetCSharpTypeName(property.SwiftTypeSpec, forAbiMarshalling: true);

        var pascalPropertyName = NameProvider.GetPropertyName(property);

        // Sibling-property fallback: when this property is part of a sibling group (two or
        // more class-bound protocols declaring the same property name+type with differing
        // accessor sets), the Swift fan-out picks ANY populated sibling vtable, not the one
        // matching the proxy actually registered for this EveryProtocol instance. Without
        // a per-instance fallback in the receiver, a smaller-sibling proxy whose vtable was
        // skipped by the fan-out would silently return "" / no-op. We emit additional
        // lookups across the sibling interfaces (filtered by setter-presence for the setter
        // receiver) so whichever vtable Swift picks correctly locates the proxy.
        // See EveryProtocolEmitter.ComputeSiblingPropertyFallbacks and the receiver-fallback
        // helper EmitGetterFallbackLookups / EmitSetterFallbackLookups below.
        var protoQName = EveryProtocolEmitter.GetProtocolFallbackKey(protocolDecl);
        var siblingFallbacks = _emissionContext.GetSiblingPropertyFallbacks(protoQName, property.Name);

        if (hasGetter)
        {
            var receiverName = $"Receive_{property.Name}_get";
            if (emittedReceivers.Add(receiverName))
            {
                var getterSuppressed = EmitReceiverAvailabilitySuppressionPrologue(
                    writer, property.AvailabilityAnnotations, protocolDecl);
                var getterDescriptor = $"{protocolDecl.Name}.{property.Name} getter";
                var degraded = EmitReceiverOrDegrade(writer, "IntPtr", receiverName, "IntPtr vtHandle, IntPtr selfContainer",
                    getterDescriptor, () =>
                {
                    // The interface property uses idiomatic C# types (e.g., string, string?, IReadOnlyList<string>)
                    // but MarshalToSwiftBuffer expects Swift ABI types (SwiftString, SwiftOptional<SwiftString>, etc.).
                    // Projection-based conversion handles existentials, strings, arrays, dicts, and optionals.
                    // Built per value-variable name so the live exit and the degraded exit lower the value
                    // through one expression builder rather than two hand-kept-in-sync strings.
                    // F1: If property is narrowed (int/uint), widen back to nint/nuint for Swift ABI MarshalToSwiftBuffer.
                    // Plain nint: result is int → (nint)result ensures 8-byte write.
                    // Plain nuint: result is uint → (nuint)result ensures 8-byte write.
                    // Optional<nint/nuint>: getterConversion builds SwiftOptional<nint>.NewSome(resultVal) where
                    //   resultVal is int/uint (unwrapped from int?/uint?) — implicit widening handles it.
                    string? BuildGetterConversion(string varName)
                    {
                        var conversion = GetReceiverGetterConversion(varName, property.SwiftTypeSpec);
                        if (conversion == null && NativeIntOverloadEmitter.TryGetAbiWideningType(property.SwiftTypeSpec, out var abiType))
                            conversion = $"({abiType}){varName}";
                        return conversion;
                    }

                    var getterConversion = BuildGetterConversion("result");

                    // String returns use Utf8Slice encoding to avoid ARC issues with MarshalToSwiftBuffer<SwiftString>.
                    // SwiftString contains ARC-managed references that Unsafe.Write can't retain properly,
                    // causing crashes when Swift reads the result. Utf8Slice passes raw bytes safely.
                    bool isStringReturn = IsStringTypeSpec(property.SwiftTypeSpec);

                    writer.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
                    writer.WriteLine($"private static IntPtr {receiverName}(IntPtr vtHandle, IntPtr selfContainer)");
                    writer.WriteLine("{");
                    writer.Indent++;
                    EmitUcoGuardOpen(writer);
                    // Read only the first existential word: this is the proxy handle (Payload0),
                    // the sole field TryGetProxy actually uses. Avoids the 5-word over-read of
                    // *(ExistentialContainer1*)selfContainer, which over-reads stack memory when
                    // Swift passes a class-bound (2-word) existential for EveryObjCProtocol.
                    writer.WriteLine("var handle = *(IntPtr*)selfContainer;");
                    // Both branches resolve the C# impl from ProxyLifetimeTracker: the no-sibling path
                    // via EmitResolveImplOrDegrade, the sibling fan-out path via per-interface lookups.
                    // When every proxy misses, the terminal splits on the carrier's lane — a Swift-rooted
                    // carrier FailFasts (the impl cannot be collected while Swift holds it, so this is an
                    // invariant violation, not a value to fake), a consumer-owned one hands back the
                    // return type's identity value the way Swift drops a call to a nil weak delegate.
                    var getterDegradation = BuildValueReturnDegradation(writer, property.SwiftTypeSpec,
                        BuildGetterConversion, isStringReturn);
                    if (siblingFallbacks == null || siblingFallbacks.Count == 0)
                    {
                        EmitResolveImplOrDegrade(writer, interfaceName, protocolDecl, $"{pascalPropertyName} getter", getterDegradation);
                        writer.WriteLine($"var result = impl.{pascalPropertyName};");
                        if (isStringReturn)
                        {
                            writer.WriteLine("return MarshalStringToUtf8Slice(result);");
                        }
                        else if (getterConversion != null)
                        {
                            writer.WriteLine($"{ReceiverResultLocal(property.SwiftTypeSpec)} swiftResult = {getterConversion};");
                            writer.WriteLine("return MarshalToSwiftBuffer(swiftResult);");
                        }
                        else
                        {
                            writer.WriteLine("return MarshalToSwiftBuffer(result);");
                        }
                    }
                    else
                    {
                        EmitGetterLookupHit(writer, interfaceName, "primary", pascalPropertyName, getterConversion, ReceiverResultLocal(property.SwiftTypeSpec), isStringReturn);
                        int siblingIdx = 0;
                        foreach (var sibling in siblingFallbacks)
                        {
                            var siblingIface = GetQualifiedInterfaceName(sibling.Proto);
                            EmitGetterLookupHit(writer, siblingIface, $"s{siblingIdx}", pascalPropertyName, getterConversion, ReceiverResultLocal(property.SwiftTypeSpec), isStringReturn);
                            siblingIdx++;
                        }
                        EmitSiblingFanOutTerminal(writer, protocolDecl, $"{pascalPropertyName} getter", getterDegradation);
                    }
                    EmitUcoGuardCloseFailFast(writer);
                    writer.Indent--;
                    writer.WriteLine("}");
                    writer.WriteLine();
                });
                // Reverse-dispatch getter CONSUME degrade: the getter hands `result` back to Swift via the
                // silent-drop CONSUME arm (no throw → not a fail-fast stub), so record it here when the body
                // emitted cleanly. A suppressed proxy on the getter's value type surfaces one classified row.
                if (!degraded)
                    RecordReceiverGetterConsumeDegrade(getterDescriptor, property.SwiftTypeSpec);
                EmitReceiverAvailabilitySuppressionEpilogue(writer, getterSuppressed);
            }
        }

        if (hasSetter)
        {
            var receiverName = $"Receive_{property.Name}_set";
            if (emittedReceivers.Add(receiverName))
            {
                // The set trampoline calls the interface's `set` accessor, which carries the
                // setter's own floor when Swift introduced it after the property — so this
                // bracket is decided off the setter's annotations, not the property's.
                var setterSuppressed = EmitReceiverAvailabilitySuppressionPrologue(
                    writer, AvailabilityHelpers.SelectSetterAnnotations(property), protocolDecl);
                EmitReceiverOrDegrade(writer, "void", receiverName, "IntPtr vtHandle, IntPtr selfContainer, IntPtr valuePtr",
                    $"{protocolDecl.Name}.{property.Name} setter", () =>
                {
                    // Issue #40: a Swift-class (or Optional<class>) value arrives as the address of a
                    // borrowed slot holding the heap pointer (&valueCopy). The runtime copy-out helper returns
                    // the wrapper (or null) directly, so the marshalled value IS the assignment value — no
                    // idiomatic cast (which would re-wrap and, for the optional, false-trip on Unsafe.Read).
                    var classCopyOut = GetReceiverClassCopyOutExpr("valuePtr", property.SwiftTypeSpec);

                    // Optional ObjC-bridgeable VALUE setter (URL?): the Swift thunk borrows the bridged
                    // NSObject and passes one optional ObjC pointer word (nil = 0x0), so read a bare IntPtr
                    // and +0-bridge it — NOT the default two-word SwiftOptional<IntPtr> carrier, which would
                    // reinterpret the value's storage bytes as a pointer. Own the marshal read AND the
                    // assignment together (coupled) and short-circuit the default conversion below — mirror
                    // of the reverse-RETURN optional-bridgeable arm.
                    // Call unconditionally so the out-vars are definitely assigned; class copy-out still wins.
                    bool objcOptApplies = TryGetReceiverObjCPointerRead(property.SwiftTypeSpec, "valuePtr", "value", out var objcOptMarshal, out var objcOptConv, isParameter: false);
                    bool isObjCOptRead = classCopyOut == null && objcOptApplies;

                    // Check if the property type needs conversion (e.g., SwiftOptional<SwiftString> → string?)
                    // The receiver marshals the Swift ABI type, but the interface uses the idiomatic C# type.
                    // Projection-based conversion handles existentials, strings, arrays, dicts, and optionals.
                    var returnConversion = (classCopyOut != null || isObjCOptRead) ? null : GetReceiverSetterConversion("value", property.SwiftTypeSpec);
                    var assignmentExpr = isObjCOptRead ? objcOptConv : (returnConversion ?? "value");
                    // F1: Narrow nint/nuint ABI value to int/uint for property assignment.
                    // Plain nint: value is nint (MarshalFromSwift<nint>) → (int)value.
                    // Optional<nint>: returnConversion is "((nint?)value)" → (int?)((nint?)value).
                    //
                    // This one stays a plain cast, unlike every other narrowing on the read side.
                    // The body it lands in is an [UnmanagedCallersOnly] receiver Swift calls
                    // directly, closed by the fail-fast guard: an exception raised here cannot
                    // unwind into Swift, so it takes the process down instead of reaching anyone who
                    // could act on it. Truncating a value a C# implementation is about to store in
                    // its own field is a smaller harm than aborting the app on a Swift-side write,
                    // and the interface's declared int/uint type is what leaves the caller no wider
                    // slot to put it in. Widening this surface belongs to the interface projection,
                    // not to the receiver.
                    if (!isObjCOptRead && classCopyOut == null && NativeIntOverloadEmitter.TryGetNarrowedType(property.SwiftTypeSpec, out var narrowedType))
                        assignmentExpr = $"({narrowedType}){assignmentExpr}";

                    // String property: local MarshalFromSwift<SwiftString> uses Unsafe.Read which
                    // can't construct a managed SwiftString from raw Swift memory. Use runtime marshaller.
                    // Reference-backed collection wrappers (SwiftArray/SwiftDictionary/SwiftSet) hit the same
                    // Unsafe.Read-on-a-managed-ref hazard and route through GetReceiverRawMaterialization.
                    var marshalExpr = isObjCOptRead
                        ? objcOptMarshal
                        : classCopyOut
                        ?? (IsStringTypeSpec(property.SwiftTypeSpec)
                            ? $"global::Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwiftObject<Swift.SwiftString>(valuePtr)"
                            : GetReceiverRawMaterialization(abiTypeName, "valuePtr", property.SwiftTypeSpec));

                    var setterSiblings = siblingFallbacks?.Where(s => s.HasSetter).ToList();
                    if (setterSiblings == null || setterSiblings.Count == 0)
                    {
                        writer.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
                        writer.WriteLine($"private static void {receiverName}(IntPtr vtHandle, IntPtr selfContainer, IntPtr valuePtr)");
                        writer.WriteLine("{");
                        writer.Indent++;
                        EmitUcoGuardOpen(writer);
                        writer.WriteLine("var handle = *(IntPtr*)selfContainer;");
                        // Resolve the impl from ProxyLifetimeTracker. A Swift-rooted carrier cannot have
                        // been collected while Swift held the proxy, so a null resolve there trips the loud
                        // backstop rather than silently dropping the write; a consumer-owned carrier drops
                        // the write, which is what Swift does when a weak delegate has gone nil.
                        EmitResolveImplOrDegrade(writer, interfaceName, protocolDecl,
                            $"{pascalPropertyName} setter", VoidDegradation(writer));
                        writer.WriteLine($"var value = {marshalExpr};");
                        writer.WriteLine($"impl.{pascalPropertyName} = {assignmentExpr};");
                        EmitUcoGuardCloseFailFast(writer);
                        writer.Indent--;
                        writer.WriteLine("}");
                        writer.WriteLine();
                    }
                    else
                    {
                        writer.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
                        writer.WriteLine($"private static void {receiverName}(IntPtr vtHandle, IntPtr selfContainer, IntPtr valuePtr)");
                        writer.WriteLine("{");
                        writer.Indent++;
                        EmitUcoGuardOpen(writer);
                        writer.WriteLine("var handle = *(IntPtr*)selfContainer;");
                        writer.WriteLine($"var value = {marshalExpr};");
                        EmitSetterLookupHit(writer, interfaceName, "primary", pascalPropertyName, assignmentExpr);
                        int siblingIdx = 0;
                        foreach (var sibling in setterSiblings)
                        {
                            var siblingIface = GetQualifiedInterfaceName(sibling.Proto);
                            EmitSetterLookupHit(writer, siblingIface, $"s{siblingIdx}", pascalPropertyName, assignmentExpr);
                            siblingIdx++;
                        }
                        // Every proxy lookup missed — the same "no live implementation" state the
                        // no-sibling path resolves to, so it takes the same two-lane terminal.
                        EmitSiblingFanOutTerminal(writer, protocolDecl, $"{pascalPropertyName} setter",
                            VoidDegradation(writer));
                        EmitUcoGuardCloseFailFast(writer);
                        writer.Indent--;
                        writer.WriteLine("}");
                        writer.WriteLine();
                    }
                });
                EmitReceiverAvailabilitySuppressionEpilogue(writer, setterSuppressed);
            }
        }
    }

    /// <summary>
    /// Emits the Swift-callback receivers for a dispatchable closure property.
    /// Setter receiver wraps (fnPtr, ctxPtr) into a managed
    /// <c>Action</c> via <see cref="SwiftEscapingClosure{TDelegate}"/> and assigns
    /// it onto the impl. Getter receiver decomposes the user-supplied delegate
    /// stored on the impl back into a (fnPtr, ctxPtr) pair Swift can re-wrap into
    /// a Swift closure value. Currently restricted to <c>() -&gt; Void</c> shape
    /// (enforced by <see cref="EveryProtocolEmitter.IsDispatchableClosureProperty"/>).
    /// </summary>
    private void EmitDispatchableClosurePropertyReceivers(CSharpWriter writer, PropertyDecl property,
        ProtocolDecl protocolDecl, string proxyClassName, string interfaceName, ClosureHandler closureHandler,
        HashSet<string> emittedReceivers)
    {
        if (!EveryProtocolEmitter.TryGetDispatchableClosureParam(property.SwiftTypeSpec, closureHandler, out var closure, out var isOptional) || closure is null)
            throw new InvalidOperationException($"EmitDispatchableClosurePropertyReceivers called on non-dispatchable property '{property.Name}'.");

        var hasGetter = property.Accessors.OfType<GetAccessorDecl>().Any();
        var hasSetter = property.Accessors.OfType<SetAccessorDecl>().Any();
        var pascalPropertyName = NameProvider.GetPropertyName(property);
        var delegateType = closureHandler.GetCSharpDelegateType(closure);
        var nullableDelegateType = isOptional ? $"{delegateType}?" : delegateType;

        // Sibling fallback applies the same shape as value-typed properties — see
        // EmitPropertyReceivers above. Closure properties have a different value
        // shape (16-byte (fnPtr, ctxPtr) buffer / set takes the pair) but the
        // proxy-lookup-fan-out logic is identical: any populated sibling vtable
        // can route to this receiver, so we must try each sibling's
        // IProtocolProxyImpl<T> after the primary.
        var protoQName = EveryProtocolEmitter.GetProtocolFallbackKey(protocolDecl);
        var siblingFallbacks = _emissionContext.GetSiblingPropertyFallbacks(protoQName, property.Name);
        var setterSiblings = siblingFallbacks?.Where(s => s.HasSetter).ToList();

        // Per-(protocol, property) C# cdecl thunk + invoker class — fired from Swift when
        // the materialised getter closure is called. ctx is the GCHandle.ToIntPtr of the
        // user-supplied delegate stored on impl.<PascalProp>; the box wrapping it on the
        // Swift side guarantees release via the SwiftClosureContext destroy callback.
        var getterThunkName = $"_PropClosureThunk_{property.Name}";

        if (hasSetter)
        {
            var receiverName = $"Receive_{property.Name}_set";
            if (emittedReceivers.Add(receiverName))
            {
                // Setter floor, not the property's — see EmitReceiverAvailabilitySuppressionPrologue.
                var setterSuppressed = EmitReceiverAvailabilitySuppressionPrologue(
                    writer, AvailabilityHelpers.SelectSetterAnnotations(property), protocolDecl);
                var entryPoint = EveryProtocolEmitter.GetProtocolClosurePropertyInvokeThunkEntryPoint(protocolDecl, property);
                var helperName = EveryProtocolEmitter.GetProtocolClosureInvokeThunkHelperName(entryPoint);
                var invokerClassName = ClosureEmitter.GetInvokerClassName(helperName);

                writer.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
                writer.WriteLine($"private static void {receiverName}(IntPtr vtHandle, IntPtr selfContainer, IntPtr rawFn, IntPtr rawCtx)");
                writer.WriteLine("{");
                writer.Indent++;
                EmitUcoGuardOpen(writer);
                writer.WriteLine("var handle = *(IntPtr*)selfContainer;");
                if (setterSiblings == null || setterSiblings.Count == 0)
                {
                    EmitResolveImplOrDegrade(writer, interfaceName, protocolDecl, $"{pascalPropertyName} setter", VoidDegradation(writer));
                    EmitClosureSetterBody(writer, isOptional, pascalPropertyName, delegateType, invokerClassName, implVar: "impl");
                }
                else
                {
                    EmitClosureSetterLookupHit(writer, interfaceName, "primary", isOptional, pascalPropertyName, delegateType, invokerClassName);
                    int idx = 0;
                    foreach (var sibling in setterSiblings)
                    {
                        var siblingIface = GetQualifiedInterfaceName(sibling.Proto);
                        EmitClosureSetterLookupHit(writer, siblingIface, $"s{idx}", isOptional, pascalPropertyName, delegateType, invokerClassName);
                        idx++;
                    }
                    // Every proxy lookup missed — the same "no live implementation" state the
                    // no-sibling path resolves to, so it takes the same two-lane terminal.
                    EmitSiblingFanOutTerminal(writer, protocolDecl, $"{pascalPropertyName} setter",
                        VoidDegradation(writer));
                }
                EmitUcoGuardCloseFailFast(writer);
                writer.Indent--;
                writer.WriteLine("}");
                writer.WriteLine();
                EmitReceiverAvailabilitySuppressionEpilogue(writer, setterSuppressed);
            }
        }

        if (hasGetter)
        {
            var receiverName = $"Receive_{property.Name}_get";
            if (emittedReceivers.Add(receiverName))
            {
                var getterSuppressed = EmitReceiverAvailabilitySuppressionPrologue(
                    writer, property.AvailabilityAnnotations, protocolDecl);
                writer.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
                writer.WriteLine($"private static IntPtr {receiverName}(IntPtr vtHandle, IntPtr selfContainer)");
                writer.WriteLine("{");
                writer.Indent++;
                EmitUcoGuardOpen(writer);
                writer.WriteLine("var handle = *(IntPtr*)selfContainer;");
                // 16-byte buffer carrying (fnPtr, ctxPtr). Allocate up-front so every exit
                // path returns the same shape.
                writer.WriteLine("var buf = (IntPtr)NativeMemory.AllocZeroed(16);");
                if (siblingFallbacks == null || siblingFallbacks.Count == 0)
                {
                    EmitResolveImplOrDegrade(writer, interfaceName, protocolDecl, $"{pascalPropertyName} getter",
                        ClosureBufferDegradation(writer, isOptional, getterThunkName));
                    EmitClosureGetterBody(writer, pascalPropertyName, nullableDelegateType, getterThunkName, implVar: "impl");
                    writer.WriteLine("return buf;");
                }
                else
                {
                    EmitClosureGetterLookupHit(writer, interfaceName, "primary", pascalPropertyName, nullableDelegateType, getterThunkName);
                    int idx = 0;
                    foreach (var sibling in siblingFallbacks)
                    {
                        var siblingIface = GetQualifiedInterfaceName(sibling.Proto);
                        EmitClosureGetterLookupHit(writer, siblingIface, $"s{idx}", pascalPropertyName, nullableDelegateType, getterThunkName);
                        idx++;
                    }
                    // Every proxy lookup missed. Same two-lane split as the no-sibling path — the fan-out
                    // exhausting its candidates is the identical "no live implementation" state.
                    EmitSiblingFanOutTerminal(writer, protocolDecl, $"{pascalPropertyName} getter",
                        ClosureBufferDegradation(writer, isOptional, getterThunkName));
                }
                EmitUcoGuardCloseFailFast(writer);
                writer.Indent--;
                writer.WriteLine("}");
                writer.WriteLine();
                EmitReceiverAvailabilitySuppressionEpilogue(writer, getterSuppressed);
            }
        }

        // Stable C# cdecl thunk used by the materialised Swift closure on the getter side.
        // ctx is the GCHandle.ToIntPtr of impl.<PascalProp>. Restricted to () -> Void by
        // EveryProtocolEmitter.IsDispatchableClosureProperty.
        if (hasGetter && emittedReceivers.Add(getterThunkName))
        {
            var thunkSuppressed = EmitReceiverAvailabilitySuppressionPrologue(
                writer, property.AvailabilityAnnotations, protocolDecl);
            writer.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
            writer.WriteLine($"private static void {getterThunkName}(IntPtr ctx)");
            writer.WriteLine("{");
            writer.Indent++;
            EmitUcoGuardOpen(writer);
            writer.WriteLine("if (ctx == IntPtr.Zero) return;");
            writer.WriteLine("var handle = global::System.Runtime.InteropServices.GCHandle.FromIntPtr(ctx);");
            writer.WriteLine("if (!handle.IsAllocated) return;");
            writer.WriteLine($"if (handle.Target is {delegateType} _del)");
            writer.Indent++;
            writer.WriteLine("_del();");
            writer.Indent--;
            EmitUcoGuardCloseFailFast(writer);
            writer.Indent--;
            writer.WriteLine("}");
            writer.WriteLine();
            EmitReceiverAvailabilitySuppressionEpilogue(writer, thunkSuppressed);
        }
    }

    /// <summary>
    /// Emits the Swift-callback receiver for a closure-returning protocol method.
    /// Receiver takes only <c>(vtHandle, selfContainer)</c>, calls the
    /// C# impl's parameterless method to obtain a managed delegate, and returns a
    /// 16-byte buffer carrying (fnPtr, GCHandle) so Swift can wrap the pair into a
    /// real <c>() -&gt; Void</c> closure. Currently restricted to <c>() -&gt; Void</c>
    /// returns (enforced by <see cref="EveryProtocolEmitter.IsDispatchableClosureReturningMethod"/>).
    /// </summary>
    private void EmitDispatchableClosureReturningMethodReceiver(CSharpWriter writer, MethodDecl method,
        ProtocolDecl protocolDecl, string proxyClassName, string interfaceName, int index, ClosureHandler closureHandler)
    {
        if (method.CSSignature.FirstOrDefault()?.SwiftTypeSpec is not ClosureTypeSpec retClosure)
            throw new InvalidOperationException(
                $"EmitDispatchableClosureReturningMethodReceiver called on method '{method.Name}' without a closure return type.");

        var receiverName = $"Receive_{method.Name}_{index}";
        var pascalMethodName = NameProvider.GetMethodName(ProtocolMethodDisambiguator.EffectiveNameInput(method, protocolDecl, _typeDatabase), propertyNames: null);
        var delegateType = closureHandler.GetCSharpDelegateType(retClosure);
        var returnedThunkName = $"_MethodClosureThunk_{method.Name}_{index}";

        writer.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
        writer.WriteLine($"private static IntPtr {receiverName}(IntPtr vtHandle, IntPtr selfContainer)");
        writer.WriteLine("{");
        writer.Indent++;
        EmitUcoGuardOpen(writer);
        writer.WriteLine("var handle = *(IntPtr*)selfContainer;");
        // 16-byte buffer carrying (fnPtr, ctxPtr). Allocate up-front so every exit
        // path returns the same shape (mirrors Shape 3's getter).
        writer.WriteLine("var buf = (IntPtr)NativeMemory.AllocZeroed(16);");
        // The gate admits only a non-optional `() -> Void` return, so the degraded exit must hand Swift a
        // callable pair rather than the zeroed buffer — see ClosureBufferDegradation.
        EmitResolveImplOrDegrade(writer, interfaceName, protocolDecl, $"{pascalMethodName}()",
            ClosureBufferDegradation(writer, isOptional: false, returnedThunkName));
        writer.WriteLine($"{delegateType}? _del = impl.{pascalMethodName}();");
        writer.WriteLine("if (_del is null)");
        writer.Indent++;
        writer.WriteLine("return buf;");
        writer.Indent--;
        writer.WriteLine("var _gch = global::System.Runtime.InteropServices.GCHandle.Alloc(_del);");
        writer.WriteLine($"*(IntPtr*)buf = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, void>)&{returnedThunkName};");
        writer.WriteLine("*(IntPtr*)(buf + IntPtr.Size) = global::System.Runtime.InteropServices.GCHandle.ToIntPtr(_gch);");
        writer.WriteLine("return buf;");
        EmitUcoGuardCloseFailFast(writer);
        writer.Indent--;
        writer.WriteLine("}");
        writer.WriteLine();

        // Stable C# cdecl thunk fired by the materialised Swift closure on the Swift
        // side. ctx is the GCHandle.ToIntPtr of the Action returned from impl.<Method>().
        // Restricted to () -> Void by IsDispatchableClosureReturningMethod.
        writer.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
        writer.WriteLine($"private static void {returnedThunkName}(IntPtr ctx)");
        writer.WriteLine("{");
        writer.Indent++;
        EmitUcoGuardOpen(writer);
        writer.WriteLine("if (ctx == IntPtr.Zero) return;");
        writer.WriteLine("var handle = global::System.Runtime.InteropServices.GCHandle.FromIntPtr(ctx);");
        writer.WriteLine("if (!handle.IsAllocated) return;");
        writer.WriteLine($"if (handle.Target is {delegateType} _del)");
        writer.Indent++;
        writer.WriteLine("_del();");
        writer.Indent--;
        EmitUcoGuardCloseFailFast(writer);
        writer.Indent--;
        writer.WriteLine("}");
        writer.WriteLine();
    }

    /// <summary>
    /// Emits the Swift-callback receiver for a protocol method whose single parameter
    /// is an <c>@escaping () async -&gt; Int32</c> closure. Receiver takes
    /// <c>(vtHandle, selfContainer, rawArg0_fn, rawArg0_ctx)</c>, wraps the (fnPtr, ctx) pair
    /// into a managed <c>Func&lt;Task&lt;int&gt;&gt;</c> via the per-(protocol, method) async invoker
    /// class, and invokes the C# impl with that delegate. The invoker bridges
    /// <c>InvokeAsync()</c> → Swift @_cdecl thunk → completion callback → TCS.SetResult.
    /// Currently restricted to <c>() async -&gt; Int32</c> (enforced by
    /// <see cref="EveryProtocolEmitter.IsDispatchableAsyncClosureMethod"/>).
    /// </summary>
    private void EmitDispatchableAsyncClosureMethodReceiver(CSharpWriter writer, MethodDecl method,
        ProtocolDecl protocolDecl, string proxyClassName, string interfaceName, int index, ClosureHandler closureHandler)
    {
        // Locate the single async-closure param (gate guarantees exactly one).
        ArgumentDecl? asyncParam = null;
        ClosureTypeSpec? asyncClosure = null;
        int argIdx = -1;
        foreach (var (param, idx, closure) in EveryProtocolEmitter.EnumerateDispatchableAsyncClosureParams(method, closureHandler))
        {
            asyncParam = param;
            asyncClosure = closure;
            argIdx = idx;
            break;
        }
        if (asyncParam is null || asyncClosure is null || argIdx < 0)
            throw new InvalidOperationException(
                $"EmitDispatchableAsyncClosureMethodReceiver called on method '{method.Name}' without an async closure parameter.");

        var receiverName = $"Receive_{method.Name}_{index}";
        var delegateType = closureHandler.GetCSharpDelegateType(asyncClosure);
        var entryPoint = EveryProtocolEmitter.GetProtocolAsyncClosureInvokeThunkEntryPoint(protocolDecl, method, index, argIdx);
        var helperName = EveryProtocolEmitter.GetProtocolAsyncClosureInvokeThunkHelperName(entryPoint);
        var invokerClassName = GetAsyncClosureInvokerClassName(helperName);

        // Mirror the property-collision rename used by the non-async receiver so the
        // impl method name lines up with what the interface emits.
        var protoQualifiedName = protocolDecl.SwiftTypeName?.ModuleQualifiedName
                               ?? $"{protocolDecl.ModuleDecl?.Name ?? "Unknown"}.{protocolDecl.Name}";
        var canonicalPropertyNames = _emissionContext.GetInterfacePropertyNames(protoQualifiedName);
        HashSet<string> receiverPropertyNames = canonicalPropertyNames != null
            ? new HashSet<string>(canonicalPropertyNames)
            : new HashSet<string>();
        var pascalMethodName = NameProvider.GetPublicMethodName(
            ProtocolMethodDisambiguator.EffectiveNameInput(method, protocolDecl, _typeDatabase), method.IsAsync, hasReturnValue: false,
            propertyNames: receiverPropertyNames,
            isSelfReturning: false,
            parameterCount: 1,
            isMutating: method.IsMutating);

        writer.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
        writer.WriteLine($"private static void {receiverName}(IntPtr vtHandle, IntPtr selfContainer, IntPtr rawArg0_fn, IntPtr rawArg0_ctx)");
        writer.WriteLine("{");
        writer.Indent++;
        EmitUcoGuardOpen(writer);
        writer.WriteLine("var handle = *(IntPtr*)selfContainer;");
        EmitResolveImplOrDegrade(writer, interfaceName, protocolDecl, $"{pascalMethodName}()", VoidDegradation(writer));
        // Wrap the (fnPtr, ctx) pair in SwiftEscapingClosure so Arc.Retain keeps the Swift
        // context alive across the async boundary; the invoker class holds the wrapper
        // reference for the duration of the impl call. Use a method-group bound to the
        // invoker (Mono-JIT-safe — no display class in the call chain).
        writer.WriteLine($"var _wrapper = SwiftEscapingClosure<{delegateType}>.FromSwift(rawArg0_fn, rawArg0_ctx);");
        writer.WriteLine($"var _inv = new {invokerClassName}((nint)_wrapper.FunctionPointer, (nint)_wrapper.Context, _wrapper);");
        writer.WriteLine($"{delegateType} handler = _inv.InvokeAsync;");
        writer.WriteLine($"impl.{pascalMethodName}(handler);");
        EmitUcoGuardCloseFailFast(writer);
        writer.Indent--;
        writer.WriteLine("}");
        writer.WriteLine();
    }

    /// <summary>
    /// Derives the async closure invoker class name from the per-method helper name.
    /// Mirrors <see cref="ClosureEmitter.GetInvokerClassName"/> for the async path.
    /// </summary>
    internal static string GetAsyncClosureInvokerClassName(string helperMethodName)
    {
        return $"_AsyncClosureInv_{helperMethodName.Replace("_InvokeAsyncClosureThunk_", "")}";
    }

    private void EmitSubscriptReceivers(CSharpWriter writer, SubscriptDecl subscript, ProtocolDecl protocolDecl, string interfaceName, int index, HashSet<string> emittedReceivers)
    {
        var proxyClassName = GetProxyClassName(protocolDecl);
        // P0: Use ABI type for MarshalFromSwift (reads Swift memory layout)
        var returnTypeName = GetCSharpTypeName(subscript.ReturnTypeSpec, forAbiMarshalling: true);
        var paramCount = subscript.IndexParameters.Count;
        var indexArgs = string.Join(", ", Enumerable.Range(0, paramCount).Select(i => $"index{i}"));

        // Sibling-subscript fallback: same shape as the property sibling pipeline. When
        // this subscript participates in a sibling group, the Swift fan-out can pick any
        // populated sibling vtable, so each receiver tries its own interface first and then
        // falls back to the recorded sibling interfaces. See
        // EveryProtocolEmitter.ComputeSiblingSubscriptFallbacks.
        var protoQName = EveryProtocolEmitter.GetProtocolFallbackKey(protocolDecl);
        var subscriptKey = $"subscript_{index}(" +
            string.Join(",", subscript.IndexParameters.Select(p => p.SwiftTypeSpec?.ToString() ?? "")) + ")";
        var siblingFallbacks = _emissionContext.GetSiblingSubscriptFallbacks(protoQName, subscriptKey);

        if (subscript.HasGetter)
        {
            var receiverName = $"Receive_subscript_{index}_get";
            if (emittedReceivers.Add(receiverName))
            {
                // Build parameter list
                var paramTypes = "IntPtr vtHandle, IntPtr selfContainer" + string.Concat(
                    subscript.IndexParameters.Select((p, i) => $", IntPtr arg{i}"));

                var getterDescriptor = $"{protocolDecl.Name} subscript{RenderReceiverParamSignature(subscript.IndexParameters)} getter";
                var degraded = EmitReceiverOrDegrade(writer, "IntPtr", receiverName, paramTypes,
                    getterDescriptor, () =>
                {
                    writer.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
                    writer.WriteLine($"private static IntPtr {receiverName}({paramTypes})");
                    writer.WriteLine("{");
                    writer.Indent++;
                    EmitUcoGuardOpen(writer);

                    writer.WriteLine("var handle = *(IntPtr*)selfContainer;");
                    // subscriptIsString / subscriptGetterConv are shared by the no-sibling path and
                    // every sibling lookup-hit below. The all-siblings-missed terminal never fabricates
                    // a fallback buffer: on a Swift-rooted carrier an unresolved impl across all proxies
                    // is a lifetime-invariant violation and FailFasts, and on a consumer-owned carrier it
                    // is the ordinary collected-delegate state and yields the return type's identity value.
                    var subscriptIsString = IsStringTypeSpec(subscript.ReturnTypeSpec);
                    string? BuildSubscriptGetterConversion(string varName)
                        => GetReceiverExistentialGetterConversion(varName, subscript.ReturnTypeSpec)
                            ?? GetReceiverGetterConversion(varName, subscript.ReturnTypeSpec);
                    var subscriptGetterConv = BuildSubscriptGetterConversion("result");
                    var subscriptDegradation = BuildValueReturnDegradation(writer, subscript.ReturnTypeSpec,
                        BuildSubscriptGetterConversion, subscriptIsString);

                    // Unmarshal index parameters once — the same `index{i}` locals feed the direct
                    // `impl[...]` call and every sibling-fallback lookup below. An index is an ordinary
                    // receiver INPUT, so it goes through the shared pipeline (nil-preserving optional
                    // conversion included) rather than handing the raw ABI carrier to the indexer.
                    for (int i = 0; i < subscript.IndexParameters.Count; i++)
                    {
                        var param = subscript.IndexParameters[i];
                        EmitReceiverArgumentRead(writer, param.SwiftTypeSpec, $"arg{i}", $"rawIndex{i}", $"index{i}");
                    }

                    if (siblingFallbacks == null || siblingFallbacks.Count == 0)
                    {
                        EmitResolveImplOrDegrade(writer, interfaceName, protocolDecl, "subscript getter", subscriptDegradation);
                        writer.WriteLine($"var result = impl[{indexArgs}];");
                        // String returns use Utf8Slice encoding to avoid ARC issues with
                        // MarshalToSwiftBuffer<SwiftString> — same rationale as the property
                        // getter path: SwiftString contains ARC-managed references that
                        // Unsafe.Write can't retain properly, crashing the receiver when
                        // Swift reads the result.
                        if (subscriptIsString)
                        {
                            writer.WriteLine("return MarshalStringToUtf8Slice(result);");
                        }
                        else if (subscriptGetterConv != null)
                        {
                            writer.WriteLine($"{ReceiverResultLocal(subscript.ReturnTypeSpec)} swiftResult = {subscriptGetterConv};");
                            writer.WriteLine("return MarshalToSwiftBuffer(swiftResult);");
                        }
                        else
                        {
                            writer.WriteLine("return MarshalToSwiftBuffer(result);");
                        }
                    }
                    else
                    {
                        EmitSubscriptGetterLookupHit(writer, interfaceName, "primary", indexArgs, subscript.ReturnTypeSpec, subscriptGetterConv, subscriptIsString);
                        int siblingIdx = 0;
                        foreach (var sibling in siblingFallbacks)
                        {
                            var siblingIface = GetQualifiedInterfaceName(sibling.Proto);
                            EmitSubscriptGetterLookupHit(writer, siblingIface, $"s{siblingIdx}", indexArgs, subscript.ReturnTypeSpec, subscriptGetterConv, subscriptIsString);
                            siblingIdx++;
                        }
                        EmitSiblingFanOutTerminal(writer, protocolDecl, "subscript getter", subscriptDegradation);
                    }

                    EmitUcoGuardCloseFailFast(writer);
                    writer.Indent--;
                    writer.WriteLine("}");
                    writer.WriteLine();
                });
                // Reverse-dispatch subscript-getter CONSUME degrade: the value returns to Swift via the
                // silent-drop CONSUME arm (no throw → not a fail-fast stub), so record it when the body
                // emitted cleanly — the subscript twin of the property-getter gate above.
                if (!degraded)
                    RecordReceiverGetterConsumeDegrade(getterDescriptor, subscript.ReturnTypeSpec);
            }
        }

        if (subscript.HasSetter)
        {
            var receiverName = $"Receive_subscript_{index}_set";
            if (emittedReceivers.Add(receiverName))
            {
                // Build parameter list (includes value after self)
                var paramTypes = "IntPtr vtHandle, IntPtr selfContainer, IntPtr valuePtr" + string.Concat(
                    subscript.IndexParameters.Select((p, i) => $", IntPtr arg{i}"));

                EmitReceiverOrDegrade(writer, "void", receiverName, paramTypes,
                    $"{protocolDecl.Name} subscript{RenderReceiverParamSignature(subscript.IndexParameters)} setter", () =>
                {
                    writer.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
                    writer.WriteLine($"private static void {receiverName}({paramTypes})");
                    writer.WriteLine("{");
                    writer.Indent++;
                    EmitUcoGuardOpen(writer);

                    writer.WriteLine("var handle = *(IntPtr*)selfContainer;");

                    // Unmarshal value once — same value used for every sibling lookup.
                    if (IsStringTypeSpec(subscript.ReturnTypeSpec))
                    {
                        writer.WriteLine($"var value = global::Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwiftObject<Swift.SwiftString>(valuePtr).ToString();");
                    }
                    // Issue #40: a Swift-class (or Optional<class>) value arrives as the address of a
                    // borrowed slot; copy it out instead of Unsafe.Read-ing the heap pointer as a managed ref.
                    else if (GetReceiverClassCopyOutExpr("valuePtr", subscript.ReturnTypeSpec) is string valueClassCopyOut)
                    {
                        writer.WriteLine($"var value = {valueClassCopyOut};");
                    }
                    // Optional ObjC-bridgeable VALUE (URL?, NS_TYPED_ENUM newtypes): the Swift thunk
                    // passes one optional ObjC pointer word, so read a bare IntPtr and +0-bridge it.
                    // GetReceiverSetterConversion's contract requires this shape to be intercepted at
                    // the call site — its default arm fails closed rather than reinterpret the value's
                    // storage bytes as the two-word SwiftOptional<IntPtr> carrier. Ordered after the
                    // class copy-out arm above, matching the property setter's precedence.
                    else if (TryGetReceiverObjCPointerRead(
                        subscript.ReturnTypeSpec, "valuePtr", "rawValue",
                        out var subscriptObjCOptMarshal, out var subscriptObjCOptConv, isParameter: false))
                    {
                        writer.WriteLine($"var rawValue = {subscriptObjCOptMarshal};");
                        writer.WriteLine($"var value = {subscriptObjCOptConv};");
                    }
                    else
                    {
                        // Project the incoming value through the SAME general converter this subscript's
                        // GETTER and the property setter already use (existential arm first, then the
                        // projection visitor). Consulting only the existential arm here left every other
                        // projected shape — Optional<String> the loudest — sitting in its raw ABI carrier
                        // while the interface slot expects the idiomatic type: the two accessors of one
                        // member disagreed on that member's projection, and the assignment could not
                        // compile. One converter for both accessors is what keeps them agreeing.
                        var subscriptSetterConv = GetReceiverSetterConversion("rawValue", subscript.ReturnTypeSpec);
                        if (subscriptSetterConv != null)
                        {
                            writer.WriteLine($"var rawValue = {GetReceiverRawMaterialization(returnTypeName, "valuePtr", subscript.ReturnTypeSpec)};");
                            writer.WriteLine($"var value = {subscriptSetterConv};");
                        }
                        else
                        {
                            writer.WriteLine($"var value = {GetReceiverRawMaterialization(returnTypeName, "valuePtr", subscript.ReturnTypeSpec)};");
                        }
                    }

                    // Unmarshal index parameters — same shared input pipeline as the getter's indices
                    // and as method parameters, so an optional index keeps Swift's nil distinct from a
                    // present zero. The `index{i}` locals feed the direct call and the sibling fallbacks.
                    for (int i = 0; i < subscript.IndexParameters.Count; i++)
                    {
                        var param = subscript.IndexParameters[i];
                        EmitReceiverArgumentRead(writer, param.SwiftTypeSpec, $"arg{i}", $"rawIndex{i}", $"index{i}");
                    }

                    var setterSiblings = siblingFallbacks?.Where(s => s.HasSetter).ToList();
                    if (setterSiblings == null || setterSiblings.Count == 0)
                    {
                        EmitResolveImplOrDegrade(writer, interfaceName, protocolDecl, "subscript setter", VoidDegradation(writer));
                        writer.WriteLine($"impl[{indexArgs}] = value;");
                    }
                    else
                    {
                        EmitSubscriptSetterLookupHit(writer, interfaceName, "primary", indexArgs);
                        int siblingIdx = 0;
                        foreach (var sibling in setterSiblings)
                        {
                            var siblingIface = GetQualifiedInterfaceName(sibling.Proto);
                            EmitSubscriptSetterLookupHit(writer, siblingIface, $"s{siblingIdx}", indexArgs);
                            siblingIdx++;
                        }
                        // Every proxy lookup missed — the same "no live implementation" state the
                        // no-sibling path resolves to, so it takes the same two-lane terminal.
                        EmitSiblingFanOutTerminal(writer, protocolDecl, "subscript setter", VoidDegradation(writer));
                    }

                    EmitUcoGuardCloseFailFast(writer);
                    writer.Indent--;
                    writer.WriteLine("}");
                    writer.WriteLine();
                });
            }
        }
    }

    /// <summary>
    /// Emits a try-lookup block for one interface in a sibling-subscript getter receiver.
    /// On lookup hit, materialises the subscript value, applies any conversion, and returns
    /// via MarshalToSwiftBuffer. On miss, falls through to the next sibling. Indexes are
    /// unmarshalled once by the caller and threaded in via <paramref name="indexArgs"/>.
    /// The impl variable is suffixed per-lookup (<c>impl_{slug}</c>) because a declaration
    /// pattern variable in an <c>if</c> condition leaks into the ENCLOSING method scope, not
    /// the block — two bare <c>is {} impl</c> siblings would collide (CS0128) and the second
    /// read possibly-unassigned (CS0165). <c>result</c>/<c>swiftResult</c> stay bare because
    /// they are block-scoped <c>var</c>s. Same per-slug scheme as <see cref="EmitGetterLookupHit"/>.
    /// </summary>
    private void EmitSubscriptGetterLookupHit(CSharpWriter writer, string interfaceName, string slug,
        string indexArgs, TypeSpec returnTypeSpec, string? getterConversion, bool isStringReturn)
    {
        var implVar = $"impl_{slug}";
        writer.WriteLine($"if (Swift.Runtime.ProxyLifetimeTracker.ResolveImpl<{interfaceName}>(handle) is {{}} {implVar})");
        writer.WriteLine("{");
        writer.Indent++;
        writer.WriteLine($"var result = {implVar}[{indexArgs}];");
        if (isStringReturn)
        {
            writer.WriteLine("return MarshalStringToUtf8Slice(result);");
        }
        else if (getterConversion != null)
        {
            writer.WriteLine($"{ReceiverResultLocal(returnTypeSpec)} swiftResult = {getterConversion};");
            writer.WriteLine("return MarshalToSwiftBuffer(swiftResult);");
        }
        else
        {
            writer.WriteLine("return MarshalToSwiftBuffer(result);");
        }
        writer.Indent--;
        writer.WriteLine("}");
    }

    /// <summary>
    /// Emits a try-lookup block for one interface in a sibling-subscript setter receiver.
    /// On lookup hit, performs the assignment and returns. On miss, falls through to the
    /// next sibling.
    /// </summary>
    private void EmitSubscriptSetterLookupHit(CSharpWriter writer, string interfaceName, string slug, string indexArgs)
    {
        var implVar = $"impl_{slug}";
        writer.WriteLine($"if (Swift.Runtime.ProxyLifetimeTracker.ResolveImpl<{interfaceName}>(handle) is {{}} {implVar})");
        writer.WriteLine("{");
        writer.Indent++;
        writer.WriteLine($"{implVar}[{indexArgs}] = value;");
        writer.WriteLine("return;");
        writer.Indent--;
        writer.WriteLine("}");
    }

    private void EmitMethodReceiver(CSharpWriter writer, MethodDecl method, ProtocolDecl protocolDecl, string interfaceName, int index, HashSet<string> emittedReceivers)
    {
        var receiverName = $"Receive_{method.Name}_{index}";
        if (!emittedReceivers.Add(receiverName))
            return;

        var proxyClassName = GetProxyClassName(protocolDecl);

        // Closure-returning protocol methods take a dedicated receiver shape — no
        // params, returns a 16-byte buffer of (fnPtr, ctxPtr) that Swift materialises
        // into a real `() -> Void` closure.
        var closureHandlerForReturn = new ClosureHandler(_typeDatabase, _moduleName);
        if (EveryProtocolEmitter.IsDispatchableClosureReturningMethod(method, closureHandlerForReturn))
        {
            EmitDispatchableClosureReturningMethodReceiver(writer, method, protocolDecl, proxyClassName, interfaceName, index, closureHandlerForReturn);
            return;
        }

        // Async closure-param methods receive (rawArg0_fn, rawArg0_ctx) exactly like
        // regular escaping closure params, but wrap them into a
        // Func<Task<int>> via a TaskCompletionSource bridge so the C# impl can `await`
        // the Swift async closure. Cdecl invoke thunk lives on the Swift side; the
        // completion callback resumes the TCS from a static UnmanagedCallersOnly thunk.
        if (EveryProtocolEmitter.IsDispatchableAsyncClosureMethod(method, closureHandlerForReturn))
        {
            EmitDispatchableAsyncClosureMethodReceiver(writer, method, protocolDecl, proxyClassName, interfaceName, index, closureHandlerForReturn);
            return;
        }

        // Real-async reverse-dispatch witness (S13 Pillar C): a primitive-shaped `async throws`
        // requirement is satisfied by a genuine continuation handoff, NOT the legacy thread-blocking
        // sync slot. The Swift witness suspends on withCheckedThrowingContinuation and calls this
        // widened Start-thunk; this receiver spawns the impl's Task and resumes the Swift continuation
        // box via the trailing success/error function pointers. Excludes every closure/generic/Self
        // shape above (EmitsRealAsyncWitness rejects them), so it only sees the plain value shape.
        if (EveryProtocolEmitter.EmitsRealAsyncWitness(method))
        {
            EmitRealAsyncWitnessReceiver(writer, method, protocolDecl, interfaceName, index);
            return;
        }

        var returnType = method.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
        var hasReturn = returnType != null && !returnType.IsEmptyTuple;
        var returnTypeName = hasReturn ? GetCSharpTypeName(returnType!) : "void";

        var nonEmptyParams = method.CSSignature.Skip(1)
            .Where(p => !DefaultParameterOverloadEmitter.IsDebugParameter(p) && !p.SwiftTypeSpec.IsEmptyTuple)
            .ToList();
        // Dispatchable closure params expand into two P/Invoke slots — fnPtr + ctx — so the
        // receiver signature matches the expanded EveryProtocol cdecl vtable trampoline
        // (see EveryProtocolEmitter.CountVtableSlots). `Optional<Closure>` also uses two slots;
        // nil round-trips as `IntPtr.Zero`. Value-shaped params remain a single IntPtr each.
        var closureHandlerForParams = new ClosureHandler(_typeDatabase, _moduleName);
        var receiverParamFragments = new List<string>();
        for (int i = 0; i < nonEmptyParams.Count; i++)
        {
            if (EveryProtocolEmitter.TryGetDispatchableClosureParam(nonEmptyParams[i].SwiftTypeSpec, closureHandlerForParams, out _, out _))
                receiverParamFragments.Add($"IntPtr rawArg{i}_fn, IntPtr rawArg{i}_ctx");
            else
                receiverParamFragments.Add($"IntPtr rawArg{i}");
        }
        var paramTypes = "IntPtr vtHandle, IntPtr selfContainer" + string.Concat(
            receiverParamFragments.Select(f => ", " + f));

        var csharpReturnType = hasReturn ? "IntPtr" : "void";

        // Sibling-method fallback: when this method participates in a same-signature group (two or
        // more protocols declaring the same Swift method signature), the Swift owner body fans out
        // across sibling vtables and may pick ANY populated sibling's vtable — not the one matching
        // the proxy registered for this EveryProtocol instance. Without a per-instance fallback the
        // owner's receiver cannot locate a smaller-sibling proxy and returns the dead-impl null
        // value. We try this interface first, then the recorded sibling interfaces. Restricted to
        // plain sync value/string/ObjC-return methods — exactly the shape the Swift side fans out
        // (async Task returns and dispatchable-closure params take other emit paths that do not
        // fan out, so applying the fallback there would mis-marshal). See
        // EveryProtocolEmitter.ComputeSiblingMethodFallbacks.
        bool hasDispatchableClosureParamForFallback = nonEmptyParams.Any(p =>
            EveryProtocolEmitter.TryGetDispatchableClosureParam(p.SwiftTypeSpec, closureHandlerForParams, out _, out _));
        IReadOnlyList<ModuleEmissionContext.SiblingMethodFallback>? siblingFallbacks = null;
        if (!method.IsAsync && !hasDispatchableClosureParamForFallback)
        {
            var protoQNameForMethod = EveryProtocolEmitter.GetProtocolFallbackKey(protocolDecl);
            var methodMapKey = EveryProtocolEmitter.GetMethodSiblingMapKey(method);
            siblingFallbacks = _emissionContext.GetSiblingMethodFallbacks(protoQNameForMethod, methodMapKey);
        }

        // The method receiver's marshalling (per-param setter conversions, the return
        // existential-getter conversion) can throw SuppressedProxyReferenceException when an
        // existential touches a protocol proxy whose EveryProtocol conformance was suppressed at
        // generation. Guard the whole body: on throw the partial body is rolled back and the receiver
        // re-emitted as a fail-fast stub that keeps this exact signature (csharpReturnType /
        // receiverName / paramTypes), so the vtable static-init that address-takes &Receive_* still
        // resolves (a missing symbol is CS0103). The closure / async-closure / real-async receiver
        // shapes returned early above and are not routed through here — they take dedicated emit paths.
        var methodDescriptor = $"{protocolDecl.Name}.{method.Name}{RenderReceiverParamSignature(nonEmptyParams)}";
        var degraded = EmitReceiverOrDegrade(writer, csharpReturnType, receiverName, paramTypes,
            methodDescriptor,
            () => EmitMethodReceiverBody(writer, method, protocolDecl, interfaceName, index,
                receiverName, paramTypes, csharpReturnType, returnType, hasReturn,
                nonEmptyParams, closureHandlerForParams, siblingFallbacks));
        // Reverse-dispatch return-value CONSUME degrade: a method that RETURNS an existential hands it
        // back to Swift via the silent-drop CONSUME arm. Record it only when the body did NOT fail-fast
        // (a suppressed existential PARAM throws and is already recorded as receiver-failfast) — the
        // returned value is never marshalled from a fail-fast stub, so it must not be double-classified.
        if (!degraded && hasReturn)
            RecordReceiverGetterConsumeDegrade(methodDescriptor, returnType);
    }

    /// <summary>
    /// Emits the live body of a plain value-shaped method receiver — the non-closure / non-async path
    /// of <see cref="EmitMethodReceiver"/>. Factored out so <see cref="EmitReceiverOrDegrade"/> can
    /// wrap it in the suppressed-proxy checkpoint/rollback guard without reindenting the body. May throw
    /// <see cref="SuppressedProxyReferenceException"/> from its param/return marshalling; the caller
    /// catches it and degrades the receiver to a fail-fast stub.
    /// </summary>
    private void EmitMethodReceiverBody(CSharpWriter writer, MethodDecl method,
        ProtocolDecl protocolDecl, string interfaceName, int index, string receiverName,
        string paramTypes, string csharpReturnType, TypeSpec? returnType, bool hasReturn,
        List<ArgumentDecl> nonEmptyParams, ClosureHandler closureHandlerForParams,
        IReadOnlyList<ModuleEmissionContext.SiblingMethodFallback>? siblingFallbacks)
    {
        writer.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
        writer.WriteLine($"private static {csharpReturnType} {receiverName}({paramTypes})");
        writer.WriteLine("{");
        writer.Indent++;

        // Optional-existential returns fall through to the normal marshalling path:
        // GetReceiverExistentialGetterConversion's Optional<existential> arm builds a valid
        // SwiftOptional<ExistentialContainerN> (NewSome/NewNone) from the C# proxy on the success
        // path below. A vanished impl no longer returns a fabricated buffer (the old "zeroed
        // buffer (None)" stub silently dropped every non-nil return); it FailFasts (Design B2).

        EmitUcoGuardOpen(writer);
        writer.WriteLine("var handle = *(IntPtr*)selfContainer;");

        // Return-conversion metadata is emitter-side (not generated output); one builder parameterised by
        // the value's variable name serves the live exit, every sibling-fallback lookup block, and the
        // degraded exit, so none of them can drift in how the value is lowered. String returns use Utf8Slice
        // encoding to avoid ARC issues with SwiftString. The existential→getter fallback covers
        // ObjC-bridgeable, Date, NativeRemapped, etc.; without it a return of e.g. Foundation.NSUrl would
        // write a managed reference via MarshalToSwiftBuffer instead of extracting the .Handle ObjC pointer
        // Swift expects. Async receivers on this legacy fallback path satisfy the async requirement through
        // the sync-ABI witness slot: the impl call below blocks the Task (asyncResultUnwrap) so `result` is
        // the unwrapped T, and these T-shaped conversions then apply exactly as for a sync return. (Earlier
        // this path skipped the conversions for async because `result` was a Task<T>; the unwrap makes that
        // special-casing wrong — Swift reads T, so a String/ObjC async return MUST be converted.)
        // Primitive-shaped async returns never reach here — they took the real reverse-async witness above.
        bool isStringMethodReturn = hasReturn && IsStringTypeSpec(returnType!);
        string? BuildMethodReturnConversion(string varName)
            => hasReturn && !isStringMethodReturn
                ? GetReceiverExistentialGetterConversion(varName, returnType!)
                    ?? GetReceiverGetterConversion(varName, returnType!)
                : null;

        // No-sibling path resolves the impl from ProxyLifetimeTracker; the sibling path skips this and
        // instead does per-interface lookups after unmarshalling, since params must be unmarshalled once
        // before trying each sibling impl. Either way a null resolve splits on the carrier's lane: a
        // Swift-rooted carrier FailFasts (the impl cannot be collected while Swift holds the proxy), a
        // consumer-owned one drops the call or returns the return type's identity value.
        var methodDegradation = hasReturn
            ? BuildValueReturnDegradation(writer, returnType, BuildMethodReturnConversion, isStringMethodReturn)
            : VoidDegradation(writer);
        bool useMethodSiblingFallback = siblingFallbacks != null && siblingFallbacks.Count > 0;
        if (!useMethodSiblingFallback)
        {
            EmitResolveImplOrDegrade(writer, interfaceName, protocolDecl, $"{method.Name}()", methodDegradation);
        }

        // Unmarshal parameters - use param{i} for local variable names to avoid conflicts with rawArg{i}
        // B10: After unmarshalling, apply type conversion from ABI to idiomatic C# types
        // (e.g., SwiftOptional<SwiftString> → string?) to match the interface method signature.
        // P0: Use ABI types for MarshalFromSwift — idiomatic types (string, bool?) can't read Swift memory.
        var argNames = new List<string>();
        // Parallel `ref `/`` modifiers for inout params. `ref param{i}` binds the interface method's
        // `ref` slot to a managed local that holds a COPY of the Swift value, so nothing the
        // implementation stores there reaches Swift on its own: every impl call below is followed by
        // the write-backs collected here, which assign each local back into the slot the Swift
        // conformance passed (`&xCopy`, assigned to `x` once the receiver returns).
        var argModifiers = new List<string>();
        var inOutWriteBacks = new List<string>();
        int argIndex = 0;
        foreach (var param in nonEmptyParams)
        {
            var rawArgName = $"rawParam{argIndex}";
            var argName = $"param{argIndex}";

            // Dispatchable closure params arrive as expanded (fnPtr, ctx) IntPtrs. Wrap them
            // in SwiftEscapingClosure<TDelegate>.FromSwift (which Arc.Retain's the context for
            // ARC-correct lifetime) and bind the result to the per-shape invoker class so the
            // C# impl receives a regular managed delegate (e.g. Action / Func<...>).
            // `Optional<Closure>`: nil arrives as `IntPtr.Zero` and projects to `null`.
            // Same Mono-JIT-safe pattern as closure returns: named invoker class + method
            // group (no display class in the call chain).
            if (EveryProtocolEmitter.TryGetDispatchableClosureParam(param.SwiftTypeSpec, closureHandlerForParams, out var dispatchClosure, out var isOptional))
            {
                var entryPoint = EveryProtocolEmitter.GetProtocolClosureInvokeThunkEntryPoint(protocolDecl, method, index, argIndex);
                var helperName = EveryProtocolEmitter.GetProtocolClosureInvokeThunkHelperName(entryPoint);
                var invokerClassName = ClosureEmitter.GetInvokerClassName(helperName);
                var delegateType = closureHandlerForParams.GetCSharpDelegateType(dispatchClosure!);
                var wrapperVar = $"_closureWrapper{argIndex}";
                var invVar = $"_inv{argIndex}";
                if (isOptional)
                {
                    var nullableDelegateType = $"{delegateType}?";
                    writer.WriteLine($"// Optional Swift closure (fnPtr, ctx) → managed {nullableDelegateType}. nil arrives as IntPtr.Zero.");
                    writer.WriteLine($"{nullableDelegateType} {argName};");
                    writer.WriteLine($"if (rawArg{argIndex}_fn == IntPtr.Zero)");
                    writer.Indent++;
                    writer.WriteLine($"{argName} = null;");
                    writer.Indent--;
                    writer.WriteLine("else");
                    writer.WriteLine("{");
                    writer.Indent++;
                    writer.WriteLine($"var {wrapperVar} = SwiftEscapingClosure<{delegateType}>.FromSwift(rawArg{argIndex}_fn, rawArg{argIndex}_ctx);");
                    writer.WriteLine($"var {invVar} = new {invokerClassName}((nint){wrapperVar}.FunctionPointer, (nint){wrapperVar}.Context, {wrapperVar});");
                    writer.WriteLine($"{argName} = {invVar}.Invoke;");
                    writer.Indent--;
                    writer.WriteLine("}");
                }
                else
                {
                    writer.WriteLine($"// Wrap Swift closure (fnPtr, ctx) into a managed {delegateType} via SwiftEscapingClosure (ARC) + invoker class (Mono-JIT-safe).");
                    writer.WriteLine($"var {wrapperVar} = SwiftEscapingClosure<{delegateType}>.FromSwift(rawArg{argIndex}_fn, rawArg{argIndex}_ctx);");
                    writer.WriteLine($"var {invVar} = new {invokerClassName}((nint){wrapperVar}.FunctionPointer, (nint){wrapperVar}.Context, {wrapperVar});");
                    writer.WriteLine($"{delegateType} {argName} = {invVar}.Invoke;");
                }
            }
            // Every other shape goes through the shared input pipeline (string read, class copy-out,
            // dictionary materialization, optional ObjC-bridgeable value read, discriminator-aware
            // optional conversion, plain raw read) — the same pipeline subscript indices use.
            else if (param.IsInOut)
            {
                // `ref` binds only a local of exactly the interface's parameter type, which the read's
                // carrier-shaped local need not be (a SwiftArray<T> read for an IEnumerable<T> slot), so
                // read into a temporary and declare the bound local with the interface type.
                EmitReceiverArgumentRead(writer, param.SwiftTypeSpec, $"rawArg{argIndex}", rawArgName, $"{argName}In");
                writer.WriteLine($"{GetCSharpTypeName(param.SwiftTypeSpec, isParameter: true)} {argName} = {argName}In;");
                if (BuildInOutWriteBack(param.SwiftTypeSpec, $"rawArg{argIndex}", argName) is string writeBack)
                    inOutWriteBacks.Add(writeBack);
            }
            else
            {
                EmitReceiverArgumentRead(writer, param.SwiftTypeSpec, $"rawArg{argIndex}", rawArgName, argName);
            }
            argNames.Add(argName);
            argModifiers.Add(param.IsInOut ? "ref " : "");
            argIndex++;
        }

        var argsString = string.Join(", ", argNames.Select((n, i) => argModifiers[i] + n));

        var isSelfReturning = MethodEnvironment.IsSelfReturningMethod(method);
        // Mirror the property-collision rename applied during interface emission
        // (ProtocolProxyEmitter.InterfaceImpl.cs L62–L88). Use the canonical cached
        // set populated by ProtocolHandler / InterfacePropertyNamePrecomputer so the
        // receiver's view matches what the interface actually emits — including
        // emitted static abstract property names and excluding skipped instance
        // properties. Without this, the receiver invokes `impl.RichText(range)`
        // for a method that the interface emitted as `RichTextMethod(range)`
        // because a same-named property took the PascalCased slot (CS1955), and
        // static-property collisions are missed while skipped-property collisions
        // are over-applied.
        // The public C# method name depends on the TARGET protocol's OWN property set (a
        // same-named property steals the PascalCased slot, renaming the method). Compute it
        // per protocol via ComputeReceiverPascalMethodName so the sibling-fallback calls below
        // bind to each sibling's own emitted name, not the primary protocol's.
        var pascalMethodName = ComputeReceiverPascalMethodName(method, protocolDecl, hasReturn, isSelfReturning);

        var returnConv = BuildMethodReturnConversion("result");
        var resultLocal = hasReturn ? ReceiverResultLocal(returnType) : "var";

        // This is the LEGACY blocking async receiver — the fallback for async requirements the real
        // reverse-async witness predicate rejects (EveryProtocolEmitter.EmitsRealAsyncWitness:
        // non-primitive return, arity > 4, generic/Self shapes). Primitive-shaped async requirements
        // returned early at the EmitsRealAsyncWitness branch above into EmitRealAsyncWitnessReceiver,
        // which hands the continuation back to Swift instead of blocking. On THIS path the async
        // requirement is satisfied via the SYNC-ABI witness slot (the sync witness ABI for the
        // remaining shapes), so the C# impl returns Task<T> (or Task) while the Swift witness reads the
        // unwrapped T (or void). Block on the Task so the sync witness body marshals T, not the Task
        // object — without this the receiver would MarshalToSwiftBuffer(Task<T>) and silently corrupt
        // the return ABI. Mirrors the forward-closure async-bridge idiom (Func<Task<T>> →
        // .GetAwaiter().GetResult()). Async is gated out of the sibling-fallback path above, so the
        // unwrap is only needed below.
        //
        // Blocking this slot is NOT deadlock-free in general — the earlier "no SynchronizationContext,
        // so blocking cannot self-deadlock" claim was too narrow. There is no SynchronizationContext
        // to re-enter, but the conformance can still self-deadlock by awaiting work that needs THIS
        // thread to make progress: a continuation pinned to the blocked thread (e.g. another
        // @MainActor hop reaching back to the main thread this witness is blocking), or cooperative
        // thread-pool starvation when many witnesses block pool threads at once. Those are inherent to
        // the sync-blocked Issue-1 workaround; the real async witness (Session 13, S13 Pillar C)
        // removes them for every shape it accepts, and this fallback retains them only for the shapes
        // it cannot yet carry. What this seam DOES guarantee: an exception escaping the awaited work
        // cannot silently corrupt the boundary — the async UCO close below converts any escape
        // (cancellation or other) into a member-named FailFast, because the sync slot has no Swift
        // error channel to carry it.
        string asyncResultUnwrap = method.IsAsync ? ".GetAwaiter().GetResult()" : string.Empty;

        // The C# interface reshapes an async requirement to a trailing `CancellationToken
        // cancellationToken = default`. When the SAME protocol also declares a sync namesake projecting
        // to the same C# name (Swift `func foo() async` + `func fooAsync()`, AF05 ruling b), BOTH
        // overloads coexist and a bare `impl.FooAsync(args)` binds the SYNC (exact-arity) overload —
        // whose return is not a Task, so the `.GetAwaiter().GetResult()` unwrap above fails to compile
        // (CS1061). Pass the trailing token explicitly so the call binds the async overload; a
        // reverse-dispatched async witness carries no token, so `default` is the correct value. Harmless
        // when no sync namesake exists — it just makes the always-present default-token argument explicit
        // (same bound overload, same behavior). Mirrors the real reverse-async witness receiver's
        // asyncImplArgs. For a SYNC method this is exactly `argsString` (no token — a sync C# overload has
        // no CancellationToken parameter), so the sibling-fallback impl calls below — which are reached
        // only for sync methods (async is gated out of the sibling path at siblingFallbacks setup) — stay
        // byte-identical. Using one expression at every impl-call site keeps them from drifting.
        string implCallArgs = method.IsAsync
            ? (argsString.Length > 0
                ? $"{argsString}, default(global::System.Threading.CancellationToken)"
                : "default(global::System.Threading.CancellationToken)")
            : argsString;

        if (useMethodSiblingFallback)
        {
            // The Swift owner body fans out across sibling vtables and may dispatch into whichever
            // sibling proxy the C# impl populated — not necessarily the one matching this interface.
            // Params are already unmarshalled once above; try this interface first, then each
            // recorded sibling interface, then fall back to the dead-impl null value.
            EmitMethodLookupHit(writer, interfaceName, "primary", pascalMethodName, implCallArgs, hasReturn, isStringMethodReturn, returnConv, resultLocal, inOutWriteBacks);
            int siblingIdx = 0;
            foreach (var sibling in siblingFallbacks!)
            {
                var siblingIface = GetQualifiedInterfaceName(sibling.Proto);
                // The sibling interface names this method from ITS OWN property set, which may
                // differ from the primary's (one declares a same-named property forcing a rename,
                // the other does not). Resolve per sibling so the call binds to the name that
                // interface actually emitted — reusing pascalMethodName would emit a call to a
                // method the sibling interface never defined (CS1061/CS1955).
                var siblingPascalMethodName = ComputeReceiverPascalMethodName(method, sibling.Proto, hasReturn, isSelfReturning);
                EmitMethodLookupHit(writer, siblingIface, $"s{siblingIdx}", siblingPascalMethodName, implCallArgs, hasReturn, isStringMethodReturn, returnConv, resultLocal, inOutWriteBacks);
                siblingIdx++;
            }
            EmitSiblingFanOutTerminal(writer, protocolDecl, $"{method.Name}()", methodDegradation);
        }
        else if (hasReturn)
        {
            writer.WriteLine($"var result = impl.{pascalMethodName}({implCallArgs}){asyncResultUnwrap};");
            foreach (var writeBack in inOutWriteBacks) writer.WriteLine(writeBack);
            if (isStringMethodReturn)
            {
                writer.WriteLine("return MarshalStringToUtf8Slice(result);");
            }
            else if (returnConv != null)
            {
                writer.WriteLine($"{resultLocal} swiftResult = {returnConv};");
                writer.WriteLine("return MarshalToSwiftBuffer(swiftResult);");
            }
            else
            {
                writer.WriteLine("return MarshalToSwiftBuffer(result);");
            }
        }
        else
        {
            writer.WriteLine($"impl.{pascalMethodName}({implCallArgs}){asyncResultUnwrap};");
            foreach (var writeBack in inOutWriteBacks) writer.WriteLine(writeBack);
        }

        // Async receivers on this legacy fallback path block the Task on the sync-ABI slot (Issue 1)
        // and have no Swift error channel, so any escape — cancellation or otherwise — is
        // process-terminating. Use the member-named async close (Finding 36) so the FailFast is
        // attributable rather than anonymous; sync receivers keep the plain FailFast close.
        // (Primitive-shaped async requirements never reach here — the real reverse-async witness above
        // carries the error back through the Swift continuation box instead of FailFasting.)
        if (method.IsAsync)
            EmitUcoGuardCloseAsyncWitnessFailFast(writer, $"{protocolDecl.Name}.{method.Name}");
        else
            EmitUcoGuardCloseFailFast(writer);
        writer.Indent--;
        writer.WriteLine("}");
        writer.WriteLine();
    }

    /// <summary>
    /// Emits the C# receiver for an S13 Pillar C real-async reverse-dispatch witness — the inverse of
    /// the forward async-closure Start thunk. Swift's <c>func m(...) async throws -&gt; T</c> witness
    /// suspends on <c>withCheckedThrowingContinuation</c> and calls this widened
    /// <c>[UnmanagedCallersOnly]</c> slot with <c>(vtHandle, selfContainer, &lt;value args&gt;,
    /// continuationBoxPtr, successFuncPtr, errorFuncPtr)</c>. Rather than block the slot and
    /// <c>.GetAwaiter().GetResult()</c> the impl's <c>Task</c> (the legacy Issue-1 workaround), this
    /// resolves the C# impl, marshals the (blittable-primitive) args synchronously while Swift's pointers
    /// are still live, then hands the impl's <c>Task&lt;T&gt;</c> to
    /// <see cref="Swift.Runtime.AsyncClosureHelper"/> via <c>RunAsync</c>. The helper runs the Task on
    /// the pool and, on completion, resumes the Swift continuation box exactly once — success marshals
    /// <c>T</c> into a result buffer and calls <c>successFuncPtr</c>; a fault (including
    /// <see cref="System.OperationCanceledException"/>) resumes with the error message via
    /// <c>errorFuncPtr</c>. A shared <c>AsyncResumeGuard</c> makes resume strictly once. On the THROWING
    /// path the UCO envelope's <see cref="UcoGuardEmitter.UcoFaultPolicy.ResumeBoxError"/> close routes a
    /// post-resolution synchronous escape (a marshal fault, or an impl that throws before returning its
    /// <c>Task</c>) into a box error-resume, so the Swift task is not abandoned; the NON-throwing path
    /// has no Swift error channel and FailFasts such an escape instead. A dead-proxy resolve (no live C#
    /// impl for the handle) splits on the carrier's lane, like every other receiver: a Swift-rooted carrier
    /// FailFasts before the box is touched, since its root is strong for as long as Swift holds the proxy;
    /// a consumer-owned carrier degrades, resuming the continuation box with the collected-implementation
    /// error on the <c>throws</c> shape and with the return type's identity value otherwise — or keeping the
    /// hard terminal when that type has no synthesizable value.
    /// <see cref="EveryProtocolEmitter.EmitsRealAsyncWitness"/> gates this to the plain value shape
    /// (non-inout blittable-primitive params + return), so the arg loop is the simple
    /// materialize-and-pass form with no closure/inout/string/ObjC arms.
    /// </summary>
    private void EmitRealAsyncWitnessReceiver(CSharpWriter writer, MethodDecl method,
        ProtocolDecl protocolDecl, string interfaceName, int index)
    {
        var receiverName = $"Receive_{method.Name}_{index}";

        var returnType = method.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
        // EmitsRealAsyncWitness guarantees a single blittable-primitive scalar return; the interface
        // method is `Task<{csReturnType}>`, so the closure state and helper generic are <csReturnType>.
        var csReturnType = GetCSharpTypeName(returnType!);

        // A throwing requirement resumes the Swift continuation box WITH the error on a C# fault (real
        // Swift error channel). A non-throwing requirement has no error channel: a fault FailFasts the
        // process — mirroring the forward non-throwing async-closure Start thunk. The slot's trailing
        // error-FP stays in the ABI either way (width is throwing-agnostic, +3); the non-throwing path
        // simply never invokes it.
        var isThrowing = method.Throws;

        var nonEmptyParams = method.CSSignature.Skip(1)
            .Where(p => !DefaultParameterOverloadEmitter.IsDebugParameter(p) && !p.SwiftTypeSpec.IsEmptyTuple)
            .ToList();

        // ABI param slots: (vtHandle, selfContainer, one raw value pointer per arg, then the trailing
        // continuation box + success/error function pointers). Matches the widened Swift vtable field
        // (EveryProtocolEmitter.EmitMethodVtableField, +3) and the C# local delegate (GetWidth +3).
        var receiverParamFragments = nonEmptyParams.Select((_, i) => $"IntPtr rawArg{i}");
        var paramTypes = "IntPtr vtHandle, IntPtr selfContainer"
            + string.Concat(receiverParamFragments.Select(f => ", " + f))
            + ", IntPtr continuationBoxPtr, IntPtr successFuncPtr, IntPtr errorFuncPtr";

        var isSelfReturning = MethodEnvironment.IsSelfReturningMethod(method);
        var pascalMethodName = ComputeReceiverPascalMethodName(method, protocolDecl, hasReturn: true, isSelfReturning);

        // Sibling-method fallback (the real-async twin of the sync receiver's path at ~L930): when this
        // real-async method participates in a same-signature group across protocols, the Swift owner
        // witness fans out across sibling vtables and may dispatch into whichever sibling proxy the C#
        // impl populated — OR, once any owner-conforming proxy has primed the owner's process-wide
        // vtable, the owner branch fires for a non-owner-only instance. Either way the owner receiver
        // must resolve THIS instance's proxy across the recorded sibling interfaces, not just its own,
        // or it FailFasts a perfectly live smaller-sibling impl. ComputeSiblingMethodFallbacks already
        // groups async methods (includeAsyncEffect:true), so the entry exists for real-async pairs; it
        // is empty for a solo group, leaving the single-resolve path byte-identical.
        var protoQNameForMethod = EveryProtocolEmitter.GetProtocolFallbackKey(protocolDecl);
        var methodSiblingMapKey = EveryProtocolEmitter.GetMethodSiblingMapKey(method);
        var siblingFallbacks = _emissionContext.GetSiblingMethodFallbacks(protoQNameForMethod, methodSiblingMapKey);
        bool useSiblingFallback = siblingFallbacks != null && siblingFallbacks.Count > 0;

        writer.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
        writer.WriteLine($"private static unsafe void {receiverName}({paramTypes})");
        writer.WriteLine("{");
        writer.Indent++;

        // Shared resume-once guard + the success/error completion delegates. Each claims the guard
        // before invoking its Swift @_cdecl resume symbol, so a success and an error (or a racing
        // duplicate) can never both consume the same box. Built BEFORE the guarded body because the
        // ResumeBoxError catch resumes through errorAction. Mirrors the forward Start thunk
        // (ClosureEmitter.Async.cs) exactly.
        writer.WriteLine("var __resumeGuard = new global::Swift.Runtime.AsyncResumeGuard();");
        writer.WriteLine("var successAction = new global::System.Action<IntPtr, IntPtr>((box, resultPtr) =>");
        writer.WriteLine("{");
        writer.Indent++;
        writer.WriteLine("if (!__resumeGuard.TryClaim()) return;");
        writer.WriteLine("var fp = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)successFuncPtr;");
        writer.WriteLine("fp(box, resultPtr);");
        writer.Indent--;
        writer.WriteLine("});");
        if (isThrowing)
        {
            // Only the throwing path resumes-with-error: the Swift box carries a CheckedContinuation<T,
            // Error> and the `_error` @_cdecl symbol. The non-throwing slot fills error-FP with a sentinel
            // (never invoked), so no errorAction is built — RunAsyncNonThrowing FailFasts on a fault.
            writer.WriteLine("var errorAction = new global::System.Action<IntPtr, IntPtr>((box, errPtr) =>");
            writer.WriteLine("{");
            writer.Indent++;
            writer.WriteLine("if (!__resumeGuard.TryClaim()) return;");
            writer.WriteLine("var fp = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)errorFuncPtr;");
            writer.WriteLine("fp(box, errPtr);");
            writer.Indent--;
            writer.WriteLine("});");
        }

        // The degraded exit for a consumer-owned carrier whose implementation was collected. This slot is
        // the one reverse-dispatch shape with a genuine Swift error channel, so a `throws` requirement
        // resumes the continuation box WITH the collected-implementation error — the consumer's Swift code
        // sees an ordinary thrown error at the call site instead of a killed process. A non-throwing
        // requirement has no channel, so it resumes successfully with the return type's identity value.
        // `solo` picks the exit shape: the solo path runs the resume plumbing itself and returns, while the
        // sibling path only binds __asyncFunc and falls through to the shared plumbing below.
        var degradedMember = EscapeForCSharpStringLiteral($"{protocolDecl.Name}.{method.Name}()");
        ReceiverDegradation BuildRealAsyncDegradation(bool solo)
        {
            string thunk;
            if (isThrowing)
            {
                thunk = $"() => global::System.Threading.Tasks.Task.FromException<{csReturnType}>("
                    + $"global::Swift.Runtime.ProxyDegradation.CollectedImplError(handle, \"{degradedMember}\"))";
            }
            else if (TryGetDegradedDefaultExpression(returnType, out _))
            {
                thunk = $"() => global::System.Threading.Tasks.Task.FromResult<{csReturnType}>(default({csReturnType}))";
            }
            else
            {
                return ReceiverDegradation.Unsatisfiable(returnType?.ToString() ?? "Swift.Void");
            }

            return ReceiverDegradation.Degrade(() =>
            {
                if (!solo)
                {
                    writer.WriteLine($"__asyncFunc = {thunk};");
                    return;
                }
                EmitRealAsyncWitnessRun(writer, isThrowing, csReturnType, thunk);
                writer.WriteLine("return;");
            });
        }

        EmitUcoGuardOpen(writer);
        writer.WriteLine("var handle = *(IntPtr*)selfContainer;");
        // Solo group: resolve the single impl from this interface. Sibling group: defer resolution until
        // after the args are marshalled, then try the primary interface then each sibling interface (params
        // must be read once before the per-interface lookups, since the matched impl is captured by the
        // AsyncFunc). Either way an unresolvable impl splits on the carrier's lane — Swift-rooted FailFasts,
        // consumer-owned resumes the Swift continuation with the degraded outcome above.
        if (!useSiblingFallback)
            EmitResolveImplOrDegrade(writer, interfaceName, protocolDecl, $"{method.Name}()",
                BuildRealAsyncDegradation(solo: true));

        // Marshal args synchronously — Swift's argument pointers are valid only for the duration of
        // this synchronous call, so read them out to managed values BEFORE RunAsync spawns the Task.
        // Each is a blittable primitive, so the simple materialize form applies (no closure/inout/
        // string/ObjC arms). The values are then captured by the AsyncFunc closure.
        var argNames = new List<string>();
        int argIndex = 0;
        foreach (var param in nonEmptyParams)
        {
            var paramTypeName = GetCSharpTypeName(param.SwiftTypeSpec, forAbiMarshalling: true);
            var argName = $"arg{argIndex}";
            writer.WriteLine($"var {argName} = {GetReceiverRawMaterialization(paramTypeName, $"rawArg{argIndex}", param.SwiftTypeSpec)};");
            argNames.Add(argName);
            argIndex++;
        }
        var argsString = string.Join(", ", argNames);

        // The C# interface reshapes an async requirement to `Task<T> NameAsync(..., CancellationToken
        // cancellationToken = default)`. When the SAME protocol also declares a sync namesake projecting
        // to the same C# name (Swift `func foo() async` + `func fooAsync()`, AF05 ruling b), BOTH
        // `NameAsync` overloads exist and a bare `impl.NameAsync(args)` binds the SYNC (exact-arity)
        // overload — the wrong return type (CS0029: int vs Task<int>). Pass the trailing CancellationToken
        // explicitly to bind the async overload; a Swift async reverse-dispatch carries no token, so
        // `default` is the correct value. Harmless when no sync namesake exists — it just makes the
        // always-present default-token argument explicit (same bound overload, same runtime behavior).
        var asyncImplArgs = argsString.Length > 0
            ? $"{argsString}, default(global::System.Threading.CancellationToken)"
            : "default(global::System.Threading.CancellationToken)";

        // The AsyncFunc thunk handed to the helper. Solo: the inline lambda on the already-resolved
        // `impl` (byte-identical to the pre-fan-out output). Sibling: a `__asyncFunc` local bound to
        // whichever interface — primary first, then each recorded sibling — actually resolves a live
        // impl for THIS handle, so a smaller-sibling proxy reached through the owner's primed vtable is
        // still located. Each sibling interface may project this method under a different name (a
        // same-named property forces a rename on one side), so the bound call uses that interface's own
        // projected name.
        string asyncFuncExpr;
        if (useSiblingFallback)
        {
            writer.WriteLine($"global::System.Func<global::System.Threading.Tasks.Task<{csReturnType}>> __asyncFunc;");
            writer.WriteLine($"if (Swift.Runtime.ProxyLifetimeTracker.ResolveImpl<{interfaceName}>(handle) is {{}} __impl_primary)");
            writer.WriteLine("{");
            writer.Indent++;
            writer.WriteLine($"__asyncFunc = () => __impl_primary.{pascalMethodName}({asyncImplArgs});");
            writer.Indent--;
            writer.WriteLine("}");
            int siblingIdx = 0;
            foreach (var sibling in siblingFallbacks!)
            {
                var siblingIface = GetQualifiedInterfaceName(sibling.Proto);
                var siblingPascalMethodName = ComputeReceiverPascalMethodName(method, sibling.Proto, hasReturn: true, isSelfReturning);
                writer.WriteLine($"else if (Swift.Runtime.ProxyLifetimeTracker.ResolveImpl<{siblingIface}>(handle) is {{}} __impl_s{siblingIdx})");
                writer.WriteLine("{");
                writer.Indent++;
                writer.WriteLine($"__asyncFunc = () => __impl_s{siblingIdx}.{siblingPascalMethodName}({asyncImplArgs});");
                writer.Indent--;
                writer.WriteLine("}");
                siblingIdx++;
            }
            writer.WriteLine("else");
            writer.WriteLine("{");
            writer.Indent++;
            // No primary or sibling proxy resolves for this handle. On a Swift-rooted carrier that is a
            // lifetime violation and throws — which also supplies definite-assignment for __asyncFunc
            // (every other branch assigns it); on a consumer-owned carrier the degraded thunk is bound
            // instead and the shared resume plumbing below carries the outcome back to Swift.
            EmitSiblingFanOutTerminal(writer, protocolDecl, $"{method.Name}()",
                BuildRealAsyncDegradation(solo: false));
            writer.Indent--;
            writer.WriteLine("}");
            asyncFuncExpr = "__asyncFunc";
        }
        else
        {
            asyncFuncExpr = $"() => impl.{pascalMethodName}({asyncImplArgs})";
        }

        // Hand the impl's Task<T> to the shared async helper: it runs the Task on the pool and, on
        // completion, resumes the box exactly once. The GCHandle is `default` (the box owns lifetime;
        // nothing to free here — see AsyncClosureHelper remarks). Arity-0 state: the args are bound
        // inside AsyncFunc, so the no-extra-arg overload is selected. Throwing → RunAsync (success
        // marshals T → successFuncPtr; fault → errorFuncPtr). Non-throwing → RunAsyncNonThrowing
        // (success → successFuncPtr; fault FailFasts, no Swift error channel).
        EmitRealAsyncWitnessRun(writer, isThrowing, csReturnType, asyncFuncExpr);

        // One UCO envelope (ResumeBoxError), body varies by effect — exactly the forward Start thunk
        // shape. A synchronous escape (dead proxy already FailFasts; a faulting impl that throws before
        // returning its Task) routes through the box on the throwing path and FailFasts on the
        // non-throwing path, so the Swift task is never abandoned and the box is consumed exactly once.
        var resumeErrorBody = isThrowing
            ? "global::Swift.Runtime.AsyncClosureHelper.ReportError(__uco_ex, continuationBoxPtr, errorAction);"
            : "global::Swift.Runtime.AsyncClosureHelper.FailFastNonThrowing(__uco_ex);";
        UcoGuardEmitter.EmitClose(writer, UcoGuardEmitter.UcoFaultPolicy.ResumeBoxError,
            resumeErrorBody: new[] { resumeErrorBody });
        writer.Indent--;
        writer.WriteLine("}");
        writer.WriteLine();
    }

    /// <summary>
    /// Hands an <c>AsyncFunc</c> thunk to the shared async helper, which runs the Task on the pool and
    /// resumes the Swift continuation box exactly once. Throwing → <c>RunAsync</c> (success marshals
    /// <c>T</c> → <c>successFuncPtr</c>; fault → <c>errorFuncPtr</c>). Non-throwing → <c>RunAsyncNonThrowing</c>
    /// (success → <c>successFuncPtr</c>; fault FailFasts, no Swift error channel). The <c>GCHandle</c> is
    /// <c>default</c> — the box owns lifetime, so there is nothing to free here.
    /// <para>Shared by the live exit and the consumer-owned degraded exit so both resume the box through
    /// identical plumbing: the degraded call differs only in the thunk it hands over.</para>
    /// </summary>
    private static void EmitRealAsyncWitnessRun(CSharpWriter writer, bool isThrowing, string csReturnType,
        string asyncFuncExpr)
    {
        if (isThrowing)
        {
            writer.WriteLine("global::Swift.Runtime.AsyncClosureHelper.RunAsync(");
            writer.Indent++;
            writer.WriteLine("default(global::System.Runtime.InteropServices.GCHandle),");
            writer.WriteLine($"new global::Swift.Runtime.AsyncThrowingClosureState<{csReturnType}> {{ AsyncFunc = {asyncFuncExpr} }},");
            writer.WriteLine("continuationBoxPtr, successAction, errorAction);");
            writer.Indent--;
        }
        else
        {
            writer.WriteLine("global::Swift.Runtime.AsyncClosureHelper.RunAsyncNonThrowing(");
            writer.Indent++;
            writer.WriteLine("default(global::System.Runtime.InteropServices.GCHandle),");
            writer.WriteLine($"new global::Swift.Runtime.AsyncClosureState<{csReturnType}> {{ AsyncFunc = {asyncFuncExpr} }},");
            writer.WriteLine("continuationBoxPtr, successAction);");
            writer.Indent--;
        }
    }

    /// <summary>
    /// Computes the public C# method name the interface for <paramref name="proto"/> emits for
    /// <paramref name="method"/>, mirroring the property-collision rename applied during interface
    /// emission (ProtocolProxyEmitter.InterfaceImpl.cs L62–L88): a same-named property takes the
    /// PascalCased slot, renaming the method (e.g. <c>RichText(range)</c> → <c>RichTextMethod(range)</c>).
    /// <para>Resolved against the canonical cached property-name set (populated by ProtocolHandler /
    /// InterfacePropertyNamePrecomputer for every protocol in the module) so the receiver's view
    /// matches what the interface actually emits — including static-abstract property names and
    /// excluding skipped instance properties.</para>
    /// <para>Computed PER protocol because the same-signature sibling fan-out calls into multiple
    /// sibling interfaces, and the method name depends on each TARGET protocol's own property set.
    /// Reusing one protocol's name for a sibling whose property set differs would emit a call to a
    /// method that sibling interface never defined (CS1061/CS1955).</para>
    /// </summary>
    private string ComputeReceiverPascalMethodName(
        MethodDecl method, ProtocolDecl proto, bool hasReturn, bool isSelfReturning)
    {
        var protoQualifiedName = proto.SwiftTypeName?.ModuleQualifiedName
                               ?? $"{proto.ModuleDecl?.Name ?? "Unknown"}.{proto.Name}";
        var canonicalPropertyNames = _emissionContext.GetInterfacePropertyNames(protoQualifiedName);
        HashSet<string> receiverPropertyNames;
        if (canonicalPropertyNames != null)
        {
            receiverPropertyNames = new HashSet<string>(canonicalPropertyNames);
        }
        else
        {
            // Defensive fallback: the prepass populates the cache for every protocol in
            // the module, so this branch should not trigger in practice. Mirror the
            // canonical construction (instance + emitted static).
            receiverPropertyNames = new HashSet<string>();
            foreach (var property in proto.Properties)
            {
                if (property.IsStatic)
                {
                    if (_staticAbstractPropertyNames.Contains(property.Name))
                        receiverPropertyNames.Add(NameProvider.GetPropertyName(property));
                }
                else if (!_skippedPropertyNames.Contains(property.Name) || _closureSkippedPropertyNames.Contains(property.Name))
                {
                    receiverPropertyNames.Add(NameProvider.GetPropertyName(property));
                }
            }
        }
        return NameProvider.GetPublicMethodName(ProtocolMethodDisambiguator.EffectiveNameInput(method, proto, _typeDatabase), method.IsAsync, hasReturn,
            propertyNames: receiverPropertyNames,
            isSelfReturning: isSelfReturning,
            parameterCount: method.CSSignature.Skip(1).Count(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !a.SwiftTypeSpec.IsEmptyTuple),
            isMutating: method.IsMutating);
    }

    /// <summary>
    /// Gets a dictionary conversion expression for receiver parameters using projections.
    /// Receivers pass unmarshalled ABI types to the C# interface implementation, which expects
    /// IDictionary&lt;K,V&gt; (parameter form). Projection-based .AsProjected() returns IReadOnlyDictionary,
    /// which doesn't implement IDictionary. This method uses .ToDictionary() for eager materialization
    /// to produce a Dictionary&lt;K,V&gt; that satisfies the IDictionary contract.
    /// Returns null if the type is not a dictionary or doesn't need conversion.
    /// </summary>
    private string? GetReceiverDictionaryConversion(string rawArgName, TypeSpec? typeSpec)
    {
        if (typeSpec == null) return null;

        var projection = ProjectReceiverType(typeSpec, isParameter: false);
        if (projection is not DictionaryProjection dict) return null;

        // Owned (+1) element conversions: materializing this receiver param via .ToDictionary()
        // drives SwiftDictionary's entry enumerator, whose MarshalMovedValueFromSlot MOVES each key
        // and value out of its slot at +1 (the source dict keeps its own independent +1, so adoption
        // never double-frees). An existential leaf must therefore adopt+release that moved-out +1 on
        // Dispose/finalize or it leaks; GetOwnedReturnElementConversion appends `ownsContainer: true`
        // for it and is a no-op (== non-owning form) for every scalar/non-existential leaf. The
        // non-owning GetReturnElementConversion stays reserved for the +0 borrowed SCALAR receiver
        // path (GetReceiverExistentialSetterConversion's standalone arm).
        var keyConv = dict.KeyProjection.GetOwnedReturnElementConversion("kvp.Key");
        var valConv = dict.ValueProjection.GetOwnedReturnElementConversion("kvp.Value");

        // SwiftDictionary<K,V> implements IReadOnlyDictionary, not IDictionary.
        // Receiver params need IDictionary, so always materialize via .ToDictionary().
        var keyExpr = keyConv ?? "kvp.Key";
        var valueExpr = valConv ?? "kvp.Value";

        // Cast values to the public interface type to satisfy invariant Dictionary<K,V>.
        // e.g., Dictionary<string, RowAdapterProxy> doesn't satisfy IDictionary<string, IRowAdapter>
        // even though RowAdapterProxy : IRowAdapter, because Dictionary is invariant.
        var valPubType = dict.ValueProjection.PublicType;
        var keyPubType = dict.KeyProjection.PublicType;
        return DictionaryProjection.Materialize(rawArgName, $"kvp => ({keyPubType}){keyExpr}", $"kvp => ({valPubType}){valueExpr}", dict.KeyProjection);
    }

    /// <summary>
    /// Converts C# idiomatic value to Swift ABI for MarshalToSwiftBuffer in getter receivers.
    /// Dispatches on projection type for whole-value conversion.
    /// Returns null if no conversion needed (passthrough).
    /// </summary>
    /// <summary>
    /// How a receiver declares the local holding its converted return value: <c>using var</c> when the
    /// conversion builds a Swift collection (or the tagged optional of one) that C# owns only until
    /// <c>MarshalToSwiftBuffer</c> copies it into the buffer Swift takes. The copy holds Swift's own
    /// references, so the temporary gives its back as soon as the copy is made, not when the collector
    /// reaches it. Every other conversion either yields a plain value or hands the result over as is.
    /// </summary>
    private string ReceiverResultLocal(TypeSpec? typeSpec)
    {
        if (typeSpec == null)
            return "var";
        var projection = ProjectReceiverType(typeSpec, isParameter: true);
        return projection != null && CollectionElementSelect.BuildsDisposableTemporary(projection) ? "using var" : "var";
    }

    private string? GetReceiverGetterConversion(string varName, TypeSpec? typeSpec)
    {
        if (typeSpec == null) return null;

        // Check existential first — they're more specific
        var existentialConv = GetReceiverExistentialGetterConversion(varName, typeSpec);
        if (existentialConv != null) return existentialConv;

        var projection = ProjectReceiverType(typeSpec, isParameter: true);
        if (projection == null) return null;

        return projection.Accept(new ReceiverGetterConversionVisitor(varName, this));
    }

    private string? GetReceiverSetGetterConversion(SetProjection set, string varName)
    {
        // ObjC-bridgeable element (e.g. Set<URL>): the whole container bridges to an NSSet handed to
        // Swift as a +1-retained NS pointer (the reverse of the forward accessor's NS-bridge), NOT a
        // layout-incompatible SwiftSet<IntPtr>. The Swift thunk balances the retain with takeRetainedValue().
        if (set.UsesObjCContainerBridge)
            return set.GetReverseReceiverObjCBridgeConversion(varName);
        var rawElem = set.ElementProjection.SwiftContainerGenericType;
        var elemConv = set.ElementProjection.GetParameterElementConversion("e");
        // Skip per-element conversion when SwiftContainerGenericType matches the C# public type
        // (e.g. NonFrozenStruct): SwiftSet<TWrapper>.FromEnumerable wants typed wrappers directly so
        // ISwiftObject.MarshalToSwift copies the struct's payload bytes by value into each slot.
        // Mirrors the SetProjection.BuildContainerSetup skip-conversion rule.
        if (elemConv != null && rawElem != set.ElementProjection.PublicType)
            return $"SwiftSet<{rawElem}>.FromEnumerable({CollectionElementSelect.Elements(varName, "e => " + elemConv, set.ElementProjection)})";
        return $"SwiftSet<{rawElem}>.FromEnumerable({varName})";
    }

    private string? GetReceiverArrayGetterConversion(ArrayProjection arr, string varName)
    {
        // ObjC-bridgeable element (e.g. Array<URL>): whole container bridges to a +1-retained NSArray
        // pointer (see GetReceiverSetGetterConversion), not a layout-incompatible SwiftArray<IntPtr>.
        if (arr.UsesObjCContainerBridge)
            return arr.GetReverseReceiverObjCBridgeConversion(varName);
        var rawElem = arr.ElementProjection.SwiftContainerGenericType;
        var elemConv = arr.ElementProjection.GetParameterElementConversion("e");
        // Same skip-conversion rule as ArrayProjection.BuildContainerSetup.
        if (elemConv != null && rawElem != arr.ElementProjection.PublicType)
            return $"SwiftArray<{rawElem}>.FromEnumerable({CollectionElementSelect.Elements(varName, "e => " + elemConv, arr.ElementProjection)})";
        return $"SwiftArray<{rawElem}>.FromEnumerable({varName})";
    }

    private string? GetReceiverDictGetterConversion(DictionaryProjection dict, string varName)
    {
        // ObjC-bridgeable key or value (e.g. Dictionary<String,URL>): whole container bridges to a
        // +1-retained NSDictionary pointer (see GetReceiverSetGetterConversion), not a layout-
        // incompatible SwiftDictionary<IntPtr,IntPtr>.
        if (dict.UsesObjCContainerBridge)
            return dict.GetReverseReceiverObjCBridgeConversion(varName);
        var rawK = dict.KeyProjection.SwiftContainerGenericType;
        var rawV = dict.ValueProjection.SwiftContainerGenericType;
        var keyConv = dict.KeyProjection.GetParameterElementConversion("kvp.Key");
        var valConv = dict.ValueProjection.GetParameterElementConversion("kvp.Value");
        // Same skip-conversion rule as DictionaryProjection.BuildContainerSetup — when
        // SwiftContainerGenericType matches the C# public type for a key or value projection,
        // FromDictionary expects typed wrappers (not IntPtr handles) and ISwiftObject.MarshalToSwift
        // copies struct payload bytes by value via VWT.
        var skipKeyConv = keyConv != null && rawK == dict.KeyProjection.PublicType;
        var skipValConv = valConv != null && rawV == dict.ValueProjection.PublicType;
        var effectiveKeyConv = skipKeyConv ? null : keyConv;
        var effectiveValConv = skipValConv ? null : valConv;
        if (effectiveKeyConv != null || effectiveValConv != null)
        {
            var keyExpr = effectiveKeyConv ?? "kvp.Key";
            var valExpr = effectiveValConv ?? "kvp.Value";
            return $"SwiftDictionary<{rawK}, {rawV}>.FromDictionary({(effectiveValConv != null ? CollectionElementSelect.ConsumedPairs(varName, $"kvp => new KeyValuePair<{rawK}, {rawV}>({keyExpr}, {valExpr})", dict.KeyProjection, dict.ValueProjection) : CollectionElementSelect.Pairs(varName, $"kvp => new KeyValuePair<{rawK}, {rawV}>({keyExpr}, {valExpr})", dict.KeyProjection, dict.ValueProjection))})";
        }
        return $"SwiftDictionary<{rawK}, {rawV}>.FromDictionary({varName})";
    }

    private string? GetReceiverOptionalGetterConversion(OptionalProjection opt, string varName)
    {
        var inner = opt.InnerProjection;
        var optType = inner.SwiftContainerGenericType;
        // Arms that hand the wrapper VALUE straight to NewSome (NonFrozenStruct, blittable/enum,
        // FrozenWithMemory) need the inner's metadata-bearing wrapper type as the generic. The
        // handle-passing arms (Class/KeyPath/ObjC) keep optType, which is the
        // nil-pointer-optimized IntPtr.
        var passthroughOptType = inner.MarshalFromSwiftType;
        return inner switch
        {
            StringProjection => $"({varName} is {{}} {varName}Val ? SwiftOptional<{optType}>.NewSome(new SwiftString({varName}Val)) : SwiftOptional<{optType}>.NewNone())",
            DataProjection => $"({varName} is {{}} {varName}Val ? SwiftOptional<{optType}>.NewSome(Swift.Foundation.Data.FromByteArray({varName}Val)) : SwiftOptional<{optType}>.NewNone())",
            DateProjection => $"({varName} is {{}} {varName}Val ? SwiftOptional<{optType}>.NewSome(({varName}Val - {DateProjection.SwiftEpoch}).TotalSeconds) : SwiftOptional<{optType}>.NewNone())",
            NativeRemappedProjection nrp => $"({varName} is {{}} {varName}Val ? SwiftOptional<{optType}>.NewSome({(nrp.FromFactoryMethod != null ? $"{nrp.SwiftWrapperType}.{nrp.FromFactoryMethod}({varName}Val)" : $"new {nrp.SwiftWrapperType}({varName}Val)")}) : SwiftOptional<{optType}>.NewNone())",
            // Scalar ObjC-CLASS Optional return (NSURLSession & friends): Optional<class-reference> is a
            // nil-pointer-optimized single-word slot, so it coincides with SwiftOptional<IntPtr>'s marshaled
            // layout. The Swift thunk consumes it via the raw-buffer move() arm, which expects a +1-owned
            // slot; NewSome(Handle) alone deposits a borrowed +0 handle, so transfer a +1 ARC retain
            // (Arc.UnknownObjectRetain → the pointer, isa-dispatched swift_unknownObjectRetain) to balance
            // the move — symmetric with the non-optional scalar arm above and the container path.
            ObjCBridgedProjection => $"({varName} is {{}} {varName}Val ? SwiftOptional<{optType}>.NewSome({ObjCContainerBridgeOwner.RetainedObjectHandle($"{varName}Val")}) : SwiftOptional<{optType}>.NewNone())",
            // Scalar ObjC-BRIDGEABLE VALUE Optional return (Foundation.URL, NS_TYPED_ENUM newtypes):
            // Optional<URL> is a MULTI-WORD resilient value type, NOT a nil-pointer-optimized single-word
            // slot. Depositing a SwiftOptional<IntPtr> (one word) and reading it Swift-side as Optional<URL>
            // via move() reads past the buffer and reinterprets unrelated bytes as a URL value → corrupt URL
            // → SIGSEGV when the caller touches it. Instead deposit a bare optional ObjC POINTER: a +1
            // retained handle for .some, IntPtr.Zero for .none. MarshalToSwiftBuffer<IntPtr> writes exactly
            // one raw word and the Swift thunk reads it as an UnsafeRawPointer? (0 = nil), then bridges the
            // live NSURL into a URL at +1 — symmetric with the non-optional bridgeable arm. The paired Swift
            // pointer-optional read is emitted for the same optional-bridgeable-VALUE shape.
            ObjCBridgeableProjection objcVal => $"({varName} is {{}} {varName}Val ? {ObjCContainerBridgeOwner.RetainedObjectHandle(objcVal.BridgeWriteExpression($"{varName}Val"))} : global::System.IntPtr.Zero)",
            ArrayProjection arr => BuildOptionalContainerGetterConversion(arr.UsesObjCContainerBridge, varName, optType,
                GetReceiverArrayGetterConversion(arr, $"{varName}Val")),
            DictionaryProjection dict => BuildOptionalContainerGetterConversion(dict.UsesObjCContainerBridge, varName, optType,
                GetReceiverDictGetterConversion(dict, $"{varName}Val")),
            SetProjection set => BuildOptionalContainerGetterConversion(set.UsesObjCContainerBridge, varName, optType,
                GetReceiverSetGetterConversion(set, $"{varName}Val")),
            // Closures have their own ABI (SwiftClosureData/function pointers) — can't wrap in SwiftOptional.
            // Passthrough; accessor methods handle closure marshalling.
            ClosureProjection => null,
            // ObjC-rooted classes use .Handle (ObjC pointer), not .Payload. Same +1 transfer retain as
            // the ObjCBridged/ObjCBridgeable Optional arms above: the Swift move() arm expects a +1-owned
            // slot, so retain the borrowed handle before depositing it.
            ObjCRootedClassProjection => $"({varName} is {{}} {varName}Val ? SwiftOptional<{optType}>.NewSome({ObjCContainerBridgeOwner.RetainedObjectHandle($"{varName}Val")}) : SwiftOptional<{optType}>.NewNone())",
            // Class: OptionalProjection.SwiftContainerGenericType returns "IntPtr" (nil-pointer-optimized),
            // so optType=IntPtr and we pass a raw IntPtr handle.
            ClassProjection => $"({varName} is {{}} {varName}Val ? SwiftOptional<{optType}>.NewSome({varName}Val.Payload.DangerousGetHandle()) : SwiftOptional<{optType}>.NewNone())",
            // KeyPath: same shape as ClassProjection but the wrapper IS the SafeHandle (no
            // .Payload indirection). OptionalProjection still uses IntPtr as the container
            // generic type because KeyPaths are nil-pointer-optimized reference classes.
            KeyPathProjection => $"({varName} is {{}} {varName}Val ? SwiftOptional<{optType}>.NewSome({varName}Val.DangerousGetHandle()) : SwiftOptional<{optType}>.NewNone())",
            // NonFrozenStruct: optType IS the typed wrapper (NonFrozenStructProjection.SwiftContainerGenericType
            // returns _typeName). SwiftOptional<TWrapper>.NewSome takes the typed wrapper directly so
            // ISwiftObject.MarshalToSwift copies the struct's payload bytes by value via VWT.
            // Lowering the Some-arg to .Payload.DangerousGetHandle() would type-mismatch (passing IntPtr
            // where the typed wrapper is expected) — same ABI-mismatch class as passing raw IntPtr slots
            // for ISwiftObject elements instead of the typed wrapper.
            NonFrozenStructProjection => $"({varName} is {{}} {varName}Val ? SwiftOptional<{passthroughOptType}>.NewSome({varName}Val) : SwiftOptional<{passthroughOptType}>.NewNone())",
            // Blittable, SimpleEnum, etc. — MarshalToSwiftBuffer writes raw bytes via Unsafe.Write<T>,
            // so C# int? (Nullable<int>) is NOT layout-compatible with SwiftOptional<int> (a class).
            // Must explicitly wrap in SwiftOptional<T>.NewSome/NewNone.
            _ => $"({varName} is {{}} {varName}Val ? SwiftOptional<{passthroughOptType}>.NewSome({varName}Val) : SwiftOptional<{passthroughOptType}>.NewNone())"
        };
    }

    private static string? BuildOptionalContainerGetterConversion(bool bridgesToObjC, string varName, string optType, string? innerConv)
    {
        if (innerConv == null) return null;
        // A container that bridges to an Objective-C collection ([URL]?, [K: URL]?, Set<URL>?) is
        // returned as one optional object pointer: the +1 collection, or zero for nil. The Swift thunk
        // reads that word as an UnsafeRawPointer? and takes the collection's retain, as it does for a
        // non-optional bridged container; a SwiftOptional of native storage is not what it reads.
        if (bridgesToObjC)
            return $"({varName} is {{}} {varName}Val ? {innerConv} : global::System.IntPtr.Zero)";
        // The optional stores a copy of the container built here, which is consumed rather than
        // left to its finalizer holding its storage and every element reference in it.
        return $"({varName} is {{}} {varName}Val ? SwiftOptional<{optType}>.NewSomeConsuming({innerConv}) : SwiftOptional<{optType}>.NewNone())";
    }

    /// <summary>
    /// Materialization of a reverse-dispatch receiver parameter/value from its borrowed Swift slot.
    /// <paramref name="slotExpr"/> is the address the Swift thunk passed via <c>&amp;{param}Copy</c>: the
    /// thunk owns that storage and deinitializes it when the receiver returns, so the read must produce
    /// a value the managed side can keep without owning the slot.
    ///
    /// The projection kind picks one of three reads (see <see cref="ReceiverSlotReadKind"/>). The
    /// proxy-local <c>MarshalFromSwift&lt;T&gt;</c> is a bare <c>Unsafe.Read&lt;T&gt;</c>, which is sound
    /// only for blittable carriers: applied to a managed wrapper class it reinterprets Swift's payload
    /// bytes as an object reference (garbage ref → NullReferenceException or
    /// <c>swift_abortRetainOverflow</c> SIGABRT), and applied to a C# enum whose Swift discriminator is
    /// narrower than the C# backing type it also drags in bytes of the neighbouring value. So
    /// reference-backed container wrappers materialize through the runtime object read, managed
    /// wrappers and enums through the runtime borrowed copy-out, and only genuinely blittable carriers
    /// keep the local fast path.
    /// </summary>
    /// <summary>
    /// Reads ONE borrowed incoming receiver slot into an idiomatic managed local — the shared
    /// conversion pipeline every reverse-dispatch INPUT position goes through: a method parameter, a
    /// subscript index, and (via its own call site, which additionally owns the string/closure arms)
    /// a setter value. Emits either one line (<paramref name="varName"/> alone, when the ABI carrier
    /// already IS the idiomatic type) or two (<paramref name="rawVarName"/> holding the ABI carrier,
    /// then <paramref name="varName"/> holding the converted value).
    /// <para>Threading every input through here is what keeps <c>Optional</c> honest. A raw
    /// <c>SwiftOptional&lt;T&gt;</c> handed straight to the managed callee takes that type's
    /// <c>implicit operator T?</c>, which is declared on an unconstrained <c>T</c> and is therefore
    /// just <c>T</c> in IL: for a value-typed inner a <c>.none</c> arrives as <c>default(T)</c> widened
    /// into a <c>Nullable&lt;T&gt;</c> whose <c>HasValue</c> is TRUE, so Swift's <c>nil</c> reaches the
    /// implementation as a present zero. The conversion this pipeline applies branches on the carrier's
    /// own case tag instead (see <see cref="GetReceiverOptionalSetterConversion"/>).</para>
    /// <para>Closure and <c>inout</c> shapes are NOT handled here: they need per-call-site state (a
    /// closure's invoke-thunk entry point, the <c>ref</c> modifier) and stay at the method-parameter
    /// site that owns them.</para>
    /// </summary>
    private void EmitReceiverArgumentRead(CSharpWriter writer, TypeSpec? typeSpec, string slotExpr,
        string rawVarName, string varName)
    {
        var abiTypeName = GetCSharpTypeName(typeSpec, forAbiMarshalling: true);

        // String: the local MarshalFromSwift<T> is a bare Unsafe.Read and can't construct a managed
        // SwiftString out of Swift's 16-byte value — go through the runtime's object read.
        if (typeSpec is not null && IsStringTypeSpec(typeSpec))
        {
            writer.WriteLine($"var {rawVarName} = global::Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwiftObject<Swift.SwiftString>({slotExpr});");
            writer.WriteLine($"var {varName} = {rawVarName}.ToString();");
            return;
        }

        // Issue #40: a Swift-class (or Optional<class>) argument arrives as the address of a borrowed
        // slot holding the heap pointer; copy it out (deref + ObjC-aware retain) instead of
        // Unsafe.Read-ing that pointer as a managed reference.
        if (GetReceiverClassCopyOutExpr(slotExpr, typeSpec) is string classCopyOut)
        {
            writer.WriteLine($"var {varName} = {classCopyOut};");
            return;
        }

        // An Objective-C class only the resolver's ObjC bridging reaches (Foundation's NSObject or
        // NSXPCConnection have no record of their own, so the projection factory returns nothing):
        // its slot holds the object pointer, borrowed; bridge the live object at +0 instead of
        // Unsafe.Read-ing the pointer as a managed reference.
        if (GetResolverOnlyObjCClassType(typeSpec) is string objcClass)
        {
            writer.WriteLine($"var {varName} = {MarshallingHelpers.FormatObjCBridgeCall(objcClass, $"MarshalFromSwift<global::System.IntPtr>({slotExpr})", nonNull: true)};");
            return;
        }

        // One Objective-C pointer word: an optional ObjC-bridgeable VALUE (URL?, NS_TYPED_ENUM
        // newtypes; nil = 0x0, NOT the two-word SwiftOptional<IntPtr> carrier) or a container,
        // optional or not, that crosses as the Objective-C collection it bridges to (ahead of the
        // dictionary arm below, which reads Swift's native storage).
        if (TryGetReceiverObjCPointerRead(typeSpec, slotExpr, rawVarName,
                out var objcOptMarshal, out var objcOptConv))
        {
            writer.WriteLine($"var {rawVarName} = {objcOptMarshal};");
            writer.WriteLine($"var {varName} = {objcOptConv};");
            return;
        }

        // Dictionaries: the interface slot is IDictionary<K,V> (parameter form) while the projection
        // produces IReadOnlyDictionary<K,V>, so materialize eagerly.
        if (GetReceiverDictionaryConversion(rawVarName, typeSpec) is string dictConversion)
        {
            writer.WriteLine($"var {rawVarName} = {GetReceiverRawMaterialization(abiTypeName, slotExpr, typeSpec)};");
            writer.WriteLine($"var {varName} = {dictConversion};");
            return;
        }

        var conversion = GetReceiverSetterConversion(rawVarName, typeSpec);
        if (conversion != null)
        {
            writer.WriteLine($"var {rawVarName} = {GetReceiverRawMaterialization(abiTypeName, slotExpr, typeSpec)};");
            writer.WriteLine($"var {varName} = {conversion};");
            return;
        }

        writer.WriteLine($"var {varName} = {GetReceiverRawMaterialization(abiTypeName, slotExpr, typeSpec)};");
    }

    /// <summary>
    /// Classifies how a reverse-dispatch receiver writes an <c>inout</c> parameter of
    /// <paramref name="typeSpec"/> back to Swift. The Swift conformance consults the same answer and
    /// traps rather than dispatch a requirement whose mutation the receiver could not write back.
    /// </summary>
    internal static ReceiverInOutWriteBackKind ClassifyInOutWriteBack(TypeSpec typeSpec, ITypeDatabase typeDatabase,
        string moduleName, ModuleEmissionContext? emissionContext)
    {
        // A resolver-only ObjC class (see ResolverOnlyObjCClassType) writes back like an ObjC class
        // with a record of its own: the receiver hands the slot the new object's handle.
        var projection = s_projectionFactory.Project(typeSpec,
            new ProjectionContext { TypeDatabase = typeDatabase, IsParameter = true, CurrentModuleName = moduleName, EmissionContext = emissionContext })
            ?? (ResolverOnlyObjCClassType(typeSpec, typeDatabase, moduleName, emissionContext) is string objcClass ? new ObjCBridgedProjection(objcClass) : null);
        return projection?.Accept(new ReceiverInOutWriteBackKindVisitor()) ?? ReceiverInOutWriteBackKind.Unsupported;
    }

    /// <summary>
    /// The statement that assigns the managed <c>inout</c> local <paramref name="varName"/> back into
    /// the initialized Swift slot <paramref name="slotExpr"/> after the implementation returns, or
    /// <c>null</c> when the type has no write-back (the Swift conformance traps before dispatching).
    /// The value is lowered with the conversion a return of the same type uses, so an <c>inout</c>
    /// write-back and a return cannot drift in carrier or ownership.
    /// </summary>
    private string? BuildInOutWriteBack(TypeSpec typeSpec, string slotExpr, string varName)
    {
        const string Marshal = "global::Swift.Runtime.InteropServices.SwiftMarshal";
        switch (ClassifyInOutWriteBack(typeSpec, _typeDatabase, _moduleName, _emissionContext))
        {
            case ReceiverInOutWriteBackKind.Value:
            {
                var abiTypeName = IsStringTypeSpec(typeSpec)
                    ? "Swift.SwiftString"
                    : GetCSharpTypeName(typeSpec, forAbiMarshalling: true);
                var conversion = GetReceiverGetterConversion(varName, typeSpec) ?? varName;
                return $"{Marshal}.ReplaceValueInSlot<{abiTypeName}>({slotExpr}, {conversion});";
            }
            case ReceiverInOutWriteBackKind.ClassReference:
            {
                var projection = ProjectReceiverType(typeSpec, isParameter: true);
                var isOptional = projection is OptionalProjection;
                var classProjection = projection is OptionalProjection opt ? opt.InnerProjection : projection;
                var handleMember = classProjection is ClassProjection ? "Payload.DangerousGetHandle()" : "Handle";
                var handleExpr = isOptional
                    ? $"({varName} is {{}} {varName}Ref ? {varName}Ref.{handleMember} : global::System.IntPtr.Zero)"
                    : $"{varName}.{handleMember}";
                // The slot takes its own retain inside the call; keep the wrapper alive until then.
                return $"{Marshal}.ReplaceClassReferenceInSlot({slotExpr}, {handleExpr}); global::System.GC.KeepAlive({varName});";
            }
            default:
                return null;
        }
    }

    private string GetReceiverRawMaterialization(string abiTypeName, string slotExpr, TypeSpec? typeSpec)
    {
        const string Marshal = "global::Swift.Runtime.InteropServices.SwiftMarshal";
        return GetReceiverSlotReadKind(typeSpec) switch
        {
            ReceiverSlotReadKind.ObjectMarshal => $"{Marshal}.MarshalFromSwiftObject<{abiTypeName}>({slotExpr})",
            ReceiverSlotReadKind.CopiedValue => $"{Marshal}.MarshalCopiedValueFromSlot<{abiTypeName}>({slotExpr})",
            ReceiverSlotReadKind.ObjectReferenceCell => ExistentialHandler.AnyObjectCellRead(slotExpr),
            _ => $"MarshalFromSwift<{abiTypeName}>({slotExpr})",
        };
    }

    /// <summary>
    /// An Optional the Swift thunk hands a reverse-dispatch receiver (a settable property, a subscript
    /// setter or a method parameter) as one optional ObjC pointer word (nil = 0x0): an Optional ObjC
    /// class (<see cref="ObjCBridgedProjection"/>), whose Optional is nil-pointer-optimized to the
    /// class's single word, and an Optional ObjC-bridgeable value (URL?, NS_TYPED_ENUM newtypes), whose
    /// thunk borrows the bridged NSObject and passes its pointer, and an Optional <c>@objc</c> protocol
    /// existential, whose value is the object pointer itself. The receiver reads the borrowed slot
    /// as a bare <c>IntPtr</c> and bridges the live object at +0 (<c>GetNSObject</c> consumes no retain,
    /// matching the borrow). The default Optional carrier, <c>SwiftOptional&lt;IntPtr&gt;</c>, is
    /// <c>Optional&lt;Int&gt;</c>: a word plus a tag byte, so copying it reads past a class slot and
    /// takes the next byte for the case, and reinterprets a bridgeable value's storage outright. The
    /// marshal type and the conversion are returned together so they can never drift. Swift-class and
    /// ObjC-rooted Optionals keep the class copy-out path. A container of Objective-C-bridgeable
    /// elements, optional or not, also arrives as one pointer word, to the collection it bridges to,
    /// borrowed for the call and copied by the read (<see cref="BorrowedObjCContainerRead"/>). Every
    /// other shape returns false.
    /// </summary>
    private bool TryGetReceiverObjCPointerRead(TypeSpec? typeSpec, string slotExpr, string varName, out string marshalExpr, out string convExpr, bool isParameter = true)
    {
        marshalExpr = "";
        convExpr = "";
        if (typeSpec == null)
            return false;
        // A property's or subscript's new value is read as the member's own type (isParameter:
        // false), whose nested collections are the read-only shapes the setter takes.
        var projection = ProjectReceiverType(typeSpec, isParameter);
        if (BorrowedObjCContainerRead(projection, varName) is string container)
        {
            // A container of Objective-C-bridgeable elements: the thunk lends the collection it
            // bridges to for the call (EveryProtocolEmitter.TryBuildObjCPointerInput), which the read copies.
            marshalExpr = $"MarshalFromSwift<IntPtr>({slotExpr})";
            convExpr = container;
            return true;
        }
        if (projection is OptionalProjection { InnerProjection: var inner } && BorrowedObjCContainerRead(inner, varName) is string optionalContainer)
        {
            marshalExpr = $"MarshalFromSwift<IntPtr>({slotExpr})";
            convExpr = $"({varName} == global::System.IntPtr.Zero ? null : {optionalContainer})";
            return true;
        }
        // An optional `@objc` protocol existential (Swift-declared or declared in Objective-C) is one
        // nullable object pointer, borrowed for the call.
        if (projection is OptionalProjection { InnerProjection: ExistentialProjection { IsObjCExistential: true } objcExistential })
        {
            marshalExpr = $"MarshalFromSwift<IntPtr>({slotExpr})";
            convExpr = $"({varName} == global::System.IntPtr.Zero ? null : {objcExistential.GetReturnElementConversion(varName)})";
            return true;
        }
        string? bridge = projection switch
        {
            OptionalProjection { InnerProjection: ObjCBridgeableProjection bridgeable } => bridgeable.BridgeReadExpression(varName, nonNull: true),
            OptionalProjection { InnerProjection: ObjCBridgedProjection objcClass } => MarshallingHelpers.FormatObjCBridgeCall(objcClass.PublicType, varName, nonNull: true),
            _ => null,
        };
        if (bridge is null)
            return false;
        marshalExpr = $"MarshalFromSwift<IntPtr>({slotExpr})";
        convExpr = $"({varName} == global::System.IntPtr.Zero ? null : {bridge})";
        return true;
    }

    /// <summary>
    /// The read of a borrowed Objective-C collection handle <paramref name="varName"/> into the
    /// managed collection <paramref name="projection"/> names, as an element of an enclosing
    /// collection is read; <c>null</c> when the projection is not a container that crosses as an
    /// Objective-C collection. A dictionary reads into its concrete type, which satisfies both the
    /// parameter's <c>IDictionary</c> and a setter's <c>IReadOnlyDictionary</c>.
    /// </summary>
    private static string? BorrowedObjCContainerRead(ITypeProjection? projection, string varName) => projection switch
    {
        ArrayProjection { UsesObjCContainerBridge: true } array => array.GetReturnElementConversion($"ObjCRuntime.Runtime.GetNSObject({varName})!"),
        SetProjection { UsesObjCContainerBridge: true } set => set.GetReturnElementConversion(varName),
        DictionaryProjection { UsesObjCContainerBridge: true } dictionary => dictionary.GetBorrowedObjCBridgeReadExpression(varName),
        _ => null,
    };

    /// <summary>
    /// Classifies how a receiver parameter's borrowed ABI slot must be read, from the top-level
    /// projection kind. An unprojectable Swift collection (<c>Set&lt;Box&lt;String&gt;&gt;</c>, whose bound
    /// generic element has no projection) is still its raw <c>SwiftSet</c>/<c>SwiftArray</c>/
    /// <c>SwiftDictionary</c> wrapper, read like a projected one, and an unprojectable Optional of one
    /// is its raw <c>SwiftOptional</c> wrapper, copied out like a projected Optional; any other
    /// unprojectable type falls back to the local raw read, which is what the receiver emitted before
    /// any classification existed.
    /// </summary>
    private ReceiverSlotReadKind GetReceiverSlotReadKind(TypeSpec? typeSpec)
    {
        if (typeSpec == null) return ReceiverSlotReadKind.RawRead;
        var projection = ProjectReceiverType(typeSpec, isParameter: true);
        if (projection != null)
            return projection.Accept(new ReceiverSlotReadKindVisitor());
        return IsUnprojectedSwiftCollectionCarrier(typeSpec) switch
        {
            true when MarshallingHelpers.IsSwiftOptional(typeSpec) => ReceiverSlotReadKind.CopiedValue,
            true => ReceiverSlotReadKind.ObjectMarshal,
            false => ReceiverSlotReadKind.RawRead,
        };
    }

    /// <summary>
    /// Whether an unprojectable type's raw carrier is a managed Swift collection wrapper, bare or
    /// inside any number of Optionals.
    /// </summary>
    private static bool IsUnprojectedSwiftCollectionCarrier(TypeSpec typeSpec)
    {
        if (MarshallingHelpers.IsSwiftArray(typeSpec) || MarshallingHelpers.IsSwiftSet(typeSpec) || MarshallingHelpers.IsSwiftDictionary(typeSpec))
            return true;
        return MarshallingHelpers.IsSwiftOptional(typeSpec)
            && typeSpec is NamedTypeSpec { GenericParameters: [var wrapped] }
            && IsUnprojectedSwiftCollectionCarrier(wrapped);
    }

    /// <summary>
    /// Routes a Swift-class (or <c>Optional&lt;class&gt;</c>) reverse-callback parameter through the
    /// runtime borrowed-slot copy-out instead of the per-proxy local <c>MarshalFromSwift&lt;T&gt;</c>
    /// (which does <c>Unsafe.Read&lt;T&gt;</c> and reinterprets the Swift heap pointer as a managed
    /// reference → SIGSEGV on first use). <paramref name="slotExpr"/> is the receiver's raw
    /// <c>IntPtr</c> argument — the address of the borrowed slot the Swift thunk passed via
    /// <c>&amp;{param}Copy</c>. Applies to true Swift classes (pure-Swift <see cref="ClassProjection"/>
    /// and <c>@objc:NSObject</c> <see cref="ObjCRootedClassProjection"/>), whose ObjC-vs-native retain
    /// dispatch the runtime helper handles via <c>swift_unknownObjectRetain</c>. ObjC-<i>bridged</i>
    /// value types (<see cref="ObjCBridgedProjection"/>) are NOT Swift heap classes and keep their
    /// existing <c>MarshalFromSwift&lt;IntPtr&gt;</c> + GetNSObject path. Returns the full RHS marshal
    /// expression, or <c>null</c> for any non-class param (caller keeps its own path).
    /// </summary>
    /// <summary>
    /// The projection a Swift callback receiver marshals a slot of <paramref name="typeSpec"/> through:
    /// the factory's, or, for an Objective-C class only the resolver's ObjC bridging reaches (see
    /// <see cref="GetResolverOnlyObjCClassType"/>), the ObjC-bridged projection of its C# type, so
    /// every receiver direction (argument, index, setter value, return, getter result) bridges the
    /// object pointer the way it does for an ObjC class with a record of its own: a borrowed argument
    /// is bridged at +0, a result crosses to Swift with a +1 retain the Swift thunk's <c>move()</c>
    /// takes over.
    /// </summary>
    private ITypeProjection? ProjectReceiverType(TypeSpec? typeSpec, bool isParameter)
    {
        if (typeSpec is null)
            return null;
        return s_projectionFactory.Project(typeSpec,
                new ProjectionContext { TypeDatabase = _typeDatabase, IsParameter = isParameter, CurrentModuleName = _moduleName, EmissionContext = _emissionContext })
            ?? (GetResolverOnlyObjCClassType(typeSpec) is string objcClass ? new ObjCBridgedProjection(objcClass) : null);
    }

    /// <summary>
    /// The C# type of an Objective-C class argument the projection factory cannot project because
    /// the type database holds no record for it, only the resolver's ObjC bridging does (a Foundation
    /// class); null for any other type, including one whose Apple projection is absent.
    /// </summary>
    internal string? GetResolverOnlyObjCClassType(TypeSpec? typeSpec)
        => ResolverOnlyObjCClassType(typeSpec, _typeDatabase, _moduleName, _emissionContext);

    internal static string? ResolverOnlyObjCClassType(TypeSpec? typeSpec, ITypeDatabase typeDatabase,
        string moduleName, ModuleEmissionContext? emissionContext)
    {
        if (typeSpec is not NamedTypeSpec { GenericParameters.Count: 0 } named)
            return null;
        if (s_projectionFactory.Project(typeSpec,
                new ProjectionContext { TypeDatabase = typeDatabase, IsParameter = true, CurrentModuleName = moduleName, EmissionContext = emissionContext }) is not null)
            return null;
        if (!typeDatabase.TryGetTypeRecord(named, out var record)
            || !MarshallingHelpers.IsObjCBridged(record)
            || record.Kind != TypeRecordKind.Class
            || (record.Flags & TypeRecordFlags.AbsentAppleProjection) != 0)
            return null;
        var name = record.CSharpTypeName.FullyQualifiedName;
        return name.StartsWith("global::", StringComparison.Ordinal) ? name : "global::" + name;
    }

    private string? GetReceiverClassCopyOutExpr(string slotExpr, TypeSpec? typeSpec)
    {
        if (typeSpec == null) return null;

        var projection = ProjectReceiverType(typeSpec, isParameter: true);
        if (projection == null) return null;

        return projection.Accept(new ReceiverClassCopyOutVisitor(slotExpr));
    }

    /// <summary>
    /// Converts Swift ABI value to C# idiomatic for interface assignment in setter receivers.
    /// Dispatches on projection type for whole-value conversion.
    /// Returns null if no conversion needed (passthrough).
    /// </summary>
    private string? GetReceiverSetterConversion(string varName, TypeSpec? typeSpec)
    {
        if (typeSpec == null) return null;

        // Check existential first
        var existentialConv = GetReceiverExistentialSetterConversion(varName, typeSpec);
        if (existentialConv != null) return existentialConv;

        var projection = ProjectReceiverType(typeSpec, isParameter: false);
        if (projection == null) return null;

        return projection.Accept(new ReceiverSetterConversionVisitor(varName, this));
    }

    private string? GetReceiverArraySetterConversion(ArrayProjection arr, string varName)
    {
        // Owned (+1): the .AsProjected element read drives SwiftArray's subscript getter, whose
        // InitializeWithCopy moves each element out at +1 — an existential leaf must adopt+release it.
        // GetOwnedReturnElementConversion is a no-op for non-existential leaves.
        var elemConv = arr.ElementProjection.GetOwnedReturnElementConversion("e");
        if (elemConv != null)
            return $"{varName}.AsProjected(e => {elemConv})";
        return null;  // SwiftArray<T> IS IReadOnlyList<T> — no conversion needed
    }

    private string? GetReceiverSetSetterConversion(SetProjection set, string varName)
    {
        // Owned (+1): enumerating the SwiftSet moves each element out at +1; an existential leaf must
        // adopt it. (Set<any P> is ill-formed in Swift, so this is a no-op in practice — GetOwned*
        // falls back to the non-owning form for the Hashable scalar leaves a Set can actually hold.)
        var elemConv = set.ElementProjection.GetOwnedReturnElementConversion("e");
        if (elemConv != null)
            return set.ReadSet(varName, elemConv);
        return null;  // SwiftSet<T> IS IReadOnlySet<T> — no conversion needed
    }

    private string? GetReceiverDictSetterConversion(DictionaryProjection dict, string varName)
    {
        // Owned (+1): the setter materialization moves each key/value out of the SwiftDictionary at +1
        // (entry enumerator / indexer) — a buried existential leaf (e.g. [String: [String: any P]])
        // must adopt+release it. No-op for non-existential leaves; see GetReceiverDictionaryConversion.
        var keyConv = dict.KeyProjection.GetOwnedReturnElementConversion("k");
        var valConv = dict.ValueProjection.GetOwnedReturnElementConversion("v");
        if (keyConv == null && valConv == null) return null;
        // Reuse DictionaryProjection.BuildAsProjected so the invariant value-slot cast (CastValueSelectorBody)
        // is applied identically here: a settable [String: [String: any P]] property feeds the converted
        // value into an IReadOnlyDictionary<…, IReadOnlyDictionary<…>> setter param whose value slot is
        // invariant, so a bare concrete-donor inner selector body would be CS0266 (same hazard the forward
        // return path solved). For non-container values BuildAsProjected emits the exact prior shape unchanged.
        return $"{varName}{dict.BuildAsProjected(keyConv, valConv)}";
    }

    private string? GetReceiverOptionalSetterConversion(OptionalProjection opt, string varName)
    {
        var inner = opt.InnerProjection;
        return inner switch
        {
            // SwiftString is a managed CLASS, so `SwiftOptional<T>`'s `implicit operator T?` yields a
            // genuine null for None and `?.` short-circuits correctly.
            StringProjection => $"((SwiftString?){varName})?.ToString()",
            // The three arms below must NOT use that same `(T?)` collapse. `implicit operator T?` is
            // declared on an UNCONSTRAINED T, so for a VALUE-type inner — Swift.Foundation.Data is a
            // struct, a Swift Date arrives as a double, and a native-remapped wrapper may be either —
            // `T?` is just `T` in IL and a None comes back as `default(T)`, which then widens into a
            // Nullable<T> whose HasValue is TRUE. Swift's `nil` would reach the C# implementation as
            // an empty-but-present value (a zero-length byte[], the Swift epoch, a default wrapper)
            // with no way for the callee to tell it apart from a real one. Branch on the case tag,
            // which is the only thing that actually carries None.
            DataProjection => $"({varName}.Case == Swift.SwiftOptionalCases.None ? (byte[]?)null : (byte[]?){varName}.Some.ToByteArray())",
            DateProjection => $"({varName}.Case == Swift.SwiftOptionalCases.None ? (System.DateTimeOffset?)null : (System.DateTimeOffset?){DateProjection.SwiftEpoch}.AddSeconds({varName}.Some))",
            NativeRemappedProjection nrp => $"({varName}.Case == Swift.SwiftOptionalCases.None ? ({nrp.PublicType}?)null : ({nrp.PublicType}?){varName}.Some.{nrp.ToConversionMethod}())",
            ObjCBridgedProjection objc => $"({varName}.Case == Swift.SwiftOptionalCases.None ? null : {MarshallingHelpers.FormatObjCBridgeCall(objc.PublicType, $"{varName}.Some", nonNull: true)})",
            // Optional ObjC-bridgeable VALUE (URL?, NS_TYPED_ENUM newtypes) is a MULTI-word resilient value,
            // NOT a nil-pointer-optimized one-word slot like the ObjCBridged CLASS arm above. Its
            // reverse-receiver read is owned by the coupled TryGetReceiverObjCPointerRead at
            // the property-setter / method-param emission sites (read one optional ObjC pointer word, +0
            // bridge). Reaching this arm would mean a value-materialization caller skipped that interception
            // and paired a .Case/.Some read with the default two-word SwiftOptional<IntPtr> marshal — the
            // exact layout mismatch the fix removed — so fail closed at generation rather than emit it.
            ObjCBridgeableProjection => throw new InvalidOperationException(
                "Optional<ObjC-bridgeable value> reverse-receiver read must be handled by TryGetReceiverObjCPointerRead (one-word optional ObjC pointer), not GetReceiverOptionalSetterConversion."),
            ArrayProjection arr => GetReceiverOptionalContainerSetterConversion(arr, varName, arr.PublicType),
            DictionaryProjection dict => GetReceiverOptionalContainerSetterConversion(dict, varName, dict.PublicType),
            SetProjection set => GetReceiverOptionalContainerSetterConversion(set, varName, set.PublicType),
            // Closures have their own ABI — passthrough, accessor methods handle marshalling.
            ClosureProjection => null,
            // Everything else (class, non-frozen struct, blittable frozen struct, enum, bool, tuple,
            // KeyPath): the Optional is already deserialized as SwiftOptional<PublicType> via
            // MarshalFromSwift, so .Some is the PublicType, not an IntPtr. This arm branches on the
            // case tag for the same reason the Data/Date/NativeRemapped arms above do, and NOT only
            // for the reference-typed inners: a VALUE-typed inner reaching here (a blittable frozen
            // struct, an enum, a primitive) would take SwiftOptional<T>'s `implicit operator T?`,
            // which — being declared on an unconstrained T — is just T in IL, so a None would arrive
            // as default(T) widened into a Nullable<T> whose HasValue is TRUE and the implementation
            // could not tell Swift's nil from a genuinely zeroed value. Optional<existential> never
            // reaches here: GetReceiverExistentialSetterConversion intercepts it upstream.
            _ => $"({varName}.Case == Swift.SwiftOptionalCases.None ? ({inner.PublicType}?)null : ({inner.PublicType}?){varName}.Some)"
        };
    }

    private string? GetReceiverOptionalContainerSetterConversion(ITypeProjection innerContainer, string varName, string idiomaticType)
    {
        var containerConv = innerContainer.GetReturnContainerConversion($"{varName}.Some");
        var someExpr = containerConv ?? $"{varName}.Some";
        // Cast the some arm to the idiomatic type to avoid ternary covariance issues.
        // e.g., Dictionary<string, TypeProxy> vs IReadOnlyDictionary<string, IType>
        return $"({varName}.Case == Swift.SwiftOptionalCases.None ? ({idiomaticType}?)null : ({idiomaticType}){someExpr})";
    }

    /// <summary>
    /// Gets a conversion expression for existential types in getter returns (C# idiomatic → Swift ABI).
    /// Uses TypeProjectionFactory to project the type, then extracts parameter element conversions
    /// (public → ABI direction) for each existential composition pattern.
    /// Returns null if the type is not an existential or doesn't need conversion.
    /// </summary>
    private string? GetReceiverExistentialGetterConversion(string varName, TypeSpec? typeSpec)
    {
        if (typeSpec == null) return null;

        var projection = ProjectReceiverType(typeSpec, isParameter: true);
        if (projection == null) return null;

        // Standalone existential. This is the getter RETURN direction (C#→Swift, +1 owned), so mint
        // an owned container rather than borrow the proxy's R0 — matching the array/dictionary arms
        // below, which already route through the owned GetArrayElementCarrierConversion. Note this is
        // the owned C#→Swift (Parameter) transform, NOT the owned Swift→C# (Return) adopt used by the
        // collection SETTER arms — see the two methods' docs in ExistentialProjection.
        if (projection is ExistentialProjection existProj)
            return existProj.GetOwnedParameterElementConversion(varName);

        // Optional<existential> — same owned C#→Swift direction; mint the inner +1.
        if (projection is OptionalProjection optProj && optProj.InnerProjection is ExistentialProjection innerExist)
        {
            var containerType = innerExist.PInvokeType;
            var extractExpr = innerExist.GetOwnedParameterElementConversion($"{varName}Val");
            return $"({varName} is {{}} {varName}Val ? SwiftOptional<{containerType}>.NewSome({extractExpr}) : SwiftOptional<{containerType}>.NewNone())";
        }

        // Array<existential>. Carrier + per-element conversion must agree on stride: a class-bound
        // single-protocol element uses the 16-byte ClassExistentialContainer1 (matching the read
        // direction's ArrayElementCarrierType), with the element narrowed from the proxy-produced
        // ExistentialContainer1; opaque/composition elements stay on the 40-byte carrier (no-op).
        if (projection is ArrayProjection arrProj && arrProj.ElementProjection is ExistentialProjection arrExist)
        {
            var containerType = arrExist.ArrayElementCarrierType;
            var elemConv = arrExist.GetArrayElementCarrierConversion("i");
            return $"SwiftArray<{containerType}>.FromEnumerable(global::System.Linq.Enumerable.Select({varName}, i => {elemConv}))";
        }

        // Set<existential>. Same owned-carrier + stride agreement as the array path above. This arm is
        // REQUIRED here (not in the legacy GetReceiverSetGetterConversion switch fall-through, which has
        // no existential awareness): a class-bound single-protocol element uses the 16-byte
        // ClassExistentialContainer1, opaque/composition elements stay on the 40-byte carrier (no-op).
        if (projection is SetProjection setProj && setProj.ElementProjection is ExistentialProjection setExist)
        {
            var containerType = setExist.ArrayElementCarrierType;
            var elemConv = setExist.GetArrayElementCarrierConversion("i");
            return $"SwiftSet<{containerType}>.FromEnumerable(global::System.Linq.Enumerable.Select({varName}, i => {elemConv}))";
        }

        // Dictionary<K, existential>. Carrier + per-value conversion must agree on stride, exactly like
        // the array path above: a class-bound single-protocol VALUE uses the 16-byte
        // ClassExistentialContainer1 (matching DictionaryProjection's carrier), with the value narrowed
        // via the owned CreateOwnedClassCarrier;
        // opaque/composition values stay on the 40-byte carrier (no-op). Keys are never class-bound
        // existentials (`any P` is not Hashable), so only the value carrier changes.
        if (projection is DictionaryProjection dictProj && dictProj.ValueProjection is ExistentialProjection dictExist)
        {
            var containerType = dictExist.ArrayElementCarrierType;
            var keyConv = dictProj.KeyProjection.GetParameterElementConversion("kvp.Key");
            var abiKeyType = dictProj.KeyProjection.SwiftContainerGenericType;
            // Skip per-element key conversion when SwiftContainerGenericType matches the C# public type
            // (e.g. NonFrozenStruct like Swift.AnyHashable): SwiftDictionary<TWrapper, V>.FromDictionary
            // wants typed wrappers directly so ISwiftObject.MarshalToSwift copies the struct's payload
            // bytes by value into each slot. Lowering to .Payload.DangerousGetHandle() would yield
            // Dictionary<nint, V> and fail to convert to IEnumerable<KeyValuePair<TWrapper, V>>.
            // Mirrors the skip-conversion rule in DictionaryProjection.BuildContainerSetup and
            // BuildDictionarySetterReceiverExpression.
            var skipKeyConv = keyConv != null && abiKeyType == dictProj.KeyProjection.PublicType;
            var keyExpr = skipKeyConv ? "kvp.Key" : (keyConv ?? "kvp.Key");
            var valConv = dictExist.GetArrayElementCarrierConversion("kvp.Value");
            // The pairs stream into the Swift dictionary as they are converted: a key that borrows an
            // object's pointer is copied while its object is still reachable, and a pair whose
            // conversion throws leaves the values minted before it with the abandoned dictionary.
            var pairs = CollectionElementSelect.Pairs(
                varName, $"kvp => new KeyValuePair<{abiKeyType}, {containerType}>({keyExpr}, {valConv})", dictProj.KeyProjection);
            return $"SwiftDictionary<{abiKeyType}, {containerType}>.FromDictionary({pairs})";
        }

        return null;
    }

    /// <summary>
    /// Gets a conversion expression for existential types in setter params (Swift ABI → C# idiomatic).
    /// Uses TypeProjectionFactory to project the type, then extracts return element conversions
    /// (ABI → public direction) for each existential composition pattern.
    /// Returns null if the type is not an existential or doesn't need conversion.
    /// </summary>
    private string? GetReceiverExistentialSetterConversion(string varName, TypeSpec? typeSpec)
    {
        if (typeSpec == null) return null;

        var projection = ProjectReceiverType(typeSpec, isParameter: false);
        if (projection == null) return null;

        // Standalone existential
        if (projection is ExistentialProjection existProj)
            return existProj.GetReturnElementConversion(varName);

        // Optional<existential>
        if (projection is OptionalProjection optProj && optProj.InnerProjection is ExistentialProjection innerExist)
        {
            var publicType = innerExist.PublicType;
            var wrapExpr = innerExist.GetReturnElementConversion($"{varName}.Some");
            return $"({varName}.Case == Swift.SwiftOptionalCases.None ? null : ({publicType}?){wrapExpr})";
        }

        // Array<existential> — COLLECTION element, NOT the scalar standalone arm above. The
        // .AsProjected read moves each element out of the SwiftArray at +1 (subscript getter
        // InitializeWithCopy), so the existential leaf must adopt+release it via the owned form;
        // the +0 borrowed standalone/Optional arms above deliberately keep the non-owning form.
        if (projection is ArrayProjection arrProj && arrProj.ElementProjection is ExistentialProjection arrExist)
        {
            var publicType = arrExist.PublicType;
            var elemConv = arrExist.GetOwnedReturnElementConversion("c");
            return $"{varName}.AsProjected<{publicType}>(c => {elemConv})";
        }

        // Dictionary<K, existential> — COLLECTION value, moved out of the SwiftDictionary at +1 by
        // .ToDictionary()'s entry enumerator (MarshalMovedValueFromSlot), so the existential value
        // leaf adopts+releases it via the owned form (no-op for the scalar key leaf).
        if (projection is DictionaryProjection dictProj && dictProj.ValueProjection is ExistentialProjection dictExist)
        {
            var publicType = dictExist.PublicType;
            var valConv = dictExist.GetOwnedReturnElementConversion("kvp.Value");
            var keyConv = dictProj.KeyProjection.GetOwnedReturnElementConversion("kvp.Key");
            var keyExpr = keyConv ?? "kvp.Key";
            return DictionaryProjection.Materialize(varName, $"kvp => {keyExpr}", $"kvp => ({publicType}){valConv}", dictProj.KeyProjection);
        }

        return null;
    }

    /// <summary>
    /// Checks if a TypeSpec represents Swift.String.
    /// String returns from proxy receivers use Utf8Slice encoding instead of MarshalToSwiftBuffer,
    /// because SwiftString contains ARC-managed references that Unsafe.Write can't retain.
    /// </summary>
    private static bool IsStringTypeSpec(TypeSpec typeSpec)
    {
        return typeSpec is NamedTypeSpec nts && nts.Name == "Swift.String";
    }

    /// <summary>
    /// Returns true if the protocol's existential is class-bound (2-word
    /// <c>[classRef][witnessTable]</c> layout). Reads <see cref="TypeRecordFlags.ClassBound"/>
    /// off the protocol's own TypeRecord; ModuleProcessor walks the inheritance chain
    /// when setting the flag so a child protocol inheriting class-boundedness from any
    /// ancestor (issue #40) is correctly classified here without a second walk.
    /// Also used by ProtocolProxyEmitter.SwiftObject.cs for the Swift→C# wrap factory.
    /// </summary>
    private bool IsProtocolClassBound(ProtocolDecl protocolDecl)
    {
        if (protocolDecl.SwiftTypeName != null
            && _typeDatabase.TryGetTypeRecord(protocolDecl.SwiftTypeName, out var record)
            && record.Kind == TypeRecordKind.Protocol)
        {
            return (record.Flags & TypeRecordFlags.ClassBound) != 0;
        }
        // Defensive fallback for emit paths that run before the TypeRecord is
        // registered (direct-emitter test fixtures and external callers). Only
        // the directly-declared bit is available here; transitive class-boundedness
        // requires the parse-time walk's TypeRecord flag.
        return protocolDecl.IsClassBound;
    }

    /// <summary>
    /// Records the class-bound protocol's descriptor symbol + exporting library for
    /// <c>ClassExistentialContainer1</c> metadata registration in the module initializer.
    /// No-op for opaque protocols and when the descriptor symbol or library can't be resolved
    /// (cross-module protocols whose defining module isn't in the database). The carrier metadata
    /// is protocol-agnostic for the arity, so a single successful registration covers every
    /// class-bound existential in the module.
    /// </summary>
    private void RecordClassBoundExistentialMetadata(ProtocolDecl protocolDecl)
    {
        if (_emissionContext.IsImplicitFallback)
            return;
        if (!IsProtocolClassBound(protocolDecl))
            return;
        if (protocolDecl.SwiftTypeName == null
            || !_typeDatabase.TryGetTypeRecord(protocolDecl.SwiftTypeName, out var record)
            || record.Kind != TypeRecordKind.Protocol
            || string.IsNullOrEmpty(record.ProtocolDescriptorSymbol))
            return;

        // @objc protocols export no Swift `…Mp` descriptor and never marshal through the
        // ClassExistentialContainer1 carrier (IsClassBoundArity1Existential returns false for
        // them), so registering its metadata would load a nonexistent symbol and is unused.
        if ((record.Flags & TypeRecordFlags.ObjCProtocol) != 0)
            return;

        var moduleName = protocolDecl.ModuleDecl?.Name ?? protocolDecl.SwiftTypeName.Module;
        if (string.IsNullOrEmpty(moduleName))
            return;

        string libraryName;
        try
        {
            libraryName = _typeDatabase.GetLibraryPath(moduleName);
        }
        catch
        {
            // Defining module not in the database (cross-module protocol vended by a
            // dependency the binding doesn't own a database for) — skip; registration
            // is best-effort and one class-bound protocol's descriptor suffices.
            return;
        }

        _emissionContext.RecordClassBoundExistentialRegistration(libraryName, record.ProtocolDescriptorSymbol!);
    }

    /// <summary>
    /// Records this proxy for <c>Swift.Runtime.SwiftProtocolRegistry</c>: its interface, whether its
    /// existential uses the class-bound layout (the same decision <see cref="EmitConstructors"/>
    /// makes), and the protocol descriptor the runtime looks a conformance up by. The runtime needs
    /// the descriptor of every protocol a refining protocol's proxy can be passed as, so a protocol
    /// whose descriptor or library cannot be resolved is still registered, without one: a value
    /// retargeted to it is then refused before any native call rather than passed with another
    /// protocol's witness table.
    /// </summary>
    private void RecordProtocolProxyRegistration(ProtocolDecl protocolDecl, string interfaceName, string proxyClassName)
    {
        if (_emissionContext.IsImplicitFallback || protocolDecl.AssociatedTypes.Count > 0)
            return;
        var moduleName = protocolDecl.ModuleDecl?.Name ?? protocolDecl.SwiftTypeName?.Module;
        if (string.IsNullOrEmpty(moduleName) || !string.Equals(moduleName, _moduleName, StringComparison.Ordinal))
            return;

        TypeRecord? record = null;
        if (protocolDecl.SwiftTypeName != null
            && _typeDatabase.TryGetTypeRecord(protocolDecl.SwiftTypeName, out var found)
            && found.Kind == TypeRecordKind.Protocol)
            record = found;
        var isObjC = record != null && (record.Flags & TypeRecordFlags.ObjCProtocol) != 0;

        string? libraryName = null;
        string? descriptorSymbol = null;
        if (!isObjC && !string.IsNullOrEmpty(record?.ProtocolDescriptorSymbol))
        {
            try
            {
                libraryName = _typeDatabase.GetLibraryPath(moduleName);
                descriptorSymbol = record!.ProtocolDescriptorSymbol;
            }
            catch
            {
                libraryName = null;
            }
        }

        _emissionContext.RecordProtocolProxyRegistration(new ProtocolProxyRegistration(
            InterfaceName: interfaceName,
            ProxyClassName: proxyClassName,
            IsClassBound: IsProtocolClassBound(protocolDecl) || _useObjCBase,
            IsObjC: isObjC,
            LibraryName: libraryName,
            DescriptorSymbol: libraryName == null ? null : descriptorSymbol));
    }

    private void EmitConstructors(CSharpWriter writer, ProtocolDecl protocolDecl, string interfaceName)
    {
        var proxyClassName = GetProxyClassName(protocolDecl);

        // Class-bound protocols (: AnyObject) use a 2-word existential layout:
        //   [classRef] [witnessTable]
        // Opaque protocols use a 5-word layout:
        //   [payload0] [payload1] [payload2] [metadata] [witnessTable]
        // We always allocate ExistentialContainer1 (5 words) but fill the first N words
        // according to the protocol's existential layout.
        //
        // _useObjCBase protocols (NSObjectProtocol-rooted via EveryObjCProtocol) are
        // class-bound by construction even when protocolDecl.IsClassBound is false
        // (the `IsClassBound` bool on the model only reflects an explicit AnyObject /
        // : class constraint — it does not transitively detect NSObjectProtocol
        // inheritance). Swift loads `any P` for these as a 2-word ObjC protocol
        // existential, so the witness table must land at Payload1, not _witnessTable0.
        //
        // Class-boundedness inherits transitively: `protocol Child: Parent` where Parent
        // is `: AnyObject` makes Child class-bound too. ModuleProcessor walks the chain
        // when setting TypeRecordFlags.ClassBound, so reading the flag here is sufficient.
        // Without the 2-word layout, Swift reads WT from Payload1 (which C# leaves zero)
        // → SIGSEGV on the first witness dispatch (@objc:NSObject reverse-dispatch repro, issue #40).
        var useClassBoundContainerLayout = IsProtocolClassBound(protocolDecl) || _useObjCBase;
        // Opaque (5-word) proxies read their own module's EveryProtocol metadata from the
        // per-proxy static field s_everyProtocolMetadata (Finding 33 — see the field declaration
        // and rationale in ProtocolProxyEmitter.StaticInit.cs). The field initializer fetches the
        // handle from this module's NativeMethods accessor, so there is no process-global
        // first-wins latch and no priming step in the ctor.
        var containerInitLines = useClassBoundContainerLayout
            ? "_swiftContainer.Payload1 = (IntPtr)ProtocolWitnessTableHandle;"
            : "_swiftContainer.ObjectMetadata = s_everyProtocolMetadata;\n                _swiftContainer[0] = ProtocolWitnessTableHandle;";

        // Constructor for C# implementation.
        if (_isReadOnlyProxy)
        {
            // A read-only (Swift-vended-only) proxy has NO reverse EveryProtocol conformance:
            // the @_cdecl Create{...} factory and ProtocolWitnessTableHandle it would need are
            // never emitted, so the C#→Swift synthesis direction is unsupported. Fail fast with
            // a clear NotSupportedException as the FIRST statement, before touching the dangling
            // Create P/Invoke (calling it would surface as an opaque EntryPointNotFoundException).
            // The supported direction is the forward read via the ExistentialContainer1 ctor below.
            writer.WriteLines($$"""
                /// <summary>
                /// Not supported. A C# type cannot conform back to {{interfaceName}}: this proxy is
                /// forward-only (read-only), wrapping Swift-vended <c>any {{interfaceName}}</c> values.
                /// </summary>
                /// <param name="implementation">Unused; this constructor always throws.</param>
                public {{proxyClassName}}({{interfaceName}} implementation)
                {
                    throw new global::System.NotSupportedException(
                        "Cannot create a Swift-backed proxy from a C# implementation of '{{interfaceName}}': "
                        + "this protocol is forward-only (read-only). Swift-vended 'any {{interfaceName}}' values "
                        + "can be read, but a C# type cannot conform back to it.");
                }

                /// <summary>
                /// Not supported, for the same reason as the single-argument overload. Present so
                /// marshalling emitted for a non-retaining Swift sink compiles uniformly.
                /// </summary>
                /// <param name="implementation">Unused; this constructor always throws.</param>
                /// <param name="ownership">Unused; this constructor always throws.</param>
                public {{proxyClassName}}({{interfaceName}} implementation, global::Swift.Runtime.ProxyImplOwnership ownership)
                {
                    throw new global::System.NotSupportedException(
                        "Cannot create a Swift-backed proxy from a C# implementation of '{{interfaceName}}': "
                        + "this protocol is forward-only (read-only). Swift-vended 'any {{interfaceName}}' values "
                        + "can be read, but a C# type cannot conform back to it.");
                }

                """);
        }
        else
        {
        writer.WriteLines($$"""
            /// <summary>
            /// Creates a proxy wrapping a C# implementation of {{interfaceName}}, rooted by Swift
            /// liveness — the shape every retaining Swift sink needs.
            /// </summary>
            /// <param name="implementation">The C# implementation of the protocol.</param>
            public unsafe {{proxyClassName}}({{interfaceName}} implementation)
                : this(implementation, global::Swift.Runtime.ProxyImplOwnership.SwiftRooted)
            {
            }

            /// <summary>
            /// Creates a proxy wrapping a C# implementation of {{interfaceName}} with an explicit
            /// ownership mode.
            /// </summary>
            /// <param name="implementation">The C# implementation of the protocol.</param>
            /// <param name="ownership">
            /// Which side owns this carrier. <c>SwiftRooted</c> (the default construction) roots the
            /// implementation by Swift liveness; <c>ConsumerOwned</c> is emitted for a Swift sink that
            /// does not retain (<c>weak</c>/<c>unowned</c> storage), where the implementation owns the
            /// carrier and the two are collected together once the consumer drops the implementation.
            /// </param>
            public unsafe {{proxyClassName}}({{interfaceName}} implementation, global::Swift.Runtime.ProxyImplOwnership ownership)
            {
                if (implementation == null) throw new ArgumentNullException(nameof(implementation));{{DefaultsRefusalConstructorSuffix()}}
                var __consumerOwned = ownership == global::Swift.Runtime.ProxyImplOwnership.ConsumerOwned;
                // Design B2: for a retaining sink the impl is rooted by Swift-liveness through
                // ProxyLifetimeTracker's strong handle-keyed GCHandle (allocated in Track below),
                // NOT by this proxy. _csharpImplRef stays WEAK and exists only to satisfy the
                // covariant IProtocolProxyImpl<T>.UserImpl cross-module contract — reverse dispatch
                // resolves the impl via ProxyLifetimeTracker.ResolveImpl, never through this field.
                //
                // A consumer-owned carrier inverts that: the tracker's root is a long weak handle,
                // so this proxy holds the impl STRONGLY. That back-edge keeps the impl resolvable
                // for a callback racing this proxy's finalizer, and closes no cycle because the
                // only thing holding this proxy is a memo keyed weakly on that same impl.
                _csharpImplRef = new WeakReference<{{interfaceName}}>(implementation);
                _csharpImplStrong = __consumerOwned ? implementation : null;

                // Create a real Swift {{(_useObjCBase ? "EveryObjCProtocol" : "EveryProtocol")}} instance via @_cdecl factory.
                // The pointer carries a construction +1 (R0) from Unmanaged.passRetained(). We hold
                // it as a plain IntPtr. Under Design B2, R0 is owned by THIS proxy and released on
                // the proxy's finalizer/Dispose via ProxyLifetimeTracker.ReleaseHandle (the
                // finalizer-safe Cdecl trampoline). Releasing R0 drives Swift's last retain to zero,
                // which fires EveryProtocol.deinit -> OnEveryProtocolDeinit, freeing the impl's
                // root (strong on the Swift-rooted lane, the long weak handle on the
                // consumer-owned one) and dropping the (weak) SwiftObjectRegistry entry.
                _everyProtocolHandle = NativeMethods.{{CreateHelperMethodName}}();
                _ownsEveryProtocolR0 = true;

                try
                {
                    // Create existential container manually. Opaque (5-word) layouts store this
                    // module's own EveryProtocol metadata (s_everyProtocolMetadata, Finding 33);
                    // class-bound (NSObjectProtocol-rooted) layouts don't consult ObjectMetadata.
                    _swiftContainer = new ExistentialContainer1();
                    _swiftContainer.Payload0 = _everyProtocolHandle;
                    {{containerInitLines}}

                    // Register this proxy WEAKLY so Swift callbacks can find us while the consumer
                    // holds a reference, but the proxy can still be collected once dropped — its
                    // collection is the signal that releases R0 (see the lifetime analysis in
                    // ProxyLifetimeTracker). The entry is dropped when OnEveryProtocolDeinit fires.
                    SwiftObjectRegistry.Register(_everyProtocolHandle, this);

                    // Wire Swift deinit -> C# callback. The context arg is the handle
                    // itself, so OnEveryProtocolDeinit can locate the registry entry
                    // and tracker bookkeeping for targeted teardown.
                    NativeMethods.{{SetDeinitCallbackMethodName}}(
                        _everyProtocolHandle,
                        &Swift.Runtime.ProxyLifetimeTracker.OnEveryProtocolDeinit,
                        _everyProtocolHandle);

                    // Record the R0 entry and root the impl for reverse dispatch: strongly for a
                    // Swift-rooted carrier, through a long weak handle for a consumer-owned one
                    // (whose strong reference is _csharpImplStrong above). Tracker must be called
                    // AFTER the deinit callback is wired up so that a super-fast Swift release
                    // (e.g., never-stored call) still routes through OnEveryProtocolDeinit before
                    // the finalizer path runs.
                    if (__consumerOwned)
                        Swift.Runtime.ProxyLifetimeTracker.TrackConsumerOwned(implementation, _everyProtocolHandle);
                    else
                        Swift.Runtime.ProxyLifetimeTracker.Track(implementation, _everyProtocolHandle);
                }
                catch
                {
                    // Ctor failed before tracker/registry wiring was complete — release R0
                    // directly to avoid leaking the Swift instance. This runs on a normal thread
                    // (not the finalizer), so the direct CallConvSwift Arc.Release is safe here.
                    SwiftObjectRegistry.Unregister(_everyProtocolHandle);
                    try { global::Swift.Runtime.Arc.Release(_everyProtocolHandle); } catch { /* already deallocating */ }
                    throw;
                }
                // Design B2: do NOT suppress finalization. The finalizer is what releases R0 when
                // the consumer drops the proxy without disposing it.
                Swift.Runtime.SwiftDisposeScope.TryRegister(this);
            }

            """);
        }

        // The container ctor is the forward-read path, emitted for ALL proxies INCLUDING
        // read-only ones: it wraps a Swift-vended `any P` existential and needs no reverse
        // dispatch, so it is the sole supported constructor for a read-only proxy.
        writer.WriteLines($$"""
            /// <summary>
            /// Creates a proxy from an existing Swift existential container.
            /// This constructor is used internally by generated marshalling code.
            /// </summary>
            /// <remarks>
            /// Swift-backed proxies created with this constructor dispatch blittable and String
            /// protocol members through witness table accessors. Non-dispatchable members
            /// (non-blittable non-String types, throwing, async) throw <see cref="global::System.NotSupportedException"/>.
            /// </remarks>
            /// <param name="container">The Swift existential container.</param>
            /// <param name="ownsContainer">
            /// True when this proxy ADOPTS a Swift-returned existential at +1 (set by the
            /// owned-return marshalling paths). The proxy then owns the container's
            /// value-witness retains and releases them on Dispose/finalize. Defaults to
            /// false: borrowed parameter wraps, payload-pointer reads, and externally
            /// constructed/synthetic containers do NOT own a +1 and must not be released.
            /// </param>
            [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
            public {{proxyClassName}}(ExistentialContainer1 container, bool ownsContainer = false)
            {
                _swiftContainer = container;
                _csharpImplRef = null;
                _csharpImplStrong = null;
                _everyProtocolHandle = IntPtr.Zero;
                // Swift-backed proxies do NOT own a construction +1 (R0) — they wrap a container
                // Swift already owns — so the finalizer/Dispose must not call ReleaseHandle.
                _ownsEveryProtocolR0 = false;
                _ownsContainer = ownsContainer;
                // Only an owning proxy has anything to release; suppress the finalizer for
                // borrowed/synthetic containers so they never queue a no-op finalize (and,
                // critically, never run a value-witness Destroy on a container they don't own).
                if (!ownsContainer)
                    GC.SuppressFinalize(this);
                Swift.Runtime.SwiftDisposeScope.TryRegister(this);
            }

            """);
    }

    /// <summary>
    /// Opens a <c>try</c> block guarding the managed body of an <c>[UnmanagedCallersOnly]</c>
    /// receiver. A managed exception that unwinds across the native (Swift) call boundary is
    /// undefined behaviour — the process aborts with a corrupted, undiagnosable stack. Pair
    /// with <see cref="EmitUcoGuardCloseFailFast"/> to convert any such escape into a
    /// controlled <see cref="System.Environment.FailFast(string, System.Exception)"/> that
    /// carries the original exception. Mirrors the closure-callback guard in ClosureEmitter.
    /// </summary>
    private static void EmitUcoGuardOpen(CSharpWriter writer)
    {
        UcoGuardEmitter.EmitOpen(writer);
    }

    /// <summary>
    /// Closes the <c>try</c> opened by <see cref="EmitUcoGuardOpen"/> with a catch that
    /// fail-fasts on any unhandled exception. The trailing <c>throw;</c> matches the proven
    /// non-throwing closure-callback shape and keeps value-returning receivers well-formed.
    /// </summary>
    private static void EmitUcoGuardCloseFailFast(CSharpWriter writer)
    {
        UcoGuardEmitter.EmitClose(writer, UcoGuardEmitter.UcoFaultPolicy.FailFast,
            exceptionVar: "__uco_ex", fullyQualified: true);
    }

    /// <summary>
    /// Closes the <c>try</c> opened by <see cref="EmitUcoGuardOpen"/> for a <b>legacy blocking
    /// async</b> protocol-requirement receiver with a member-named FailFast (Finding 36). This is the
    /// close for the fallback path only — async requirements the real reverse-async witness predicate
    /// rejects (<see cref="EveryProtocolEmitter.EmitsRealAsyncWitness"/>: non-primitive return,
    /// arity &gt; 4, generic/Self). Same fail-closed policy as <see cref="EmitUcoGuardCloseFailFast"/>
    /// — that fallback blocks on the synchronously-blocked reverse-dispatch slot (upstream Issue 1)
    /// and has no Swift error channel, so any escape is process-terminating — but it names
    /// <paramref name="member"/> and splits out <see cref="System.OperationCanceledException"/> so a
    /// cancellation token wired into the conformance produces an attributable diagnostic instead of an
    /// anonymous Swift-library crash. Primitive-shaped async requirements use the real reverse-async
    /// witness instead, which resumes the Swift continuation box with the error rather than FailFasting.
    /// </summary>
    private static void EmitUcoGuardCloseAsyncWitnessFailFast(CSharpWriter writer, string member)
    {
        UcoGuardEmitter.EmitCloseAsyncWitnessFailFast(writer, member,
            exceptionVar: "__uco_ex", fullyQualified: true);
    }

    /// <summary>
    /// The terminal a reverse-dispatch receiver takes when the C# implementation cannot be resolved AND
    /// the carrier is <b>consumer-owned</b> — the implementation was assigned into a non-retaining Swift
    /// slot (<c>weak</c>/<c>unowned</c>), so nothing on the Swift side roots it and a collected
    /// implementation is a legal state an application reaches by dropping its delegate while the Swift
    /// object still holds the conformer through some other reference.
    /// <para><see cref="EmitReturn"/> writes the degraded exit for this receiver's shape — no-op for a
    /// <c>void</c> slot, the return type's identity value for a value slot, a Swift error resume for a
    /// throwing async slot. It is <c>null</c> when the return type has no value the binding can
    /// synthesize on the consumer's behalf, in which case the receiver keeps a hard terminal (with a
    /// message naming this lane and its fix) rather than fabricating bytes Swift would misread.</para>
    /// </summary>
    internal readonly struct ReceiverDegradation
    {
        private ReceiverDegradation(Action? emitReturn, string returnDescription)
        {
            EmitReturn = emitReturn;
            ReturnDescription = returnDescription;
        }

        /// <summary>Writes the degraded exit, or <c>null</c> when none can be synthesized.</summary>
        public Action? EmitReturn { get; }

        /// <summary>Names the unsatisfiable return type for the hard terminal's diagnostic.</summary>
        public string ReturnDescription { get; }

        /// <summary>A receiver that can degrade, writing <paramref name="emitReturn"/> as its exit.</summary>
        public static ReceiverDegradation Degrade(Action emitReturn)
            => new(emitReturn, string.Empty);

        /// <summary>
        /// A receiver whose return type (<paramref name="returnDescription"/>) admits no synthesizable
        /// Swift value, so the consumer-owned lane keeps a hard terminal too.
        /// </summary>
        public static ReceiverDegradation Unsatisfiable(string returnDescription)
            => new(null, returnDescription);
    }

    /// <summary>
    /// Emits the reverse-dispatch preamble for a receiver that has NO sibling fallback: resolve the C#
    /// implementation from the handle-keyed root in <c>ProxyLifetimeTracker</c> and bind it to a non-null
    /// local <c>impl</c> typed as <paramref name="interfaceName"/>. The resolve happens ONCE, at receiver
    /// entry, into a strong local — so a consumer dropping the implementation part-way through a callback
    /// cannot null it mid-body.
    /// <para>What a null resolve means depends on the lane, so the emitted terminal asks
    /// <c>ProxyLifetimeTracker.IsConsumerOwnedCarrier</c> at run time (one receiver serves proxies of both
    /// lanes, so this cannot be decided at emission). Swift-rooted: the root is strong for as long as Swift
    /// holds the proxy, so a null resolve is an invariant violation and trips the loud
    /// <see cref="SwiftClosureMarshaller.FailFastDeadProxyImpl"/> backstop rather than silently fabricating
    /// a return value. Consumer-owned: the root is weak by design and a null resolve is the ordinary
    /// collected-delegate state, so <paramref name="degradation"/>'s exit runs instead and the process
    /// lives.</para>
    /// <para>Both arms of the emitted terminal leave the block — the degraded one by returning (or, on the
    /// real-async slot, by binding a degraded task thunk), the Swift-rooted one by throwing — so <c>impl</c>
    /// is non-null downstream and CS0161 is satisfied on a value-returning receiver.</para>
    /// <paramref name="memberDescription"/> names the protocol member for both diagnostics.
    /// </summary>
    private static void EmitResolveImplOrDegrade(CSharpWriter writer, string interfaceName,
        ProtocolDecl protocolDecl, string memberDescription, ReceiverDegradation degradation)
    {
        writer.WriteLine($"var impl = Swift.Runtime.ProxyLifetimeTracker.ResolveImpl<{interfaceName}>(handle);");
        writer.WriteLine("if (impl is null)");
        writer.WriteLine("{");
        writer.Indent++;
        EmitDeadImplTerminal(writer, protocolDecl, memberDescription, degradation, acrossSiblings: false);
        writer.Indent--;
        writer.WriteLine("}");
    }

    /// <summary>
    /// Emits the all-siblings-missed terminal of a sibling-fan-out receiver: the primary proxy and every
    /// recorded sibling proxy failed to resolve a live C# implementation. Same two-lane split as
    /// <see cref="EmitResolveImplOrDegrade"/> — a consumer-owned carrier degrades through
    /// <paramref name="degradation"/>, a Swift-rooted one trips the loud backstop.
    /// </summary>
    private static void EmitSiblingFanOutTerminal(CSharpWriter writer, ProtocolDecl protocolDecl,
        string memberDescription, ReceiverDegradation degradation)
    {
        EmitDeadImplTerminal(writer, protocolDecl, memberDescription, degradation, acrossSiblings: true);
    }

    /// <summary>
    /// Emits the two-lane dead-impl terminal shared by both entry points, as an <c>if</c>/<c>else</c> so
    /// each lane is a closed branch: the consumer-owned arm reports the degradation once for this carrier
    /// and takes <paramref name="degradation"/>'s exit (or, when the return type admits no synthesizable
    /// value, a hard terminal whose message names THIS lane and the consumer-side fix); the Swift-rooted
    /// arm throws the loud backstop, whose message names ITS own invariant.
    /// <para>The <c>else</c> is what lets a degraded exit be something other than a <c>return</c> — the
    /// real-async slot binds a degraded task thunk and falls through to the shared resume plumbing, and the
    /// unconditional <c>throw</c> that shape would otherwise inherit would make that unreachable. The
    /// <c>throw</c> token in the Swift-rooted arm still supplies a value-returning receiver's terminal
    /// control-flow exit, required because C#'s definite-return analysis (CS0161) is purely syntactic and
    /// does NOT consult <c>[DoesNotReturn]</c>.</para>
    /// </summary>
    private static void EmitDeadImplTerminal(CSharpWriter writer, ProtocolDecl protocolDecl,
        string memberDescription, ReceiverDegradation degradation, bool acrossSiblings)
    {
        var member = EscapeForCSharpStringLiteral($"{protocolDecl.Name}.{memberDescription}");
        writer.WriteLine("if (global::Swift.Runtime.ProxyLifetimeTracker.IsConsumerOwnedCarrier(handle))");
        writer.WriteLine("{");
        writer.Indent++;
        if (degradation.EmitReturn is null)
        {
            writer.WriteLine("throw global::Swift.Runtime.ProxyDegradation.FailFastUnsatisfiableReturn(handle, "
                + $"\"{member}\", \"{EscapeForCSharpStringLiteral(degradation.ReturnDescription)}\");");
        }
        else
        {
            writer.WriteLine($"global::Swift.Runtime.ProxyDegradation.ReportCollectedImpl(handle, \"{member}\");");
            degradation.EmitReturn();
        }
        writer.Indent--;
        writer.WriteLine("}");
        writer.WriteLine("else");
        writer.WriteLine("{");
        writer.Indent++;
        writer.WriteLine($"throw global::Swift.Runtime.SwiftClosureMarshaller.FailFastDeadProxyImpl({BuildDeadImplMessageExpression(protocolDecl, memberDescription, acrossSiblings)});");
        writer.Indent--;
        writer.WriteLine("}");
    }

    /// <summary>A receiver whose slot returns nothing: the degraded call is simply dropped, as Swift drops
    /// a call to a <c>nil</c> weak delegate. Returns rather than falling through — everything after the
    /// terminal dereferences the implementation that is not there.</summary>
    private static ReceiverDegradation VoidDegradation(CSharpWriter writer)
        => ReceiverDegradation.Degrade(() => writer.WriteLine("return;"));

    /// <summary>
    /// A receiver whose slot returns a closure pair, degraded to the identity closure of its own shape.
    /// <para>For an <c>Optional</c> closure slot the zeroed 16-byte <c>buf</c> the live path already
    /// allocated IS the value Swift reads as <c>nil</c>, so the degraded exit hands back the same buffer
    /// the <c>_del is null</c> arm does.</para>
    /// <para>A NON-optional slot has no nil to bind: the Swift side of the getter reads the function-pointer
    /// word and traps when it is null, so returning the zeroed buffer would turn a collected implementation
    /// into a process kill on the lane whose whole point is that it does not kill the process. The dispatchable
    /// closure shape is <c>() -&gt; Void</c>, whose identity value is the closure that does nothing — so the
    /// degraded exit writes the receiver's own thunk into the function-pointer word and leaves the context word
    /// zero. That thunk returns immediately on a zero context, so Swift wraps a well-formed closure of the
    /// requirement's type whose calls are dropped: the closure analogue of the calls Swift drops on a
    /// <c>nil</c> weak delegate.</para>
    /// </summary>
    /// <param name="isOptional">Whether the slot's Swift type is <c>Optional</c> of the closure.</param>
    /// <param name="thunkName">The receiver's own cdecl closure thunk, used as the no-op function pointer.</param>
    private static ReceiverDegradation ClosureBufferDegradation(CSharpWriter writer, bool isOptional, string thunkName)
        => ReceiverDegradation.Degrade(() =>
        {
            if (!isOptional)
                writer.WriteLine($"*(IntPtr*)buf = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, void>)&{thunkName};");
            writer.WriteLine("return buf;");
        });

    /// <summary>
    /// Builds the degraded exit for a receiver that marshals a VALUE back to Swift. Synthesizes the return
    /// type's identity value (see <see cref="TryGetDegradedDefaultExpression"/>) and hands it to the same
    /// marshalling tail the live path uses — <paramref name="buildConversion"/> re-renders the live
    /// conversion against the degraded local, so the two exits can't drift in how they lower the value.
    /// When no valid Swift value can be synthesized the receiver keeps a hard terminal instead.
    /// </summary>
    private ReceiverDegradation BuildValueReturnDegradation(CSharpWriter writer, TypeSpec? returnSpec,
        Func<string, string?> buildConversion, bool isStringReturn)
    {
        if (!TryGetDegradedDefaultExpression(returnSpec, out var defaultExpr))
            return ReceiverDegradation.Unsatisfiable(returnSpec?.ToString() ?? "Swift.Void");

        return ReceiverDegradation.Degrade(() =>
        {
            writer.WriteLine($"var __degraded = {defaultExpr};");
            if (isStringReturn)
            {
                writer.WriteLine("return MarshalStringToUtf8Slice(__degraded);");
                return;
            }
            var conversion = buildConversion("__degraded");
            if (conversion != null)
                writer.WriteLine($"{ReceiverResultLocal(returnSpec)} __degradedSwift = {conversion};");
            writer.WriteLine(conversion != null
                ? "return MarshalToSwiftBuffer(__degradedSwift);"
                : "return MarshalToSwiftBuffer(__degraded);");
        });
    }

    /// <summary>
    /// The C# expression for the value a degraded consumer-owned callback hands back for
    /// <paramref name="returnSpec"/>, or <c>false</c> when the type has none that is certainly a valid
    /// Swift value.
    /// <para>The rule is deliberately narrow: a degraded return must be a value whose meaning is
    /// "nothing here", not merely a well-formed bit pattern. That is the language's own identity set — an
    /// optional's <c>nil</c>, <c>false</c>, a numeric zero, an empty string, an empty collection, and the
    /// zeroed form of a frozen value type (which is what <c>BlittableProjection</c> stands for).</para>
    /// <para>Refused, and why each is genuinely unsatisfiable rather than merely awkward: a non-optional
    /// class or existential has no null to give; an enumeration's zeroed form IS an inhabitant but names a
    /// specific semantic case the consumer never chose, which is worse than saying so out loud; a
    /// resilient/non-frozen aggregate or a tuple has no guarantee its zeroed bytes inhabit the type; an
    /// unconstrained generic parameter has unknown layout.</para>
    /// <para>The element type of a COLLECTION is not part of this question. Swift's empty array, set and
    /// dictionary need no element instance and no element metadata, so an empty
    /// <c>Array&lt;any P&gt;</c> is as synthesizable as an empty <c>Array&lt;Int&gt;</c> even though a bare
    /// <c>any P</c> is not — the element conversion is threaded through a sequence that is never
    /// enumerated.</para>
    /// </summary>
    private bool TryGetDegradedDefaultExpression(TypeSpec? returnSpec, out string expression)
    {
        expression = string.Empty;
        if (returnSpec == null)
            return false;

        // A Swift pointer projects to System.IntPtr, whose `default` is the null address — and a
        // non-optional UnsafePointer/UnsafeMutablePointer/UnsafeRawPointer/OpaquePointer excludes
        // null from its inhabitants, so Swift is entitled to dereference whatever comes back. That
        // makes zero a well-formed bit pattern that is NOT a value of the type: the one blittable
        // carrier whose zeroed form the arms below would wrongly accept. Refused here, before the
        // projection is consulted, because the projection has already erased the pointer-ness.
        // The OPTIONAL pointer is a different type whose nil IS an inhabitant, and it is spelled
        // Optional<...> rather than a pointer name, so it still degrades to nil below.
        if (returnSpec is NamedTypeSpec pointerSpec && AppleFrameworkRegistry.IsPointerType(pointerSpec.Name))
            return false;

        var projection = s_projectionFactory.Project(returnSpec, BuildDegradationProjectionContext());
        switch (projection)
        {
            // A bare existential has no nil form: `any P` is not `Optional<any P>`, so there is no
            // value of the type to hand back. Refused explicitly rather than by falling through, and
            // deliberately NOT by asking whether the type is existential-SHAPED — a collection whose
            // ELEMENT is existential is a different question, answered by the arms below, because an
            // empty collection needs no element at all.
            case ExistentialProjection:
                return false;
            case BoolProjection:
                expression = "false";
                return true;
            case StringProjection:
                expression = "string.Empty";
                return true;
            // Frozen value types and primitives: `default` is the zeroed form, which for these carriers
            // is a value Swift reads as 0 / false / an all-zero frozen struct. A generic parameter is
            // excluded — its layout (and whether zeroed bytes inhabit it) is unknown at emission — and
            // so is any aggregate whose zeroed bytes are not PROVEN to inhabit the type: blittability
            // says how the value crosses the boundary, not that all-zero is a value of it (see
            // <see cref="IsZeroInhabitedValueType"/>).
            case BlittableProjection blittable when !blittable.IsGenericParameter
                    && IsZeroInhabitedValueType(returnSpec):
                expression = $"default({blittable.PublicType})";
                return true;
            case ArrayProjection array:
                expression = $"global::System.Array.Empty<{array.ElementProjection.PublicType}>()";
                return true;
            case SetProjection set:
                expression = $"new global::System.Collections.Generic.HashSet<{set.ElementProjection.PublicType}>()";
                return true;
            case DictionaryProjection dictionary:
                // An optional key type's dictionary is the one that can hold nil (DictionaryProjection.Materialize).
                expression = (dictionary.HasOptionalKey ? "new global::Swift.NilKeyDictionary<" : "new global::System.Collections.Generic.Dictionary<")
                    + $"{dictionary.KeyProjection.PublicType}, {dictionary.ValueProjection.PublicType}>()";
                return true;
            // Optional<T> degrades to nil for every inner shape whose getter conversion has a NewNone arm
            // — which is all of them except a closure, whose ABI is a (fnPtr, ctx) pair the optional
            // container cannot carry (its conversion is a passthrough, so `default` would be marshalled
            // as raw bytes).
            case OptionalProjection optional when optional.InnerProjection is not ClosureProjection:
                expression = $"default({optional.PublicType})";
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Whether the ZEROED form of <paramref name="spec"/> is certainly an inhabitant of the Swift type —
    /// the question <c>BlittableProjection</c> does NOT answer. Blittability establishes that the value
    /// crosses the boundary as raw bytes; it says nothing about whether all-zero bytes are a value the
    /// Swift side may use. A <c>@frozen</c> struct holding a non-optional <c>UnsafeRawPointer</c> is
    /// perfectly blittable and its zeroed form is a null pointer the Swift caller is entitled to
    /// dereference — the aggregate form of the bare-pointer return already refused above.
    /// <para>The field model consulted is the one the generator already keeps for frozen structs:
    /// <see cref="TypeRecord.AbiFieldLayout"/>, the per-stored-field classification (<c>i</c>nteger /
    /// <c>f</c>loat / <c>b</c>ool / <c>p</c>ointer, with byte widths) computed once at parse time from
    /// the struct's stored properties and flattened THROUGH nested frozen structs — so a pointer buried
    /// in a nested aggregate shows up as a <c>p</c> fragment in the outer struct's own string, and one
    /// scan covers the whole recursion. Nothing else in the emitter models a struct's fields (a
    /// <c>TypeRecord</c> carries no property list), so this reuses that model rather than inventing a
    /// second one.</para>
    /// <para>The rule is deliberately fail-closed. Accepted: a numeric primitive scalar (whose zero is
    /// the language's own zero), an empty frozen struct (no field to be wrong about), and a frozen
    /// struct whose every flattened field is numeric or bool. Refused: anything carrying a
    /// <c>p</c> field, and anything whose layout could not be classified at all — including a struct
    /// holding an <c>Optional</c> pointer, whose nil IS an inhabitant but which the field classifier
    /// declines to encode. Refusing there costs a degraded answer the type could have given; accepting
    /// on an unproven layout would hand Swift bytes that are not a value.</para>
    /// </summary>
    private bool IsZeroInhabitedValueType(TypeSpec? spec)
    {
        if (spec is not NamedTypeSpec named)
            return false;

        // Defense in depth: the caller already refuses a bare non-optional pointer return by name, and
        // a pointer can never be reached through the record arms below (it has no TypeRecord).
        if (AppleFrameworkRegistry.IsPointerType(named.Name))
            return false;

        // Numeric primitive scalars — Int/UInt/the fixed widths/Float/Double/CGFloat — plus the
        // Foundation typealiases that project straight onto a C# primitive (TimeInterval → double).
        // Their zero is the language's own zero. Bool never reaches here (BoolProjection).
        if (CdeclParamMapper.IsBlittablePrimitiveSwiftType(named.Name) ||
            MarshallingHelpers.TypeAliasToCSPrimitive.ContainsKey(named.Name))
            return true;

        if (!_typeDatabase.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName(named.Name), out var record) &&
            !_typeDatabase.TryGetTypeRecord(named, out record))
            return false;
        if (record is null || record.Kind != TypeRecordKind.Struct ||
            !record.Flags.HasFlag(TypeRecordFlags.Frozen))
            return false;

        if (string.IsNullOrEmpty(record.AbiFieldLayout))
        {
            // No layout string means either an EMPTY frozen struct (nothing to zero wrongly — the
            // parser emits no fragments for a struct with no stored instance properties) or a struct
            // whose fields could not be classified. Only the measured-empty case is provable.
            return record.InlineSize is 0;
        }

        foreach (var fragment in record.AbiFieldLayout!.Split(','))
        {
            var field = fragment.Trim();
            // 'p' is a pointer or class-reference field — the one class whose zero is not a value.
            // An unrecognised fragment is not proof of anything, so it refuses too.
            if (field.Length == 0 || (field[0] != 'i' && field[0] != 'f' && field[0] != 'b'))
                return false;
        }
        return true;
    }

    private ProjectionContext BuildDegradationProjectionContext()
        => new ProjectionContext
        {
            TypeDatabase = _typeDatabase,
            IsParameter = true,
            CurrentModuleName = _moduleName,
            EmissionContext = _emissionContext
        };

    /// <summary>
    /// Builds the Swift-rooted lane's dead-impl diagnostic expression. Keeps the invariant it names
    /// accurate to THAT lane — the implementation is rooted by Swift liveness there, so its collection
    /// while Swift still holds the proxy really is a violation. (A consumer-owned carrier never reaches
    /// this message; see <see cref="EmitConsumerOwnedDegradeBranch"/>.)
    /// </summary>
    private static string BuildDeadImplMessageExpression(ProtocolDecl protocolDecl, string memberDescription,
        bool acrossSiblings)
    {
        var member = EscapeForCSharpStringLiteral($"{protocolDecl.Name}.{memberDescription}");
        var scope = acrossSiblings ? " across the primary proxy and all sibling proxies" : string.Empty;
        return $"\"Swift reverse-dispatch on {member} resolved no live C# implementation for EveryProtocol handle 0x\" "
            + $"+ handle.ToString(\"X\") + \"{scope}. This carrier is rooted by Swift liveness, so the implementation "
            + "cannot be collected while Swift holds the proxy — a lifetime-invariant violation (see "
            + "ProxyLifetimeTracker).\"";
    }

    /// <summary>
    /// Escapes a member/type description for embedding in an emitted C# string literal. Descriptions carry
    /// Swift type syntax (<c>[String: Any]</c>, <c>(label: Type)</c>) that is literal-safe, but a
    /// backslash or quote would otherwise break the generated file.
    /// </summary>
    private static string EscapeForCSharpStringLiteral(string value)
        => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    /// <summary>
    /// Emits a try-lookup block for one interface in a sibling-property getter receiver.
    /// On lookup hit, materialises the property value, applies any conversion, and returns
    /// via the appropriate marshalling helper. On miss, falls through to the next sibling.
    /// </summary>
    private static void EmitGetterLookupHit(CSharpWriter writer, string interfaceName, string slug,
        string pascalPropertyName, string? getterConversion, string resultLocal, bool isStringReturn)
    {
        var implVar = $"impl_{slug}";
        writer.WriteLine($"if (Swift.Runtime.ProxyLifetimeTracker.ResolveImpl<{interfaceName}>(handle) is {{}} {implVar})");
        writer.WriteLine("{");
        writer.Indent++;
        writer.WriteLine($"var result = {implVar}.{pascalPropertyName};");
        if (isStringReturn)
            writer.WriteLine("return MarshalStringToUtf8Slice(result);");
        else if (getterConversion != null)
        {
            writer.WriteLine($"{resultLocal} swiftResult = {getterConversion};");
            writer.WriteLine("return MarshalToSwiftBuffer(swiftResult);");
        }
        else
        {
            writer.WriteLine("return MarshalToSwiftBuffer(result);");
        }
        writer.Indent--;
        writer.WriteLine("}");
    }

    /// <summary>
    /// Emits a try-lookup block for one interface in a sibling-method receiver. On lookup hit,
    /// invokes the impl method (params threaded in via <paramref name="argsString"/>), then for a
    /// returning method applies any conversion and returns via the appropriate marshalling helper;
    /// for a void method calls and returns. On miss, falls through to the next sibling. Uses bare
    /// <c>result</c>/<c>swiftResult</c> (each block is its own C# scope) so the shared
    /// <paramref name="returnConv"/> expression — which references <c>result</c> — binds correctly.
    /// </summary>
    private static void EmitMethodLookupHit(CSharpWriter writer, string interfaceName, string slug,
        string pascalMethodName, string argsString, bool hasReturn, bool isStringReturn, string? returnConv,
        string resultLocal, IReadOnlyList<string> inOutWriteBacks)
    {
        var implVar = $"impl_{slug}";
        writer.WriteLine($"if (Swift.Runtime.ProxyLifetimeTracker.ResolveImpl<{interfaceName}>(handle) is {{}} {implVar})");
        writer.WriteLine("{");
        writer.Indent++;
        if (hasReturn)
        {
            writer.WriteLine($"var result = {implVar}.{pascalMethodName}({argsString});");
            foreach (var writeBack in inOutWriteBacks) writer.WriteLine(writeBack);
            if (isStringReturn)
            {
                writer.WriteLine("return MarshalStringToUtf8Slice(result);");
            }
            else if (returnConv != null)
            {
                writer.WriteLine($"{resultLocal} swiftResult = {returnConv};");
                writer.WriteLine("return MarshalToSwiftBuffer(swiftResult);");
            }
            else
            {
                writer.WriteLine("return MarshalToSwiftBuffer(result);");
            }
        }
        else
        {
            writer.WriteLine($"{implVar}.{pascalMethodName}({argsString});");
            foreach (var writeBack in inOutWriteBacks) writer.WriteLine(writeBack);
            writer.WriteLine("return;");
        }
        writer.Indent--;
        writer.WriteLine("}");
    }

    /// <summary>
    /// Emits a try-lookup block for one interface in a sibling-property setter receiver.
    /// On lookup hit, assigns the marshalled value and returns. On miss, falls through to
    /// the next sibling. The trailing block implicitly silently drops the write when no
    /// sibling proxy is registered for this handle.
    /// </summary>
    private static void EmitSetterLookupHit(CSharpWriter writer, string interfaceName, string slug,
        string pascalPropertyName, string assignmentExpr)
    {
        var implVar = $"impl_{slug}";
        writer.WriteLine($"if (Swift.Runtime.ProxyLifetimeTracker.ResolveImpl<{interfaceName}>(handle) is {{}} {implVar})");
        writer.WriteLine("{");
        writer.Indent++;
        writer.WriteLine($"{implVar}.{pascalPropertyName} = {assignmentExpr};");
        writer.WriteLine("return;");
        writer.Indent--;
        writer.WriteLine("}");
    }

    /// <summary>
    /// Returns a fully-qualified C# interface name suitable for use in a same-file
    /// <c>SwiftObjectRegistry.TryGetProxy&lt;IProtocolProxyImpl&lt;...&gt;&gt;</c> call.
    /// Cross-module siblings need the <c>global::&lt;ns&gt;.{Interface}</c> prefix because
    /// the proxy class file may not <c>using</c> the sibling's namespace; <c>&lt;ns&gt;</c>
    /// is the GENERATED C# namespace (resolved through <see cref="NamespacePatternResolver"/>),
    /// not the raw Swift module name — under <c>--namespace-pattern</c> they can differ
    /// (e.g. Swift <c>StoreKit</c> → C# <c>StoreKit2</c>).
    /// </summary>
    private string GetQualifiedInterfaceName(ProtocolDecl protocolDecl)
    {
        var moduleName = protocolDecl.ModuleDecl?.Name ?? "";
        var baseName = NameProvider.GetInterfaceName(protocolDecl.Name, moduleName: moduleName);
        if (protocolDecl.ParentDecl is TypeDecl parentType)
        {
            var parentNames = new List<string>();
            BaseDecl? current = parentType;
            while (current is TypeDecl td)
            {
                parentNames.Insert(0, td.Name);
                current = td.ParentDecl;
            }
            baseName = string.Join(".", parentNames) + "." + baseName;
        }
        if (string.IsNullOrEmpty(moduleName))
            return baseName;
        var csNamespace = _emissionContext.NamespaceResolver?.ResolveNamespace(moduleName) ?? moduleName;
        return $"global::{csNamespace}.{baseName}";
    }

    /// <summary>
    /// Closure-property setter body (assignment + wrapper construction), parameterised
    /// over the impl variable so the no-fallback and per-sibling-lookup paths can share
    /// the same body shape.
    /// </summary>
    private static void EmitClosureSetterBody(CSharpWriter writer, bool isOptional, string pascalPropertyName,
        string delegateType, string invokerClassName, string implVar)
    {
        writer.WriteLine("if (rawFn == IntPtr.Zero)");
        writer.WriteLine("{");
        writer.Indent++;
        if (isOptional)
            writer.WriteLine($"{implVar}.{pascalPropertyName} = null;");
        else
            writer.WriteLine("// Non-Optional closure property: nil fnPtr is a contract violation; leave existing impl value unchanged.");
        writer.WriteLine("return;");
        writer.Indent--;
        writer.WriteLine("}");
        writer.WriteLine($"var _wrapper = SwiftEscapingClosure<{delegateType}>.FromSwift(rawFn, rawCtx);");
        writer.WriteLine($"var _inv = new {invokerClassName}((nint)_wrapper.FunctionPointer, (nint)_wrapper.Context, _wrapper);");
        writer.WriteLine($"{implVar}.{pascalPropertyName} = _inv.Invoke;");
        writer.WriteLine("return;");
    }

    /// <summary>
    /// Closure-property setter sibling-lookup branch: tries
    /// <c>IProtocolProxyImpl&lt;sibling&gt;</c>; on hit it executes the same setter
    /// body and returns. On miss it falls through to the next sibling. The trailing
    /// block silently drops the write when no sibling proxy matches the handle.
    /// </summary>
    private void EmitClosureSetterLookupHit(CSharpWriter writer, string interfaceName, string slug,
        bool isOptional, string pascalPropertyName, string delegateType, string invokerClassName)
    {
        var implVar = $"impl_{slug}";
        writer.WriteLine($"if (Swift.Runtime.ProxyLifetimeTracker.ResolveImpl<{interfaceName}>(handle) is {{}} {implVar})");
        writer.WriteLine("{");
        writer.Indent++;
        EmitClosureSetterBody(writer, isOptional, pascalPropertyName, delegateType, invokerClassName, implVar);
        writer.Indent--;
        writer.WriteLine("}");
    }

    /// <summary>
    /// Closure-property getter body (reads delegate from impl, allocates GCHandle, writes
    /// (fnPtr, ctxPtr) into the 16-byte buffer). Caller is responsible for the
    /// surrounding allocation and the final <c>return buf;</c>.
    /// </summary>
    private static void EmitClosureGetterBody(CSharpWriter writer, string pascalPropertyName,
        string nullableDelegateType, string getterThunkName, string implVar)
    {
        writer.WriteLine($"{nullableDelegateType} _del = {implVar}.{pascalPropertyName};");
        writer.WriteLine("if (_del is not null)");
        writer.WriteLine("{");
        writer.Indent++;
        // GCHandle is freed by the Swift-side _SBClosureCtx box's deinit via the
        // SwiftClosureContext destroy trampoline.
        writer.WriteLine("var _gch = global::System.Runtime.InteropServices.GCHandle.Alloc(_del);");
        writer.WriteLine($"*(IntPtr*)buf = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, void>)&{getterThunkName};");
        writer.WriteLine("*(IntPtr*)(buf + IntPtr.Size) = global::System.Runtime.InteropServices.GCHandle.ToIntPtr(_gch);");
        writer.Indent--;
        writer.WriteLine("}");
    }

    /// <summary>
    /// Closure-property getter sibling-lookup branch: tries
    /// <c>IProtocolProxyImpl&lt;sibling&gt;</c>; on hit it executes the getter body
    /// and returns the populated buffer. On miss it falls through to the next sibling
    /// (which keeps the zero-initialised buffer).
    /// </summary>
    private void EmitClosureGetterLookupHit(CSharpWriter writer, string interfaceName, string slug,
        string pascalPropertyName, string nullableDelegateType, string getterThunkName)
    {
        var implVar = $"impl_{slug}";
        writer.WriteLine($"if (Swift.Runtime.ProxyLifetimeTracker.ResolveImpl<{interfaceName}>(handle) is {{}} {implVar})");
        writer.WriteLine("{");
        writer.Indent++;
        EmitClosureGetterBody(writer, pascalPropertyName, nullableDelegateType, getterThunkName, implVar);
        writer.WriteLine("return buf;");
        writer.Indent--;
        writer.WriteLine("}");
    }
}
