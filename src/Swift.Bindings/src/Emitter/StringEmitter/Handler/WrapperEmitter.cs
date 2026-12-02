// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.CodeDom.Compiler;

namespace BindingsGeneration
{
    /// <summary>
    /// Provides methods for emitting wrappers.
    /// </summary>
    internal partial class WrapperEmitter : IAsyncTupleHelpers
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
        private readonly bool _requiresOpaqueReturnWrapper;
        private readonly bool _requiresFixedBlock;
        private readonly TypeDatabaseExtensions.AnyTypeFallbackInfo? _fallbackInfo;
        // Typed throws state — resolved once, used by both EmitAsync (Swift) and EmitAsyncWrapper (C#).
        // useTypedErrorCallback: true when the method has typed throws, the error type resolves,
        // and the method is not a free-function async (D5 guard).
        private readonly bool useTypedErrorCallback;
        private readonly string? typedThrowsSwiftErrorType;  // e.g., "SwiftBindingsTestLib.ParseError"
        private readonly string? typedThrowsCSharpErrorType;  // e.g., "ParseError"
        private readonly bool typedErrorTransfersOwnershipAsync; // true when MarshalFromSwift takes ownership of error buffer
        // True when the typed error type is `IsFrozenStructProjectedAsClass` — frozen
        // struct with reference-typed fields. The frozen-struct `NewFromPayload` does an
        // `InitializeWithCopy` into a fresh `NativeMemory.Alloc` buffer (owned by the
        // SafeHandle), leaving the wire carrier with `+1` retains on its heap fields.
        // The cleanup must run a VWT `Destroy` on the wire buffer (release the retains)
        // before `SBW_Free` (release the carrier). Mutually exclusive with the other
        // typed-error shapes — this flag implies `typedErrorTransfersOwnershipAsync`
        // should NOT be set, since the SafeHandle owns the COPY, not the wire carrier.
        private readonly bool typedErrorRequiresVwtDestroyAsync;
        // True when the typed error type is a Swift class. Mirrors the cascade
        // dispatcher's `CascadePayloadShape.ClassPointerDirect`: the wire is a +1
        // retained class pointer (no carrier buffer) — Swift emits
        // `Unmanaged.passRetained(error as! T as AnyObject).toOpaque()`, and C#'s
        // `MarshalFromSwift<T>` constructs the SwiftObject taking ownership of the
        // retain. There is nothing to `SBW_Free` (no buffer); on marshal failure C#
        // calls `Arc.Release(errorPtr)` to balance the retain. Mutually exclusive
        // with the other typed-error shapes.
        private readonly bool typedErrorIsClassDirectAsync;
        // Plain-throws → typed-exception cascade: true when this is a plain-throws
        // async method (Throws but not HasTypedThrows) AND the module has registered error
        // types via ErrorEnumRegistryEmitter. Drives the 6-param cascade-dispatch wire format.
        private readonly bool useCascadeErrorCallback;
        private readonly SyncMethodPlan _syncPlan;
        private readonly ModuleEmissionContext _emissionContext;

        /// <summary>
        /// True once this constructor's native call was wired into C# override dispatch: the
        /// constructor then activates dispatch as the last step of adopting the instance.
        /// </summary>
        private bool _overrideDispatchConstructor;
        private bool _needsUnsafeBody;

        /// <summary>
        /// Local-variable name for the P/Invoke return value. Normally "result"; renamed to
        /// "__result" when a method parameter is also named "result" to prevent CS0841/CS0136
        /// shadowing on the self-referential P/Invoke call expression.
        /// </summary>
        private string ReturnLocalName => _syncPlan.ReturnLocalName;

        // Synthetic wrapper-body local names (resultPtr / hasValuePtr / swiftIndirectResult /
        // bufferPtr / returnMetadata). Normally the bare spelling, but renamed to a
        // double-underscore variant when a user-facing C# parameter claims the same name, so
        // the indirect-result buffer locals can't shadow a parameter (CS0136) or silently bind
        // to it. The allocation snippets in MethodMarshalPlanBuilder and the return-marshalling
        // reads here pull from the SAME MethodEnvironment.SyntheticLocals bundle, so the
        // declaration and every read agree by construction. Output-preserving: in the common
        // (non-colliding) case Reserve returns the bare name, keeping generated code byte-identical.
        private string ResultPtrName => _env.SyntheticLocals.ResultPtr;
        private string HasValuePtrName => _env.SyntheticLocals.HasValuePtr;
        private string SwiftIndirectResultName => _env.SyntheticLocals.SwiftIndirectResult;
        private string BufferPtrName => _env.SyntheticLocals.BufferPtr;
        private string ReturnMetadataName => _env.SyntheticLocals.ReturnMetadata;
        // The failable-initializer factory's own body locals and the existential return read-back,
        // resolved through the same bundle for the same reason.
        private string SelfMetadataName => _env.SyntheticLocals.SelfMetadata;
        private string OptionalMetadataName => _env.SyntheticLocals.OptionalMetadata;
        private string ResultBufferName => _env.SyntheticLocals.ResultBuffer;
        private string TagName => _env.SyntheticLocals.Tag;
        private string PayloadBufferName => _env.SyntheticLocals.PayloadBuffer;
        private string ExistentialResultName => _env.SyntheticLocals.ExistentialResult;
        private string SwiftResultValueName => _env.SyntheticLocals.SwiftResultValue;
        private string SuccessName => _env.SyntheticLocals.Success;
        private string AsyncHandleName => _env.SyntheticLocals.AsyncHandle;
        // The cancellation token an async member appends to its own signature. A parameter rather
        // than a body local, so it is resolved the same way every other lane that appends one does.
        private string CancellationTokenName => NameProvider.ResolveCancellationTokenName(_env.MethodDecl);
        // The live async C# callback-plumbing path. The Swift @_cdecl half is emitted by
        // WrapperEmitter.Async.EmitAsync; the C# callback half by _asyncHarness.EmitAsyncWrapper.
        private readonly AsyncHarnessEmitter _asyncHarness;
        // Set once EmitClosureHandleDeclarations has written the closure GCHandle locals, so the
        // async pre-try emission and the ordinary declaration block can't declare them twice.
        private bool _closureHandleDeclarationsEmitted;
        // Tracks existential container heap allocations for cleanup in the finally block.
        // Populated by EmitExistentialHeapDeclarations, consumed by EmitExistentialContainerCleanup.
        // OwnsVar is the name of the runtime owns-bit local (non-null only for the EC1 GetOrCreate
        // path, the only one that can freshly box a value conformer at +1); when set,
        // the finally runs the existential value-witness destroy gated on that bit before freeing.
        // KeepAliveVar names the reference the finally GC.KeepAlive's after the native call (design
        // change 4) so an otherwise-unrooted proxy cannot be finalized — and release R0 — mid-call.
        // For the EC1 GetOrCreate path it is the `object?` local GetOrCreate writes the backing proxy
        // into; for the EC2+/well-known borrowed path it is the method parameter itself (the proxy is
        // passed through, not re-boxed). Null only when the arg owns no pinnable backing.
        private readonly List<ExistentialHeapInfo> _existentialHeapNames = new();

        private readonly record struct ExistentialHeapInfo(string HeapName, string? OwnsVar, int WitnessTableCount, string? KeepAliveVar);

        // Post-call readback statements for blittable frozen-struct inout params. Collected at the
        // point the stack buffer is emitted (EmitCdeclFrozenStructMarshalling) so the readback is
        // emitted iff the buffer was — no separate gate to drift. Flushed after the P/Invoke call by
        // EmitGenericInoutWriteback, while {name}Ptr is still in scope, into the now-`ref` public param.
        private readonly List<string> _cdeclFrozenStructInoutWritebacks = new();

        // String projection writebacks can allocate/throw. Run them in a finally AFTER
        // native error/return conversion has released or adopted its owned result, while
        // the String temporaries still own their mutated payloads.
        private readonly List<MarshalStatement> _stringInoutWritebacks = new();
        private string? _stringInoutCallCompletedName;
        private string? _stringInoutUnadoptedObjCResultName;

        // Tracks parameter names for Optional<generic> arguments passed under Swift @in
        // (callee-destroyed) convention via raw CallConvSwift. Swift consumes the buffer;
        // running the SwiftOptional's normal Dispose afterwards would call VWT Destroy on
        // a deinitialized buffer, double-releasing class fields. Cleared per-emission.
        // Populated by TryEmitParameterConversionViaProjection, consumed by EmitInConventionOptionalCleanup.
        private readonly List<string> _inConventionOptionalNames = new();

        // Tracks parameter names for Optional @objc-existential arguments whose plain managed conformer
        // was auto-wrapped into a freshly-built EveryProtocol proxy (see the Optional @objc auto-wrap
        // branch in TryEmitParameterConversionViaProjection). The proxy backs the bare object pointer on
        // the wire but is rooted only weakly, so its liveness must be pinned across Swift's borrow with a
        // post-call GC.KeepAlive — a GC between the wrap and the native call could otherwise finalize it
        // and release R0 mid-call (UAF). Each entry names a `{name}KeepAlive` local declared in the setup.
        // Populated by TryEmitParameterConversionViaProjection, consumed by EmitObjCExistentialConformerKeepAlive.
        private readonly List<string> _objcConformerKeepAliveNames = new();

        // Optional existential arguments this body converts into an optional buffer. The buffer holds a
        // copy of the argument's container taken without a retain, so the argument object is pinned until
        // the call returns. Populated by TryEmitParameterConversionViaProjection, consumed by
        // EmitBorrowedExistentialArgumentKeepAlive.
        private readonly List<string> _borrowedOptionalExistentialNames = new();

        // Arguments whose object pointer the call borrows (LiveHandleExpressions.PassesBorrowedObjectPointer).
        // Populated by TryEmitParameterConversionViaProjection, consumed by
        // EmitBorrowedExistentialArgumentKeepAlive.
        private readonly List<string> _borrowedObjectArgumentNames = new();

        // Counts currently-open raw-buffer `fixed (...)` blocks. Every call to
        // EmitRawBufferFixedStart increments by the number of UnsafeRawBufferPointer
        // parameters; the paired EmitRawBufferFixedEnd decrements by the same count.
        // AssertRawBufferFixedDepthZero (called at wrapper emission tail) fails fast
        // if a future emitter adds an early return between Start and End, since that
        // would produce uncompilable output with an unclosed fixed block. The
        // emitter path is synchronous and not recursive within a single wrapper, so
        // a plain int counter is sufficient — no disposable-scope plumbing needed.
        private int _rawBufferFixedDepth;

        string IAsyncTupleHelpers.GetPInvokeTypeForTupleElement(TypeSpec element)
            => GetPInvokeTypeForTupleElement(element);
        string IAsyncTupleHelpers.GetCSharpTypeForTupleElement(TypeSpec element, bool applyIdiomaticConversion)
            => GetCSharpTypeForTupleElement(element, applyIdiomaticConversion);

        /// <summary>
        /// True when the method has @_cdecl existential parameters that require heap allocation.
        /// Used by constructor and method paths to determine if try/finally cleanup is needed.
        /// </summary>
        private bool HasExistentialHeapAllocations =>
            _env.MethodDecl.UsesCdeclWrapper &&
            _env.MethodDecl.CSSignature.Skip(1).Any(a => _env.ExistentialHandler.IsExistential(a.SwiftTypeSpec));

        /// <summary>
        /// True when a @_cdecl tuple PARAMETER carries a Swift class element written into the ABI
        /// buffer as a bare object handle (see the tuple-buffer build in <c>EmitSafeHandleAddRef</c>).
        /// The handle is a borrowed (+0) raw pointer with no retain, so the owning ValueTuple — and
        /// thus the class wrapper's backing SafeHandle — must be <c>GC.KeepAlive</c>'d across the
        /// native call (<see cref="EmitTupleParamKeepAlive"/>) or a concurrent finalize could release
        /// the Swift object mid-call (use-after-free). All-primitive tuples need no keep-alive (their
        /// slots are value copies). Structural (not list-populated) so it agrees with the try/finally
        /// decision computed BEFORE marshalling emits.
        /// </summary>
        private bool HasCdeclTupleClassKeepAlive =>
            _env.MethodDecl.UsesCdeclWrapper &&
            _env.MethodDecl.CSSignature.Skip(1).Any(TupleParamNeedsKeepAlive);

        /// <summary>
        /// True for a single argument that is a buffer-marshallable @_cdecl tuple with at least one
        /// borrow-aliasing element — a Swift class written as its +0 object handle, or a Swift.String
        /// written as the borrowed 16-byte value read through the source element — that
        /// <see cref="HasCdeclTupleClassKeepAlive"/> must pin past the call. Both alias the source
        /// tuple's ARC root, so the source must be kept alive until the native call returns.
        /// </summary>
        private bool TupleParamNeedsKeepAlive(ArgumentDecl arg)
        {
            if (!_env.TupleHandler.IsTuple(arg))
                return false;
            var tts = _env.TupleHandler.GetTupleTypeSpec(arg);
            return tts != null
                && _env.TupleHandler.IsCdeclBufferMarshallableTuple(tts)
                && tts.Elements.Any(_env.TupleHandler.TupleElementNeedsBorrowKeepAlive);
        }

        internal WrapperEmitter(
            MethodEnvironment methodEnv,
            SignatureHandler signatureHandler,
            TypeDatabaseExtensions.AnyTypeFallbackInfo? fallbackInfo = null,
            ModuleEmissionContext? emissionContext = null)
        {
            _env = methodEnv;
            _fallbackInfo = fallbackInfo;
            _emissionContext = emissionContext ?? ModuleEmissionContext.CreateImplicitFallback();
            _genericContext = methodEnv.ParentDecl is TypeDecl parentType
                ? GenericContext.FromMethodInType(methodEnv.MethodDecl, parentType)
                : GenericContext.FromMethod(methodEnv.MethodDecl);

            _wrapperSignature = signatureHandler.GetWrapperSignature();
            _pInvokeSignature = signatureHandler.GetPInvokeSignature();

            _requiresIndirectResult = MarshallingHelpers.MethodRequiresIndirectResult(methodEnv);
            _requiresSwiftAsync = _env.MethodDecl.IsAsync;
            // Detect opaque return types (some Protocol) that need a Swift wrapper
            // to box the concrete return value into an existential container (any Protocol)
            _requiresOpaqueReturnWrapper = _env.MethodDecl.CSSignature.First().SwiftTypeSpec is ProtocolListTypeSpec { IsOpaque: true };
            // Async methods need SwiftSelf to pass self to the Swift wrapper
            _requiresSwiftSelf = MarshallingHelpers.MethodRequiresSwiftSelf(methodEnv);
            // Async methods call our generated Swift wrapper which handles errors internally
            _requiresSwiftError = !_requiresSwiftAsync && _env.MethodDecl.Throws;

            // Resolve typed throws for async error callback emission.
            // Falls back to untyped when: (a) no typed throws, (b) error type unresolvable.
            useTypedErrorCallback = false;
            if (_env.MethodDecl.HasTypedThrows && _requiresSwiftAsync)
            {
                if (_env.TypeDatabase.TryGetTypeRecord(_env.MethodDecl.ThrownErrorType!, out var errorTypeRecord))
                {
                    typedThrowsSwiftErrorType = _env.MethodDecl.ThrownErrorType!.ToString();
                    typedThrowsCSharpErrorType = errorTypeRecord.CSharpTypeName.FullyQualifiedName;
                    useTypedErrorCallback = true;

                    // Per-shape ownership: parallels the cascade dispatcher's
                    // `CascadePayloadShape` selector in <see cref="ErrorRegistryHelperEmitter"/>.
                    // Four mutually-exclusive shapes:
                    //   - frozen-with-memory struct → VWT `Destroy` + `SBW_Free` in finally
                    //     (the generated frozen-struct `NewFromPayload` copies into a fresh
                    //     buffer, leaving the wire carrier with +1 retains on heap fields).
                    //   - class error → `Arc.Release` on marshal failure; no buffer at all
                    //     (Swift hands a +1 retained class pointer; C#'s `NewFromPayload`
                    //     takes ownership of the retain on success).
                    //   - complex enum / non-frozen struct → `SBW_Free` only on marshal
                    //     failure (success transfers buffer ownership to the SafeHandle).
                    //   - simple enum / plain frozen struct → `SBW_Free` in finally
                    //     (marshal copies bytes by value).
                    bool isComplexEnum = errorTypeRecord.Kind == TypeRecordKind.Enum &&
                        !errorTypeRecord.Flags.HasFlag(TypeRecordFlags.SimpleEnum);
                    bool isNonFrozenStruct = errorTypeRecord.Kind == TypeRecordKind.Struct &&
                        !MarshallingHelpers.IsTypeFrozen(errorTypeRecord);
                    bool isFrozenStructAsClass = errorTypeRecord.Kind == TypeRecordKind.Struct &&
                        MarshallingHelpers.IsFrozenStructProjectedAsClass(errorTypeRecord);
                    bool isClassError = errorTypeRecord.Kind == TypeRecordKind.Class;
                    typedErrorRequiresVwtDestroyAsync = isFrozenStructAsClass;
                    typedErrorIsClassDirectAsync = isClassError;
                    typedErrorTransfersOwnershipAsync = isComplexEnum || isNonFrozenStruct;
                }
            }

            // Plain-throws cascade: distinct from useTypedErrorCallback (which handles
            // statically-typed `throws(T)`). A plain `async throws` method fires the cascade
            // path only when the module has at least one Error-conforming type registered via
            // ErrorEnumRegistryEmitter — otherwise there's nothing to cascade against and the
            // existing 3-param stringification fallback stays in effect.
            useCascadeErrorCallback = !useTypedErrorCallback
                && _requiresSwiftAsync
                && _env.MethodDecl.Throws
                && _emissionContext.ErrorTypeOrder.Count > 0;

            // Frozen struct value types need a fixed block to pin 'this' and get a pointer.
            // Two cases: (1) setters modify the struct in-place (pointer semantics),
            // (2) standalone closure Cdecl wrappers pass self as explicit IntPtr.
            // In both cases the fixed block provides __self for pointer access.
            _requiresFixedBlock = false;
            if (_env.ParentDecl is StructDecl structDecl && structDecl.IsFrozen)
            {
                var typeRecord = _env.TypeDatabase.GetTypeRecordOrThrow(structDecl.SwiftTypeName);
                // Only pure frozen structs (no memory management) need the fixed block
                // Frozen structs with memory management use _payload SafeHandle like non-frozen types
                if (!MarshallingHelpers.RequiresMemoryManagement(typeRecord))
                {
                    // Setters always need the fixed block for pointer-based mutation.
                    // Standalone closure Cdecl wrappers, @_cdecl method wrappers, and native thunks
                    // need it only for instance methods (static methods have no self parameter to pin).
                    _requiresFixedBlock = MarshallingHelpers.MethodIsSetter(_env.MethodDecl)
                        || (_env.MethodDecl.UsesFreeFunctionWrapper && _requiresSwiftSelf)
                        || (_env.MethodDecl.UsesCdeclMethodWrapper && _requiresSwiftSelf)
                        || (_env.MethodDecl.UsesNativeThunk && _requiresSwiftSelf);
                }
            }

            _asyncHarness = new AsyncHarnessEmitter(
                _env,
                _wrapperSignature,
                _pInvokeSignature,
                useTypedErrorCallback,
                typedThrowsSwiftErrorType,
                typedThrowsCSharpErrorType,
                typedErrorTransfersOwnershipAsync,
                typedErrorRequiresVwtDestroyAsync,
                typedErrorIsClassDirectAsync,
                _emissionContext,
                this);

            // Build the sync method plan
            var builder = new MethodMarshalPlanBuilder(
                _env, _genericContext, _wrapperSignature, _pInvokeSignature,
                _requiresIndirectResult, _requiresSwiftSelf, _requiresSwiftError,
                _requiresSwiftAsync, _requiresFixedBlock,
                IsProtocolAvailableForConstraint,
                ErrorRegistryHelperEmitter.GetSyncDispatchHelperReference(
                    _env.MethodDecl.ModuleDecl?.Name, _emissionContext));
            _syncPlan = builder.BuildSyncPlan();
            _needsUnsafeBody = _syncPlan.RequiresUnsafe;

            // CdeclFrozenStruct params (and an inout simple enum's buffer) use stackalloc + byte*,
            // which require unsafe context
            if (_env.MethodDecl.CSSignature.Skip(1).Any(arg =>
                    ClassifyCdeclInoutSimpleEnum(arg, _env, out _) == CdeclInoutSimpleEnum.Buffer)
                || _env.MethodDecl.CSSignature.Skip(1).Any(arg =>
                    WrapperValidation.PassesFrozenStructByAddress(arg, _env) &&
                    !_env.BoundGenericsHandler.IsBoundGeneric(arg) &&
                    !_env.ClosureHandler.IsClosure(arg) &&
                    !MarshallingHelpers.IsConvertibleType(arg.SwiftTypeSpec) &&
                    !_env.TypeConversionHandler.HasNativeTypeRemapping(arg.SwiftTypeSpec)))
            {
                _needsUnsafeBody = true;
            }

            // @_cdecl buffer-marshallable tuple params use stackalloc + pointer casts which require
            // unsafe context (primitive-by-value and/or class-handle elements).
            if (_env.MethodDecl.UsesCdeclWrapper &&
                _env.MethodDecl.CSSignature.Skip(1).Any(arg =>
                    _env.TupleHandler.IsTuple(arg) &&
                    _env.TupleHandler.GetTupleTypeSpec(arg) is TupleTypeSpec tts &&
                    _env.TupleHandler.IsCdeclBufferMarshallableTuple(tts)))
            {
                _needsUnsafeBody = true;
            }

            // @_cdecl existential params use Unsafe.AsPointer which requires unsafe context
            if (_env.MethodDecl.UsesCdeclWrapper &&
                _env.MethodDecl.CSSignature.Skip(1).Any(arg =>
                    _env.ExistentialHandler.IsExistential(arg.SwiftTypeSpec)))
            {
                _needsUnsafeBody = true;
            }

            // UnsafeRawBufferPointer / UnsafeMutableRawBufferPointer params pin via
            // `fixed (byte* p = span)` which requires unsafe. Both variants follow the same
            // emission shape; only the public C# parameter type and the Swift-side
            // reconstruction differ — see CdeclParamMapper.
            if (_env.MethodDecl.CSSignature.Skip(1).Any(arg =>
                    MarshallingHelpers.IsAnyUnsafeRawBufferPointer(arg.SwiftTypeSpec)))
            {
                _needsUnsafeBody = true;
            }
        }

        /// <summary>
        /// True when this async method has at least one parameter whose marshalling produces
        /// a Swift container (<c>SwiftArray&lt;T&gt;</c>, <c>SwiftSet&lt;T&gt;</c>,
        /// <c>SwiftDictionary&lt;K,V&gt;</c>) that the @_cdecl wrapper reads via
        /// <c>UnsafeRawPointer</c>. The container's <c>using var</c> would otherwise dispose
        /// the buffer when the foreground async wrapper returns <c>tcs.Task</c> — before the
        /// Swift continuation has finished reading the buffer on its own thread.
        ///
        /// Drives the emission of <c>AsyncDeferredDisposeList _asyncDeferredList</c> in the
        /// holder array and the corresponding <c>_asyncDeferredList.Items.Add(paramSwift)</c>
        /// hand-off in <see cref="WrapperEmitter.Marshalling"/>'s
        /// <c>TryEmitParameterConversionViaProjection</c>.
        /// </summary>
        internal bool RequiresAsyncDeferredDisposeList()
        {
            if (!_requiresSwiftAsync)
                return false;

            // Only @_cdecl wrappers route collection params through RenderWithHandleOverride
            // — the SwiftArray/Set/Dictionary 'using var' lifetime bug only manifests on that
            // path. Other wrapper shapes (witness, protocol-extension) pass containers
            // differently and are not affected here.
            if (!_env.MethodDecl.UsesCdeclWrapper)
                return false;

            return _env.MethodDecl.CSSignature.Skip(1).Any(IsAsyncDeferredDisposeContainerParam);
        }

        /// <summary>
        /// True when <paramref name="p"/> is the kind of parameter whose serialization
        /// container must outlive the foreground async wrapper. See
        /// <see cref="RequiresAsyncDeferredDisposeList"/>.
        /// </summary>
        internal bool IsAsyncDeferredDisposeContainerParam(ArgumentDecl p)
        {
            // Mirror the gates that EmitTypeConversions / TryEmitParameterConversionViaProjection
            // applies. EmitTypeConversions filters only on IsConvertibleType (Array / Set /
            // Dictionary / Optional / String / Date / Data) — it does NOT exclude bound
            // generics. EmitBoundGenericArguments will defer Set<Int> et al to EmitTypeConversions
            // whenever the projection factory can handle them. Excluding bound generics here
            // would silently skip the most common shape (Set<Int>, Array<Int>, …) and emit
            // an undefined `_asyncDeferredList` reference at the marshalling site.
            if (_env.ClosureHandler.IsClosure(p)) return false;
            if (_env.TupleHandler.IsTuple(p)) return false;
            if (_env.ExistentialHandler.IsExistential(p.SwiftTypeSpec)) return false;
            if (!MarshallingHelpers.IsConvertibleType(p.SwiftTypeSpec)) return false;

            var projection = s_projectionFactory.Project(p.SwiftTypeSpec,
                _env.NewProjectionContext(isParameter: true, genericContext: _genericContext, parentTypeDecl: _env.ParentDecl as TypeDecl));
            if (projection == null) return false;
            // ObjC bridge containers don't create a SwiftArray-like 'using var' — they
            // emit `using var {name}NSArray = ...` whose lifetime is foreground-only and
            // matches the NSArray's ObjC ARC handoff to Swift. Out of scope here.
            if (projection.UsesObjCContainerBridge) return false;

            // Match the projection set that TryEmitParameterConversionViaProjection routes
            // to RenderWithHandleOverride at WrapperEmitter.Marshalling.cs ~654.
            return projection is ArrayProjection or SetProjection or DictionaryProjection;
        }

        /// <summary>
        /// Emits the consumer-facing [UnsupportedSwiftType] flag when a parameter degraded to a
        /// fallback (e.g. a PAT existential the resolver could not project to an interface). Shared
        /// by the constructor / ObjC-rooted-constructor / failable-factory emit paths so a degraded
        /// `init(_ a: any P)` carries the same loud marker a degraded method already does — and the
        /// AttributeUsage on UnsupportedSwiftTypeAttribute includes Constructor, so this is valid C#.
        /// EmitAttribute also records the existential degradation onto the emission context for the
        /// per-distinct SWIFTBIND023 diagnostic (dedup-safe alongside RecordExistentialDegradations).
        /// </summary>
        private void EmitFallbackAttribute(CSharpWriter csWriter)
        {
            if (_fallbackInfo.HasValue)
            {
                UnsupportedSwiftTypeSupport.EmitAttribute(csWriter, _fallbackInfo.Value, _emissionContext);
            }
        }

        /// <summary>
        /// True when this member maps to a Swift <c>@MainActor</c>-isolated declaration — either by
        /// its own isolation or inherited from a <c>@MainActor</c> parent type, less a
        /// <c>nonisolated</c> opt-out. A property accessor's backing method reads the isolation the
        /// parser applies to it from its property's facts, the same bits that make its Swift
        /// <c>@_cdecl</c> wrapper <c>@MainActor</c>.
        /// </summary>
        private bool IsMainActorMember
            => WrapperValidation.NeedsMainActorAnnotation(
                   _env.ParentDecl,
                   _env.MethodDecl.IsMainActorIsolated,
                   _env.MethodDecl.IsNonisolated);

        /// <summary>
        /// <see cref="IsMainActorMember"/> for the consumer-facing attribute and remarks. An accessor's
        /// backing method is private and carries neither: <c>PropertyHandler</c> writes them on the
        /// public property.
        /// </summary>
        private bool NeedsMainActorSurfacing
            => !_env.MethodDecl.IsAccessor && IsMainActorMember;

        /// <summary>
        /// Writes the member's doc lines: its symbol-graph doc comment and, for a
        /// <c>@MainActor</c>-isolated member, the isolation <c>&lt;remarks&gt;</c>. Must run before the
        /// member's first attribute, including the fallback marker and anything injected later at a
        /// pre-signature checkpoint: a doc comment written after an attribute documents nothing
        /// (CS1587). Accessor backing methods carry no docs; their property surfaces them. The param
        /// tags name the wrapper signature's parameters, which every declaration this emitter writes
        /// renders from, plus the synthetic trailing token or <c>out</c> result the caller names.
        /// </summary>
        private void EmitMemberDocumentation(
            CSharpWriter csWriter, bool isConstructor = false, string? failableResultName = null, bool includeMainActorRemarks = true,
            string? cancellationTokenName = null)
        {
            if (!_env.MethodDecl.IsAccessor)
                XmlDocCommentEmitter.EmitMethodDocComment(
                    csWriter, _env.MethodDecl, _wrapperSignature.Parameters.Select(p => p.Name).ToList(),
                    isConstructor, cancellationTokenName, failableResultName);
            if (includeMainActorRemarks && NeedsMainActorSurfacing)
                TypeAnnotationHelper.EmitSwiftMainActorMemberRemarks(csWriter);
        }

        /// <summary>
        /// Emits the <c>[SwiftMainActor]</c> marker attribute for a <c>@MainActor</c>-isolated member.
        /// Surfaced per-member (in addition to any type-level attribute) so the requirement is visible
        /// via reflection; <see cref="EmitMemberDocumentation"/> writes the matching remark. Must run
        /// with the member's other attributes, before its signature.
        /// </summary>
        private void EmitMainActorMemberAttribute(CSharpWriter csWriter)
        {
            if (!NeedsMainActorSurfacing)
                return;
            TypeAnnotationHelper.EmitSwiftMainActorMemberAttribute(csWriter);
        }

        /// <summary>
        /// Emits the Debug-only main-thread guard as the first statement of a <c>@MainActor</c>-isolated
        /// member's body, a property accessor's backing method included: the public property calls it
        /// on every read and write. A subscript accessor has none, since the parser records no
        /// isolation of a subscript's own and so cannot tell a <c>nonisolated</c> one apart. Compiled
        /// out in Release (<c>[Conditional("DEBUG")]</c>), so it is purely a development-time check
        /// and changes no release output. Must run immediately after the opening brace.
        /// </summary>
        private void EmitMainActorGuard(CSharpWriter csWriter)
        {
            if (!IsMainActorMember || _env.MethodDecl.BacksSubscript)
                return;
            csWriter.WriteLine("global::Swift.Runtime.MainActorGuard.AssertMainThread();");
        }

        /// <summary>
        /// Emits the constructor wrapper.
        /// </summary>
        /// <param name="writer">The IndentedTextWriter instance.</param>
        internal void EmitConstructor(CSharpWriter csWriter)
        {
            bool isObjCRooted = _env.ParentDecl is ClassDecl cd && cd.IsObjCRooted;

            if (isObjCRooted)
            {
                EmitObjCRootedConstructor(csWriter);
                return;
            }

            EmitConstructorCore(csWriter);
        }

        /// <summary>
        /// The non-ObjC-rooted constructor body. Shared verbatim with the static-factory recovery for a
        /// label-colliding initializer (<see cref="EmitInitFactory"/>): the marshalling, the call and the
        /// cleanup are identical, and only the declaration line and the terminal — an instance-field write
        /// versus a returned local — differ, which the three factory-aware hooks below handle.
        /// </summary>
        private void EmitConstructorCore(CSharpWriter csWriter)
        {
            bool isGeneric = _env.MethodDecl.IsGeneric;
            bool hasClosures = _env.MethodDecl.CSSignature.Skip(1).Any(_env.ClosureHandler.IsClosure);
            bool needsTryFinally = isGeneric || hasClosures || HasExistentialHeapAllocations || HasCdeclTupleClassKeepAlive;

            // Emit closure callbacks and error helper P/Invokes before constructor body
            EmitErrorHelperPInvokes(csWriter);
            if (hasClosures)
            {
                EmitClosureCallbacks(csWriter);
            }

            EmitMemberDocumentation(csWriter, isConstructor: true);
            EmitFallbackAttribute(csWriter);
            // Capture ahead of the attributes and signature so a CONSUME-degraded parameter — discovered
            // only once the body's marshalling has been emitted — can still have its marker injected in
            // front of them. Same contract as the method path.
            var preSignatureCheckpoint = csWriter.Checkpoint();
            AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, _env.MethodDecl, _env.ParentDecl, emitObsolete: false);
            EmitSafetyObsolete(csWriter);
            EmitMainActorMemberAttribute(csWriter);
            EmitSignatureConstructor(csWriter);
            // ABI floor, same contract as the method path: capture the body start so a constructor with
            // no ABI-correct call route can have its call replaced by a throw once the body has been
            // emitted (emitting first, then rolling back the TEXT, keeps every emit-time counter and
            // side table balanced — skipping the emission outright would not).
            var abiFloorBodyCheckpoint = csWriter.Checkpoint();
            EmitBodyStart(csWriter);
            EmitAvailabilityGuard(csWriter);
            EmitMainActorGuard(csWriter);
            EmitUnsafeBlockStart(csWriter);
            EmitMarshallingBaseAliases(csWriter);
            EmitNonCopyableArgumentPreflight(csWriter);
            EmitSafeHandleAddRef(csWriter);

            // Declare variables (SwiftError, TypeMetadata, payloads, GCHandles).
            // Always emit — SwiftError 'ref' requires pre-declaration even without try-finally.
            EmitDeclarationsForAllocations(csWriter);
            EmitExistentialHeapDeclarations(csWriter);
            EmitInitFactoryResultDeclaration(csWriter);
            EmitConventionCSlotSaveDeclarations(csWriter, needsTryFinally);

            if (needsTryFinally)
            {
                EmitTryBlockStart(csWriter);
            }

            EmitSwiftSelf(csWriter);

            // For generic constructors, marshal generic arguments and get witness tables
            if (isGeneric)
            {
                EmitGenericArguments(csWriter);
            }

            EmitBoundGenericArguments(csWriter);
            EmitClosureMarshalling(csWriter);
            EmitTypeConversions(csWriter);
            EmitCdeclFrozenStructMarshalling(csWriter);
            EmitExistentialContainerMarshalling(csWriter);
            EmitConsumedArgumentHandOvers(csWriter);

            if (isGeneric)
            {
                EmitProtocolWitnessTables(csWriter);
            }

            // The result storage is allocated after every argument conversion, next to the call: a
            // conversion that throws (a null string, an unconvertible existential) would otherwise leave
            // storage that holds no value, which a handle's finalizer destroys or a raw buffer leaks.
            EmitIndirectResultArgumentPreflight(csWriter);
            EmitIndirectResultConstructor(csWriter);
            EmitArrayOwnershipRetain(csWriter);
            EmitStringInoutWritebackScopeStart(csWriter);
            EmitRawBufferFixedStart(csWriter);
            var payloadWrittenFlag = EmitUnwrittenPayloadGuardStart(csWriter);
            EmitPInvokeCall(csWriter);
            EmitPayloadWritten(csWriter, payloadWrittenFlag);
            EmitConsumedNonCopyableParamCleanup(csWriter);
            EmitInConventionOptionalCleanup(csWriter);
            EmitObjCExistentialConformerKeepAlive(csWriter);
            EmitGenericInoutWritebackThenSwiftError(csWriter, releaseUnreadResult: true, releaseUninitializedResult: true);
            EmitReturnConstructor(csWriter);
            EmitUnwrittenPayloadGuardEnd(csWriter, payloadWrittenFlag);
            EmitRawBufferFixedEnd(csWriter);
            EmitDisposeScopeRegistration(csWriter);
            // Last: Swift reaches the C# overrides only once the generated constructor is done.
            // A consumer constructor's own body still runs after it, as after a C# base
            // constructor that calls a virtual member.
            if (_overrideDispatchConstructor)
                csWriter.WriteLine(ClassOverrideBridge.ActivationStatement);
            EmitInitFactoryReturn(csWriter);
            EmitStringInoutWritebackScopeEnd(csWriter);

            // Add cleanup in finally block for generics and closures
            if (needsTryFinally)
            {
                EmitTryBlockEnd(csWriter);
                EmitFinally(csWriter);
            }

            EmitUnsafeBlockEnd(csWriter);
            EmitBodyEnd(csWriter);
            AssertRawBufferFixedDepthZero();
            ApplyAbiFloorTombstone(csWriter, abiFloorBodyCheckpoint);
            InjectConsumeDegradedMarker(csWriter, preSignatureCheckpoint);
        }

        /// <summary>
        /// Emits a constructor for ObjC-rooted classes using the static helper pattern.
        /// The P/Invoke call happens inside a static CreateSwiftInstance_... method that
        /// returns NativeHandle. The constructor chains to base(NativeHandle) and calls
        /// DangerousRelease() to balance NSObject's retain.
        /// </summary>
        private void EmitObjCRootedConstructor(CSharpWriter csWriter)
        {
            EmitObjCRootedStaticHelper(csWriter);

            // Now emit the public constructor that calls the helper
            EmitMemberDocumentation(csWriter, isConstructor: true);
            EmitFallbackAttribute(csWriter);
            // The marshalling that discovers a CONSUME degrade ran in the static helper above, but the
            // member a consumer names is this public constructor — so the marker is captured around it,
            // not the helper.
            var preSignatureCheckpoint = csWriter.Checkpoint();
            AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, _env.MethodDecl, _env.ParentDecl, emitObsolete: false);
            EmitSafetyObsolete(csWriter);
            EmitMainActorMemberAttribute(csWriter);
            EmitSignatureConstructor(csWriter);
            EmitBodyStart(csWriter);
            // No main-thread guard here: the Swift init already ran inside the static helper called
            // from `: base(helper(...))` above, so the guard lives at the top of that helper instead.
            EmitReturnConstructor(csWriter); // Emits DangerousRelease()
            EmitBodyEnd(csWriter);
            AssertRawBufferFixedDepthZero();
            InjectConsumeDegradedMarker(csWriter, preSignatureCheckpoint);
        }

        /// <summary>
        /// Emits the ObjC-rooted <c>CreateSwiftInstance_…</c> static helper — the whole P/Invoke call
        /// sequence, ending in an <c>ObjCRuntime.NativeHandle</c>. Both the public constructor (which
        /// invokes it from its <c>: base(...)</c> initializer) and the static-factory recovery for a
        /// label-colliding initializer are thin tails on top of it.
        /// </summary>
        private void EmitObjCRootedStaticHelper(CSharpWriter csWriter)
        {
            bool isGeneric = _env.MethodDecl.IsGeneric;
            bool hasClosures = _env.MethodDecl.CSSignature.Skip(1).Any(_env.ClosureHandler.IsClosure);
            bool needsTryFinally = isGeneric || hasClosures || HasExistentialHeapAllocations || HasCdeclTupleClassKeepAlive;

            // Emit closure callbacks and error helper P/Invokes before constructor
            EmitErrorHelperPInvokes(csWriter);
            if (hasClosures)
            {
                EmitClosureCallbacks(csWriter);
            }

            // Emit the static helper method first
            var helperName = $"CreateSwiftInstance_{NameProvider.GetPInvokeName(_env.EmissionSymbol, (MethodDecl)_env.MethodDecl)}";
            var helperParams = _wrapperSignature.ParametersString();
            csWriter.WriteLine($"private static unsafe ObjCRuntime.NativeHandle {helperName}({helperParams})");
            // ABI floor: the Swift init runs inside this helper, which the public constructor invokes from
            // its `: base(helper(...))` initializer — so replacing the HELPER's body is what makes an
            // ObjC-rooted constructor with no ABI-correct call route throw instead of fault. Capture the
            // helper's body start (the checkpoint sits ahead of its opening brace, which the replacement
            // body re-emits).
            var abiFloorHelperBodyCheckpoint = csWriter.Checkpoint();
            csWriter.WriteLine("{");
            csWriter.Indent++;

            EmitMarshallingBaseAliases(csWriter);
            EmitNonCopyableArgumentPreflight(csWriter);

            // The Swift init runs in this helper (the public constructor calls it from `: base(...)`),
            // so the availability guard must sit at the top of the helper, ahead of the P/Invoke.
            EmitAvailabilityGuard(csWriter);

            // For an ObjC-rooted @MainActor initializer the Swift init runs in THIS helper, which the
            // public constructor invokes from its `: base(helper(...))` initializer — i.e. before the
            // constructor body executes. The main-thread guard must therefore sit at the top of the
            // helper (ahead of the P/Invoke), not in the constructor body, or it would assert only
            // after the off-main-thread Swift init had already run.
            EmitMainActorGuard(csWriter);

            // The helper body contains the full P/Invoke call sequence
            EmitSafeHandleAddRef(csWriter);
            EmitBoundGenericArguments(csWriter);

            // Declare variables (SwiftError, GCHandles, etc.) before use.
            // Always emit — SwiftError 'ref' requires pre-declaration even without try-finally.
            EmitDeclarationsForAllocations(csWriter);
            EmitExistentialHeapDeclarations(csWriter);
            EmitConventionCSlotSaveDeclarations(csWriter, needsTryFinally);

            // Argument marshalling allocates what the finally releases (GCHandles, existential
            // buffers) and installs each C callback's delegate in its slot, which the finally
            // restores, so it runs inside the try as on the other constructor and method paths.
            if (needsTryFinally)
            {
                EmitTryBlockStart(csWriter);
            }

            EmitClosureMarshalling(csWriter);
            EmitTypeConversions(csWriter);
            EmitCdeclFrozenStructMarshalling(csWriter);
            EmitExistentialContainerMarshalling(csWriter);
            EmitConsumedArgumentHandOvers(csWriter);

            if (isGeneric)
            {
                EmitGenericArguments(csWriter);
                EmitProtocolWitnessTables(csWriter);
            }

            EmitStringInoutWritebackScopeStart(csWriter, tracksUnadoptedObjCResult: true);
            if (_requiresIndirectResult)
            {
                // Non-frozen struct constructors: result goes into buf via SwiftIndirectResult or IntPtr
                csWriter.WriteLine("IntPtr* buf = stackalloc IntPtr[1];");
                if (_env.MethodDecl.UsesCdeclConstructorWrapper)
                    csWriter.WriteLine($"var {ResultPtrName} = (IntPtr)buf;");
                else
                    csWriter.WriteLine($"var {SwiftIndirectResultName} = new SwiftIndirectResult(buf);");
                EmitRawBufferFixedStart(csWriter);
                EmitPInvokeCall(csWriter);
                EmitConsumedNonCopyableParamCleanup(csWriter);
                EmitInConventionOptionalCleanup(csWriter);
                EmitObjCExistentialConformerKeepAlive(csWriter);
                // Swift's write to a generic `inout` reaches the caller through the helper's own
                // `ref` parameter. The instance in the buffer is still unread, so a write-back that
                // throws releases it, and raises Swift's error instead when Swift threw.
                EmitGenericInoutWritebackThenSwiftError(csWriter, releaseUnreadResult: true,
                    unreadResultRelease: "if (*buf != IntPtr.Zero) global::Swift.Runtime.Arc.UnknownObjectRelease(*buf);");
                csWriter.WriteLine("if (*buf == IntPtr.Zero)");
                csWriter.Indent++;
                csWriter.WriteLine("throw new InvalidOperationException(\"Swift initializer returned null.\");");
                csWriter.Indent--;
                if (_stringInoutUnadoptedObjCResultName != null)
                    csWriter.WriteLine($"{_stringInoutUnadoptedObjCResultName} = (IntPtr)*buf;");
                csWriter.WriteLine("return new ObjCRuntime.NativeHandle(*buf);");
                EmitRawBufferFixedEnd(csWriter);
            }
            else
            {
                // Class constructors: P/Invoke returns IntPtr directly (pointer in register)
                EmitRawBufferFixedStart(csWriter);
                EmitPInvokeCall(csWriter);
                EmitConsumedNonCopyableParamCleanup(csWriter);
                EmitInConventionOptionalCleanup(csWriter);
                EmitObjCExistentialConformerKeepAlive(csWriter);
                // The returned instance is still unread (the base constructor adopts it only after
                // the helper returns), so a generic `inout` write-back that throws releases it, and
                // raises Swift's error instead when Swift threw.
                EmitGenericInoutWritebackThenSwiftError(csWriter, releaseUnreadResult: true);
                csWriter.WriteLine($"if ({ReturnLocalName} == IntPtr.Zero)");
                csWriter.Indent++;
                csWriter.WriteLine("throw new InvalidOperationException(\"Swift initializer returned null.\");");
                csWriter.Indent--;
                if (_stringInoutUnadoptedObjCResultName != null)
                    csWriter.WriteLine($"{_stringInoutUnadoptedObjCResultName} = {ReturnLocalName};");
                csWriter.WriteLine($"return new ObjCRuntime.NativeHandle({ReturnLocalName});");
                EmitRawBufferFixedEnd(csWriter);
            }

            EmitStringInoutWritebackScopeEnd(csWriter);
            if (needsTryFinally)
            {
                EmitTryBlockEnd(csWriter);
                EmitFinally(csWriter);
            }

            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();
            ApplyAbiFloorTombstone(csWriter, abiFloorHelperBodyCheckpoint);
        }

        /// <summary>
        /// Emits the method wrapper.
        /// </summary>
        /// <param name="writer">The IndentedTextWriter instance.</param>
        internal void EmitMethod(CSharpWriter csWriter, SwiftWriter swiftWriter)
        {
            _asyncHarness.EmitAsyncWrapper(csWriter);
            EmitErrorHelperPInvokes(csWriter);
            EmitClosureCallbacks(csWriter);
            EmitClosureReturnInvokeThunkHelper(csWriter);
            // The signature this method writes appends a CancellationToken to an async member.
            EmitMemberDocumentation(csWriter, cancellationTokenName: _requiresSwiftAsync ? CancellationTokenName : null);
            if (_fallbackInfo.HasValue)
            {
                UnsupportedSwiftTypeSupport.EmitAttribute(csWriter, _fallbackInfo.Value, _emissionContext);
            }
            // Checkpoint BEFORE the member's attributes and signature. When a member produce-throws
            // because its {Protocol}Proxy was suppressed, its read must fail at COMPILE time (SB0006
            // [Obsolete(error:true)]), not silently at runtime — but that is only known after the body
            // is (attempted to be) emitted, by which point the signature (and, for async, the faulting
            // body) is already written and cannot be re-emitted without duplicating its Swift side. So
            // we capture the emitted member text, roll back to here, emit the marker, and restore the
            // text verbatim ahead of it.
            var preSignatureCheckpoint = csWriter.Checkpoint();
            AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, _env.MethodDecl, _env.ParentDecl, emitObsolete: false);
            EmitSafetyObsolete(csWriter);
            EmitMainActorMemberAttribute(csWriter);
            EmitReturnTypeOriginalSwiftType(csWriter);
            EmitSignatureMethod(csWriter);
            // PRODUCE-path proxy gate (method body). A return/marshalling construction may attempt
            // `new {Proxy}(…)` for a proxy whose EveryProtocol conformance was suppressed. The
            // signature and any [return: OriginalSwiftType] attribute are already written; checkpoint
            // here so the recovery keeps them (and the caller-emitted P/Invoke) and replaces ONLY the
            // body with a throw stub — byte-equivalent to the retired CoGater's body rewrite. CONSUME
            // references never reach this catch: they drop their wrap fallback locally and the member
            // emits normally.
            var proxyBodyCheckpoint = csWriter.Checkpoint();
            bool produceThrew = false;
            try
            {
                EmitMethodBody(csWriter, swiftWriter);
                // The async existential-return arm faults the awaiting Task in-body (preserving its
                // carrier release + Task lifecycle) rather than throwing up here, so it signals via the
                // env flag instead of the catch below.
                if (_env.AsyncReturnProxySuppressed)
                    produceThrew = true;
            }
            catch (SuppressedProxyReferenceException ex)
            {
                csWriter.RollbackTo(proxyBodyCheckpoint);
                EmitProxySuppressedThrowBody(csWriter);
                // Persist the per-member decline as a classified skip (not a silent throw stub). This is
                // the sole boundary for method-path degraded members, including scalar property/subscript
                // accessors that restub here rather than in their own handler.
                SuppressedProxyReporting.Record(_env.MethodDecl, SuppressedProxyReporting.Site.ProduceThrow, ex.ProxyClassName);
                produceThrew = true;
            }
            // ABI floor. A member that reached the direct-CallConvSwift path with a non-blittable P/Invoke
            // signature has no call route the Swift calling convention can carry: invoking it faults the
            // process rather than throwing, which no consumer can defend against and no compile gate can
            // see. Replace the call with a throw at the SAME body checkpoint the suppressed-proxy recovery
            // uses, so the attributes (including the SB0001 marker the signature emitter already wrote from
            // this same predicate), the signature and the caller's P/Invoke are preserved byte-for-byte and
            // only the body changes. The suppressed-proxy path already throws for its own reason and adds an
            // error-level marker on top, so it wins when both apply.
            if (!produceThrew)
            {
                _primaryBodyReplaced = ApplyAbiFloorTombstone(csWriter, proxyBodyCheckpoint);
            }
            if (produceThrew)
            {
                _primaryBodyReplaced = true;
                if (_env.MethodDecl.IsAccessor)
                {
                    // A synthesized property/subscript accessor (`{Name}_Get()`): do NOT poison it — the
                    // public getter delegates to it via `get => Name_Get();` and an [Obsolete(error:true)]
                    // accessor would fail that generated delegation to compile. Record it so the PUBLIC
                    // getter (emitted later, in the property/subscript handler) carries the SB0006 marker.
                    _emissionContext?.RecordAccessorProduceThrow(_env.MethodDecl);
                }
                else
                {
                    // Public method (including the async faulting-Task arm): inject the SB0006 marker
                    // ahead of the already-written attributes + signature + body.
                    var capturedMember = csWriter.RollbackToAndCapture(preSignatureCheckpoint);
                    capturedMember = RemoveObsoleteAttributeLines(capturedMember);
                    // The warning-level marker the signature emitter wrote is gone from the emitted
                    // member, so its report row has to go too — otherwise the report names an
                    // attribute nothing in the binding carries. The error-level path records its own.
                    ReportCollector.WithdrawMemberSafetyMarked(
                        _env.MethodDecl, _env.MethodDecl.ParentDecl, _env.CSharpMethodName);
                    EmitSuppressedProxyReadPoison(csWriter);
                    csWriter.AppendCaptured(capturedMember);
                    _emissionContext?.RecordMethodProduceThrow(_env.MethodDecl);
                }
            }
            else
            {
                // The return did NOT produce-throw (that path took the SB0006 error branch above, which
                // subsumes this warning), so a CONSUME-degraded parameter still deserves its own marker.
                InjectConsumeDegradedMarker(csWriter, preSignatureCheckpoint);
            }
        }

        /// <summary>
        /// Injects the warning-level SB0008 marker ahead of an already-written member when that member
        /// marshalled a C#→Swift existential whose <c>{Protocol}Proxy</c> was suppressed — i.e. a
        /// C#-authored conformer passed to it silently never fires. The degrade is only known after the
        /// body has been emitted (the marshalling emitters record it as they go), by which point the
        /// signature is already written, so the member text is captured, the marker emitted, and the text
        /// restored verbatim ahead of it — the same capture/re-append the error-level SB0006 path uses.
        ///
        /// Shared by every member kind that can carry a consume-degraded parameter — plain methods,
        /// constructors, ObjC-rooted constructors and failable factories — so the marker cannot be present
        /// on one member kind and silently absent on another with the identical parameter list.
        ///
        /// Warning-level does NOT need the <see cref="RemoveObsoleteAttributeLines"/> dance (a build warning
        /// cannot break generated delegation), but <c>[Obsolete]</c> is <c>AllowMultiple=false</c>: if an
        /// earlier emitter already wrote a warning-level marker (SB0001/SB0002/deprecation), leave it —
        /// adding a second <c>[Obsolete]</c> would not compile, and the existing one already forces consumer
        /// attention. The report row is recorded independently at each consume site, so skipping the marker
        /// here loses only the in-source signal, never the persisted diagnostic.
        ///
        /// Property/subscript accessors are excluded: their public surface is emitted by their own handler,
        /// not here, so a marker on the synthesized accessor would land on a member no consumer names.
        ///
        /// Being the last step of every such member, it also records the <c>[Obsolete]</c> line the member
        /// finally carries, which the convenience forwarders calling the member copy.
        /// </summary>
        private void InjectConsumeDegradedMarker(
            CSharpWriter csWriter, BufferedSourceWriter.WriterCheckpoint preSignatureCheckpoint)
        {
            if (_env.MethodDecl.IsAccessor)
                return;

            if (_emissionContext?.WasConsumeDegradedMember(_env.MethodDecl) == true)
            {
                var capturedMember = csWriter.RollbackToAndCapture(preSignatureCheckpoint);
                if (!ContainsObsoleteAttributeLine(capturedMember))
                    EmitConsumeDegradedWarning(csWriter);
                csWriter.AppendCaptured(capturedMember);
            }

            // Every marker this member can carry is settled by now, so record the one it has for the
            // convenience forwarders that call it (see ModuleEmissionContext.RecordEmittedObsoleteAttribute).
            if (_emissionContext != null && FindMemberObsoleteAttribute(csWriter.TextSince(preSignatureCheckpoint)) is { } attribute)
                _emissionContext.RecordEmittedObsoleteAttribute(_env.MethodDecl, attribute);
        }

        /// <summary>
        /// The <c>[Obsolete]</c> line among the attributes that open <paramref name="memberText"/>, or
        /// null. Only the leading attribute and comment lines are read, so an attribute inside the
        /// member's body is never mistaken for the member's own.
        /// </summary>
        internal static string? FindMemberObsoleteAttribute(string memberText)
        {
            foreach (var rawLine in memberText.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
                    continue;
                if (!line.StartsWith("[", StringComparison.Ordinal))
                    return null;
                if (line.StartsWith("[Obsolete(", StringComparison.Ordinal) || line == "[Obsolete]")
                    return line;
            }
            return null;
        }

        /// <summary>
        /// True if <paramref name="memberText"/> already carries a single-line <c>[Obsolete(…)]</c> attribute.
        /// A warning-level consume-degrade marker must not be added on top of one (<c>[Obsolete]</c> is
        /// <c>AllowMultiple=false</c>), so this gates the SB0008 injection the way
        /// <see cref="RemoveObsoleteAttributeLines"/> resolves the same collision for the error-level path.
        /// </summary>
        private static bool ContainsObsoleteAttributeLine(string memberText) =>
            memberText.Split('\n').Any(line => line.TrimStart().StartsWith("[Obsolete(", StringComparison.Ordinal));

        /// <summary>
        /// Drops any single-line <c>[Obsolete(…)]</c> attribute from an emitted member's captured text.
        /// <c>[Obsolete]</c> is <c>AllowMultiple=false</c>, so the SB0006 error marker cannot coexist with
        /// a warning-level one (SB0001/SB0002 or a deprecation) that <see cref="EmitSafetyObsolete"/> may
        /// have written — and the error marker strictly subsumes it (the member cannot be used at all).
        /// Each such attribute is emitted as one physical line, so line-level removal is exact.
        /// </summary>
        private static string RemoveObsoleteAttributeLines(string memberText)
        {
            var kept = memberText
                .Split('\n')
                .Where(line => !line.TrimStart().StartsWith("[Obsolete(", StringComparison.Ordinal));
            return string.Join("\n", kept);
        }

        /// <summary>
        /// Emits the method body (everything after the public signature). Extracted so the PRODUCE-path
        /// proxy gate in <see cref="EmitMethod"/> can wrap it in a single checkpoint/try and replace it
        /// wholesale via <see cref="EmitProxySuppressedThrowBody"/> on a suppressed-proxy throw.
        /// </summary>
        private void EmitMethodBody(CSharpWriter csWriter, SwiftWriter swiftWriter)
        {
            EmitBodyStart(csWriter);
            EmitAvailabilityGuard(csWriter);
            EmitMainActorGuard(csWriter);
            EmitUnsafeBlockStart(csWriter);
            EmitMarshallingBaseAliases(csWriter);
            EmitNonCopyableArgumentPreflight(csWriter);
            EmitConsumedNonCopyableSelfGuard(csWriter);
            // Existential heap variables (`void* xHeap = null;`) must precede EmitAsync.
            // For async methods, EmitAsync opens an outer `try {` whose closing brace is
            // written later by EmitReturnMethod, and the matching `finally { Free(xHeap); }`
            // is written by EmitFinally AFTER that close — so the declarations have to live
            // at the outer scope, not inside the async try, to remain reachable in the
            // trailing finally (CS0103 otherwise). Sync methods are unaffected — the decls
            // still sit above their try-finally block.
            EmitExistentialHeapDeclarations(csWriter);
            // Save the @convention(c) [ThreadStatic] slot occupant before the call. Like the existential
            // heap declarations above, this must precede EmitAsync so the local stays at the outer scope
            // and remains reachable in the trailing finally (where the slot is restored) for async methods.
            EmitConventionCSlotSaveDeclarations(csWriter, NeedsTryFinallyForMethod());
            // Same scope hazard as the existential heaps above, for the closure GCHandle locals:
            // EmitAsync opens the foreground try and EmitReturnMethod writes its catch, which frees
            // any handle whose ownership never crossed into the Swift wrapper. Declared inside that
            // try they would be unreachable from the catch (CS0103).
            if (_requiresSwiftAsync)
                EmitClosureHandleDeclarations(csWriter);
            EmitAsync(csWriter, swiftWriter);
            EmitOpaqueReturnWrapper(swiftWriter);
            EmitTypedErrorExtractor(swiftWriter);
            EmitSafeHandleAddRef(csWriter);

            EmitDeclarationsForAllocations(csWriter);
            EmitCdeclPayloadDeclaration(csWriter);

            bool needsTryFinally = NeedsTryFinallyForMethod();
            if (needsTryFinally)
                EmitTryBlockStart(csWriter);
            EmitFixedBlockStart(csWriter);

            EmitSwiftSelf(csWriter);
            EmitIndirectResultMethod(csWriter);
            EmitGenericArguments(csWriter);
            EmitBoundGenericArguments(csWriter);
            EmitClosureMarshalling(csWriter);
            EmitTypeConversions(csWriter);
            EmitCdeclFrozenStructMarshalling(csWriter);
            EmitExistentialContainerMarshalling(csWriter);
            EmitConsumedArgumentHandOvers(csWriter);
            EmitProtocolWitnessTables(csWriter);
            EmitOptionalReturnBuffer(csWriter);
            EmitStringInoutWritebackScopeStart(csWriter);
            EmitRawBufferFixedStart(csWriter);
            EmitPInvokeCall(csWriter);
            EmitMethodLevelGenericRefusal(csWriter);
            EmitCdeclResultLiveMarker(csWriter);
            EmitConsumedNonCopyableParamCleanup(csWriter);
            EmitConsumedNonCopyableSelfCleanup(csWriter);
            EmitInConventionOptionalCleanup(csWriter);
            EmitObjCExistentialConformerKeepAlive(csWriter);
            EmitGenericInoutWritebackThenSwiftError(csWriter, releaseUnreadResult: true);
            EmitReturnMethod(csWriter);
            EmitRawBufferFixedEnd(csWriter);

            EmitStringInoutWritebackScopeEnd(csWriter);
            EmitFixedBlockEnd(csWriter);
            if (needsTryFinally)
            {
                EmitTryBlockEnd(csWriter);
                EmitFinally(csWriter);
            }
            EmitUnsafeBlockEnd(csWriter);
            EmitBodyEnd(csWriter);
            AssertRawBufferFixedDepthZero();
        }

        /// <summary>
        /// The throw message a PRODUCE-path suppressed-proxy member carries. Kept verbatim from the
        /// retired generate-then-strip body rewrite so emit-time output matches byte-for-byte.
        /// </summary>
        internal const string ProxySuppressedMessage =
            "Protocol proxy not available: EveryProtocol conformance was not emitted.";

        /// <summary>
        /// DiagnosticId for the compile-time-visible marker on a suppressed-proxy read/return. Distinct
        /// from the warning-only SB0001 (JIT risk) / SB0002 (missing symbol): SB0006 is emitted with
        /// <c>error: true</c>, so any consumer read is a build error, not a silent runtime throw.
        /// </summary>
        internal const string ProxySuppressedDiagnosticId = "SB0006";

        /// <summary>
        /// Consumer-facing text for the SB0006 marker. Explains the read has no value to return and that
        /// a setter, where present, still works — steering the consumer to the assign-only surface.
        /// </summary>
        internal const string ProxySuppressedObsoleteMessage =
            "This member is unavailable: its Swift protocol proxy (the EveryProtocol reverse-dispatch " +
            "conformance) could not be generated, so any read or return can only throw. A setter, where " +
            "the member has one, still works.";

        /// <summary>
        /// Emits the compile-time-visible <c>[Obsolete(..., error: true, DiagnosticId = "SB0006")]</c>
        /// marker in front of a member — or a single accessor — whose read/return can only ever throw
        /// because its <c>{Protocol}Proxy</c> was suppressed. <c>error: true</c> turns any consumer read
        /// into a build error (the throw-stub body stays underneath as a defense-in-depth backstop),
        /// satisfying the policy that "reads always throw" be visible at compile time, never a silent
        /// runtime trap. Works at method level and accessor level alike, unlike
        /// <see cref="EmitSafetyObsolete"/>, which defers accessors to property-level wiring.
        /// </summary>
        internal static void EmitSuppressedProxyReadPoison(CSharpWriter csWriter)
        {
            csWriter.WriteLine(
                $"[Obsolete(\"{UnsupportedSwiftTypeSupport.EscapeStringLiteral(ProxySuppressedObsoleteMessage)}\", " +
                $"true, DiagnosticId = \"{ProxySuppressedDiagnosticId}\", " +
                "UrlFormat = \"https://github.com/justinwojo/swift-dotnet-bindings/wiki/Troubleshooting\")]");
        }

        /// <summary>
        /// DiagnosticId for the compile-time-visible marker on a CONSUME-degraded position (a method
        /// parameter or enum-case payload that accepts an existential whose <c>{Protocol}Proxy</c>
        /// reverse-dispatch conformance was suppressed). Property/subscript setters with the same degrade
        /// deliberately get no SB0008: Swift guarantees a getter alongside every setter, that getter's
        /// produce path already carries the SB0006 error marker for the same suppressed type, and
        /// <c>[Obsolete]</c> is AllowMultiple=false — so the member is never silent and cannot carry both.
        /// Distinct from SB0006 (produce-throw): the surrounding member still works for a
        /// Swift-vended conformer, so this marker is emitted at WARNING level (<c>error: false</c>) — a build
        /// warning steering the consumer, not a build error. SB0007 is reserved, so SB0008 is the next id.
        /// </summary>
        internal const string ProxyConsumeDegradedDiagnosticId = "SB0008";

        /// <summary>
        /// Consumer-facing text for the SB0008 marker. Explains that a C#-authored conformer passed into this
        /// position silently never fires (there is no proxy to marshal it into Swift's reverse-dispatch), while
        /// a value that originated in Swift round-trips correctly — the honest guidance a warning-level
        /// <c>[Obsolete]</c> gives, since C# cannot mark a single parameter position.
        /// </summary>
        internal const string ProxyConsumeDegradedObsoleteMessage =
            "A C#-authored conformer passed here will never be invoked from Swift: this parameter/setter " +
            "accepts an existential whose reverse-dispatch proxy (its EveryProtocol conformance) could not " +
            "be generated, so only a value that originated in Swift round-trips. The member otherwise works.";

        /// <summary>
        /// Emits the warning-level <c>[Obsolete(..., false, DiagnosticId = "SB0008")]</c> marker in front of a
        /// member (or accessor) that has a CONSUME-degraded position. Warning-level (not <c>error: true</c>
        /// like <see cref="EmitSuppressedProxyReadPoison"/>) because the member itself remains callable for a
        /// Swift-vended conformer — the marker is a visible signal that a C#-authored conformer silently
        /// no-fires, not a hard prohibition on the member. Mirrors the SB0006 emit shape so a future refactor
        /// cannot quietly change the id the wiki/troubleshooting docs point to.
        /// </summary>
        internal static void EmitConsumeDegradedWarning(CSharpWriter csWriter)
        {
            csWriter.WriteLine(
                $"[Obsolete(\"{UnsupportedSwiftTypeSupport.EscapeStringLiteral(ProxyConsumeDegradedObsoleteMessage)}\", " +
                $"false, DiagnosticId = \"{ProxyConsumeDegradedDiagnosticId}\", " +
                "UrlFormat = \"https://github.com/justinwojo/swift-dotnet-bindings/wiki/Troubleshooting\")]");
        }

        /// <summary>
        /// Body replacement for a member whose PRODUCE-path proxy construction was suppressed. The
        /// signature (and any <c>[return: OriginalSwiftType]</c> attribute) is already written and the
        /// caller still emits the P/Invoke, so only the body is replaced — a public throw stub matching
        /// the retired CoGater's rewrite. Uses <see cref="EmitBodyStart"/>/<see cref="EmitBodyEnd"/> so
        /// the brace framing and trailing blank line match a normally-emitted body.
        /// </summary>
        private void EmitProxySuppressedThrowBody(CSharpWriter csWriter)
        {
            EmitBodyStart(csWriter);
            csWriter.WriteLine($"throw new NotSupportedException(\"{ProxySuppressedMessage}\");");
            EmitBodyEnd(csWriter);
        }

        /// <summary>
        /// The throw message carried by a member with no ABI-correct call route — the Swift declaration, or
        /// the type declaring it, is module-internal, so no @_cdecl wrapper can name it, and the
        /// direct-CallConvSwift fallback it is left with carries a signature the calling convention cannot
        /// deliver. Self-describing on purpose: the consumer sees why the call cannot exist without having
        /// to correlate the throw with the [Obsolete] text.
        /// </summary>
        internal const string UnmitigatedAbiMessage =
            "This member has no ABI-correct call path: it — or the Swift type declaring it — is internal " +
            "to its Swift module, so no Swift wrapper can be generated for it, and its direct P/Invoke " +
            "signature is not blittable, which the Swift calling convention cannot carry. It is declared " +
            "so that source and protocol conformances referencing it still compile.";

        /// <summary>
        /// The throw message carried by a member whose Optional is physically wider than the single
        /// machine word its direct P/Invoke signature reserves for it. A separate sentence from
        /// <see cref="UnmitigatedAbiMessage"/> because it is a different failure with a different
        /// cause: nothing here is unnameable or non-blittable — the call is well-formed and simply
        /// too narrow to carry the value, which is why it produced wrong answers instead of errors.
        /// </summary>
        /// <summary>
        /// The throw message carried by a member whose payload the direct path can only render as a
        /// foreign object. A third sentence rather than a reuse of
        /// <see cref="TruncatedLargeOptionalAbiMessage"/> because the width that message blames is
        /// correct here — an <c>Array</c> is one refcounted pointer either way — and pointing a
        /// consumer at a truncation that is not happening costs them the search.
        /// </summary>
        internal const string ForeignObjectRenderedAbiMessage =
            "This member has no ABI-correct call path: it carries a container whose elements bridge " +
            "to Objective-C, and the direct P/Invoke can only render that as a Foundation collection " +
            "object. Its slot is the right width — what would cross it is the wrong value, because " +
            "there is no Swift wrapper here to unwrap the collection back into the native container " +
            "the callee reads. It is declared so that source and protocol conformances referencing " +
            "it still compile.";

        internal const string TruncatedLargeOptionalAbiMessage =
            "This member has no ABI-correct call path: it carries an Optional whose Swift representation " +
            "is wider than the single machine word its direct P/Invoke signature reserves for it, and no " +
            "Swift wrapper is available to pass the value through memory instead. Calling it would read " +
            "the remaining bytes from uninitialized memory — which, for an Optional that has no separate " +
            "tag byte, also decides whether the value reads as nil. It is declared so that source and " +
            "protocol conformances referencing it still compile.";

        internal const string WitnessTableArityMismatchAbiMessage =
            "This member has no ABI-correct call path: its Swift entry point takes a protocol witness " +
            "table for a constraint on one of its own generic parameters that the binding cannot " +
            "supply, because the protocol is not projected to C#. Calling it would leave Swift reading " +
            "that witness table from a register nobody wrote. It is declared so that source and " +
            "protocol conformances referencing it still compile.";

        internal const string GenericClassStaticMetatypeAbiMessage =
            "This member has no ABI-correct call path: it is a static member of a generic class, which " +
            "Swift calls with the class's metatype as self, and no Swift wrapper could be generated to " +
            "supply it. It is declared so that source and protocol conformances referencing it still compile.";

        internal const string GenericValueStaticIndirectResultAbiMessage =
            "This member has no ABI-correct call path: it is a static member of a generic type returning " +
            "a value whose layout depends on the type's generic parameters, which Swift returns through a " +
            "result buffer the direct call does not pass, and no Swift wrapper could be generated to call " +
            "it instead. It is declared so that source and protocol conformances referencing it still compile.";

        internal const string UnprojectableBoundGenericValueResultAbiMessage =
            "This member has no ABI-correct call path: it returns a bound-generic value type the " +
            "binding has no projection for, and the call available to it would read that value out " +
            "of one register-sized slot. It is declared so that source and protocol conformances " +
            "referencing it still compile.";

        internal const string AddressOnlyPlatformValueAbiMessage =
            "This member has no ABI-correct call path: it passes or returns a platform value type the SDK " +
            "declares resilient, which Swift moves through memory, and no Swift wrapper could be generated " +
            "to carry it. It is declared so that source and protocol conformances referencing it still compile.";

        internal const string GenericValueIndirectResultAbiMessage =
            "This member has no ABI-correct call path: it returns a generic value type whose layout is not " +
            "visible outside its Swift module, which Swift returns through a result buffer the direct call " +
            "does not pass, and no Swift wrapper could be generated to call it instead. It is declared so " +
            "that source and protocol conformances referencing it still compile.";

        /// <summary>
        /// Body replacement for a member classified as having no ABI-correct call route. Emitting the call
        /// anyway does not produce a member that "might" misbehave — it faults the process on invocation —
        /// so the call is replaced by a throw while the declaration, its attributes and the caller-emitted
        /// P/Invoke stay put. Keeping the declaration is what separates this from a skip: a protocol-required
        /// member that vanished would break its conformance (CS0535) and the pinned public surface would
        /// silently shrink. The P/Invoke left behind targets the library's own exported Swift symbol (a
        /// wrapped member never reaches here), so nothing dangles. Uses <see cref="EmitBodyStart"/>/
        /// <see cref="EmitBodyEnd"/> so the brace framing and trailing blank line match a normal body.
        /// </summary>
        private void EmitUnmitigatedAbiThrowBody(CSharpWriter csWriter, string message)
        {
            EmitBodyStart(csWriter);
            csWriter.WriteLine(
                $"throw new NotSupportedException(\"{UnsupportedSwiftTypeSupport.EscapeStringLiteral(message)}\");");
            EmitBodyEnd(csWriter);
        }

        /// <summary>
        /// The one place the ABI floor is applied. If the member has no call route at all
        /// (<see cref="WrapperValidation.IsUncallableInternalDirectDispatch"/>), the already-emitted body
        /// text is rolled back to <paramref name="bodyCheckpoint"/> and replaced with a throw, and the
        /// decline is persisted as a classified skip so the surface report does not count a tombstone as a
        /// working binding. Every emitting path (method, constructor, ObjC-rooted constructor helper,
        /// failable-init factory) routes through here so the floor cannot apply unevenly across member
        /// kinds — a member kind that emits its own body without calling this keeps emitting a call that
        /// faults the process.
        ///
        /// <para>Deliberately narrower than the SB0001 marker: the marker's predicate runs on the Swift
        /// declaration and over-reports, firing on open generics and other shapes the emitter passes
        /// indirectly and which call correctly. Tombstoning on the marker's predicate would replace working
        /// members with throws.</para>
        /// </summary>
        /// <returns><c>true</c> when the body was replaced.</returns>
        private bool ApplyAbiFloorTombstone(CSharpWriter csWriter, BufferedSourceWriter.WriterCheckpoint bodyCheckpoint)
        {
            // Two independent ways to have no ABI-correct call route, checked in order of how
            // badly each fails. Truncation comes first because it is the one that produces a wrong
            // answer rather than a fault, so its message is the more useful one when a member
            // happens to satisfy both.
            string message;
            string skipDetail;

            if (WrapperValidation.HasAddressOnlyPlatformValueDirectDispatch(_env))
            {
                message = AddressOnlyPlatformValueAbiMessage;
                skipDetail =
                    "The member passes or returns a platform value type the SDK declares resilient "
                    + "(not @frozen), which Swift passes and returns through memory, and no @_cdecl wrapper "
                    + "took it; the direct CallConvSwift P/Invoke it falls back to carries the value in a "
                    + "register, where Swift reads an address. The member is emitted as a throwing tombstone "
                    + "(declaration retained so conformances referencing it still compile) and carries the "
                    + $"{WrapperValidation.UncallableAbiDiagnosticId} marker.";
            }
            else if (WrapperValidation.HasForeignObjectRenderedDirectDispatch(_env))
            {
                message = ForeignObjectRenderedAbiMessage;
                skipDetail =
                    "The member carries a container whose elements bridge to Objective-C, which the "
                    + "direct CallConvSwift path can only render as an NSArray/NSDictionary/NSSet "
                    + "object — but with no @_cdecl wrapper to unwrap it on entry, Swift reads that "
                    + "object where its own native container storage belongs, and reads a returned "
                    + "one back as a Foundation collection it then owns. The slot is the right width; "
                    + "what crosses it is the wrong value. The member is emitted as a throwing "
                    + "tombstone (declaration retained so conformances referencing it still compile) "
                    + $"and carries the {WrapperValidation.UncallableAbiDiagnosticId} marker.";
            }
            else if (WrapperValidation.HasTruncatedLargeOptionalDirectDispatch(_env))
            {
                message = TruncatedLargeOptionalAbiMessage;
                skipDetail =
                    "The member carries an Optional whose Swift representation is wider than the single "
                    + "machine word the direct CallConvSwift P/Invoke reserves for it, and no @_cdecl "
                    + "wrapper, native thunk, free-function wrapper or Optional out-buffer wrapper is "
                    + "available to pass it through memory instead, so the emitted call would transfer "
                    + "only the first word and read the rest from uninitialized memory. The member is "
                    + "emitted as a throwing tombstone (declaration retained so conformances referencing "
                    + $"it still compile) and carries the {WrapperValidation.UncallableAbiDiagnosticId} marker.";
            }
            else if (WrapperValidation.IsUncallableInternalDirectDispatch(_env))
            {
                message = UnmitigatedAbiMessage;
                skipDetail =
                    "The Swift declaration, or the type declaring it, is module-internal, so no @_cdecl "
                    + "wrapper, native thunk or free-function wrapper can name it, and the direct "
                    + "CallConvSwift P/Invoke it falls back "
                    + "to has a non-blittable signature. The member is emitted as a throwing tombstone "
                    + "(declaration retained so conformances referencing it still compile) and carries the "
                    + $"{WrapperValidation.UncallableAbiDiagnosticId} marker.";
            }
            else if (WrapperValidation.HasWitnessTableArityMismatch(_env))
            {
                message = WitnessTableArityMismatchAbiMessage;
                skipDetail =
                    "The member's generic Swift entry point (its own symbol, a native thunk forwarding "
                    + "to it, or a @_silgen_name wrapper declaring its generic signature) takes a "
                    + "different number of protocol witness tables for the member's own generic "
                    + "parameters than the P/Invoke passes: a constraint to a protocol the binding does "
                    + "not project gets no slot, so Swift would read that witness table from a register "
                    + "nobody wrote. The member is emitted as a throwing tombstone (declaration retained "
                    + "so conformances referencing it still compile) and carries the "
                    + $"{WrapperValidation.UncallableAbiDiagnosticId} marker.";
            }
            else if (WrapperValidation.HasMisconventionedGenericParentStaticDirectDispatch(_env))
            {
                message = _env.MethodDecl.ParentDecl is ClassDecl
                    ? GenericClassStaticMetatypeAbiMessage
                    : GenericValueStaticIndirectResultAbiMessage;
                skipDetail =
                    "The static member of a generic parent was turned down by the generic "
                    + "static-dispatch wrapper, and the direct CallConvSwift P/Invoke it falls back to "
                    + "passes the parent's generic metadata as ordinary arguments and returns by value — "
                    + "but Swift passes a class's static member its metatype as self, and returns a "
                    + "resilient generic value through the indirect-result register. The member is "
                    + "emitted as a throwing tombstone (declaration retained so conformances referencing "
                    + $"it still compile) and carries the {WrapperValidation.UncallableAbiDiagnosticId} marker.";
            }
            else if (WrapperValidation.HasResilientGenericResultDirectDispatch(_env))
            {
                message = GenericValueIndirectResultAbiMessage;
                skipDetail =
                    "The member returns a non-frozen bound-generic value type, which Swift returns "
                    + "through the indirect-result register, and no Swift wrapper took it; the direct "
                    + "CallConvSwift P/Invoke it falls back to declares that result by value and passes "
                    + "no result buffer. The member is emitted as a throwing tombstone (declaration "
                    + "retained so conformances referencing it still compile) and carries the "
                    + $"{WrapperValidation.UncallableAbiDiagnosticId} marker.";
            }
            else if (WrapperValidation.HasUnprojectableBoundGenericValueDirectResult(_env))
            {
                message = UnprojectableBoundGenericValueResultAbiMessage;
                skipDetail =
                    "The member returns a bound-generic value type the projection factory cannot "
                    + "represent, on a path with no result buffer, so the only spelling left reads the "
                    + "value out of one register-sized return slot. The member is emitted as a throwing "
                    + "tombstone (declaration retained so conformances referencing it still compile) "
                    + $"and carries the {WrapperValidation.UncallableAbiDiagnosticId} marker.";
            }
            else
            {
                return false;
            }

            csWriter.RollbackTo(bodyCheckpoint);
            EmitUnmitigatedAbiThrowBody(csWriter, message);
            ReportCollector.RecordMemberSkipped(
                _env.MethodDecl,
                SkipReason.NonBlittableCallConvSwift,
                skipDetail);
            // The rolled-back body was the import's only call, so a contradicted plan on it reaches
            // nothing: named here with the identity the import itself was declared under.
            _emissionContext.RecordOrphanedImport(CurrentImportKey(csWriter));
            return true;
        }

        /// <summary>
        /// This member's import as its <see cref="AbiCallPlan"/> will name it: the entry point after
        /// any wrapper suffix or dispatch thunk, the P/Invoke name and the plan owner.
        /// </summary>
        private SwiftPlanContradictions.ImportKey CurrentImportKey(CSharpWriter csWriter) => new(
            PInvokeEmitter.ComputeEntryPoint(_env).entryPoint,
            NameProvider.GetPInvokeName(_env.EmissionSymbol, _env.MethodDecl),
            PInvokeEmitter.ResolvePlanOwner(csWriter, _env.MethodDecl));

        /// <summary>
        /// Emits the declarations for allocations.
        /// Existential heap declarations (<c>void* xHeap = null;</c>) are NOT emitted here —
        /// callers emit them via <see cref="EmitExistentialHeapDeclarations"/> at the right
        /// scope (before <see cref="EmitAsync"/> for async methods so the variables survive
        /// the outer async try / trailing finally).
        /// </summary>
        private void EmitDeclarationsForAllocations(CSharpWriter csWriter)
        {
            foreach (var line in _syncPlan.DeclarationLines)
                csWriter.WriteLine(line);
            EmitClosureHandleDeclarations(csWriter);
        }

        /// <summary>
        /// Emits the closure GCHandle / ownership-transfer declarations, once per member. Async
        /// wrappers call this directly BEFORE <see cref="EmitAsync"/> so the locals outlive the
        /// foreground try whose catch frees an untransferred handle; the later
        /// <see cref="EmitDeclarationsForAllocations"/> call then no-ops for them. Sync wrappers get
        /// them from that call, at the same point as every other pre-try declaration.
        /// </summary>
        private void EmitClosureHandleDeclarations(CSharpWriter csWriter)
        {
            if (_closureHandleDeclarationsEmitted)
                return;
            _closureHandleDeclarationsEmitted = true;
            foreach (var line in _syncPlan.ClosureHandleDeclarationLines)
                csWriter.WriteLine(line);
        }

        /// <summary>
        /// Pre-computes existential container heap allocation variable names and emits
        /// their declarations (void* = null) before the try block so they're accessible
        /// in the finally block for cleanup.
        /// </summary>
        private void EmitExistentialHeapDeclarations(CSharpWriter csWriter)
        {
            if (!_env.MethodDecl.UsesCdeclWrapper)
                return;

            foreach (var arg in _env.MethodDecl.CSSignature.Skip(1)
                .Where(a => _env.ExistentialHandler.IsExistential(a.SwiftTypeSpec)))
            {
                var protocolList = _env.ExistentialHandler.ToProtocolListTypeSpec(arg.SwiftTypeSpec);
                if (protocolList == null || !_env.ExistentialHandler.IsSupportedExistential(protocolList))
                    continue;
                var csName = NameProvider.GetMarshallingBaseName(arg);
                var heapName = $"{csName}Heap";
                // The EC1 GetOrCreate path is the only one that can box a value conformer at +1
                // (EC2+/well-known go through the borrowed GetExistentialContainer() cast). This gate
                // MUST mirror EmitExistentialContainerMarshalling's branch at the GetOrCreate site.
                bool owningCandidate = IsOwningExistentialCandidate(protocolList);
                // A zero-witness existential (bare `Any`, or markers only such as `any Sendable`) is
                // boxed from a plain C# value by ExistentialContainer0.Box, which always yields a +1
                // the borrowing wrapper copies rather than consumes — so it too threads an owns-bit.
                bool zeroWitness = ExistentialHandler.IsZeroWitnessExistential(protocolList, _env.TypeDatabase);
                string? ownsVar = owningCandidate || zeroWitness ? $"{csName}Owns" : null;
                // Both existential-arg paths must pin the backing reference across the borrowed native
                // call (change 4): the JIT may treat the source as dead once its bytes are copied into
                // the call buffer, and under B2's weak proxy registration nothing else strong-roots an
                // auto-wrapped/Swift-vended proxy while Swift reads the @in_guaranteed container —
                // finalizing it would release R0 mid-call (UAF). The EC1 GetOrCreate path pins the proxy
                // it boxes into a fresh `{csName}KeepAlive` local; the EC2+/well-known borrowed path
                // passes the proxy/wrapper THROUGH as the parameter, so it pins the parameter local
                // (csName) directly — no fresh local to declare. (EC2+ compositions are always a
                // Swift-vended proxy; well-known wrappers self-own — pinning is harmless there.)
                // The zero-witness box holds its own copy of the value (Box re-creates a Swift string or
                // copies through the value witness), so nothing managed backs it across the call.
                string? keepAliveVar = owningCandidate ? $"{csName}KeepAlive" : zeroWitness ? null : csName;
                // The destroy's layout is the container actually built, whose witness-table count
                // excludes marker protocols (`any Sendable` is a 4-word ExistentialContainer0).
                _existentialHeapNames.Add(new ExistentialHeapInfo(heapName, ownsVar, ExistentialHandler.GetNonMarkerProtocols(protocolList, _env.TypeDatabase).Count, keepAliveVar));
                csWriter.WriteLine($"void* {heapName} = null;");
                if (ownsVar != null)
                    csWriter.WriteLine($"bool {ownsVar} = false;");
                // Only the EC1 GetOrCreate path needs a fresh keep-alive LOCAL declared; the borrowed
                // path's keepAliveVar IS the method parameter, already in scope.
                if (owningCandidate)
                    csWriter.WriteLine($"object? {keepAliveVar} = null;");
            }
        }

        /// <summary>
        /// True when an existential parameter routes through the EC1 <c>GetOrCreate</c> path, which
        /// can freshly box a value-type conformer at +1. EC2+ compositions and well-known
        /// existentials (e.g. <c>AnyError</c>) instead take the borrowed
        /// <c>GetExistentialContainer()</c> cast and never own a destroyable +1 at the call site.
        /// Zero-witness existentials (<c>ExistentialContainer0</c>) are neither: they box through
        /// <c>ExistentialContainer0.Box</c>, which always owns its +1.
        /// Mirrors the branch in <see cref="EmitExistentialContainerMarshalling"/>.
        /// </summary>
        private bool IsOwningExistentialCandidate(ProtocolListTypeSpec protocolList)
            => _env.ExistentialHandler.GetPInvokeExistentialType(protocolList) == "Swift.Runtime.ExistentialContainer1"
                && !_env.ExistentialHandler.TryGetWellKnownProtocolType(protocolList, out _);

        /// <summary>
        /// Emits the SwiftSelf variable.
        /// </summary>
        /// <param name="csWriter">The IndentedTextWriter instance.</param>
        private void EmitSwiftSelf(CSharpWriter csWriter)
        {
            if (_syncPlan.SwiftSelf == null) return;
            csWriter.WriteLine(_syncPlan.SwiftSelf.CreationCode);
            csWriter.WriteLine();
        }

        /// <summary>
        /// Emits the IndirectResult set up in constructor context.
        /// </summary>
        /// <param name="csWriter">The IndentedTextWriter instance.</param>
        private void EmitIndirectResultConstructor(CSharpWriter csWriter)
        {
            if (_syncPlan.IndirectResultConstructor == null) return;
            if (TryEmitInitFactoryIndirectResult(csWriter)) return;
            csWriter.WriteLines(_syncPlan.IndirectResultConstructor.AllocationCode);
            csWriter.WriteLine();
        }

        /// <summary>
        /// Refuses a floored case of a simple-enum argument before a constructor allocates its result
        /// storage. The call's own guard runs inside its argument list, after the allocation, and would
        /// leave that storage holding no value; this one runs first, and the call's then passes.
        /// </summary>
        private void EmitIndirectResultArgumentPreflight(CSharpWriter csWriter)
        {
            if (_syncPlan.IndirectResultConstructor == null)
                return;
            foreach (var parameter in _pInvokeSignature.Parameters)
            {
                if (parameter.Type is MarshalledType.SimpleEnum { CaseFloorGuard: { } guard })
                    csWriter.WriteLine($"{SimpleEnumCaseFloors.RequireAvailable(guard, parameter.Name)};");
            }
        }

        /// <summary>
        /// Emits the IndirectResult set up in method context.
        /// </summary>
        /// <param name="csWriter">The IndentedTextWriter instance.</param>
        private void EmitIndirectResultMethod(CSharpWriter csWriter)
        {
            if (_syncPlan.IndirectResultMethod == null) return;
            csWriter.WriteLines(_syncPlan.IndirectResultMethod.AllocationCode);
            csWriter.WriteLine();
        }

        /// <summary>
        /// Emits stack-allocated buffer for large Optional return values.
        /// The Swift wrapper writes the result into this buffer via UnsafeMutableRawPointer.
        /// </summary>
        private void EmitOptionalReturnBuffer(CSharpWriter csWriter)
        {
            if (_syncPlan.OptionalReturnBuffer == null) return;
            csWriter.WriteLines(_syncPlan.OptionalReturnBuffer.AllocationCode);
        }

        /// <summary>
        /// Emits the PInvoke call, then marks ownership transfer for any cdecl-wrapped
        /// escaping closure. Once control returns from the P/Invoke, Swift's wrapper has
        /// already constructed the `_SBClosureCtx` box at function entry — Swift ARC owns
        /// the GCHandle, so the C# `finally` must skip its own free. If the call never
        /// reaches the wrapper body (e.g. C# marshalling throws first, or the entry point
        /// cannot be resolved), the flag stays false and the `finally` frees the handle.
        /// </summary>
        /// <param name="writer">The IndentedTextWriter instance.</param>
        private void EmitPInvokeCall(CSharpWriter csWriter)
        {
            if (ClassOverrideBridge.TryRewriteCall(_env, _syncPlan.PInvokeCallStatement, _emissionContext, _emittingInitFactory, out var overrideLines))
            {
                foreach (var line in overrideLines)
                    csWriter.WriteLine(line);
                _overrideDispatchConstructor = _env.MethodDecl.IsConstructor;
            }
            else
            {
                csWriter.WriteLine(_syncPlan.PInvokeCallStatement);
            }
            EmitConsumedArgumentTransfersCompleted(csWriter);
            if (_stringInoutWritebacks.Count > 0)
                csWriter.WriteLine($"{_stringInoutCallCompletedName} = true;");
            EmitClosureOwnershipTransferred(csWriter);
            csWriter.WriteLine();
        }

        /// <summary>
        /// After a successful P/Invoke return, set the per-closure transfer flag so the
        /// finally block knows Swift's <c>_SBClosureCtx</c> now owns the GCHandle. See
        /// <see cref="EmitPInvokeCall"/> for the lifecycle rationale.
        /// </summary>
        private void EmitClosureOwnershipTransferred(CSharpWriter csWriter)
        {
            var closureParamCount = _env.MethodDecl.CSSignature.Skip(1).Count(_env.ClosureHandler.IsClosure);
            foreach (var argumentDecl in _env.MethodDecl.CSSignature.Skip(1).Where(_env.ClosureHandler.IsClosure))
            {
                var closureTypeSpec = _env.ClosureHandler.GetClosureTypeSpec(argumentDecl)!;
                if (!_env.ClosureHandler.IsSupportedClosure(closureTypeSpec) ||
                    !_env.ClosureHandler.RequiresThunk(closureTypeSpec, _env.EmissionSymbol, closureParamCount) ||
                    _env.ClosureHandler.IsAsyncClosure(closureTypeSpec) ||
                    _env.ClosureHandler.IsAsyncThrowingClosure(closureTypeSpec) ||
                    _env.ClosureHandler.IsBaselineAsyncNonThrowingClosure(closureTypeSpec))
                {
                    continue;
                }

                if (!WrapperValidation.IsEffectivelyEscaping(
                    closureTypeSpec, argumentDecl.SwiftTypeSpec, _env.ClosureHandler, _env.MethodDecl))
                    continue;

                // Both cdecl and legacy SwiftClosureData escaping paths declare the
                // {csName}Transferred flag (see MethodMarshalPlanBuilder.cs). The
                // legacy path additionally allocates an `_SBClosureCtx` box from C#
                // when the runtime dylib is present; on dylib-absent builds the box
                // pointer stays IntPtr.Zero and Swift's release of the raw GCHandle
                // ptr is a no-op — the leak persists for those builds (matching 0.10
                // behaviour) since there is no notification channel.
                var csName = NameProvider.GetMarshallingBaseName(argumentDecl);
                csWriter.WriteLine($"{csName}Transferred = true;");
            }
        }

        /// <summary>
        /// A constructor whose result Swift writes into the instance's own payload buffer (a
        /// non-frozen struct or an enum projected as a class) hands that buffer to the owning
        /// <c>_payload</c> handle before the call. On any exit where Swift has not written it (an
        /// argument conversion or guard evaluated in the call that throws, a failed native call, a
        /// Swift error) the half-built instance is unreachable, but its handle still finalizes, and a
        /// value-witness Destroy of bytes Swift never initialized releases whatever they happen to
        /// hold. A flag set once Swift has written the value guards the region: on every other exit
        /// the payload is marked consumed, which keeps the free and drops the Destroy.
        /// </summary>
        /// <returns>The flag's name, or null when the constructor needs no guard.</returns>
        private string? EmitUnwrittenPayloadGuardStart(CSharpWriter csWriter)
        {
            if (_syncPlan.IndirectResultConstructor?.AllocatesOwningPayload != true)
                return null;
            var flag = new SyntheticNameScope(_wrapperSignature.Parameters.Select(p => p.Name)
                .Append(ReturnLocalName)).Reserve("__payloadWritten");
            csWriter.WriteLine($"bool {flag} = false;");
            csWriter.WriteLine("try");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            return flag;
        }

        private void EmitPayloadWritten(CSharpWriter csWriter, string? flag)
        {
            if (flag == null)
                return;
            // Swift wrote the value unless it threw.
            csWriter.WriteLine(_syncPlan.SwiftError != null
                ? $"{flag} = {_syncPlan.SwiftError.SuccessCondition};"
                : $"{flag} = true;");
        }

        private void EmitUnwrittenPayloadGuardEnd(CSharpWriter csWriter, string? flag)
        {
            if (flag == null)
                return;
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine("finally");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine($"if (!{flag})");
            csWriter.Indent++;
            // An init factory's instance adopted the buffer as the constructor's own payload does.
            csWriter.WriteLine(_emittingInitFactory ? $"{_initFactoryResultName}._payload.MarkConsumed();" : "_payload.MarkConsumed();");
            csWriter.Indent--;
            csWriter.Indent--;
            csWriter.WriteLine("}");
        }

        /// <summary>
        /// The generic <c>inout</c> write-back, then the Swift error check. The write-back runs first so
        /// a value Swift wrote into the argument reaches the caller even when Swift threw, and it can
        /// itself throw (the argument's carrier fails to read back). When that follows a Swift error,
        /// Swift's error stays the call's outcome and is raised from the write-back's exit: raising it
        /// is what releases the error Swift handed over (and, for an initializer, the result storage
        /// Swift never wrote), which rethrowing the write-back's exception would orphan. When Swift
        /// returned normally, an initializer's result in a raw buffer is still unowned there (the return
        /// adopts it), so that exit destroys and frees it. <paramref name="unreadResultRelease"/> is
        /// <see cref="EmitGenericInoutWriteback"/>'s, for a body that holds its result in storage of its own.
        /// </summary>
        private void EmitGenericInoutWritebackThenSwiftError(CSharpWriter csWriter, bool releaseUnreadResult,
            bool releaseUninitializedResult = false, string? unreadResultRelease = null)
        {
            var unreadConstructorResult = releaseUninitializedResult ? UnreadRawConstructorResultRelease() : null;
            bool guardsWriteback = _syncPlan.GenericInoutWritebackLines.Count > 0
                && (_syncPlan.SwiftError != null || unreadConstructorResult != null);
            if (guardsWriteback)
            {
                csWriter.WriteLine("try");
                csWriter.WriteLine("{");
                csWriter.Indent++;
            }
            EmitGenericInoutWriteback(csWriter, releaseUnreadResult, unreadResultRelease);
            if (guardsWriteback)
            {
                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine("catch");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                if (unreadConstructorResult != null)
                {
                    if (_syncPlan.SwiftError?.SuccessCondition is { } written)
                        csWriter.WriteLine($"if ({written})");
                    csWriter.Indent++;
                    csWriter.WriteLine(unreadConstructorResult);
                    csWriter.Indent--;
                }
                EmitSwiftError(csWriter, releaseUninitializedResult);
                csWriter.WriteLine("throw;");
                csWriter.Indent--;
                csWriter.WriteLine("}");
            }
            EmitSwiftError(csWriter, releaseUninitializedResult);
        }

        /// <summary>
        /// Destroys and frees an initializer's result that Swift wrote into the raw buffer a constructor
        /// or init factory allocates before the call (a frozen struct the binding projects as a class),
        /// or null for every other result: a payload handle already owns its buffer, and a class
        /// instance is released by the write-back's own unread-result release.
        /// </summary>
        private string? UnreadRawConstructorResultRelease()
        {
            if (!_env.MethodDecl.IsConstructor
                || _syncPlan.IndirectResultConstructor?.AllocationCode is not { } allocation
                || !allocation.TrimStart().StartsWith($"IntPtr {BufferPtrName} = (IntPtr)NativeMemory.Alloc(", StringComparison.Ordinal))
                return null;
            var typeName = _emittingInitFactory ? GetInitFactoryReturnTypeName() : GetResolvedConstructedTypeName();
            return $"new SwiftSafeHandle<{typeName}>({BufferPtrName}).Dispose();";
        }

        /// <summary>
        /// Emits the SwiftError handling.
        /// </summary>
        /// <param name="csWriter">The IndentedTextWriter instance.</param>
        /// <param name="releaseUninitializedResult">Set by the constructor and init-factory body, whose
        /// result buffer is allocated before the call (<see cref="EmitUninitializedResultRelease"/>).</param>
        private void EmitSwiftError(CSharpWriter csWriter, bool releaseUninitializedResult = false)
        {
            if (_syncPlan.SwiftError == null) return;
            if (releaseUninitializedResult)
                EmitUninitializedResultRelease(csWriter, _syncPlan.SwiftError.SuccessCondition);
            csWriter.WriteLines(_syncPlan.SwiftError.ErrorCheckCode);
            csWriter.WriteLine();
        }

        /// <summary>
        /// A throwing initializer of a struct the binding holds in a heap buffer writes no result
        /// when it throws, and the constructor (or init factory) allocated that buffer before the
        /// call. Release it before the throw without destroying a value that was never there: a
        /// payload handle would otherwise run the value-witness Destroy over uninitialized memory
        /// when it is finalized, and a raw buffer would leak.
        /// </summary>
        private void EmitUninitializedResultRelease(CSharpWriter csWriter, string successCondition)
        {
            if (!_env.MethodDecl.IsConstructor || _syncPlan.IndirectResultConstructor?.AllocationCode is not { } allocation)
                return;
            var setup = allocation.TrimStart();
            string[] release;
            if (setup.StartsWith("_payload = new SwiftSafeHandle<", StringComparison.Ordinal))
            {
                var payload = _emittingInitFactory ? $"{_initFactoryResultName}._payload" : "_payload";
                release = [$"{payload}.MarkContentsBorrowed();", $"{payload}.Dispose();"];
            }
            else if (setup.StartsWith($"IntPtr {BufferPtrName} = (IntPtr)NativeMemory.Alloc(", StringComparison.Ordinal))
                release = [$"NativeMemory.Free((void*){BufferPtrName});"];
            else
                return;
            csWriter.WriteLine($"if (!({successCondition}))");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            foreach (var line in release)
                csWriter.WriteLine(line);
            csWriter.Indent--;
            csWriter.WriteLine("}");
        }

        /// <summary>
        /// Emits the Swift typed error extractor function for sync typed throws.
        /// Deduped per Swift error type name via ErrorDescriptionEmitter.
        /// </summary>
        internal void EmitTypedErrorExtractor(SwiftWriter swiftWriter)
        {
            if (_syncPlan.SwiftError?.SwiftErrorTypeName == null) return;
            var moduleName = _env.MethodDecl.ModuleDecl?.Name ?? "";
            ErrorDescriptionEmitter.EmitTypedErrorExtractorIfNeeded(
                swiftWriter, moduleName, _syncPlan.SwiftError.SwiftErrorTypeName, _emissionContext);
        }

        /// <summary>
        /// Delegates to <see cref="MethodValidationGates.IsProtocolAvailableForConstraint(SwiftTypeName, ITypeDatabase)"/>
        /// so the constraint-emission filter has a single source of truth across
        /// <c>WrapperEmitter</c>, <c>PInvokeEmitter</c>, and <c>BoundGenericsHandler</c>.
        /// </summary>
        /// <param name="protocolTypeName">The protocol type name to check.</param>
        /// <returns>True if the protocol can be projected into a C# generic constraint.</returns>
        private bool IsProtocolAvailableForConstraint(SwiftTypeName protocolTypeName)
            => MethodValidationGates.IsProtocolAvailableForConstraint(protocolTypeName, _env.TypeDatabase);

        /// <summary>
        /// Emits the finally block.
        /// </summary>
        private void EmitFinally(CSharpWriter csWriter)
        {
            csWriter.WriteLine("finally");
            EmitBodyStart(csWriter);
            EmitSafeHandleRelease(csWriter);
            EmitCdeclIndirectResultCleanup(csWriter);
            EmitExistentialContainerCleanup(csWriter);
            EmitTupleParamKeepAlive(csWriter);
            EmitBodyEnd(csWriter);
        }

        /// <summary>
        /// Pins each @_cdecl tuple parameter that carries a Swift class element (written into the ABI
        /// buffer as a borrowed object handle) with <c>GC.KeepAlive</c> past the native call. The
        /// stackalloc buffer holds the raw handle with no +1 retain; without this the JIT could treat
        /// the ValueTuple as dead after the buffer is built (the tuple is not referenced again), letting
        /// the GC finalize the class wrapper's SafeHandle and release the Swift object while Swift is
        /// still reading the borrowed slot — a use-after-free. Structural and gated identically to
        /// <see cref="HasCdeclTupleClassKeepAlive"/>, so it is emitted iff the try/finally was. Runs in
        /// the foreground finally even for async: the tuple is a synchronous +0 borrow consumed before
        /// the @_cdecl wrapper returns (the stackalloc buffer cannot outlive the wrapper frame anyway).
        /// </summary>
        private void EmitTupleParamKeepAlive(CSharpWriter csWriter)
        {
            if (!_env.MethodDecl.UsesCdeclWrapper)
                return;

            foreach (var arg in _env.MethodDecl.CSSignature.Skip(1))
            {
                if (!TupleParamNeedsKeepAlive(arg))
                    continue;
                var csName = NameProvider.GetMarshallingBaseName(arg);
                csWriter.WriteLine($"global::System.GC.KeepAlive({csName});");
            }
        }

        /// <summary>
        /// Frees heap-allocated existential container memory in the finally block.
        /// For async methods the cleanup is owned by the callback's holder-cleanup
        /// loop (the heap is registered as an <c>ExistentialContainerHeap</c> entry
        /// in <c>_asyncCallHolder</c> by <see cref="EmitExistentialContainerMarshalling"/>);
        /// freeing in the foreground finally would dangle Swift's pointer because
        /// the continuation runs after the wrapper has returned <c>_tcs.Task</c>.
        /// </summary>
        private void EmitExistentialContainerCleanup(CSharpWriter csWriter)
        {
            if (_requiresSwiftAsync)
                return;

            foreach (var info in _existentialHeapNames)
            {
                // A value conformer boxed at +1 by GetOrCreate leaks unless balanced. The
                // @in_guaranteed callee borrowed the buffer, so the existential value-witness destroy
                // (uniform across inline vs. swift_allocBox) must run AFTER the native call, gated on
                // the runtime owns-bit so borrowed proxy containers are never over-released. The
                // centralized helper handles the owns-gate, the metadata-unavailable try/catch, and
                // the buffer free — single source of truth across every existential-param site.
                csWriter.WriteLine($"Swift.Runtime.ExistentialContainerFactory.DestroyAndFreeExistential({info.HeapName}, {info.WitnessTableCount}, {info.OwnsVar ?? "false"});");
                // Change 4: pin the borrowed proxy until after the native call has returned (Swift
                // has by now completed its store-retain or finished borrowing). Keeps an
                // otherwise-unrooted auto-wrapped proxy from being finalized — and releasing R0 —
                // while Swift is still using the container. No-op when the proxy is null (boxable).
                if (info.KeepAliveVar != null)
                    csWriter.WriteLine($"global::System.GC.KeepAlive({info.KeepAliveVar});");
            }
        }

        /// <summary>
        /// Emits DisposeAfterConsumption() calls for SwiftOptional&lt;generic&gt; parameters
        /// passed under Swift's @in (callee-destroyed) convention. Must be called immediately
        /// after the P/Invoke so the buffer is freed without re-running VWT Destroy on the
        /// deinitialized contents (which would double-release class fields).
        ///
        /// Pairs with <see cref="_inConventionOptionalNames"/> populated in
        /// TryEmitParameterConversionViaProjection.
        /// </summary>
        private void EmitInConventionOptionalCleanup(CSharpWriter csWriter)
        {
            foreach (var name in _inConventionOptionalNames)
            {
                csWriter.WriteLine($"{name}Swift.DisposeAfterConsumption();");
            }
        }

        /// <summary>
        /// After the P/Invoke returns, pins each auto-wrapped Optional @objc-existential conformer proxy
        /// with <c>GC.KeepAlive</c> so it cannot be collected while Swift borrows the bare object pointer
        /// it backs. A freshly built proxy is registered only weakly (via <see cref="ProxyLifetimeTracker"/>),
        /// so without this a GC between the wrap and the native call could finalize it and release R0
        /// mid-call. Pairs with <see cref="_objcConformerKeepAliveNames"/> populated in
        /// TryEmitParameterConversionViaProjection; a no-op when the method has no such parameter.
        /// </summary>
        private void EmitObjCExistentialConformerKeepAlive(CSharpWriter csWriter)
        {
            foreach (var name in _objcConformerKeepAliveNames)
            {
                csWriter.WriteLine($"global::System.GC.KeepAlive({name}KeepAlive);");
            }
            EmitBorrowedExistentialArgumentKeepAlive(csWriter);
        }

        /// <summary>
        /// Pins each existential argument until the P/Invoke returns. Its carrier is read out of the
        /// argument object (the container, a boxed error's box pointer, or an optional's buffer holding a
        /// copy of the container), so the callee borrows what that object owns; once the read is done
        /// nothing else roots the object, and its finalizer would release the payload while Swift is
        /// still using it. An enum argument crosses as the pointer to the payload its wrapper owns
        /// (<see cref="MarshalledType.EnumSafeHandleType"/>), borrowed the same way.
        /// </summary>
        private void EmitBorrowedExistentialArgumentKeepAlive(CSharpWriter csWriter)
        {
            foreach (var parameter in _pInvokeSignature.Parameters.Where(p => p.Type is MarshalledType.Existential))
                csWriter.WriteLine($"global::System.GC.KeepAlive({parameter.Name});");
            foreach (var parameter in _pInvokeSignature.Parameters.Where(p => p.Type is MarshalledType.EnumSafeHandleType))
                csWriter.WriteLine(LiveHandleExpressions.ArgumentKeepAlive(parameter.Name));
            foreach (var name in _borrowedOptionalExistentialNames)
                csWriter.WriteLine($"global::System.GC.KeepAlive({name});");
            foreach (var name in _borrowedObjectArgumentNames.Distinct())
                csWriter.WriteLine(LiveHandleExpressions.ArgumentKeepAlive(name));
        }

        /// <summary>
        /// Refuses a generic argument that is not the class Swift requires, then validates every
        /// noncopyable argument before marshalling and holds its handle until the
        /// method exits. The outer lease spans both the native call and its subsequent consumed mark;
        /// an automatic P/Invoke lease alone ends too early when Dispose races native consumption.
        /// Capturing the payload also avoids re-reading a disposed wrapper after native return.
        /// Like the receiver guard, this rejects sequential reuse, not concurrent consuming calls.
        /// </summary>
        private void EmitNonCopyableArgumentPreflight(CSharpWriter csWriter)
        {
            // A generic argument Swift requires to be a class is refused first, before any pin or
            // AddRef below would need releasing.
            foreach (var line in _syncPlan.ClassRequirementLines)
                csWriter.WriteLine(line);
            foreach (var argumentDecl in _env.MethodDecl.CSSignature.Skip(1))
            {
                if (!_env.TypeDatabase.TryGetTypeRecord(argumentDecl.SwiftTypeSpec, out var record)
                    || !record.Flags.HasFlag(TypeRecordFlags.NonCopyable))
                    continue;

                var csName = NameProvider.GetMarshallingBaseName(argumentDecl);
                // The exception names the PUBLIC parameter, which is what the caller wrote — the
                // marshalling base can be an internal alias when a sibling parameter shadows one of
                // this parameter's derived locals.
                var publicName = NameProvider.GetCSharpParameterName(argumentDecl);
                csWriter.WriteLine($"var {csName}NonCopyablePayload = {csName}.Payload;");
                csWriter.WriteLine($"if ({csName}NonCopyablePayload.IsConsumed)");
                csWriter.WriteLine($"    throw new global::System.ObjectDisposedException(nameof({publicName}), \"This ~Copyable value was already consumed; further use is invalid.\");");
                csWriter.WriteLine($"using var {csName}NonCopyablePin = new global::Swift.Runtime.SafeHandlePin({csName}NonCopyablePayload);");
            }
        }

        /// <summary>
        /// After the P/Invoke returns, emits <c>{param}.Payload.MarkConsumed();</c> for each
        /// non-copyable struct parameter passed under Swift's <c>consuming</c> (Owned) ownership.
        /// On that path the @_cdecl wrapper moved the value out of the C# buffer with <c>.move()</c>
        /// (see <see cref="CdeclParamMapper"/>) and Swift ran the value's deinit exactly once;
        /// MarkConsumed tells the owning <c>SwiftSafeHandle</c> to free the now-empty buffer WITHOUT a
        /// second value-witness Destroy. Without it the value is destroyed twice (SIGABRT).
        /// The predicate mirrors CdeclParamMapper's non-copyable branch exactly — the same ownership
        /// oracle, not a second reading of the specifier, so a member kind that consumes without an
        /// explicit <c>consuming</c> (a setter's new value, an initializer's value parameters) can't
        /// have the two halves answer differently — and is gated on the @_cdecl wrapper path, so the
        /// MarkConsumed call is emitted iff the paired <c>.move()</c> was emitted.
        /// </summary>
        private void EmitConsumedNonCopyableParamCleanup(CSharpWriter csWriter)
        {
            if (!_env.MethodDecl.UsesCdeclWrapper)
                return;

            foreach (var argumentDecl in _env.MethodDecl.CSSignature.Skip(1))
            {
                if (!CalleeArgumentOwnership.IsConsumedByCallee(_env.MethodDecl, argumentDecl))
                    continue;
                if (!_env.TypeDatabase.TryGetTypeRecord(argumentDecl.SwiftTypeSpec, out var record)
                    || !record.Flags.HasFlag(TypeRecordFlags.NonCopyable))
                    continue;

                var csName = NameProvider.GetMarshallingBaseName(argumentDecl);
                csWriter.WriteLine($"{csName}NonCopyablePayload.MarkConsumed();");
            }
        }

        /// <summary>
        /// After the P/Invoke returns, emits <c>_payload.MarkConsumed();</c> for a <c>consuming</c>
        /// instance method on a <c>~Copyable</c> struct parent. On that path the @_cdecl wrapper
        /// <c>move()</c>d <c>self</c> out of the caller-owned buffer (see
        /// <see cref="MethodWrapperEmitter"/>'s <c>consumesSelf</c> selfRef) and Swift ran the value's
        /// deinit exactly once; MarkConsumed tells the owning <c>SwiftSafeHandle</c> to free the
        /// now-empty buffer WITHOUT a second value-witness Destroy. Without it the value is destroyed
        /// twice (SIGABRT). This is the self-method analogue of
        /// <see cref="EmitConsumedNonCopyableParamCleanup"/> (the consuming-parameter path).
        ///
        /// Placed before <c>EmitSwiftError</c> so the handle is marked consumed even on the throwing
        /// path — the wrapper's <c>move()</c> deinitializes the buffer before the Swift method runs,
        /// so the buffer is already empty regardless of whether the call returns normally or throws.
        /// Gated on <c>UsesCdeclWrapper</c> so the call is emitted iff the paired <c>move()</c> was.
        /// </summary>
        private void EmitConsumedNonCopyableSelfCleanup(CSharpWriter csWriter)
        {
            if (!_env.MethodDecl.UsesCdeclWrapper)
                return;
            if (!_env.MethodDecl.IsConsuming)
                return;
            if (_env.MethodDecl.MethodType == MethodType.Static || _env.MethodDecl.IsConstructor)
                return;
            if (!WrapperValidation.IsNonCopyableStructParent(_env.ParentDecl))
                return;

            csWriter.WriteLine("_payload.MarkConsumed();");
        }

        /// <summary>
        /// Emits a fail-fast guard at the top of an instance method on a <c>~Copyable</c> struct
        /// parent: if the receiver's value was already moved out by an earlier <c>consuming</c> self
        /// method (see <see cref="EmitConsumedNonCopyableSelfCleanup"/>), throw
        /// <see cref="System.ObjectDisposedException"/> instead of passing the moved-out buffer back
        /// into Swift. Without the guard a post-consume call (e.g. <c>r.ConsumeSelf(); r.Peek();</c>)
        /// would borrow or move from a deinitialized buffer — a silent use-after-move. Swift rejects
        /// post-consume use at compile time; the C# class projection has no move checker, so this is
        /// the runtime equivalent. Applies to EVERY instance method (consuming, borrowing, mutating,
        /// plain) because any self-use after a consume is invalid; <c>_payload.IsConsumed</c> is false
        /// until a <c>consuming</c> self method runs, so the guard is a no-op on the normal path.
        ///
        /// TRANSITIVE COVERAGE: this is the SOLE emission site of the guard, yet it also protects
        /// property and subscript accessors. Property/subscript public members are expression-bodied
        /// (<c>get =&gt; CurrentId_Get();</c>) and delegate to a backing accessor method that
        /// <see cref="PropertyHandler"/>/<see cref="SubscriptHandler"/> route back through
        /// <see cref="EmitMethod"/> with <c>IsAccessor = true</c> — so the backing method carries this
        /// guard and the public accessor inherits it. Do NOT add a second guard in the property/subscript
        /// emitters; that would double-guard. The <c>GuardedResource</c> BindingTests fixture pins this
        /// transitive coverage (property + subscript read after <c>finish()</c> throw).
        ///
        /// NOT a concurrency barrier: the check (<c>IsConsumed</c>) and the consume mark are not atomic,
        /// so two threads racing a consuming call on the SAME projected instance can both pass the guard
        /// — a double-move. That mirrors Swift, whose move checking is single-threaded; a shared
        /// <c>~Copyable</c> projection is no more thread-safe than the Swift value it wraps. The guard
        /// is a single-threaded fail-fast for sequential use-after-consume, not a lock.
        /// </summary>
        private void EmitConsumedNonCopyableSelfGuard(CSharpWriter csWriter)
        {
            if (_env.MethodDecl.MethodType == MethodType.Static || _env.MethodDecl.IsConstructor)
                return;
            if (!WrapperValidation.IsNonCopyableStructParent(_env.ParentDecl))
                return;

            csWriter.WriteLine("if (_payload.IsConsumed)");
            csWriter.WriteLine("    throw new global::System.ObjectDisposedException(GetType().Name, \"This ~Copyable value was already consumed by a `consuming` method; further use is invalid.\");");
        }

        /// <summary>
        /// Determines whether the method's finally block would contain any cleanup code.
        /// When false, the try/finally wrapper is omitted to reduce generated code size.
        /// Must stay in sync with <see cref="EmitSafeHandleRelease"/> and <see cref="EmitCdeclIndirectResultCleanup"/>.
        /// </summary>
        private bool NeedsTryFinallyForMethod()
        {
            // Async instance methods defer all cleanup to callback — no finally needed
            if (_env.MethodDecl.IsAsync && _env.MethodDecl.MethodType != MethodType.Static && !_env.MethodDecl.IsConstructor)
                return false;

            // Instance methods on managed types need SafeHandle release
            if (_env.MethodDecl.MethodType != MethodType.Static && !_env.MethodDecl.IsConstructor)
            {
                if (_env.ParentDecl is StructDecl structDecl)
                {
                    var typeRecord = _env.TypeDatabase.GetTypeRecordOrThrow(structDecl.SwiftTypeName);
                    if (MarshallingHelpers.RequiresMemoryManagement(typeRecord) || !MarshallingHelpers.IsTypeFrozen(typeRecord))
                        return true;
                }
                else if (_env.ParentDecl is ClassDecl classParent && !classParent.IsObjCRooted)
                    return true;
                else if (_env.ParentDecl is EnumDecl)
                    return true;
            }

            // Generic params need VWT Destroy cleanup; closures may need GCHandle.Free
            foreach (var arg in _env.MethodDecl.CSSignature.Skip(1))
            {
                if (arg.IsGeneric) return true;
                if (_env.ClosureHandler.IsClosure(arg)) return true;
            }

            // Indirect result buffer cleanup (NativeMemory.Free)
            if (!_env.MethodDecl.IsConstructor && _syncPlan?.IndirectResultMethod?.CleanupCode != null)
                return true;

            // Existential container heap allocations need cleanup.
            // Async methods register the heap with the callback holder cleanup loop
            // (see EmitExistentialContainerMarshalling); a foreground finally would
            // dangle Swift's pointer once the continuation runs on its own thread.
            if (HasExistentialHeapAllocations && !_requiresSwiftAsync)
                return true;

            // @_cdecl tuple param with a class element written as a borrowed handle needs the
            // owning ValueTuple GC.KeepAlive'd in the finally past the native call.
            if (HasCdeclTupleClassKeepAlive)
                return true;

            return false;
        }

        /// <summary>
        /// Emits NativeMemory.Free for indirect result buffers allocated via NativeMemory.Alloc.
        /// Covers both @_cdecl paths (resultPtr) and non-cdecl SwiftIndirectResult paths.
        /// Constructor paths use _payload SafeHandle (not raw payload pointer) and don't need cleanup.
        /// Non-frozen structs and complex enums transfer ownership to SafeHandle (CleanupCode = null).
        /// </summary>
        private void EmitCdeclIndirectResultCleanup(CSharpWriter csWriter)
        {
            // Constructor indirect results use _payload SafeHandle — no raw memory to free.
            if (_env.MethodDecl.IsConstructor) return;

            var cleanup = _syncPlan?.IndirectResultMethod?.CleanupCode;
            if (cleanup != null)
            {
                foreach (var line in cleanup.Split('\n'))
                {
                    csWriter.WriteLine(line.TrimEnd('\r'));
                }
            }
        }

        /// <summary>
        /// Declares the _cdeclBuf variable before the try block so it's accessible in finally for cleanup.
        /// Emitted for both @_cdecl wrappers and non-cdecl SwiftIndirectResult paths that use
        /// NativeMemory.Alloc. The variable must be in the enclosing scope so the finally block
        /// can free it. Also needed when ownership transfers to SafeHandle (no cleanup code, but
        /// _cdeclBuf is still used in the allocation code and must be declared in the enclosing scope).
        /// Uses _cdeclBuf (not payload) to avoid CS0136 collisions with method parameters named "payload".
        /// </summary>
        private void EmitCdeclPayloadDeclaration(CSharpWriter csWriter)
        {
            var ir = _syncPlan?.IndirectResultMethod;
            if (ir?.StackAllocByteCount != null)
            {
                // Constant-size, non-escaping copy-out scratch buffer (e.g. a 2-word Utf8Slice or
                // SwiftClosureData): stackalloc instead of a per-call NativeMemory.Alloc/Free. Like
                // the heap variant it is declared before the try block so it stays in scope for the
                // whole body (AllocationCode derives resultPtr from it inside the try). The return
                // value is copied out before the wrapper returns, so the stack reclaim on frame exit
                // suffices — CleanupCode is null for this path, so no finally frees it.
                csWriter.WriteLine($"byte* _cdeclBuf = stackalloc byte[{ir.StackAllocByteCount}];");
                return;
            }
            if (ir?.CleanupCode != null || ir?.AllocationCode != null)
            {
                csWriter.WriteLine("void* _cdeclBuf = null;");
            }
            if (ir?.TracksResultLive == true)
            {
                // Reads in the finally, so it lives beside _cdeclBuf outside the try.
                csWriter.WriteLine("bool _cdeclResultLive = false;");
            }
        }

        /// <summary>
        /// Marks the indirect-result buffer as holding an initialized Swift value, so the cleanup knows
        /// whether its value-witness <c>Destroy</c> has a value to destroy: on a throwing exit Swift
        /// leaves the buffer holding whatever <c>NativeMemory.Alloc</c> handed back. Emitted only when
        /// the plan's cleanup reads the flag (<see cref="IndirectResultSetup.TracksResultLive"/>), so
        /// plans with a free-only cleanup don't carry a dead local.
        ///
        /// Observe the raw error carrier immediately after the call, before any managed post-call
        /// operation can throw. Error conversion need not have run: the raw null test already tells
        /// us whether native code initialized the result. Failable factories share this authority.
        /// </summary>
        /// <summary>
        /// Emits the method-level-generic refusal check. The opening wrapper reports a type argument
        /// whose Swift metadata failed the conformance cast through its own out-parameter; this turns
        /// that into a typed exception. It sits immediately after the P/Invoke and BEFORE the result
        /// live marker, so a refused call leaves the indirect-result buffer marked uninitialized and
        /// the cleanup frees it without destroying bytes Swift never wrote.
        /// </summary>
        private void EmitMethodLevelGenericRefusal(CSharpWriter csWriter)
        {
            if (!_env.MethodDecl.UsesMethodLevelGenericOpening) return;
            if (!MethodLevelGenericOpening.TryBuildPlan(_env, out var opened)) return;

            var refusalParameterName =
                MethodLevelGenericOpening.ResolveRefusalParameterName(_pInvokeSignature.Parameters);
            foreach (var line in MethodLevelGenericOpening.BuildRefusalCheckLines(_env, opened, refusalParameterName))
                csWriter.WriteLine(line);
        }

        private void EmitCdeclResultLiveMarker(CSharpWriter csWriter)
        {
            if (_env.MethodDecl.IsConstructor) return;
            if (_syncPlan?.IndirectResultMethod?.TracksResultLive != true) return;
            EmitResultLiveMarker(csWriter, "_cdeclResultLive");
        }

        private void EmitResultLiveMarker(CSharpWriter csWriter, string liveName)
            => csWriter.WriteLine($"{liveName} = {_syncPlan.SwiftError?.SuccessCondition ?? "true"};");

        /// <summary>
        /// Emits the start of a fixed block for frozen struct setters.
        /// The fixed block pins the struct in memory so we can get a pointer to it.
        /// </summary>
        private void EmitFixedBlockStart(CSharpWriter csWriter)
        {
            if (_syncPlan.FixedBlockHeader == null) return;
            csWriter.WriteLine(_syncPlan.FixedBlockHeader);
            csWriter.WriteLine("{");
            csWriter.Indent++;
        }

        /// <summary>
        /// Emits the end of a fixed block for frozen struct setters.
        /// </summary>
        private void EmitFixedBlockEnd(CSharpWriter csWriter)
        {
            if (_syncPlan.FixedBlockHeader == null) return;
            csWriter.Indent--;
            csWriter.WriteLine("}");
        }

        /// <summary>
        /// Emits nested `fixed (byte* {name}PinnedPtr = {name})` blocks for every
        /// Swift.UnsafeRawBufferPointer / Swift.UnsafeMutableRawBufferPointer parameter,
        /// pinning the C# (ReadOnly)Span&lt;byte&gt; so its data survives across the P/Invoke
        /// call. Empty spans pin to a null pointer, which the Swift side reconstructs as
        /// (Mutable)RawBufferPointer(start: nil, count: 0). Same `fixed` shape works for
        /// both variants — Span&lt;T&gt;.GetPinnableReference() is defined on both Span and
        /// ReadOnlySpan.
        /// </summary>
        private void EmitRawBufferFixedStart(CSharpWriter csWriter)
        {
            foreach (var arg in _env.MethodDecl.CSSignature.Skip(1))
            {
                if (!MarshallingHelpers.IsAnyUnsafeRawBufferPointer(arg.SwiftTypeSpec))
                    continue;
                var csName = NameProvider.GetMarshallingBaseName(arg);
                csWriter.WriteLine($"fixed (byte* {csName}PinnedPtr = {csName})");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                _rawBufferFixedDepth++;
            }
        }

        /// <summary>
        /// Closes the nested fixed blocks opened by <see cref="EmitRawBufferFixedStart"/>.
        /// </summary>
        private void EmitRawBufferFixedEnd(CSharpWriter csWriter)
        {
            foreach (var arg in _env.MethodDecl.CSSignature.Skip(1))
            {
                if (!MarshallingHelpers.IsAnyUnsafeRawBufferPointer(arg.SwiftTypeSpec))
                    continue;
                csWriter.Indent--;
                csWriter.WriteLine("}");
                _rawBufferFixedDepth--;
            }
        }

        /// <summary>
        /// Asserts every raw-buffer <c>fixed</c> block opened by
        /// <see cref="EmitRawBufferFixedStart"/> was closed by the paired
        /// <see cref="EmitRawBufferFixedEnd"/>. Called at the tail of every wrapper
        /// emission entry point. Throws loudly on mismatch so a future emitter
        /// that adds an early <c>return</c> (or reorders emission) between Start
        /// and End is caught at generation time, not at the C# compile step
        /// with a cryptic "closing brace expected" error.
        /// </summary>
        private void AssertRawBufferFixedDepthZero()
        {
            if (_rawBufferFixedDepth != 0)
            {
                throw new InvalidOperationException(
                    $"WrapperEmitter: {_rawBufferFixedDepth} unclosed raw-buffer fixed block(s) for " +
                    $"{_env.MethodDecl.ModuleDecl?.Name}.{_env.MethodDecl.Name}. EmitRawBufferFixedStart " +
                    "and EmitRawBufferFixedEnd must be paired — check for an early return between them.");
            }
        }

        /// <summary>
        /// Emits the try block start.
        /// </summary>
        private void EmitTryBlockStart(CSharpWriter csWriter)
        {
            csWriter.WriteLine("try");
            EmitBodyStart(csWriter);
        }

        /// <summary>
        /// Emits the try block end.
        /// </summary>
        private void EmitTryBlockEnd(CSharpWriter csWriter)
        {
            EmitBodyEnd(csWriter);
        }

        /// <summary>
        /// Emits the body start.
        /// </summary>
        /// <param name="csWriter">The IndentedTextWriter instance.</param>
        private void EmitBodyStart(CSharpWriter csWriter)
        {
            csWriter.WriteLine("{");
            csWriter.Indent++;
        }

        /// <summary>
        /// Emits a runtime OS-version guard at the top of the member body so a call on an OS below
        /// the member's EFFECTIVE availability floor throws a catchable <see cref="System.PlatformNotSupportedException"/>
        /// BEFORE the P/Invoke reaches a Swift wrapper that would dereference a weak-linked, null gated
        /// symbol (an uncatchable SIGSEGV). The floor is the member's own availability merged with the
        /// full enclosing-type chain (a static/instance member on an OS-gated type is reachable on an
        /// older OS even when it declares no stricter floor of its own) — see
        /// <see cref="AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard"/>.
        /// </summary>
        private void EmitAvailabilityGuard(CSharpWriter csWriter)
        {
            var parentName = _env.ParentDecl?.Name;
            var memberName = _env.MethodDecl.Name;
            var description = string.IsNullOrEmpty(parentName) ? memberName : $"{parentName}.{memberName}";
            if (_env.MethodDecl.IsSimulatorOnly)
                AvailabilityAttributeEmitter.EmitSimulatorOnlyGuard(csWriter, description);
            AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(
                csWriter,
                WrapperEmitterHelpers.MergeAvailabilityFromAncestors(
                    _env.MethodDecl.AvailabilityAnnotations, _env.ParentDecl),
                description);
        }

        /// <summary>
        /// Emits the body end.
        /// </summary>
        /// <param name="csWriter">The IndentedTextWriter instance.</param>
        private void EmitBodyEnd(CSharpWriter csWriter)
        {
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();
        }

        /// <summary>
        /// Emits SwiftDisposeScope.TryRegister(this) at the end of constructors for heap-backed types.
        /// Only class-projected types register (classes, non-frozen structs, frozen structs with ref fields).
        /// Frozen blittable structs (C# struct) do NOT register — boxing `this` creates a copy.
        /// ObjC-rooted classes do NOT register — lifecycle managed by NSObject.
        /// </summary>
        private void EmitDisposeScopeRegistration(CSharpWriter csWriter)
        {
            if (_env.ParentDecl is ClassDecl classDecl)
            {
                // ObjC-rooted classes use NSObject lifecycle, not DisposeScope
                if (classDecl.IsObjCRooted)
                    return;
                csWriter.WriteLine($"Swift.Runtime.SwiftDisposeScope.TryRegister({InitFactoryInstanceExpression});");
                return;
            }

            if (_env.ParentDecl is StructDecl structDecl)
            {
                if (!structDecl.IsFrozen)
                {
                    // Non-frozen struct: always projected as class (heap-backed)
                    csWriter.WriteLine($"Swift.Runtime.SwiftDisposeScope.TryRegister({InitFactoryInstanceExpression});");
                    return;
                }

                // Frozen struct: check if projected as class (has ref fields)
                var typeRecord = _env.TypeDatabase.GetTypeRecordOrThrow(structDecl.SwiftTypeName);
                if (MarshallingHelpers.IsFrozenStructProjectedAsClass(typeRecord))
                {
                    csWriter.WriteLine($"Swift.Runtime.SwiftDisposeScope.TryRegister({InitFactoryInstanceExpression});");
                }
                // Else: frozen blittable struct → C# struct, no registration
                return;
            }

            // An enum built through the constructor path is always the class projection over an
            // opaque payload (a C# enum never takes this path), registered like a payload copy-out.
            if (_env.ParentDecl is EnumDecl)
                csWriter.WriteLine($"Swift.Runtime.SwiftDisposeScope.TryRegister({InitFactoryInstanceExpression});");
        }

        /// <summary>
        /// Emits the start of an unsafe block if the method body requires unsafe context.
        /// </summary>
        private void EmitUnsafeBlockStart(CSharpWriter csWriter)
        {
            if (_needsUnsafeBody)
            {
                csWriter.WriteLine("unsafe");
                csWriter.WriteLine("{");
                csWriter.Indent++;
            }
        }

        /// <summary>
        /// Emits the end of an unsafe block if one was opened.
        /// </summary>
        private void EmitUnsafeBlockEnd(CSharpWriter csWriter)
        {
            if (_needsUnsafeBody)
            {
                csWriter.Indent--;
                csWriter.WriteLine("}");
            }
        }

        /// <summary>
        /// Gets the resolved simple type name for the parent type, accounting for nested type renames.
        /// Falls back to the declaration name if no TypeRecord is found.
        /// </summary>
        private string GetResolvedTypeName()
            => NameProvider.GetEmittedParentTypeName(_env.ParentDecl, _env.TypeDatabase);

        /// <summary>Gets the resolved enclosing type with its own managed generic arguments.</summary>
        private string GetResolvedConstructedTypeName()
        {
            var resolvedName = GetResolvedTypeName();
            return _env.ParentDecl is TypeDecl { IsGeneric: true } typeDecl
                ? resolvedName + GenericTypeEmitter.GetGenericParameterList(typeDecl)
                : resolvedName;
        }
    }
}
