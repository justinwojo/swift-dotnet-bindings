// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Builds a SyncMethodPlan from a MethodEnvironment + signatures.
/// Extracts method-level concerns (SwiftSelf, SwiftError, IndirectResult, etc.) into data
/// so WrapperEmitter's Emit* methods become thin plan-reading wrappers.
/// </summary>
internal class MethodMarshalPlanBuilder
{
    private static readonly TypeProjectionFactory s_projectionFactory = new();

    private readonly MethodEnvironment _env;
    private readonly GenericContext _genericContext;
    private readonly Signature _wrapperSignature;
    private readonly Signature _pInvokeSignature;
    private readonly bool _requiresIndirectResult;
    private readonly bool _requiresSwiftSelf;
    private readonly bool _requiresSwiftError;
    private readonly bool _requiresSwiftAsync;
    private readonly bool _requiresFixedBlock;
    private readonly Func<SwiftTypeName, bool> _isProtocolAvailable;

    /// <summary>
    /// Fully-qualified reference to the module's error-registry helper class, or null when a plain
    /// (untyped) <c>throws</c> has nothing to dispatch against and must keep the untyped exception.
    /// </summary>
    private readonly string? _errorRegistryHelperRef;

    internal MethodMarshalPlanBuilder(
        MethodEnvironment env,
        GenericContext genericContext,
        Signature wrapperSignature,
        Signature pInvokeSignature,
        bool requiresIndirectResult,
        bool requiresSwiftSelf,
        bool requiresSwiftError,
        bool requiresSwiftAsync,
        bool requiresFixedBlock,
        Func<SwiftTypeName, bool> isProtocolAvailable,
        string? errorRegistryHelperRef = null)
    {
        _errorRegistryHelperRef = errorRegistryHelperRef;
        _env = env;
        _genericContext = genericContext;
        _wrapperSignature = wrapperSignature;
        _pInvokeSignature = pInvokeSignature;
        _requiresIndirectResult = requiresIndirectResult;
        _requiresSwiftSelf = requiresSwiftSelf;
        _requiresSwiftError = requiresSwiftError;
        _requiresSwiftAsync = requiresSwiftAsync;
        _requiresFixedBlock = requiresFixedBlock;
        _isProtocolAvailable = isProtocolAvailable;
    }

    /// <summary>
    /// The single decision for how a COPY-OUT return carrier's wire buffer is torn down, shared by the
    /// <c>@_cdecl</c> and the direct <c>SwiftIndirectResult</c> paths so the two cannot drift.
    /// </summary>
    /// <remarks>
    /// <para>Copyable carrier: the carrier's <c>NewFromPayload</c> ran a value-witness
    /// <c>InitializeWithCopy</c> and took its own <c>+1</c>, so the wire buffer still owns the retains
    /// Swift wrote into it — value-witness <c>Destroy</c> the buffer, then free the storage.</para>
    /// <para><c>~Copyable</c> carrier: a value-witness copy of a non-copyable value is
    /// <c>__swift_cannot_copy_noncopyable_type</c>, an unconditional trap, so its
    /// <c>NewFromPayload</c> MOVES the value out instead (<c>InitializeWithTake</c>) and declares
    /// <c>PayloadConstructionSemantics.Move</c>. The buffer is then moved-from — it holds no value at
    /// all — and Destroying it would run the value's <c>deinit</c> a second time on memory Swift
    /// already relinquished. Free the storage only.</para>
    /// <para><c>_cdeclResultLive</c> is deliberately NOT tracked on the <c>~Copyable</c> arm, and the
    /// reason is a trade rather than a vacuity. Three exits are possible. The native call throws
    /// before writing: the buffer holds uninitialized bytes and freeing is exactly right. The call
    /// succeeds and the carrier's <c>NewFromPayload</c> moves the value out: the buffer is moved-from
    /// and freeing is again exactly right. The call succeeds but something between the return and the
    /// move throws (a metadata resolution, an allocation): the buffer still holds a live <c>+1</c>
    /// value whose <c>deinit</c> then never runs — a LEAK of that value's resources, on top of the
    /// storage we do free. A liveness flag could not close that window, because the flag records
    /// whether Swift WROTE the result, not whether the managed side already TOOK it, and the two are
    /// indistinguishable to the cleanup once the take has begun. Destroying on a set flag would turn
    /// the common successful path into a second <c>deinit</c> on moved-from memory. The arm therefore
    /// accepts the narrow leak in exchange for never double-destroying — the same trade the consuming
    /// marshal helper's <c>Move</c> guard makes on the sibling arm — because a leak is recoverable
    /// where a second <c>deinit</c> is memory corruption.</para>
    /// </remarks>
    private string BuildCopyOutWireCleanup(TypeSpec returnTypeSpec, string wireType, out bool tracksResultLive)
    {
        if (WrapperValidation.IsNonCopyableType(returnTypeSpec, _env.TypeDatabase, _env.MethodDecl.ModuleDecl))
        {
            tracksResultLive = false;
            return "NativeMemory.Free(_cdeclBuf);";
        }

        tracksResultLive = true;
        return $"if (_cdeclResultLive && TypeMetadata.TryGetTypeMetadata<{wireType}>(out var _wireCarrierMeta)) {{ global::Swift.Runtime.InteropServices.SwiftMarshal.DestroyWireBufferRetains((IntPtr)_cdeclBuf, _wireCarrierMeta.Value); }} NativeMemory.Free(_cdeclBuf);";
    }

    /// <summary>
    /// The <c>@_cdecl</c> result cleanup for a value of the C# generic parameter
    /// <paramref name="csGenericParamName"/> read from the start of <c>_cdeclBuf</c>. The concrete
    /// type is known only at run time, so the declared-semantics seam decides per carrier: an
    /// adopting carrier keeps the buffer, a copying one leaves its <c>+1</c> to destroy, and an
    /// inline read leaves only storage to free. Requires the result-live flag.
    /// </summary>
    private static string BuildGenericResultReleaseCleanup(string csGenericParamName) =>
        $"if (!_cdeclResultLive) {{ NativeMemory.Free(_cdeclBuf); }} " +
        $"else {{ TypeMetadata.TryGetTypeMetadata<{csGenericParamName}>(out var _ownedResultMeta); " +
        $"if (global::Swift.Runtime.InteropServices.SwiftMarshal.ReleaseIndirectResultValue((IntPtr)_cdeclBuf, typeof({csGenericParamName}), _ownedResultMeta, valueEscapesSeam: true)) {{ NativeMemory.Free(_cdeclBuf); }} }}";

    /// <summary>
    /// Whether the Optional <paramref name="optionalSpec"/> wraps a bare generic parameter, and if so
    /// its C# name. Uses the same projection test as the return emitter's generic-parameter arm, so
    /// the cleanup and the read always agree on the shape.
    /// </summary>
    private bool TryGetDecomposedGenericInner(TypeSpec optionalSpec, out string csGenericParamName)
    {
        csGenericParamName = "";
        if (OptionalMarshalClassifier.GetInnerSpec(optionalSpec) is not { } innerSpec)
            return false;
        var innerProjection = s_projectionFactory.Project(innerSpec,
            _env.NewProjectionContext(isParameter: false, genericContext: _genericContext,
                parentTypeDecl: _env.ParentDecl as TypeDecl));
        if (innerProjection is not BlittableProjection { IsGenericParameter: true })
            return false;
        csGenericParamName = innerProjection.MarshalFromSwiftType;
        return true;
    }

    /// <summary>
    /// Whether the managed read of an Optional existential return adopts the payload's +1, which
    /// decides whether the indirect-result buffer may simply be freed or still owes a value-witness
    /// destroy. Answers false for anything that is not an existential inner projection, so an
    /// unrecognised shape keeps the destroy rather than silently dropping a retain.
    /// </summary>
    private static bool OwnedExistentialReadAdopts(OptionalProjection optionalProjection) =>
        optionalProjection.InnerProjection is ExistentialProjection existential && existential.AdoptsOwnedReturn;

    /// <summary>
    /// Projects a return argument in this member's own generic/parent context.
    /// </summary>
    private ITypeProjection? ProjectReturn(ArgumentDecl returnArg) =>
        returnArg.SwiftTypeSpec is NamedTypeSpec returnNamed
            ? s_projectionFactory.Project(returnNamed,
                _env.NewProjectionContext(isParameter: false, genericContext: _genericContext,
                    parentTypeDecl: _env.ParentDecl as TypeDecl))
            : null;

    /// <summary>
    /// The single predicate for "does the emitted return apply its type projection?" — i.e. does the
    /// method body CONSUME the wire value into a managed representation (<c>…ToByteArray()</c>,
    /// <c>…ToArray()</c>, …) before the finally runs, or does it hand the raw carrier back to a caller
    /// that reads it afterwards?
    ///
    /// That distinction is what decides whether the indirect-result cleanup may release the value in
    /// the buffer: an accessor emits a private seam returning the raw carrier and its public property
    /// applies the projection OUTSIDE this method, so releasing there would be a use-after-free, while
    /// a projected return leaves nothing aliasing the buffer.
    ///
    /// <see cref="WrapperEmitter"/>'s return emission and the buffer-cleanup decision below must agree
    /// on this, so they read it from here rather than each re-deriving the gate. The projection-resolves
    /// check is NOT part of it: each caller already has the projection in hand at its own call site.
    /// </summary>
    internal static bool ReturnAppliesProjection(MethodEnvironment env, ArgumentDecl returnArg, bool requiresSwiftAsync)
    {
        if (returnArg.SwiftTypeSpec.IsEmptyTuple) return false;
        if (requiresSwiftAsync) return false;
        // A subscript accessor returning an Optional existential is the one accessor seam that
        // is itself the projection site: the emitted indexer getter forwards this method's value
        // straight to its caller and applies nothing of its own, so nothing aliases the wire
        // buffer after the finally. Consuming it here yields the same read the non-accessor sret
        // path already uses for Optional<any P> (a metadata-pointer null check plus an adopting
        // proxy), which is what the projected `IFoo?` return type on the seam requires. Handing
        // the raw SwiftOptional<ExistentialContainerN> carrier back instead does not even compile.
        if (env.MethodDecl.IsAccessor &&
            !(env.MethodDecl.IsSubscriptAccessor &&
              env.ExistentialHandler.IsOptionalExistential(returnArg.SwiftTypeSpec)))
            return false;
        if (env.ClosureHandler.IsClosure(returnArg)) return false;
        if (env.TupleHandler.IsTuple(returnArg)) return false;
        if (returnArg.IsGeneric) return false;
        return true;
    }

    /// <summary>
    /// Builds the complete SyncMethodPlan.
    /// </summary>
    internal SyncMethodPlan BuildSyncPlan()
    {
        var returnLocalName = ResolveReturnLocalName();
        return new SyncMethodPlan
        {
            SwiftSelf = BuildSwiftSelfSetup(),
            SwiftError = BuildSwiftErrorSetup(),
            IndirectResultConstructor = BuildIndirectResultSetup(isConstructor: true),
            IndirectResultMethod = BuildIndirectResultSetup(isConstructor: false),
            OptionalReturnBuffer = BuildOptionalReturnBufferSetup(),
            ClassRequirementLines = BuildClassRequirementLines(),
            DeclarationLines = BuildDeclarationLines(),
            ClosureHandleDeclarationLines = BuildClosureHandleDeclarationLines(),
            GenericArgumentMarshallingLines = BuildGenericArgumentMarshallingLines(),
            GenericInoutWritebackLines = BuildGenericInoutWritebackLines(),
            UnreadDirectResultReleaseCode = BuildUnreadDirectResultReleaseCode(returnLocalName),
            WitnessTableStatements = BuildWitnessTableStatements(),
            PInvokeCallStatement = BuildPInvokeCallStatement(returnLocalName),
            ReturnLocalName = returnLocalName,
            FixedBlockHeader = BuildFixedBlockHeader(),
            RequiresUnsafe = ComputeRequiresUnsafe(),
        };
    }

    /// <summary>
    /// Returns the local variable name for the P/Invoke return value.
    /// Defaults to "result" but falls back to "__result", "__result1", "__result2", …
    /// when a method parameter shares the chosen name, avoiding CS0841/CS0136 shadowing
    /// on the self-referential RHS.
    /// </summary>
    private string ResolveReturnLocalName()
    {
        // Both spellings are live in the wrapper body: the public parameter and — when a sibling
        // parameter shadows one of its derived locals — the aliased marshalling base. Declared
        // parameters the signature builders drop occupy neither identifier, so a name only such a
        // parameter holds must not move this local.
        var paramNames = new HashSet<string>(NameProvider.GetEmittedParameterNames(_env.MethodDecl));

        // A failable CLASS init routed through a @_cdecl wrapper is emitted as a static
        // `TryCreate(..., out T result)` factory whose P/Invoke returns the instance pointer
        // directly into THIS local. The factory reserves "result" for its out parameter, so
        // the P/Invoke return local must avoid it — otherwise the IntPtr local shadows the out
        // param (CS0136) and the real out param is never assigned (CS0177). The struct/indirect
        // failable paths write into a result buffer instead, so this local is unused there.
        if (_env.MethodDecl.IsConstructor &&
            _env.MethodDecl.IsFailable &&
            _env.MethodDecl.UsesCdeclConstructorWrapper &&
            _env.ParentDecl is ClassDecl)
        {
            paramNames.Add("result");
        }

        if (!paramNames.Contains("result")) return "result";
        if (!paramNames.Contains("__result")) return "__result";
        for (var i = 1; ; i++)
        {
            var candidate = $"__result{i}";
            if (!paramNames.Contains(candidate)) return candidate;
        }
    }

    /// <summary>
    /// Builds generic argument marshalling lines (stackalloc + MarshalToSwift per argument).
    /// Emitted inside the try block.
    /// </summary>
    private IReadOnlyList<string> BuildGenericArgumentMarshallingLines()
    {
        var lines = new List<string>();
        foreach (var argument in _env.MethodDecl.CSSignature.Skip(1).Where(a => a.IsGeneric))
        {
            var csName = NameProvider.GetMarshallingBaseName(argument);
            var csTypeParamName = _env.GenericTypeMapping[argument.SwiftTypeSpec.ToString()].TypeParameter;
            var metadataName = NameProvider.GetMetadataName(csTypeParamName);
            var payloadName = NameProvider.GetPayloadName(csName);

            // Marshal BEFORE publishing the pointer. The pre-try IntPtr.Zero and this ordering are
            // the buffer's live state: a non-null pointer means the span holds an initialized Swift
            // value that someone still has to destroy. Publishing first makes an uninitialized
            // stack span indistinguishable from a live one, so a MarshalToSwift that throws — a
            // ~Copyable value used a second time raises ObjectDisposedException from its own
            // consumed-state guard before writing anything — unwinds into a value-witness Destroy
            // over undefined stack bytes.
            lines.Add($"Span<byte> {payloadName}Span = stackalloc byte[(int){metadataName}.Size];");
            lines.Add($"SwiftMarshal.MarshalToSwift({csName}, ref {payloadName}Span);");
            lines.Add($"{payloadName} = (IntPtr)Unsafe.AsPointer(ref MemoryMarshal.GetReference({payloadName}Span));");
            // A Swift-convention callee reads a class-bound generic argument as the reference
            // itself, not the address of a buffer holding it. The buffer still owns the value: a
            // consumed argument hands its +1 to the callee, a borrowed one is destroyed afterwards.
            if (MarshallingHelpers.PassesGenericAsSwiftReference(_env, argument))
                lines.Add($"IntPtr {NameProvider.GetGenericReferenceName(payloadName)} = *(IntPtr*){payloadName};");
        }
        return lines;
    }

    /// <summary>
    /// Builds generic inout writeback lines emitted after the P/Invoke call.
    /// <para>
    /// The stack slot Swift wrote the mutated value into stays owned by the emitted <c>finally</c>,
    /// which value-witness-<c>Destroy</c>s it, so the write-back takes a <b>borrowed</b> copy: an
    /// independent reference for a class, an independent buffer for a reference-backed wrapper.
    /// Constructing straight from the slot would let an Adopt wrapper (a non-frozen struct) take the
    /// stack buffer as its own storage and a class wrapper wrap the slot address as an instance, both
    /// destroyed under the wrapper once the <c>finally</c> runs.
    /// </para>
    /// </summary>
    private IReadOnlyList<string> BuildGenericInoutWritebackLines()
    {
        var lines = new List<string>();
        foreach (var argument in _env.MethodDecl.CSSignature.Skip(1).Where(a => a.IsGeneric && a.IsInOut))
        {
            var csName = NameProvider.GetMarshallingBaseName(argument);
            var csTypeParamName = _env.GenericTypeMapping[argument.SwiftTypeSpec.ToString()].TypeParameter;
            var metadataName = NameProvider.GetMetadataName(csTypeParamName);
            var payloadName = NameProvider.GetPayloadName(csName);

            lines.Add($"// Write back modified inout generic parameter: copy out of the slot the finally destroys");
            lines.Add($"{csName} = SwiftMarshal.MarshalBorrowedValueFromSlot<{csTypeParamName}>((void*){payloadName}, {metadataName});");
        }
        return lines;
    }

    /// <summary>
    /// Whether the body writes generic <c>inout</c> arguments back after the call. That writeback
    /// materializes each argument through its carrier, which can throw, and it runs between the call
    /// and the return read — so a result the call produced can be abandoned unread. Same predicate as
    /// <see cref="BuildGenericInoutWritebackLines"/>.
    /// </summary>
    private bool HasGenericInoutWriteback =>
        _env.MethodDecl.CSSignature.Skip(1).Any(a => a.IsGeneric && a.IsInOut);

    /// <summary>
    /// The release for an indirect result buffer the body abandons unread (see
    /// <see cref="IndirectResultSetup.UnreadResultReleaseCode"/>): a value-witness destroy through
    /// <paramref name="metadataExpr"/>, the metadata the buffer was sized from. Null when the member
    /// has no throwing writeback, or when the buffer's layout is not the one that metadata describes:
    /// a class-bound, <c>AnyObject</c>, <c>@objc</c> or boxed-error existential crosses in a compact
    /// layout of its own, and destroying it as an opaque container would read past the cell.
    /// </summary>
    private string? BuildUnreadIndirectResultRelease(TypeSpec returnSpec, string bufferExpr, string metadataExpr)
    {
        if (!HasGenericInoutWriteback)
            return null;
        var protocolList = _env.ExistentialHandler.IsOptionalExistential(returnSpec)
            ? _env.ExistentialHandler.UnwrapOptionalExistential(returnSpec)
            : _env.ExistentialHandler.IsExistential(returnSpec)
                ? _env.ExistentialHandler.ToProtocolListTypeSpec(returnSpec)
                : null;
        if ((_env.ExistentialHandler.IsOptionalExistential(returnSpec) || _env.ExistentialHandler.IsExistential(returnSpec))
            && (protocolList == null
                || ExistentialHandler.IsBoxedErrorExistential(protocolList)
                || !(ExistentialHandler.IsZeroWitnessExistential(protocolList, _env.TypeDatabase)
                     || _env.ExistentialHandler.HasOpaqueContainerLayout(protocolList))))
            return null;
        return $"global::Swift.Runtime.InteropServices.SwiftMarshal.DestroyWireBufferRetains((IntPtr){bufferExpr}, {metadataExpr});";
    }

    /// <summary>
    /// The release for a directly returned result the body abandons unread (see
    /// <see cref="SyncMethodPlan.UnreadDirectResultReleaseCode"/>). Two shapes are handled: a retained
    /// object pointer (a Swift class or an Objective-C object, both returned at <c>+1</c> and released
    /// through the unknown-object entry point that serves either), and a frozen struct with reference
    /// fields returned in registers, whose lowered buffer is the Swift value itself and is destroyed
    /// through its metadata. A class's initializer (Swift or ObjC-rooted) and an Optional of a Swift class return the
    /// same retained pointer, nil as null. A String or collection returned in registers is not
    /// released here.
    /// </summary>
    private string? BuildUnreadDirectResultReleaseCode(string returnLocalName)
    {
        if (!HasGenericInoutWriteback || _requiresIndirectResult || _requiresSwiftAsync)
            return null;
        var releaseObject = $"if ({returnLocalName} != IntPtr.Zero) global::Swift.Runtime.Arc.UnknownObjectRelease({returnLocalName});";
        // A class initializer's instance comes back at +1 in the return register; the ObjC-rooted
        // helper hands it to the base constructor only after the write-back, like the Swift class body.
        if (_env.MethodDecl.IsConstructor)
            return _env.MethodDecl.ParentDecl is ClassDecl ? releaseObject : null;
        var returnArg = _env.MethodDecl.CSSignature.First();
        if (!_env.MethodDecl.UsesCdeclWrapper
            && MarshallingHelpers.IsOptionalSwiftClassReference(returnArg.SwiftTypeSpec, _env.MethodDecl.ParentDecl, _env.TypeDatabase))
            return releaseObject;
        if (returnArg.SwiftTypeSpec is not NamedTypeSpec returnNts || !returnNts.HasModule()
            || !_env.TypeDatabase.TryGetTypeRecord(SwiftTypeName.FromTypeSpec(returnNts), out var returnRecord))
            return null;
        if (!_env.MethodDecl.UsesCdeclWrapper && ProjectReturn(returnArg) is FrozenWithMemoryProjection frozenReturn)
            return $"global::Swift.Runtime.InteropServices.SwiftMarshal.DestroyWireBufferRetains((IntPtr)(&{returnLocalName}), "
                + $"global::Swift.Runtime.TypeMetadata.GetTypeMetadataOrThrow<{frozenReturn.PublicType}>());";
        if (returnRecord.Kind != TypeRecordKind.Class
            && !MarshallingHelpers.IsObjCBridged(returnRecord)
            && !MarshallingHelpers.IsObjCBridgeable(returnRecord))
            return null;
        return releaseObject;
    }

    /// <summary>
    /// Builds protocol witness table extraction statements.
    /// </summary>
    private IReadOnlyList<string> BuildWitnessTableStatements()
    {
        // Both constructor and method @_cdecl wrappers need PWT for constrained generic types —
        // the metadata accessor requires PWT to instantiate the specialized metatype.
        var lines = new List<string>();

        // Closed static factory accessors don't thread the parent's T or any PWTs
        // across the @_cdecl boundary, so the C# side has nothing to bind a PWT to.
        // Emitting GetOrThrow<T, …> here would also throw at runtime when the parent
        // is instantiated over a T that doesn't carry a registered conformance.
        if (IsClosedStaticFactoryAccessorCall())
            return lines;

        // Method-level-generic opening route: the wrapper's existential cast is the conformance
        // check and it runs before the payload is dereferenced, so no witness table crosses the
        // seam. Must stay in lockstep with PInvokeSignatureBuilder.HandleProtocolConformance —
        // declaring a PWT here that the signature does not take is a compile error, and taking one
        // the wrapper does not declare shifts every later argument by a register.
        if (MethodLevelGenericOpening.AppliesTo(_env))
            return lines;

        // Constructors on generic parents and static-dispatch generic-struct properties also materialize PAT /
        // Self-requirement conformances with captured descriptor symbols via the
        // dynamic-PWT helper on the parent's PInvokeHelperContext. The match must stay
        // in sync with the PInvokeSignatureBuilder.HandleProtocolConformance gate so the
        // P/Invoke parameter list and the variable declarations agree on slot count.
        bool admitDynamicPwt =
            GenericDispatchEmitter.ThreadsDescriptorBackedParentPwt(_env) &&
            _env.PInvokeHelperContext is not null;

        foreach (var genericParameter in _env.MethodDecl.GenericParameters)
        {
            var csTypeParamName = _env.GenericTypeMapping[genericParameter.TypeName].TypeParameter;
            // Ordinal so the marshal-plan PWT argument order matches the PInvoke signature
            // (PInvokeEmitter) and witness-table accessor (PInvokeHelperEmitter), all of which
            // sort the same conformances with StringComparer.Ordinal. A culture-sensitive sort
            // here would pass PWT arguments in a slot order the callee does not expect.
            var conformances = genericParameter.GenericConformances.OrderBy(c => c.ConformanceTarget.ModuleQualifiedName, StringComparer.Ordinal);
            foreach (var conformance in conformances)
            {
                // Lockstep with PInvokeSignatureBuilder.HandleProtocolConformance: a witness table
                // self or the parent metadata argument already carries is not an argument, so no
                // local for it.
                if (MarshallingHelpers.IsConformanceFulfilledBySelf(_env, genericParameter.TypeName, conformance.ConformanceTarget))
                    continue;

                bool resolvable = _isProtocolAvailable(conformance.ConformanceTarget);
                if (resolvable)
                {
                    var pwtName = NameProvider.GetProtocolWitnessTableName(csTypeParamName, conformance.ConformanceTarget.Name);
                    // Use the resolved emission namespace (umbrella fallback) so the PWT
                    // generic argument matches the actual emitted interface namespace.
                    var emissionModule = ProtocolConformanceHelper.ResolveProtocolEmissionModule(
                        conformance.ConformanceTarget, _env.TypeDatabase);
                    var protocolName = NameProvider.GetInterfaceName(
                        conformance.ConformanceTarget.Name,
                        moduleName: emissionModule,
                        currentModuleName: _env.MethodDecl.ModuleDecl?.Name ?? "");
                    lines.Add($"var {pwtName} = ProtocolWitnessTable.GetOrThrow<{csTypeParamName}, {protocolName}>();");
                    continue;
                }

                if (!admitDynamicPwt)
                    continue;

                // Dynamic PWT path: PAT / Self-requirement protocol with descriptor symbol.
                // Look up the matching HelperPwtEntry on the parent's PInvokeHelperContext
                // to obtain the disambiguated helper-method name (which already accounts
                // for same-simple-name collisions) and to trigger the lazy emission of the
                // descriptor + cache + helper-method block via GetTypeMetadataAccessorArgumentList.
                var helperContext = _env.PInvokeHelperContext!;
                if (!TryGetDynamicPwtCallExpression(
                        helperContext, csTypeParamName, conformance.ConformanceTarget,
                        out var pwtExpression))
                {
                    continue;
                }

                var pwtNameDyn = NameProvider.GetProtocolWitnessTableName(csTypeParamName, conformance.ConformanceTarget.Name);
                lines.Add($"var {pwtNameDyn} = {pwtExpression};");
            }
        }
        return lines;
    }

    /// <summary>
    /// Constructs the dynamic-PWT call expression for a PAT/Self-requirement conformance
    /// on a parent-generic param. Returns false when the conformance is not present in
    /// the helper context's pre-flattened <see cref="PInvokeHelperContext.PwtEntries"/>
    /// — that indicates the parent's helper context already routed the conformance to
    /// <see cref="PInvokeHelperContext.UnresolvedPwtConstraints"/> and the type itself
    /// is skip-gated, so emitting a PWT extraction here would be unreachable code.
    /// Triggers <c>EmitDynamicPwtHelperIfNeeded</c> via
    /// <see cref="PInvokeHelperContext.GetTypeMetadataAccessorArgumentList"/> so the
    /// descriptor field, witness-table cache, and helper method are emitted into the
    /// helper P/Invoke class.
    /// </summary>
    private static bool TryGetDynamicPwtCallExpression(
        PInvokeHelperContext helperContext,
        string csTypeParamName,
        SwiftTypeName protocolTarget,
        out string pwtExpression)
    {
        pwtExpression = string.Empty;

        HelperPwtEntry? matching = null;
        foreach (var entry in helperContext.PwtEntries)
        {
            if (entry.IsResolvable)
                continue;
            if (entry.GenericParamCsName != csTypeParamName)
                continue;
            if (entry.ProtocolModuleQualifiedName != protocolTarget.ModuleQualifiedName)
                continue;
            matching = entry;
            break;
        }

        if (matching is null)
            return false;

        // Walk GetTypeMetadataAccessorArgumentList to trigger EmitDynamicPwtHelperIfNeeded
        // as a side effect (it's the only public surface that drives helper-method
        // emission, and the list is built lazily on call).
        _ = helperContext.GetTypeMetadataAccessorArgumentList();

        var camelProtocol = char.ToLowerInvariant(matching.ProtocolName[0]) + matching.ProtocolName.Substring(1);
        // Replicate PInvokeHelperContext.GetProtocolNameDiscriminator: empty unless
        // multiple entries share the simple name.
        int sameNameCount = 0;
        foreach (var other in helperContext.PwtEntries)
        {
            if (other.ProtocolName == matching.ProtocolName)
                sameNameCount++;
            if (sameNameCount > 1) break;
        }
        var discriminator = sameNameCount > 1
            ? "_" + EmitterUtility.DeterministicHash8(matching.ProtocolModuleQualifiedName)
            : string.Empty;
        var helperMethodName = $"Get{matching.ProtocolName}{discriminator}PWT";

        pwtExpression =
            $"{helperContext.HelperClassName}.{helperMethodName}(TypeMetadata.GetTypeMetadataOrThrow<{csTypeParamName}>())";
        return true;
    }

    /// <summary>
    /// Whether the member requires its generic parameter <paramref name="rawName"/> to be a class
    /// (<c>T: AnyObject</c>), whether the member or its enclosing type declares it. C# carries no
    /// such constraint, so the member accepts every type argument, while Swift reads the argument
    /// as an object reference, or reaches the member through a conformance only a class has and
    /// casts to it unconditionally.
    /// </summary>
    internal static bool MemberRequiresClass(MethodDecl method, string rawName)
    {
        if (method.GenericParameters.FirstOrDefault(p => p.TypeName == rawName) is { } parameter
            && MarshallingHelpers.SignatureRequiresClass(method.ParsedGenericSignature, parameter))
            return true;
        return method.ParentDecl is TypeDecl parent
            && parent.GenericParameters.FirstOrDefault(p => p.TypeName == rawName) is { } parentParameter
            && MarshallingHelpers.SignatureRequiresClass(parent.ParsedTypeGenericSignature, parentParameter);
    }

    /// <summary>
    /// One check per generic parameter the member requires to be a class, refusing a C# type
    /// argument Swift would not accept before anything is acquired or sent to Swift.
    /// </summary>
    private IReadOnlyList<string> BuildClassRequirementLines()
    {
        if (IsClosedStaticFactoryAccessorCall())
            return Array.Empty<string>();
        var lines = new List<string>();
        foreach (var genericParameter in _env.MethodDecl.GenericParameters)
        {
            if (!MemberRequiresClass(_env.MethodDecl, genericParameter.TypeName))
                continue;
            var csTypeParamName = _env.GenericTypeMapping[genericParameter.TypeName].TypeParameter;
            lines.Add($"TypeMetadata.ThrowIfNotClassConstrained(TypeMetadata.GetTypeMetadataOrThrow<{csTypeParamName}>(), typeof({csTypeParamName}), \"{csTypeParamName}\");");
        }
        return lines;
    }

    /// <summary>
    /// Builds the declaration lines emitted before the try block:
    /// TypeMetadata, IntPtr payload, and GCHandle variables.
    /// </summary>
    private IReadOnlyList<string> BuildDeclarationLines()
    {
        var lines = new List<string>();

        // Closed static factory accessors take no metadata locals — the @_cdecl wrapper
        // takes only resultPtr. See ClosedStaticFactoryGate.
        bool skipMetadataLocals = IsClosedStaticFactoryAccessorCall();
        if (!skipMetadataLocals)
        {
            foreach (var genericParameter in _env.MethodDecl.GenericParameters)
            {
                var csTypeParamName = _env.GenericTypeMapping[genericParameter.TypeName].TypeParameter;
                var metadataName = NameProvider.GetMetadataName(csTypeParamName);
                lines.Add($"TypeMetadata {metadataName} = TypeMetadata.GetTypeMetadataOrThrow<{csTypeParamName}>();");
            }
        }

        // Swift's calling convention for non-constructor methods on a generic struct expects
        // the PARENT type's metadata in the first metadata slot — NOT individual generic
        // param metadata. Compute it here so the call site can pass parentMetatype.Handle
        // in place of the first parent generic param's metadata.
        if (RequiresParentMetadataInjection())
        {
            var perParamMetadata = string.Join(", ", _env.PInvokeHelperContext!.GetTypeMetadataAccessorArgumentList());
            lines.Add($"var _parentMetatype = {_env.PInvokeHelperContext.HelperClassName}.PInvoke_getMetadata(TypeMetadataRequest.Complete, {perParamMetadata});");
        }

        foreach (var argument in _env.MethodDecl.CSSignature.Skip(1).Where(a => a.IsGeneric))
        {
            var csName = NameProvider.GetMarshallingBaseName(argument);
            var payloadName = NameProvider.GetPayloadName(csName);
            lines.Add($"IntPtr {payloadName} = IntPtr.Zero;");
        }

        var swiftErrorCarrier = BuildSwiftErrorCarrierDeclaration();
        if (swiftErrorCarrier != null)
            lines.Add(swiftErrorCarrier);

        // Multi-element generic tuple non-cdecl returns split each element into its own @out
        // buffer. The first buffer reuses _cdeclBuf (declared by EmitCdeclPayloadDeclaration);
        // the rest need their own pre-try declarations so the finally block can free them.
        if (MarshallingHelpers.IsMultiElementGenericTupleIndirectReturn(_env))
        {
            var tupleSpec = (TupleTypeSpec)_env.MethodDecl.CSSignature.First().SwiftTypeSpec;
            for (int i = 1; i < tupleSpec.Elements.Count; i++)
            {
                lines.Add($"void* _tupleResult{i}Buf = null;");
            }
        }

        return lines;
    }

    /// <summary>
    /// Builds the closure GCHandle / ownership-transfer declarations. Split out of
    /// <see cref="BuildDeclarationLines"/> because the async wrapper has to place these at a wider
    /// scope than the rest — see <see cref="MethodMarshalPlan.ClosureHandleDeclarationLines"/>.
    /// </summary>
    private IReadOnlyList<string> BuildClosureHandleDeclarationLines()
    {
        var lines = new List<string>();

        // Declare GCHandle variables for escaping closures. The gate mirrors the
        // assignment site in WrapperEmitter.Marshalling.EmitClosureMarshalling:
        // baseline async closures (throwing or non-throwing) take a state-based
        // bridge in EmitAsyncThrowingClosureMarshallingSetup which declares its
        // own `var {csName}Handle = GCHandle.Alloc(...)`. A non-baseline async
        // closure is not a supported closure at all (IsSupportedClosure rejects it
        // — see below), so it is excluded here and the enclosing member is
        // tombstoned rather than marshalled. Every other thunked, SUPPORTED closure
        // — the legacy-GCHandle synchronous path — needs the pre-declaration so the
        // finally-block free can reference it.
        var closureParamCount = _env.MethodDecl.CSSignature.Skip(1).Count(_env.ClosureHandler.IsClosure);
        foreach (var argument in _env.MethodDecl.CSSignature.Skip(1).Where(_env.ClosureHandler.IsClosure))
        {
            var closureTypeSpec = _env.ClosureHandler.GetClosureTypeSpec(argument)!;
            if (_env.ClosureHandler.IsSupportedClosure(closureTypeSpec) &&
                _env.ClosureHandler.RequiresThunk(closureTypeSpec, _env.EmissionSymbol, closureParamCount) &&
                !(_env.ClosureHandler.IsAsyncClosure(closureTypeSpec) &&
                  _env.ClosureHandler.IsBaselineAsyncClosure(closureTypeSpec)))
            {
                var csName = NameProvider.GetMarshallingBaseName(argument);
                lines.Add($"GCHandle {csName}Handle = default;");

                // Track ownership transfer for escaping closures (cdecl and legacy
                // SwiftClosureData paths alike). The wrapper constructs an
                // `_SBClosureCtx` ARC box that owns the GCHandle for the duration of
                // Swift's reference; once the P/Invoke returns, Swift's ARC takes
                // over. The flag is set to true right after the call so the finally
                // block can distinguish "ownership crossed into Swift" (skip free —
                // Swift will release via deinit) from "alloc happened but call never
                // reached the wrapper body" (free here — closes the leak window when
                // C# marshalling throws between Alloc and the P/Invoke, or when the
                // entry point cannot be resolved).
                //
                // Legacy SwiftClosureData path additionally needs a Box field: we
                // construct the `_SBClosureCtx` from C# (via the runtime helper)
                // because there is no Swift-side wrapper to do it for us.
                if (!_env.ClosureHandler.IsAsyncClosure(closureTypeSpec) &&
                    WrapperValidation.IsEffectivelyEscaping(
                        closureTypeSpec, argument.SwiftTypeSpec, _env.ClosureHandler, _env.MethodDecl))
                {
                    lines.Add($"bool {csName}Transferred = false;");
                    if (!_env.MethodDecl.HasCdeclClosureMarshalling)
                    {
                        lines.Add($"IntPtr {csName}Box = IntPtr.Zero;");
                    }
                }
            }
        }

        return lines;
    }

    /// <summary>
    /// Builds the optional return buffer setup for large Optional return values.
    /// Returns null when not needed.
    /// </summary>
    private OptionalPointerWrapperSetup? BuildOptionalReturnBufferSetup()
    {
        if (!_env.BoundGenericsHandler.IsLargeOptionalReturn(_env.MethodDecl) ||
            (!_env.MethodDecl.HasOptionalPointerWrapper && !_env.MethodDecl.UsesWrapperLibrary))
            return null;

        // @_cdecl IndirectResult handles the allocation via resultPtr — no separate _optRetPtr needed.
        if (_requiresIndirectResult)
            return null;

        var returnArg = _env.MethodDecl.CSSignature.First();
        var projection = s_projectionFactory.Project(returnArg.SwiftTypeSpec,
            _env.NewProjectionContext(isParameter: false, genericContext: _genericContext,
                parentTypeDecl: _env.ParentDecl as TypeDecl));
        var swiftType = projection?.ContainerTypeName ?? _wrapperSignature.ReturnType;

        return new OptionalPointerWrapperSetup
        {
            OptionalTypeName = swiftType,
            AllocationCode = $$"""
                var _optRetSize = (int)TypeMetadata.GetTypeMetadataOrThrow<{{swiftType}}>().Size;
                byte* _optRetBuf = stackalloc byte[_optRetSize];
                IntPtr _optRetPtr = (IntPtr)_optRetBuf;
                """
        };
    }

    /// <summary>
    /// Builds the SwiftSelf creation code for instance methods.
    /// Returns null for static methods, async methods, or free function wrappers.
    /// </summary>
    private SwiftSelfSetup? BuildSwiftSelfSetup()
    {
        if (!_requiresSwiftSelf)
            return null;

        // Async methods, standalone closure Cdecl wrappers, @_cdecl method wrappers, and native thunks
        // pass self as explicit IntPtr parameter — no SwiftSelf needed.
        if (_requiresSwiftAsync || _env.MethodDecl.UsesFreeFunctionWrapper || _env.MethodDecl.UsesCdeclMethodWrapper || _env.MethodDecl.UsesNativeThunk)
            return null;

        // Frozen struct setters use a fixed block to get a pointer to 'this'
        if (_requiresFixedBlock)
        {
            return new SwiftSelfSetup
            {
                Kind = SwiftSelfKind.FixedBlock,
                CreationCode = "var self = new SwiftSelf(__self);"
            };
        }

        if (_env.ParentDecl is StructDecl structDecl && structDecl.IsFrozen)
        {
            var typeRecord = _env.TypeDatabase.GetTypeRecordOrThrow(structDecl.SwiftTypeName);
            if (MarshallingHelpers.RequiresMemoryManagement(typeRecord))
            {
                if (MarshallingHelpers.MethodIsSetter(_env.MethodDecl))
                {
                    return new SwiftSelfSetup
                    {
                        Kind = SwiftSelfKind.FrozenStructSetter,
                        CreationCode = $"var self = new SwiftSelf((void*)_payload.DangerousGetHandle());"
                    };
                }
                else
                {
                    var resolvedName = GetResolvedTypeName();
                    return new SwiftSelfSetup
                    {
                        Kind = SwiftSelfKind.FrozenStructBuffer,
                        CreationCode = $"var self = new SwiftSelf<{resolvedName}.Buffer>(*({resolvedName}.Buffer*)_payload.DangerousGetHandle());",
                        ResolvedTypeName = resolvedName
                    };
                }
            }
            else
            {
                var resolvedName = GetResolvedTypeName();
                return new SwiftSelfSetup
                {
                    Kind = SwiftSelfKind.FrozenStructValue,
                    CreationCode = $"var self = new SwiftSelf<{resolvedName}>(this);",
                    ResolvedTypeName = resolvedName
                };
            }
        }

        if (_env.ParentDecl is ClassDecl classDecl)
        {
            if (classDecl.IsObjCRooted)
            {
                // ObjC-rooted: Handle IS the object pointer (no buffer indirection).
                return new SwiftSelfSetup
                {
                    Kind = SwiftSelfKind.ObjCRootedClass,
                    CreationCode = $"var self = new SwiftSelf((void*){LiveHandleExpressions.ObjCSelf()});"
                };
            }
            return new SwiftSelfSetup
            {
                Kind = SwiftSelfKind.Class,
                CreationCode = "var self = new SwiftSelf((void*)_handle.DangerousGetHandle());"
            };
        }

        // Non-frozen struct: buffer IS the struct data
        return new SwiftSelfSetup
        {
            Kind = SwiftSelfKind.NonFrozenStruct,
            CreationCode = "var self = new SwiftSelf((void*)_payload.DangerousGetHandle());"
        };
    }

    /// <summary>
    /// Builds the IndirectResult setup for constructor or method context.
    /// Returns null when the method doesn't require indirect result.
    /// </summary>
    private IndirectResultSetup? BuildIndirectResultSetup(bool isConstructor)
    {
        if (!_requiresIndirectResult)
            return null;

        if (isConstructor)
        {
            // Include generic type parameters in SwiftSafeHandle<> for generic types.
            // Nested-on-generic-outer types drop the redundant outer generics (Option A parity
            // with GenericTypeEmitter.GetTypeDeclOwnGenericParams).
            var typeName = GetResolvedTypeName();
            if (_env.ParentDecl is TypeDecl typeDecl && typeDecl.IsGeneric)
            {
                var ownParams = GenericTypeEmitter.GetTypeDeclOwnGenericParams(typeDecl);
                if (ownParams.Count > 0)
                {
                    var genericParams = string.Join(", ", ownParams.Select(p =>
                        _env.GenericTypeMapping.TryGetValue(p.TypeName, out var mapped) ? mapped.TypeParameter : p.TypeName));
                    typeName = $"{typeName}<{genericParams}>";
                }
            }

            // For derived classes, SwiftSafeHandle<T> must use the root base type
            // because _payload is declared as SwiftSafeHandle<RootBase> on the base class.
            // Cross-module Swift parents (Bug #14) participate in the same rule: the inherited
            // _handle field was declared in the parent assembly with the cross-module root's
            // type parameter, so derived constructors must allocate against that same root.
            var safeHandleTypeName = typeName;
            if (_env.ParentDecl is ClassDecl cd && cd.HasResolvedSuperclass)
            {
                var root = cd;
                while (root.HasResolvedSuperclass)
                    root = root.ResolvedSuperclass!;
                safeHandleTypeName = GenericTypeEmitter.GetTypeNameWithGenerics(root);
            }
            else if (_env.ParentDecl is ClassDecl crossCd && crossCd.HasCrossModuleSwiftSuperclass)
            {
                safeHandleTypeName = ClassISwiftObjectMethodWriter.GetRootBaseTypeNameWithGenerics(crossCd, _env.TypeDatabase);
            }

            if (_env.MethodDecl.UsesCdeclConstructorWrapper)
            {
                // Frozen struct @_cdecl constructors: the Swift wrapper writes to resultPtr
                // but the struct is projected as a C# value type (no _payload/_payloadSize).
                // Allocate a stack buffer and read the result back after the P/Invoke call.
                if (_env.ParentDecl is StructDecl frozenStructDecl && frozenStructDecl.IsFrozen)
                {
                    var typeRecord = _env.TypeDatabase.GetTypeRecordOrThrow(frozenStructDecl.SwiftTypeName);
                    if (MarshallingHelpers.IsFrozenStructProjectedAsClass(typeRecord))
                    {
                        // Frozen struct with ref fields (projected as class with Buffer):
                        // allocate heap buffer and assign to _payload after the call.
                        return new IndirectResultSetup
                        {
                            IsConstructor = true,
                            ReturnTypeName = typeName,
                            AllocationCode = $$"""
                                IntPtr {{_env.SyntheticLocals.BufferPtr}} = (IntPtr)NativeMemory.Alloc((nuint)sizeof({{typeName}}.Buffer));
                                var {{_env.SyntheticLocals.ResultPtr}} = {{_env.SyntheticLocals.BufferPtr}};
                                """
                        };
                    }
                    else
                    {
                        // Frozen blittable struct (projected as C# struct):
                        // allocate stack buffer and assign to 'this' after the call.
                        return new IndirectResultSetup
                        {
                            IsConstructor = true,
                            ReturnTypeName = typeName,
                            AllocationCode = $$"""
                                {{typeName}} _cdeclResult;
                                var {{_env.SyntheticLocals.ResultPtr}} = (IntPtr)(&_cdeclResult);
                                """
                        };
                    }
                }

                return new IndirectResultSetup
                {
                    IsConstructor = true,
                    ReturnTypeName = typeName,
                    AllocationCode = $$"""
                        _payload = new SwiftSafeHandle<{{safeHandleTypeName}}>((IntPtr)NativeMemory.Alloc(_payloadSize));
                        var {{_env.SyntheticLocals.ResultPtr}} = _payload.DangerousGetHandle();
                        """,
                    AllocatesOwningPayload = true,
                };
            }

            return new IndirectResultSetup
            {
                IsConstructor = true,
                ReturnTypeName = typeName,
                AllocationCode = $$"""
                    _payload = new SwiftSafeHandle<{{safeHandleTypeName}}>((IntPtr)NativeMemory.Alloc(_payloadSize));
                    var {{_env.SyntheticLocals.SwiftIndirectResult}} = new SwiftIndirectResult((void*)_payload.DangerousGetHandle());
                    """,
                AllocatesOwningPayload = true,
            };
        }
        else
        {
            if (_env.MethodDecl.UsesCdeclWrapper)
            {
                // @_cdecl wrapper: plain IntPtr result buffer, not SwiftIndirectResult register.
                // _cdeclBuf is declared before try block (EmitCdeclPayloadDeclaration)
                // so it's accessible in finally for NativeMemory.Free cleanup.
                // NOTE: Native thunks are NOT included here. Thunks rely on AAPCS64's hidden x8
                // register for struct return buffers — SwiftIndirectResult is correct for thunks.
                var returnArg = _env.MethodDecl.CSSignature.First();
                var allocTypeName = _wrapperSignature.ReturnType;

                // Closure returns: fixed 2-pointer size (funcPtr + context = SwiftClosureData).
                // Optional<Closure> uses extra-inhabitant encoding (nil = zero funcPtr),
                // so it has the same 2-pointer layout.
                if (returnArg.SwiftTypeSpec is ClosureTypeSpec ||
                    _env.ClosureHandler.IsOptionalClosure(returnArg.SwiftTypeSpec))
                {
                    // SwiftClosureData (funcPtr + context) is read out into a managed delegate
                    // wrapper before the @_cdecl wrapper returns — the two words are copied, the
                    // buffer is not retained — so the fixed 2-word scratch buffer never escapes
                    // the frame. stackalloc it instead of a per-call NativeMemory.Alloc/Free (the
                    // former free only reclaimed this 16-byte container).
                    return new IndirectResultSetup
                    {
                        IsConstructor = false,
                        ReturnTypeName = "SwiftClosureData",
                        StackAllocByteCount = "nint.Size * 2",
                        AllocationCode = $"var {_env.SyntheticLocals.ResultPtr} = (IntPtr)_cdeclBuf;",
                        CleanupCode = null
                    };
                }

                // @_cdecl String returns: the Swift wrapper converts the String to SBW_Utf8Slice
                // (pointer + length). ReadUtf8Slice copies the bytes out before the wrapper
                // returns, so the fixed 2-word scratch buffer never escapes the frame — stackalloc
                // it instead of a per-call NativeMemory.Alloc/Free (the former free only reclaimed
                // this 16-byte container; String's from-handle path copies out, never adopts).
                if (returnArg.SwiftTypeSpec is NamedTypeSpec strRetNts && strRetNts.Name == "Swift.String")
                {
                    return new IndirectResultSetup
                    {
                        IsConstructor = false,
                        ReturnTypeName = "Utf8Slice",
                        StackAllocByteCount = "nint.Size * 2",
                        AllocationCode = $"var {_env.SyntheticLocals.ResultPtr} = (IntPtr)_cdeclBuf;",
                        CleanupCode = null
                    };
                }
                // Projected types: C# wrapper uses the public type (IReadOnlyList<T>, double?,
                // IReadOnlyDictionary<K,V>, etc.) but allocation needs a type with valid TypeMetadata.
                // Use MarshalFromSwiftType (not ContainerTypeName) because FrozenWithMemoryProjection's
                // ContainerTypeName is "Foo.Buffer" (ABI struct without metadata), while
                // MarshalFromSwiftType is the real type name that has TypeMetadata.
                // Skip Optional<reference-type> which uses IntPtr (no indirect result buffer).
                if (!(MethodWrapperEmitter.IsOptionalType(returnArg.SwiftTypeSpec) &&
                    CdeclParamMapper.IsOptionalWithReferenceInner(returnArg.SwiftTypeSpec, _env.TypeDatabase)))
                {
                    var projection = s_projectionFactory.Project(returnArg.SwiftTypeSpec,
                        _env.NewProjectionContext(isParameter: false, genericContext: _genericContext,
                            parentTypeDecl: _env.ParentDecl as TypeDecl));
                    if (projection != null)
                        allocTypeName = projection.MarshalFromSwiftType;
                }

                // Determine allocation strategy based on the return type:
                // - Frozen blittable structs (CGSize, CGPoint, CGRect): plain C# structs,
                //   no ISwiftObject/TypeMetadata. Use Unsafe.SizeOf for allocation.
                // - All other types: use TypeMetadata for correct size.
                // (String/Utf8Slice returns already returned above via the stackalloc fast path.)
                bool isFrozenBlittable = false;
                if (returnArg.SwiftTypeSpec is NamedTypeSpec allocNts && allocNts.HasModule())
                {
                    var allocSwiftName = SwiftTypeName.FromTypeSpec(allocNts);
                    if (_env.TypeDatabase.TryGetTypeRecord(allocSwiftName, out var allocRecord))
                    {
                        isFrozenBlittable = allocRecord.Kind == TypeRecordKind.Struct &&
                            MarshallingHelpers.IsTypeFrozen(allocRecord) &&
                            !MarshallingHelpers.RequiresMemoryManagement(allocRecord);
                    }
                }

                string allocCode;
                // Set by each arm that sizes the buffer from a Swift metadata local, which is also
                // the metadata that can destroy an unread result. A frozen blittable value holds no
                // references and the decomposed Optional layout is a getter's, which never writes back.
                string? unreadResultRelease = null;
                if (isFrozenBlittable)
                {
                    // Frozen blittable structs (CGSize, CGPoint, CGRect): plain C# structs with
                    // no ISwiftObject implementation. Use Unsafe.SizeOf instead of TypeMetadata.
                    allocCode = $$"""
                        _cdeclBuf = NativeMemory.Alloc((nuint)global::System.Runtime.CompilerServices.Unsafe.SizeOf<{{allocTypeName}}>());
                        var {{_env.SyntheticLocals.ResultPtr}} = (IntPtr)_cdeclBuf;
                        """;
                }
                else
                {
                    // Decomposed Optional getter: allocate inner type buffer + 1 byte for hasValue flag.
                    // The Swift wrapper writes inner payload and hasValue separately (no Optional<T> VWT).
                    if (_env.MethodDecl.UsesCdeclPropertyWrapper &&
                        !_env.MethodDecl.IsSubscriptAccessor &&
                        !ExistentialHandler.IsOptionalAnyErrorSpec(returnArg.SwiftTypeSpec) &&
                        OptionalMarshalClassifier.IsDecomposed(returnArg.SwiftTypeSpec, _env.TypeDatabase))
                    {
                        var innerSpec = ((NamedTypeSpec)returnArg.SwiftTypeSpec).GenericParameters[0];
                        var innerProjection = s_projectionFactory.Project(innerSpec,
                            _env.NewProjectionContext(isParameter: false, genericContext: _genericContext,
                                parentTypeDecl: _env.ParentDecl as TypeDecl));
                        // Generic parameters: layout is unknown at compile time, so size the buffer from the
                        // C# generic param's runtime metadata. The wrapper writes Value.self into resultPtr,
                        // so a class T (8-byte pointer) and a large struct T must each get exactly Size bytes
                        // followed by the hasValue byte. Falling through to the existential branch sizes the
                        // buffer to ExistentialContainer1 (16 bytes), which silently overruns for any T whose
                        // metadata.Size exceeds 15 bytes.
                        bool isGenericParam = (innerProjection as BlittableProjection)?.IsGenericParameter == true;
                        // Protocol existential inner types: ExistentialContainer1 is a C# interop struct
                        // without Swift type metadata. Use Unsafe.SizeOf instead of TypeMetadata.
                        bool isExistentialInner = !isGenericParam && (innerSpec is ProtocolListTypeSpec ||
                            (_env.TypeDatabase.TryGetTypeRecord(innerSpec, out var innerRecord) &&
                             (innerRecord.Kind == TypeRecordKind.Protocol || innerRecord.Kind == TypeRecordKind.Existential)));
                        if (isExistentialInner)
                        {
                            // Use the projected container type (ExistentialContainer1, ExistentialContainer2, etc.)
                            // to get the correct size for protocol compositions.
                            var containerTypeName = (innerProjection as ExistentialProjection)?.PInvokeType ?? "ExistentialContainer1";
                            allocCode = $$"""
                                var _innerSize = (nuint)global::System.Runtime.CompilerServices.Unsafe.SizeOf<{{containerTypeName}}>();
                                var _bufSize = Math.Max(_innerSize + 1, 16);
                                _cdeclBuf = NativeMemory.AllocZeroed(_bufSize);
                                var {{_env.SyntheticLocals.ResultPtr}} = (IntPtr)_cdeclBuf;
                                var {{_env.SyntheticLocals.HasValuePtr}} = (IntPtr)((byte*)_cdeclBuf + (int)_innerSize);
                                """;
                        }
                        else
                        {
                            var innerTypeName = innerProjection?.MarshalFromSwiftType ?? allocTypeName;
                            allocCode = $$"""
                                var {{_env.SyntheticLocals.InnerMetadata}} = TypeMetadata.GetTypeMetadataOrThrow<{{innerTypeName}}>();
                                var _bufSize = Math.Max((nuint){{_env.SyntheticLocals.InnerMetadata}}.Size + 1, 16);
                                _cdeclBuf = NativeMemory.AllocZeroed(_bufSize);
                                var {{_env.SyntheticLocals.ResultPtr}} = (IntPtr)_cdeclBuf;
                                var {{_env.SyntheticLocals.HasValuePtr}} = (IntPtr)((byte*)_cdeclBuf + {{_env.SyntheticLocals.InnerMetadata}}.Size);
                                """;
                        }
                    }
                    // For Optional returns, ensure the buffer is large enough for the tag byte.
                    // VWT metadata.Size may return incorrect values for Optional<Int32> on some
                    // runtimes (Mono iOS Simulator). Use AllocZeroed with minimum of 16 bytes.
                    else if (MethodWrapperEmitter.IsOptionalType(returnArg.SwiftTypeSpec))
                    {
                        allocCode = $$"""
                            var {{_env.SyntheticLocals.ReturnMetadata}} = TypeMetadata.GetTypeMetadataOrThrow<{{allocTypeName}}>();
                            _cdeclBuf = NativeMemory.AllocZeroed(Math.Max((nuint){{_env.SyntheticLocals.ReturnMetadata}}.Size, 16));
                            var {{_env.SyntheticLocals.ResultPtr}} = (IntPtr)_cdeclBuf;
                            """;
                        unreadResultRelease = BuildUnreadIndirectResultRelease(returnArg.SwiftTypeSpec, "_cdeclBuf", _env.SyntheticLocals.ReturnMetadata);
                    }
                    else if (returnArg.SwiftTypeSpec is TupleTypeSpec tupleSpec)
                    {
                        // Tuple returns: use GetTupleTypeMetadataFromElements() which is NativeAOT-safe
                        // (direct P/Invoke to swift_getTupleTypeMetadata). The generic
                        // GetTypeMetadataOrThrow<ValueTuple<T1,T2>>() path uses MakeGenericMethod
                        // which gets trimmed on NativeAOT.
                        var elementMetaCalls = new List<string>();
                        foreach (var element in tupleSpec.Elements)
                        {
                            // An existential's slot is its container, which no C# type's metadata
                            // describes: Any is the zero-protocol container, `any P` the opaque one
                            // with a witness table per protocol.
                            if (WrapperEmitter.ClassifyTupleExistentialElement(element, _env.ExistentialHandler, _env.TypeDatabase, out var witnessTables)
                                == WrapperEmitter.TupleExistentialLayout.Opaque)
                            {
                                elementMetaCalls.Add($"TypeMetadata.GetExistentialTypeMetadata({witnessTables})");
                                continue;
                            }
                            var elemTypeName = GetTupleElementMetadataTypeName(element);
                            elementMetaCalls.Add($"TypeMetadata.GetTypeMetadataOrThrow<{elemTypeName}>()");
                        }
                        var elementsJoined = string.Join(",\n                    ", elementMetaCalls);
                        allocCode = $$"""
                            var {{_env.SyntheticLocals.ReturnMetadata}} = TypeMetadata.GetTupleTypeMetadataFromElements(
                                {{elementsJoined}});
                            _cdeclBuf = NativeMemory.Alloc((nuint){{_env.SyntheticLocals.ReturnMetadata}}.Size);
                            var {{_env.SyntheticLocals.ResultPtr}} = (IntPtr)_cdeclBuf;
                            """;
                        unreadResultRelease = BuildUnreadIndirectResultRelease(returnArg.SwiftTypeSpec, "_cdeclBuf", _env.SyntheticLocals.ReturnMetadata);
                    }
                    else
                    {
                        allocCode = $$"""
                            var {{_env.SyntheticLocals.ReturnMetadata}} = TypeMetadata.GetTypeMetadataOrThrow<{{allocTypeName}}>();
                            _cdeclBuf = NativeMemory.Alloc((nuint){{_env.SyntheticLocals.ReturnMetadata}}.Size);
                            var {{_env.SyntheticLocals.ResultPtr}} = (IntPtr)_cdeclBuf;
                            """;
                        unreadResultRelease = BuildUnreadIndirectResultRelease(returnArg.SwiftTypeSpec, "_cdeclBuf", _env.SyntheticLocals.ReturnMetadata);
                    }
                }

                // Non-frozen structs and complex enums: NewFromPayload stores the buffer
                // pointer directly in SwiftSafeHandle (ownership transfer). Don't free here —
                // SwiftSafeHandle.ReleaseHandle() frees the buffer when disposed.
                // All other types (Utf8Slice, closures, frozen structs, collections) copy the
                // data out, so the temp buffer must be freed.
                // Decomposed Optional: conditionally freed — the return emitter sets _cdeclBuf = null
                // when NewFromPayload takes ownership (Some case). Use conditional free.
                string? cleanupCode;
                // Set by every arm whose cleanup runs a value-witness Destroy: those must not fire on
                // a throwing exit, where Swift never initialized the indirect result and the buffer
                // still holds NativeMemory.Alloc's uninitialized bytes.
                bool tracksResultLive = false;
                bool isDecomposedOptional = _env.MethodDecl.UsesCdeclPropertyWrapper &&
                    !_env.MethodDecl.IsSubscriptAccessor &&
                    !ExistentialHandler.IsOptionalAnyErrorSpec(returnArg.SwiftTypeSpec) &&
                    OptionalMarshalClassifier.IsDecomposed(returnArg.SwiftTypeSpec, _env.TypeDatabase);
                if (isDecomposedOptional && TryGetDecomposedGenericInner(returnArg.SwiftTypeSpec, out var decomposedGenericParam))
                {
                    // Decomposed Optional<T> of a generic parameter: the concrete T is known only at
                    // run time, so its carrier may adopt the inner payload (a non-frozen struct), copy
                    // out of it (a frozen struct with references, a Swift collection) or read it
                    // inline. Only the declared-semantics seam can release each correctly; assuming
                    // adoption left a copying carrier's +1 and the buffer behind on every read. The
                    // seam sees the inner payload at the buffer's start, exactly as for a bare T
                    // result, and the return emitter clears the live flag on the None case, where
                    // nothing was written.
                    cleanupCode = BuildGenericResultReleaseCleanup(decomposedGenericParam);
                    tracksResultLive = true;
                }
                else if (isDecomposedOptional)
                {
                    // Decomposed Optional: the buffer is inner-payload + a separate hasValue byte
                    // (NOT an Optional<T> value-witness buffer), and the return emitter sets
                    // _cdeclBuf = null when NewFromPayload adopts the inner (Some case). Conditional
                    // free, and NEVER a value-witness Destroy — Destroying this layout as if it were
                    // an Optional<T> value buffer would corrupt the inner/hasValue bytes.
                    cleanupCode = "if (_cdeclBuf != null) NativeMemory.Free(_cdeclBuf);";
                }
                else
                {
                    cleanupCode = "NativeMemory.Free(_cdeclBuf);";

                    // The buffer's ownership policy is decided here (the builder owns the _cdeclBuf
                    // allocation), keyed off the actual return projection:
                    //   copy-out carriers -> the from-handle ctor / NewFromPayload COPIES the wire
                    //     buffer (VWT InitializeWithCopy → +1 on embedded refs or CoW storage) into
                    //     a fresh SafeHandle-owned buffer; the temp buffer must be value-witness
                    //     Destroyed before free or that +1 is orphaned (a per-call leak).
                    //   adopt carriers  -> SafeHandle takes the buffer; don't free or destroy.
                    //
                    // The copy-out projection whitelist runs FIRST and OVERRIDES the record-based
                    // adopt heuristic. stdlib Result/Optional ARE complex enums by TypeRecord, yet
                    // their NewFromPayload runs VWT InitializeWithCopy (copy-out, not adopt) — so the
                    // "complex enum adopts" rule below would wrongly null their cleanup and orphan
                    // the wire-buffer +1. The whitelist is exactly the set of projections whose
                    // from-handle path copies; Destroy with the WIRE type the projection marshals the
                    // buffer as (SwiftOptional<…>, SwiftResult<…>, SwiftArray<…>, …). Bitwise/adopt
                    // carriers (SwiftString etc.) are NOT in the whitelist, so a VWT Destroy never
                    // runs over a buffer that isn't a Swift value buffer.
                    if (returnArg.SwiftTypeSpec is NamedTypeSpec returnNts)
                    {
                        var returnProjection = s_projectionFactory.Project(returnNts,
                            _env.NewProjectionContext(isParameter: false, genericContext: _genericContext,
                                parentTypeDecl: _env.ParentDecl as TypeDecl));
                        if (returnProjection is OptionalProjection optionalExistentialReturn
                            && _env.ExistentialHandler.IsOptionalExistential(returnArg.SwiftTypeSpec)
                            && OwnedExistentialReadAdopts(optionalExistentialReturn))
                        {
                            // Optional existential return whose managed read ADOPTS the payload: the
                            // proxy wraps the container with ownsContainer: true and balances that +1 on
                            // Dispose/finalize, so a value-witness destroy over the same buffer would
                            // release the identical +1 a second time.
                            //
                            // The class-bound arity-1 shape makes that concrete: the buffer holds the
                            // compact 2-word [classRef][witnessTable] cell read via
                            // ClassExistentialContainer1.ReadHeapCell, and the opaque 5-word
                            // SwiftOptional<ExistentialContainer1> destroy over it is a no-op today ONLY
                            // because Swift leaves the opaque-Optional discriminator region zero in the
                            // AllocZeroed buffer. The opaque 5-word shape has no such coincidence to hide
                            // behind — there the destroy genuinely releases the container the proxy owns.
                            // Free the storage and let the adopting carrier own the sole release.
                            //
                            // The adoption test is what makes this safe to state by container shape
                            // rather than by protocol arity. A bare `Any?` unboxes by COPY and leaves
                            // the container's retain exactly as Swift wrote it, so it falls through to
                            // the copy-out arm below and keeps its destroy; skipping the destroy for
                            // every Optional existential orphans that payload on every call.
                            cleanupCode = "NativeMemory.Free(_cdeclBuf);";
                        }
                        else if (returnProjection is ArrayProjection or DictionaryProjection or SetProjection
                            or OptionalProjection or ResultProjection or FrozenWithMemoryProjection)
                        {
                            // Resolve the wire metadata via the cached TryGetTypeMetadata<wireType>
                            // (already materialized by the alloc block's GetTypeMetadataOrThrow) and
                            // destroy through the NON-generic overload. Emitting the generic
                            // DestroyWireBufferRetains<wireType> would force a brand-new generic
                            // instantiation inside this (possibly generic) wrapper method's finally;
                            // for a generic-param wire type (e.g. SwiftOptional<TValue>) that shifts
                            // Mono JIT native-wrapper generation and can SIGSEGV (jit-info.c:918).
                            var wireType = returnProjection.MarshalFromSwiftType;
                            cleanupCode = BuildCopyOutWireCleanup(returnArg.SwiftTypeSpec, wireType, out tracksResultLive);
                        }
                        else if (returnProjection is DataProjection)
                        {
                            // Consumed-inline carriers: Foundation.Data is a FROZEN struct, so it misses
                            // both the copy-out whitelist above and the non-frozen arm below — yet its
                            // managed carrier declares Inline, meaning NewFromPayload is a bitwise read
                            // that ALIASES the wire buffer. A payload past Data's inline threshold lives
                            // in a separate heap allocation the buffer holds the only reference to, so
                            // freeing the buffer's words without a value-witness Destroy orphans that
                            // allocation on every call.
                            //
                            // Whether the seam MAY destroy it is exactly "was the value consumed here?".
                            // A projected return copies the bytes into a byte[] inside the try, leaving
                            // nothing aliasing the buffer; an accessor skips the projection and hands the
                            // raw carrier to its public property, which reads the payload AFTER this
                            // finally — destroying there would be a use-after-free. So the flag follows
                            // the return emitter's own projection gate rather than being assumed.
                            //
                            // Membership is a whitelist for the same reason the copy-out one above is: a
                            // projection qualifies only if the buffer genuinely holds a Swift value of
                            // the alloc type (not a bridged Utf8Slice or an ObjC pointer) AND the
                            // projection consumes it. Check both before adding a sibling here.
                            bool dataValueEscapes = !ReturnAppliesProjection(_env, returnArg, _requiresSwiftAsync);
                            cleanupCode =
                                $"if (!_cdeclResultLive) {{ NativeMemory.Free(_cdeclBuf); }} " +
                                $"else {{ TypeMetadata.TryGetTypeMetadata<{allocTypeName}>(out var _ownedResultMeta); " +
                                $"if (global::Swift.Runtime.InteropServices.SwiftMarshal.ReleaseIndirectResultValue((IntPtr)_cdeclBuf, typeof({allocTypeName}), _ownedResultMeta, valueEscapesSeam: {(dataValueEscapes ? "true" : "false")})) {{ NativeMemory.Free(_cdeclBuf); }} }}";
                            tracksResultLive = true;
                        }
                        else if (returnProjection is null &&
                            (MarshallingHelpers.IsSwiftArray(returnNts) || MarshallingHelpers.IsSwiftDictionary(returnNts)
                                || MarshallingHelpers.IsSwiftSet(returnNts)))
                        {
                            // A stdlib collection with no projection (its element has none, or is
                            // carried by the runtime collection itself, as `any Error` is) is read
                            // through the runtime carrier, which copies the value out. The collection
                            // types are frozen, so the arm below never sees them; the carrier's own
                            // declared semantics release the returned value's retain.
                            cleanupCode =
                                $"if (!_cdeclResultLive) {{ NativeMemory.Free(_cdeclBuf); }} " +
                                $"else {{ TypeMetadata.TryGetTypeMetadata<{allocTypeName}>(out var _ownedResultMeta); " +
                                $"if (global::Swift.Runtime.InteropServices.SwiftMarshal.ReleaseIndirectResultValue((IntPtr)_cdeclBuf, typeof({allocTypeName}), _ownedResultMeta, valueEscapesSeam: true)) {{ NativeMemory.Free(_cdeclBuf); }} }}";
                            tracksResultLive = true;
                        }
                        else if (returnNts.HasModule() &&
                            _env.TypeDatabase.TryGetTypeRecord(SwiftTypeName.FromTypeSpec(returnNts), out var returnTypeRecord))
                        {
                            // Non-frozen structs / complex enums (that are NOT copy-out projections):
                            // the GENERATED carriers for this shape have their NewFromPayload ADOPT the
                            // buffer pointer into the SafeHandle, and the SafeHandle frees it on dispose.
                            // But that is a property of the carrier's NewFromPayload, not of the Swift
                            // declaration's shape — a hand-written supplement projection can present as a
                            // non-frozen struct and still declare Copy (its NewFromPayload allocates its
                            // own buffer and InitializeWithCopy's into it). Nulling the cleanup on the
                            // shape alone leaks the whole buffer AND orphans the +1 Swift wrote into it
                            // for every such carrier, silently. So emit the declared-semantics seam
                            // instead and let the carrier's own PayloadConstructionSemantics decide:
                            // Adopt leaves the buffer alone (identical to the old behaviour), Copy
                            // destroys then frees, Move/Inline free.
                            bool isNonFrozenStruct = returnTypeRecord.Kind == TypeRecordKind.Struct &&
                                !MarshallingHelpers.IsTypeFrozen(returnTypeRecord);
                            bool isComplexEnum = returnTypeRecord.Kind == TypeRecordKind.Enum &&
                                !returnTypeRecord.Flags.HasFlag(TypeRecordFlags.SimpleEnum);
                            if (isNonFrozenStruct || isComplexEnum)
                            {
                                // Resolve metadata through the cached TryGetTypeMetadata and pass the
                                // carrier as a typeof() rather than a generic type argument: a fresh
                                // generic instantiation inside a (possibly generic) wrapper method's
                                // finally shifts Mono JIT native-wrapper generation and can SIGSEGV.
                                // A throwing exit never wrote the result, so no carrier adopted the
                                // buffer and its bytes are still uninitialized: free the storage
                                // outright rather than asking a carrier that was never constructed.
                                cleanupCode =
                                    $"if (!_cdeclResultLive) {{ NativeMemory.Free(_cdeclBuf); }} " +
                                    $"else {{ TypeMetadata.TryGetTypeMetadata<{allocTypeName}>(out var _ownedResultMeta); " +
                                    $"if (global::Swift.Runtime.InteropServices.SwiftMarshal.ReleaseIndirectResultValue((IntPtr)_cdeclBuf, typeof({allocTypeName}), _ownedResultMeta, valueEscapesSeam: true)) {{ NativeMemory.Free(_cdeclBuf); }} }}";
                                tracksResultLive = true;
                            }
                        }
                    }
                }
                // Bare generic parameter return (e.g. T, U, τ_0_0): the concrete type is not known
                // at emit time. MarshalFromSwift<T> transfers ownership to SwiftSafeHandle for
                // ISwiftStruct types (non-frozen structs, frozen-with-refs), but copies out for
                // primitives/frozen structs/tuples. Emit a runtime check so cleanup only runs
                // when ownership was NOT transferred.
                if (cleanupCode != null
                    && returnArg.SwiftTypeSpec is NamedTypeSpec gpNts
                    && TypeSpecHelpers.IsGenericTypeParameter(gpNts.Name)
                    && _genericContext.TryResolve(gpNts.Name, out var csGenericParamName))
                {
                    // The concrete T is only known at run time, so this is the one arm that CANNOT
                    // classify at emit time — which is exactly what the declared-semantics seam is for.
                    // Testing ISwiftStruct assignability instead answers a different question: it is
                    // true for carriers that ADOPT (leave the buffer alone, correct) but ALSO for
                    // copy-out carriers such as SwiftArray/SwiftResult, whose NewFromPayload copies into
                    // its own buffer — for those the old check leaked the whole wire buffer AND orphaned
                    // the +1 Swift wrote into it. The seam preserves every previously-correct outcome
                    // (Adopt: no free; a non-Swift T resolves to Inline: free, no destroy) and fixes the
                    // copy-out ones. valueEscapesSeam is true because MarshalFromSwift<T> hands the
                    // marshalled value straight back to the caller.
                    cleanupCode = BuildGenericResultReleaseCleanup(csGenericParamName);
                    tracksResultLive = true;
                }

                return new IndirectResultSetup
                {
                    IsConstructor = false,
                    ReturnTypeName = allocTypeName,
                    AllocationCode = allocCode,
                    CleanupCode = cleanupCode,
                    TracksResultLive = tracksResultLive && cleanupCode != null,
                    UnreadResultReleaseCode = unreadResultRelease
                };
            }

            // Multi-element generic tuple non-cdecl: Swift's ABI splits each address-only element
            // into its own @out register (x0, x1, …). Allocate one buffer per element, expose them
            // as IntPtr locals matching the P/Invoke parameter names (tupleResult{i}Ptr), and free
            // each in the finally block. The first buffer reuses _cdeclBuf (declared by
            // EmitCdeclPayloadDeclaration); subsequent buffers are added to DeclarationLines.
            if (MarshallingHelpers.IsMultiElementGenericTupleIndirectReturn(_env))
            {
                var tupleSpec = (TupleTypeSpec)_env.MethodDecl.CSSignature.First().SwiftTypeSpec;
                var elementCsTypes = new List<string>(tupleSpec.Elements.Count);
                foreach (var element in tupleSpec.Elements)
                {
                    elementCsTypes.Add(GetGenericTupleElementCSharpType(element));
                }

                var allocBuilder = new System.Text.StringBuilder();
                var cleanupBuilder = new System.Text.StringBuilder();
                var unreadReleaseBuilder = new System.Text.StringBuilder();
                for (int i = 0; i < elementCsTypes.Count; i++)
                {
                    var elemCsType = elementCsTypes[i];
                    var bufferVar = i == 0 ? "_cdeclBuf" : $"_tupleResult{i}Buf";
                    var ptrVar = $"tupleResult{i}Ptr";
                    var metaVar = $"_tupleResult{i}Meta";

                    if (allocBuilder.Length > 0) allocBuilder.AppendLine();
                    allocBuilder.AppendLine($"var {metaVar} = TypeMetadata.GetTypeMetadataOrThrow<{elemCsType}>();");
                    allocBuilder.AppendLine($"{bufferVar} = NativeMemory.Alloc((nuint){metaVar}.Size);");
                    allocBuilder.Append($"var {ptrVar} = (IntPtr){bufferVar};");

                    if (cleanupBuilder.Length > 0) cleanupBuilder.AppendLine();
                    cleanupBuilder.Append($"NativeMemory.Free({bufferVar});");

                    var elementRelease = BuildUnreadIndirectResultRelease(tupleSpec.Elements[i], bufferVar, metaVar);
                    if (elementRelease != null)
                    {
                        if (unreadReleaseBuilder.Length > 0) unreadReleaseBuilder.AppendLine();
                        unreadReleaseBuilder.Append(elementRelease);
                    }
                }

                return new IndirectResultSetup
                {
                    IsConstructor = false,
                    ReturnTypeName = _wrapperSignature.ReturnType,
                    AllocationCode = allocBuilder.ToString(),
                    CleanupCode = cleanupBuilder.ToString(),
                    UnreadResultReleaseCode = unreadReleaseBuilder.Length > 0 ? unreadReleaseBuilder.ToString() : null
                };
            }

            // Non-cdecl SwiftIndirectResult path: same ownership-transfer logic as @_cdecl.
            // _cdeclBuf is declared before the try block (EmitCdeclPayloadDeclaration) so
            // the finally block can free it. Non-frozen structs and complex enums transfer
            // ownership to SwiftSafeHandle — don't free for those.
            string? swiftIndirectCleanup = "NativeMemory.Free(_cdeclBuf);";
            // Mirrors the @_cdecl path: set by any arm whose cleanup value-witness Destroys, so the
            // destroy is skipped on a throwing exit where the result was never written.
            bool swiftIndirectTracksResultLive = false;
            var returnArg2 = _env.MethodDecl.CSSignature.First();

            // Optional<any P> direct CallConvSwift sret: the Swift function writes the
            // address-only Optional<existential> into the sret buffer using its full ABI shape
            // (≥41 bytes, alignment 8). The wrapper-signature return type for the C# wrapper is
            // a nullable existential projection (e.g. `(any Renderable)?` → `IRenderable?`) — a
            // C#-side type with no Swift type-metadata producer, so sizing the buffer through it
            // throws "Unable to get type metadata" at the first call.
            //
            // Size from SwiftOptional<ExistentialContainerN> instead. ExistentialContainerN
            // implements IExistentialContainer (metadata via swift_getExistentialTypeMetadata),
            // so SwiftOptional<…> resolves through its ISwiftObject metadata accessor and
            // produces the correct stride. This is the same shape the unmarshal path reads
            // via MarshalFromSwiftObject<SwiftOptional<…>>, keeping PInvoke signature,
            // buffer allocation, and result extraction aligned on a single Swift ABI
            // source-of-truth.
            if (_env.ExistentialHandler.IsOptionalExistential(returnArg2.SwiftTypeSpec))
            {
                var innerProtocolList = _env.ExistentialHandler.UnwrapOptionalExistential(returnArg2.SwiftTypeSpec);
                if (innerProtocolList != null && _env.ExistentialHandler.IsSupportedExistential(innerProtocolList))
                {
                    var containerType = _env.ExistentialHandler.GetPInvokeExistentialType(innerProtocolList);
                    // Same ownership split as the @_cdecl arm above: an adopting carrier owns the
                    // sole release, so the buffer is only freed; a bare `Any?`, whose read unboxes
                    // by copy, leaves the container's +1 for whoever allocated the buffer, which is
                    // this frame. Destroy through the same wire type the allocation sized and the
                    // unmarshal reads, so all three agree on one ABI shape.
                    var optionalExistentialProjection = ProjectReturn(returnArg2);
                    if (optionalExistentialProjection is not OptionalProjection optionalExistential
                        || !OwnedExistentialReadAdopts(optionalExistential))
                    {
                        swiftIndirectCleanup = BuildCopyOutWireCleanup(
                            returnArg2.SwiftTypeSpec, $"SwiftOptional<{containerType}>", out swiftIndirectTracksResultLive);
                    }
                    return new IndirectResultSetup
                    {
                        IsConstructor = false,
                        ReturnTypeName = _wrapperSignature.ReturnType,
                        AllocationCode = $$"""
                            var {{_env.SyntheticLocals.ReturnMetadata}} = TypeMetadata.GetTypeMetadataOrThrow<SwiftOptional<{{containerType}}>>();
                            _cdeclBuf = NativeMemory.AllocZeroed((nuint){{_env.SyntheticLocals.ReturnMetadata}}.Size);
                            var {{_env.SyntheticLocals.SwiftIndirectResult}} = new SwiftIndirectResult(_cdeclBuf);
                            """,
                        CleanupCode = swiftIndirectCleanup,
                        TracksResultLive = swiftIndirectTracksResultLive,
                        UnreadResultReleaseCode = BuildUnreadIndirectResultRelease(
                            returnArg2.SwiftTypeSpec, "_cdeclBuf", _env.SyntheticLocals.ReturnMetadata)
                    };
                }
            }

            // Same ownership policy as the @_cdecl path: the copy-out projection whitelist runs
            // FIRST and overrides the record-based adopt heuristic. stdlib Result/Optional are
            // complex enums by TypeRecord but copy-out wrappers (NewFromPayload runs VWT
            // InitializeWithCopy), so the wire-buffer +1 must be value-witness-Destroyed here
            // rather than left to the (wrong) "complex enum adopts → null cleanup" rule, which
            // otherwise orphans the source retain AND leaks the temp buffer (no finally emitted,
            // since WrapperEmitter only emits the finally when CleanupCode != null).
            // The opaque existential (`Any`) of a direct Swift-convention import: the container is
            // the callee's +1. The cleanup owns it once the call has written it, so a throw between
            // the call and the read (a generic inout writeback) still releases it; the return only
            // borrows it (ExistentialContainer0.Unbox).
            if (DirectSwiftCallLowering.ReturnsOpaqueExistentialIndirectly(_env))
            {
                swiftIndirectCleanup =
                    "if (_cdeclResultLive) { global::Swift.Runtime.InteropServices.SwiftMarshal.DestroyWireBufferRetains((IntPtr)_cdeclBuf, TypeMetadata.GetExistentialTypeMetadata(0)); } " +
                    "NativeMemory.Free(_cdeclBuf);";
                swiftIndirectTracksResultLive = true;
            }
            else if (returnArg2.SwiftTypeSpec is NamedTypeSpec returnNts2)
            {
                var returnProjection2 = s_projectionFactory.Project(returnNts2,
                    _env.NewProjectionContext(isParameter: false, genericContext: _genericContext,
                        parentTypeDecl: _env.ParentDecl as TypeDecl));
                if (returnProjection2 is ArrayProjection or DictionaryProjection or SetProjection
                    or OptionalProjection or ResultProjection or FrozenWithMemoryProjection)
                {
                    // Non-generic destroy via the cached TryGetTypeMetadata<wireType> (already
                    // materialized by the alloc block) — see the @_cdecl path above: emitting the
                    // generic DestroyWireBufferRetains<wireType> in a generic wrapper's finally forces
                    // a new generic instantiation that can crash Mono JIT (jit-info.c:918).
                    var wireType2 = returnProjection2.MarshalFromSwiftType;
                    swiftIndirectCleanup = BuildCopyOutWireCleanup(returnArg2.SwiftTypeSpec, wireType2, out swiftIndirectTracksResultLive);
                }
                else if (returnProjection2 is DataProjection)
                {
                    // See the @_cdecl arm: a frozen, Inline-declared carrier the projection consumes.
                    // The escape flag follows the return emitter's projection gate — an accessor seam
                    // hands the raw carrier out and must not have its payload released here.
                    bool dataValueEscapes2 = !ReturnAppliesProjection(_env, returnArg2, _requiresSwiftAsync);
                    var dataCarrierType2 = _wrapperSignature.ReturnType;
                    swiftIndirectCleanup =
                        $"if (!_cdeclResultLive) {{ NativeMemory.Free(_cdeclBuf); }} " +
                        $"else {{ TypeMetadata.TryGetTypeMetadata<{dataCarrierType2}>(out var _ownedResultMeta); " +
                        $"if (global::Swift.Runtime.InteropServices.SwiftMarshal.ReleaseIndirectResultValue((IntPtr)_cdeclBuf, typeof({dataCarrierType2}), _ownedResultMeta, valueEscapesSeam: {(dataValueEscapes2 ? "true" : "false")})) {{ NativeMemory.Free(_cdeclBuf); }} }}";
                    swiftIndirectTracksResultLive = true;
                }
                else if (returnNts2.HasModule() &&
                    _env.TypeDatabase.TryGetTypeRecord(SwiftTypeName.FromTypeSpec(returnNts2), out var returnTypeRecord2))
                {
                    // See the @_cdecl arm: adopt-vs-copy is the carrier's DECLARED contract, not a
                    // consequence of the Swift declaration being a non-frozen struct / complex enum.
                    bool isNonFrozenStruct2 = returnTypeRecord2.Kind == TypeRecordKind.Struct &&
                        !MarshallingHelpers.IsTypeFrozen(returnTypeRecord2);
                    bool isComplexEnum2 = returnTypeRecord2.Kind == TypeRecordKind.Enum &&
                        !returnTypeRecord2.Flags.HasFlag(TypeRecordFlags.SimpleEnum);
                    if (isNonFrozenStruct2 || isComplexEnum2)
                    {
                        var carrierType2 = _wrapperSignature.ReturnType;
                        swiftIndirectCleanup =
                            $"if (!_cdeclResultLive) {{ NativeMemory.Free(_cdeclBuf); }} " +
                            $"else {{ TypeMetadata.TryGetTypeMetadata<{carrierType2}>(out var _ownedResultMeta); " +
                            $"if (global::Swift.Runtime.InteropServices.SwiftMarshal.ReleaseIndirectResultValue((IntPtr)_cdeclBuf, typeof({carrierType2}), _ownedResultMeta, valueEscapesSeam: true)) {{ NativeMemory.Free(_cdeclBuf); }} }}";
                        swiftIndirectTracksResultLive = true;
                    }
                }
            }
            // Bare generic parameter return (same runtime check as @_cdecl path above).
            if (swiftIndirectCleanup != null
                && returnArg2.SwiftTypeSpec is NamedTypeSpec gpNts2
                && TypeSpecHelpers.IsGenericTypeParameter(gpNts2.Name)
                && _genericContext.TryResolve(gpNts2.Name, out var csGenericParamName2))
            {
                // See the @_cdecl arm: ISwiftStruct assignability conflates adopt with copy-out, so a
                // SwiftArray/SwiftResult T leaked the buffer and orphaned its +1. Ask the carrier.
                swiftIndirectCleanup =
                    $"if (!_cdeclResultLive) {{ NativeMemory.Free(_cdeclBuf); }} " +
                    $"else {{ TypeMetadata.TryGetTypeMetadata<{csGenericParamName2}>(out var _ownedResultMeta); " +
                    $"if (global::Swift.Runtime.InteropServices.SwiftMarshal.ReleaseIndirectResultValue((IntPtr)_cdeclBuf, typeof({csGenericParamName2}), _ownedResultMeta, valueEscapesSeam: true)) {{ NativeMemory.Free(_cdeclBuf); }} }}";
                swiftIndirectTracksResultLive = true;
            }

            // Size the buffer from the type Swift writes, not from the C# spelling of the result.
            // An Optional's spelling can name a different type than its Swift layout: `T?` on an
            // unconstrained generic parameter is just T in C#, so its metadata is T's and the
            // buffer comes up short of Optional<T> by the tag byte Swift stores after a payload
            // with no spare bits. The Optional's wire type (SwiftOptional<X>, or its object
            // carrier) is the one the unmarshal and the cleanup above already read, so all three
            // agree on one layout.
            var allocTypeName2 = _wrapperSignature.ReturnType;
            if (MethodWrapperEmitter.IsOptionalType(returnArg2.SwiftTypeSpec)
                && ProjectReturn(returnArg2) is OptionalProjection optionalReturnProjection2)
            {
                allocTypeName2 = optionalReturnProjection2.MarshalFromSwiftType;
            }
            // The opaque existential (`Any`) projects to `object`, which has no Swift metadata: the
            // buffer holds its container.
            else if (DirectSwiftCallLowering.ReturnsOpaqueExistentialIndirectly(_env))
            {
                allocTypeName2 = "Swift.Runtime.ExistentialContainer0";
            }

            return new IndirectResultSetup
            {
                IsConstructor = false,
                ReturnTypeName = _wrapperSignature.ReturnType,
                AllocationCode = $$"""
                    var {{_env.SyntheticLocals.ReturnMetadata}} = TypeMetadata.GetTypeMetadataOrThrow<{{allocTypeName2}}>();
                    _cdeclBuf = NativeMemory.Alloc((nuint){{_env.SyntheticLocals.ReturnMetadata}}.Size);
                    var {{_env.SyntheticLocals.SwiftIndirectResult}} = new SwiftIndirectResult(_cdeclBuf);
                    """,
                CleanupCode = swiftIndirectCleanup,
                TracksResultLive = swiftIndirectTracksResultLive && swiftIndirectCleanup != null,
                // An existential sized here is sized through its public spelling, not a container
                // metadata, so only a non-existential result is destroyed through that metadata.
                UnreadResultReleaseCode = _env.ExistentialHandler.IsExistential(returnArg2.SwiftTypeSpec)
                    ? null
                    : BuildUnreadIndirectResultRelease(returnArg2.SwiftTypeSpec, "_cdeclBuf", _env.SyntheticLocals.ReturnMetadata)
            };
        }
    }

    /// <summary>
    /// Translates a tuple element TypeSpec to a C# type name for use inside
    /// <c>TypeMetadata.GetTypeMetadataOrThrow&lt;T&gt;()</c> and
    /// <c>SwiftMarshal.MarshalFromSwift&lt;T&gt;()</c> within a generic-tuple wrapper body.
    /// Bare generic parameters resolve via the active <see cref="GenericContext"/>;
    /// concrete and bound-generic types fall back to the type-database resolver
    /// shared with the @_cdecl tuple metadata path.
    /// </summary>
    private string GetGenericTupleElementCSharpType(TypeSpec element)
    {
        if (element is NamedTypeSpec ns &&
            TypeSpecHelpers.IsGenericTypeParameter(ns.Name) &&
            _genericContext.TryResolve(ns.Name, out var csName))
        {
            return csName;
        }
        return GetTupleElementMetadataTypeName(element);
    }

    /// <summary>
    /// Builds the SwiftError setup for throwing methods.
    /// Returns null for non-throwing methods or async methods (which handle errors internally).
    /// Extracts the real error description from Swift via SBW_GetErrorDescription,
    /// releases the error reference via SBW_ReleaseError, and frees the C string via SBW_Free.
    /// For typed throws (C2), also extracts the typed error value via SBW_ExtractTypedError,
    /// with nil-check fallback to message-only exception.
    /// </summary>
    private SwiftErrorSetup? BuildSwiftErrorSetup()
    {
        if (!_requiresSwiftError)
            return null;

        // For typed throws with a resolvable error type, throw SwiftException<TError>
        string? syncTypedErrorType = null;
        string? swiftErrorTypeName = null;
        string? typedErrorSafeSuffix = null;
        // Determine if the typed error type transfers ownership to SafeHandle during MarshalFromSwift.
        // Complex enums and non-frozen structs are projected as C# classes — MarshalFromSwift
        // creates a SafeHandle wrapping the buffer pointer, taking ownership. SBW_Free must NOT
        // be called afterward (double-free → SIGSEGV on GC finalizer thread).
        bool typedErrorTransfersOwnership = false;
        if (_env.MethodDecl.HasTypedThrows &&
            _env.TypeDatabase.TryGetTypeRecord(_env.MethodDecl.ThrownErrorType!, out var syncErrorTypeRecord))
        {
            syncTypedErrorType = syncErrorTypeRecord.CSharpTypeName.FullyQualifiedName;
            swiftErrorTypeName = _env.MethodDecl.ThrownErrorType!.ToString();
            typedErrorSafeSuffix = ErrorDescriptionEmitter.MakeSafeSymbolSuffix(swiftErrorTypeName);

            // MarshalFromSwift<T> takes ownership of the buffer for any type projected as a
            // C# class (SafeHandle wraps the pointer). This includes:
            // - Complex enums (non-SimpleEnum) → EnumSafeHandle
            // - Non-frozen structs → ClassWithOpaquePayload / SafeHandle
            // - Frozen structs with RequiresMemoryManagement → FrozenStructProjectedAsClass / SafeHandle
            // - Swift classes → SwiftClassHandle
            // For these, SBW_Free must NOT be called (double-free when SafeHandle finalizes).
            bool isComplexEnum = syncErrorTypeRecord.Kind == TypeRecordKind.Enum &&
                !syncErrorTypeRecord.Flags.HasFlag(TypeRecordFlags.SimpleEnum);
            bool isNonFrozenStruct = syncErrorTypeRecord.Kind == TypeRecordKind.Struct &&
                !MarshallingHelpers.IsTypeFrozen(syncErrorTypeRecord);
            bool isFrozenStructAsClass = syncErrorTypeRecord.Kind == TypeRecordKind.Struct &&
                MarshallingHelpers.IsFrozenStructProjectedAsClass(syncErrorTypeRecord);
            bool isClass = syncErrorTypeRecord.Kind == TypeRecordKind.Class;
            typedErrorTransfersOwnership = isComplexEnum || isNonFrozenStruct || isFrozenStructAsClass || isClass;
        }

        // When inside a generic type, error helper P/Invokes are in the PInvoke helper class.
        // Prefix all calls with the helper class name.
        var hp = _env.PInvokeHelperContext != null ? $"{_env.PInvokeHelperContext.HelperClassName}." : "";

        // @_cdecl wrappers and native thunks use out IntPtr errorPtr instead of SwiftError swiftError.
        // The error pointer is the same retained AnyObject as SwiftError.Value — all downstream
        // error infrastructure (SBW_GetErrorDescription, SBW_ReleaseError) works identically.
        bool usesExplicitErrorPointer = _env.MethodDecl.UsesCdeclWrapper || _env.MethodDecl.UsesNativeThunk;

        string errorCheckCode;
        if (syncTypedErrorType != null)
        {
            if (usesExplicitErrorPointer)
            {
                // C2: Typed throws via @_cdecl out-pointer
                // For complex enums/non-frozen structs, MarshalFromSwift takes ownership of the buffer
                // (SafeHandle wraps the pointer). Only free on exception to avoid double-free on GC.
                // IMPORTANT: The throw must be OUTSIDE the try-catch so that re-throwing the
                // SwiftException doesn't trigger the catch handler that frees the buffer.
                string typedErrorBlock;
                if (typedErrorTransfersOwnership)
                {
                    typedErrorBlock = $$"""
                            {
                                    {{syncTypedErrorType}} _typedError;
                                    try
                                    {
                                        _typedError = ({{syncTypedErrorType}})SwiftMarshal.MarshalFromSwift<{{syncTypedErrorType}}>(_typedErrorPtr);
                                    }
                                    catch { {{hp}}SBW_Free(_typedErrorPtr); throw; }
                                    throw new SwiftException<{{syncTypedErrorType}}>(_typedError, _errorMessage);
                                }
                    """;
                }
                else
                {
                    typedErrorBlock = $$"""
                            {
                                    try
                                    {
                                        var _typedError = ({{syncTypedErrorType}})SwiftMarshal.MarshalFromSwift<{{syncTypedErrorType}}>(_typedErrorPtr);
                                        throw new SwiftException<{{syncTypedErrorType}}>(_typedError, _errorMessage);
                                    }
                                    finally { {{hp}}SBW_Free(_typedErrorPtr); }
                                }
                    """;
                }
                errorCheckCode = $$"""
                    if (errorPtr != IntPtr.Zero)
                    {
                        string _errorMessage;
                        try
                        {
                            _errorMessage = SwiftMarshal.ReadErrorDescription({{hp}}SBW_GetErrorDescription(errorPtr));
                            var _typedErrorPtr = {{hp}}SBW_ExtractTypedError_{{typedErrorSafeSuffix}}(errorPtr);
                            if (_typedErrorPtr != IntPtr.Zero)
                            {{typedErrorBlock}}
                            throw new SwiftException(_errorMessage);
                        }
                        finally
                        {
                            {{hp}}SBW_ReleaseError(errorPtr);
                        }
                    }
                    """;
            }
            else
            {
                // C2: Typed throws — extract error value with nil-check fallback.
                // SBW_ReleaseError is in the outermost finally, guaranteeing exactly-once release.
                // For complex enums/non-frozen structs, MarshalFromSwift takes ownership of the buffer.
                // IMPORTANT: The throw must be OUTSIDE the try-catch so that re-throwing the
                // SwiftException doesn't trigger the catch handler that frees the buffer.
                string typedErrorBlock2;
                if (typedErrorTransfersOwnership)
                {
                    typedErrorBlock2 = $$"""
                            {
                                    {{syncTypedErrorType}} _typedError;
                                    try
                                    {
                                        _typedError = ({{syncTypedErrorType}})SwiftMarshal.MarshalFromSwift<{{syncTypedErrorType}}>(_typedErrorPtr);
                                    }
                                    catch { {{hp}}SBW_Free(_typedErrorPtr); throw; }
                                    throw new SwiftException<{{syncTypedErrorType}}>(_typedError, _errorMessage);
                                }
                    """;
                }
                else
                {
                    typedErrorBlock2 = $$"""
                            {
                                    try
                                    {
                                        var _typedError = ({{syncTypedErrorType}})SwiftMarshal.MarshalFromSwift<{{syncTypedErrorType}}>(_typedErrorPtr);
                                        throw new SwiftException<{{syncTypedErrorType}}>(_typedError, _errorMessage);
                                    }
                                    finally { {{hp}}SBW_Free(_typedErrorPtr); }
                                }
                    """;
                }
                errorCheckCode = $$"""
                    if (swiftError.Value != null)
                    {
                        string _errorMessage;
                        var _errorPtr = (IntPtr)swiftError.Value;
                        try
                        {
                            _errorMessage = SwiftMarshal.ReadErrorDescription({{hp}}SBW_GetErrorDescription(_errorPtr));
                            var _typedErrorPtr = {{hp}}SBW_ExtractTypedError_{{typedErrorSafeSuffix}}(_errorPtr);
                            if (_typedErrorPtr != IntPtr.Zero)
                            {{typedErrorBlock2}}
                            throw new SwiftException(_errorMessage);
                        }
                        finally
                        {
                            {{hp}}SBW_ReleaseError(_errorPtr);
                        }
                    }
                    """;
            }
        }
        else
        {
            // A plain `throws` carries no static error type, but the module may still have
            // Error-conforming types registered. When it does, route the raw error box through the
            // module's registry helper: it classifies the box against the registered types and
            // returns SwiftException<TError> with the marshalled payload, or the untyped
            // SwiftException when nothing matched. Either shape owns the box and releases it once,
            // on finalization — the classification runs before the exception exists, so the throw
            // itself still performs no P/Invoke.
            var registryRef = _errorRegistryHelperRef;
            if (usesExplicitErrorPointer)
            {
                // Untyped throws via @_cdecl out-pointer
                errorCheckCode = registryRef != null
                    ? $$"""
                        if (errorPtr != IntPtr.Zero)
                            throw {{registryRef}}.CreateSyncException(errorPtr, {{hp}}SBW_GetErrorDescription(errorPtr), {{hp}}SBW_ReleaseError);
                        """
                    : $$"""
                        if (errorPtr != IntPtr.Zero)
                            SwiftMarshal.ThrowSwiftError(errorPtr, {{hp}}SBW_GetErrorDescription(errorPtr), {{hp}}SBW_ReleaseError);
                        """;
            }
            else
            {
                // Untyped throws — extract message via SBW_GetErrorDescription, release via SBW_ReleaseError
                errorCheckCode = registryRef != null
                    ? $$"""
                        if (swiftError.Value != null)
                        {
                            var _errorPtr = (IntPtr)swiftError.Value;
                            throw {{registryRef}}.CreateSyncException(_errorPtr, {{hp}}SBW_GetErrorDescription(_errorPtr), {{hp}}SBW_ReleaseError);
                        }
                        """
                    : $$"""
                        if (swiftError.Value != null)
                        {
                            var _errorPtr = (IntPtr)swiftError.Value;
                            SwiftMarshal.ThrowSwiftError(_errorPtr, {{hp}}SBW_GetErrorDescription(_errorPtr), {{hp}}SBW_ReleaseError);
                        }
                        """;
            }
        }

        return new SwiftErrorSetup
        {
            SuccessCondition = usesExplicitErrorPointer ? "errorPtr == IntPtr.Zero" : "swiftError.Value == null",
            IsTypedThrows = syncTypedErrorType != null,
            TypedErrorTypeName = syncTypedErrorType,
            SwiftErrorTypeName = swiftErrorTypeName,
            TypedErrorSafeSuffix = typedErrorSafeSuffix,
            ErrorCheckCode = errorCheckCode,
            CarrierDeclaration = BuildSwiftErrorCarrierDeclaration()
        };
    }

    /// <summary>
    /// Pre-declares the SwiftError a direct Swift-convention call passes by <c>ref</c> (the caller
    /// must zero-initialize it per the Swift ABI). <c>@_cdecl</c> wrappers and native thunks report
    /// through an inline <c>out IntPtr errorPtr</c> instead, so they need no carrier.
    /// </summary>
    private string? BuildSwiftErrorCarrierDeclaration()
        => _requiresSwiftError && !_env.MethodDecl.UsesCdeclWrapper && !_env.MethodDecl.UsesNativeThunk
            ? "var swiftError = default(SwiftError);"
            : null;

    /// <summary>
    /// Builds the P/Invoke call statement.
    /// </summary>
    private string BuildPInvokeCallStatement(string returnLocalName)
    {
        // A one-case frozen enum has no size: the direct Swift-convention import returns nothing.
        var voidReturn = _env.MethodDecl.CSSignature.First().SwiftTypeSpec.IsEmptyTuple
            || DirectSwiftCallLowering.ClassifySimpleEnumResult(_env) == DirectSimpleEnumCarrier.Absent;
        bool hasOptionalReturnBuffer = _env.BoundGenericsHandler.IsLargeOptionalReturn(_env.MethodDecl) &&
            (_env.MethodDecl.HasOptionalPointerWrapper || _env.MethodDecl.UsesWrapperLibrary);
        var returnPrefix = (_requiresIndirectResult || _requiresSwiftAsync || voidReturn || hasOptionalReturnBuffer) ? "" : $"var {returnLocalName} = ";
        // A class-bound generic result comes back as the reference itself; it goes into the result
        // buffer the generic return reads from, as an indirect result would have written it.
        if (_requiresIndirectResult && MarshallingHelpers.ReturnsGenericAsSwiftReference(_env))
            returnPrefix = "*(IntPtr*)_cdeclBuf = ";
        var pInvokeName = NameProvider.GetPInvokeName(_env.EmissionSymbol, _env.MethodDecl);
        var callArgs = _pInvokeSignature.CallArgumentsString(leaseScope: _env.SyntheticLocals);

        if (_env.PInvokeHelperContext != null)
        {
            // Protocol extension methods handle their own metadata via HandleGenericMetadata
            // (explicit + implicit for @_silgen_name ABI). Don't append PInvokeHelperContext metadata.
            string metadataArgs;
            if (IsClosedStaticFactoryAccessorCall())
            {
                // Closed static factory @_cdecl wrapper: takes only resultPtr. The Swift
                // wrapper hard-codes the closed T at the source-level call, so no parent
                // metadata / PWT threading required. See ClosedStaticFactoryGate.
                metadataArgs = "";
            }
            else if (_env.MethodDecl.IsProtocolExtensionMethod)
            {
                metadataArgs = "";
            }
            else if (MarshallingHelpers.RequiresClassMetatypeSelf(_env))
            {
                // The class metatype travels in the self register (see
                // PInvokeSignatureBuilder.HandleClassMetatypeSelf) and the callee reads the class's
                // generic arguments out of it. Only a method's own generic metadata — already in
                // the signature — is passed; no trailing metadata or metatype argument.
                metadataArgs = "";
            }
            else if (_env.MethodDecl.IsConstructor &&
                     _env.ParentDecl is TypeDecl { IsGeneric: true })
            {
                if (_env.MethodDecl.UsesCdeclWrapper)
                {
                    // @_cdecl constructor wrappers: metadata is already in the P/Invoke signature
                    // via HandleGenericMetadata(). The @_cdecl wrapper receives _metadata0 as a
                    // regular parameter and handles metatype dispatch internally. No extra
                    // trailing metatype argument needed.
                    metadataArgs = "";
                }
                else
                {
                    // Generic type allocating inits: the last metadata argument must be the
                    // specialized type metatype (e.g., GenericClass<T>.self, Wrapper<T>.self),
                    // not per-param T metadata.
                    // Swift allocating init ABI: (init_params, T_metadata..., Type<T>.Type metatype).
                    // Use the helper class metadata accessor to get the specialized metatype
                    // (avoids SwiftObjectHelper<Wrapper<T>> which crashes Mono's generic sharing).
                    //
                    // The metadata accessor PInvoke also takes PWT args for any
                    // protocol-constrained generic params. Use the type-metadata-accessor
                    // argument list (NOT the bare metadata list) so the call site stays
                    // in sync with the P/Invoke declaration.
                    var perParamMetadata = string.Join(", ", _env.PInvokeHelperContext.GetTypeMetadataAccessorArgumentList());
                    metadataArgs = $"{_env.PInvokeHelperContext.HelperClassName}.PInvoke_getMetadata(TypeMetadataRequest.Complete, {perParamMetadata}).Handle";
                }
            }
            else if (_env.MethodDecl.GenericParameters.Count > 0)
            {
                // Non-constructor methods with generic params: HandleGenericMetadata already
                // added inline TypeMetadata to the P/Invoke signature. Skip trailing metadata
                // from PInvokeHelperContext to avoid duplicate TypeMetadata params.
                metadataArgs = "";

                // Swift's calling convention for instance members of a generic struct or enum
                // expects the PARENT type's metadata in the first metadata slot, NOT the
                // individual generic param's metadata. Substitute the first parent-generic-param
                // metadata.Handle expression with _parentMetatype.Handle. The parent's other
                // generic parameters have no slot (IsGenericParameterMetadataFulfilledBySelf):
                // the method's own metadata follows directly, as Swift reads it.
                if (RequiresParentMetadataInjection() && _env.ParentDecl is TypeDecl parentTypeDeclForCall)
                {
                    var firstParentSwiftParam = parentTypeDeclForCall.GenericParameters[0].TypeName;
                    if (_env.GenericTypeMapping.TryGetValue(firstParentSwiftParam, out var mapping))
                    {
                        var firstParentCsParam = mapping.TypeParameter;
                        var oldArg = $"{NameProvider.GetMetadataName(firstParentCsParam)}.Handle";
                        var idx = callArgs.IndexOf(oldArg, StringComparison.Ordinal);
                        if (idx >= 0)
                        {
                            callArgs = callArgs.Substring(0, idx) + "_parentMetatype.Handle" + callArgs.Substring(idx + oldArg.Length);
                        }
                    }
                }
            }
            else
            {
                metadataArgs = string.Join(", ", _env.PInvokeHelperContext.GetMetadataArgumentList());
            }
            var fullArgs = string.IsNullOrEmpty(callArgs)
                ? metadataArgs
                : (string.IsNullOrEmpty(metadataArgs) ? callArgs : $"{callArgs}, {metadataArgs}");
            return $"{returnPrefix}{_env.PInvokeHelperContext.HelperClassName}.{pInvokeName}({fullArgs});";
        }

        return $"{returnPrefix}{pInvokeName}({callArgs});";
    }

    /// <summary>
    /// Builds the fixed block header for frozen struct pointer pinning.
    /// Returns null when no fixed block is needed.
    /// </summary>
    private string? BuildFixedBlockHeader()
    {
        if (!_requiresFixedBlock) return null;
        var resolvedName = GetResolvedConstructedParentTypeName();
        return $"fixed ({resolvedName}* __self = &this)";
    }

    /// <summary>
    /// Gets the fully constructed managed name of the enclosing type for a pointer to the
    /// caller's actual value storage. Generic property wrappers pass only that pointer as an
    /// <c>IntPtr</c> to a non-generic helper P/Invoke, but the fixed statement itself lives in
    /// the generic type and must name <c>Parent&lt;T...&gt;</c>, not the open definition.
    /// </summary>
    private string GetResolvedConstructedParentTypeName()
    {
        var resolvedName = GetResolvedTypeName();
        if (_env.ParentDecl is not TypeDecl { IsGeneric: true } typeDecl)
            return resolvedName;

        var ownParams = GenericTypeEmitter.GetTypeDeclOwnGenericParams(typeDecl);
        if (ownParams.Count == 0)
            return resolvedName;

        var genericParams = ownParams.Select((parameter, index) =>
            _env.GenericTypeMapping.TryGetValue(parameter.TypeName, out var mapped)
                ? mapped.TypeParameter
                : NameProvider.GetCSharpGenericParameterName(parameter, index));
        return $"{resolvedName}<{string.Join(", ", genericParams)}>";
    }

    /// <summary>
    /// Computes whether the method body requires an unsafe block.
    /// Constructor: always true. Method: multi-condition check.
    /// </summary>
    private bool ComputeRequiresUnsafe()
    {
        // Constructors always need unsafe (NativeMemory.Alloc, pointer ops)
        if (_env.MethodDecl.IsConstructor)
            return true;

        // Method-own generic params (excluding type-level ones)
        int methodOwnParamCount = 0;
        if (_env.MethodDecl.IsGeneric && !_env.MethodDecl.IsAccessor)
        {
            if (_env.ParentDecl is TypeDecl typeDecl && typeDecl.IsGeneric)
            {
                var typeParamNames = new HashSet<string>(typeDecl.GenericParameters.Select(p => p.TypeName));
                methodOwnParamCount = _env.MethodDecl.GenericParameters
                    .Count(p => !typeParamNames.Contains(p.TypeName));
            }
            else
            {
                methodOwnParamCount = _env.MethodDecl.GenericParameters.Count;
            }
        }

        bool containsBoundGenerics = _env.MethodDecl.CSSignature.Any(_env.BoundGenericsHandler.IsBoundGeneric);

        bool hasClosureParams = _env.MethodDecl.CSSignature.Skip(1).Any(arg =>
        {
            if (!_env.ClosureHandler.IsClosure(arg)) return false;
            var closureSpec = _env.ClosureHandler.GetClosureTypeSpec(arg);
            return closureSpec != null && _env.ClosureHandler.IsSupportedClosure(closureSpec);
        });

        var returnArg = _env.MethodDecl.CSSignature.First();
        bool hasClassReturn = !returnArg.SwiftTypeSpec.IsEmptyTuple && !returnArg.IsGeneric &&
            !_env.ExistentialHandler.IsExistential(returnArg.SwiftTypeSpec) &&
            !_env.ExistentialHandler.IsOptionalExistential(returnArg.SwiftTypeSpec) &&
            !_env.TupleHandler.IsTuple(returnArg) &&
            _env.TypeDatabase.TryGetTypeRecord(returnArg.SwiftTypeSpec, out var returnTypeRecord) &&
            returnTypeRecord.Kind == TypeRecordKind.Class && !MarshallingHelpers.IsObjCBridged(returnTypeRecord);

        // The class metatype self is built as `new SwiftSelf((void*)…)`.
        bool passesClassMetatypeSelf = MarshallingHelpers.RequiresClassMetatypeSelf(_env);

        return _requiresIndirectResult || _requiresSwiftSelf || _requiresSwiftAsync || _requiresSwiftError ||
            methodOwnParamCount > 0 || containsBoundGenerics || hasClosureParams || hasClassReturn ||
            passesClassMetatypeSelf;
    }

    /// <summary>
    /// Gets the resolved simple type name for the parent type, accounting for nested type renames.
    /// </summary>
    private string GetResolvedTypeName()
    {
        if (_env.ParentDecl is TypeDecl typeDecl &&
            _env.TypeDatabase.TryGetTypeRecord(typeDecl.SwiftTypeName, out var record))
        {
            var name = record.CSharpTypeName.Name;
            var lastDot = name.LastIndexOf('.');
            return lastDot >= 0 ? name.Substring(lastDot + 1) : name;
        }
        return _env.ParentDecl.Name;
    }

    /// <summary>
    /// Gets the C# type name suitable for TypeMetadata.GetTypeMetadataOrThrow&lt;T&gt;() for a tuple element.
    /// Primitives use their C# names (int, bool, etc. — pre-registered in KnownMetadata).
    /// ISwiftObject types use their C# type names (pre-registered via module initializer).
    /// </summary>
    private string GetTupleElementMetadataTypeName(TypeSpec element)
    {
        if (element is NamedTypeSpec namedType)
        {
            // A type nested in a bound generic (`Outer<Int32>.Leaf`) is the leaf's metadata, with
            // the arguments on the outer segment; resolving the outer name alone names the wrong type.
            if (BoundGenericTranslation.TryTranslateNestedInBoundGeneric(_env.TypeDatabase, namedType,
                    GetTupleElementMetadataTypeName, out var nestedTypeName))
            {
                return nestedTypeName;
            }

            if (namedType.ContainsGenericParameters)
            {
                var baseTypeName = SwiftTypeName.FromModuleQualifiedName(namedType.Name);
                if (_env.TypeDatabase.TryGetTypeRecord(baseTypeName, out var baseRecord))
                {
                    if (baseRecord == TypeDatabaseExtensions.IntPtrType)
                        return baseRecord.CSharpTypeName.FullyQualifiedName;
                    var translatedParams = namedType.GenericParameters
                        .Select(GetTupleElementMetadataTypeName);
                    return $"{baseRecord.CSharpTypeName.FullyQualifiedName}<{string.Join(", ", translatedParams)}>";
                }
            }

            var typeRecord = _env.TypeDatabase.GetTypeRecordOrAnyType(namedType);
            return typeRecord.CSharpTypeName.FullyQualifiedName;
        }

        return TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName;
    }

    /// <summary>
    /// True when the raw Swift-convention call passes the PARENT type's metadata in the first
    /// metadata slot: an instance member of a generic struct or enum called directly
    /// (<see cref="MarshallingHelpers.ParentGenericContext.ParentMetadataArgument"/>). The
    /// signature keeps only the parent's first generic parameter's slot for it.
    /// </summary>
    private bool RequiresParentMetadataInjection() =>
        MarshallingHelpers.GetParentGenericContext(_env) == MarshallingHelpers.ParentGenericContext.ParentMetadataArgument;

    /// <summary>
    /// True when the current accessor is a closed-static-factory getter (e.g.
    /// <c>PatBoundedStatsQuery&lt;T&gt;.presetA</c>) routed through a parameter-free @_cdecl
    /// wrapper. The wrapper hard-codes the closed T at the source-level call, so the C#
    /// side must not append parent metadata or PWT args to the P/Invoke call.
    /// </summary>
    private bool IsClosedStaticFactoryAccessorCall()
    {
        if (!_env.MethodDecl.UsesCdeclPropertyWrapper) return false;
        if (!_env.MethodDecl.IsAccessor) return false;
        return ClosedStaticFactoryGate.IsClosedStaticFactoryAccessor(_env.MethodDecl);
    }
}
