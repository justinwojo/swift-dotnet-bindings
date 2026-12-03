// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.CodeDom.Compiler;

namespace BindingsGeneration
{
    internal partial class WrapperEmitter
    {
        /// <summary>
        /// Returns the helper class name prefix for referencing hoisted async callbacks.
        /// When async callbacks are hoisted to the PInvokeHelper class (generic parent types),
        /// field/method references must be prefixed with the helper class name.
        /// </summary>
        private string AsyncCallbackPrefix =>
            _env.PInvokeHelperContext != null ? $"{_env.PInvokeHelperContext.HelperClassName}." : "";

        /// <summary>
        /// Returns generic params string containing only method-own generics (excluding parent-type generics).
        /// Used for async extension wrappers where parent-type generics come from the extension scope.
        /// </summary>
        private static string BuildMethodOwnGenericParams(MethodDecl methodDecl)
        {
            var parentParams = methodDecl.ParentDecl is TypeDecl td && td.IsGeneric
                ? new HashSet<string>(td.GenericParameters.Select(p => p.TypeName))
                : new HashSet<string>();
            var ownParams = methodDecl.GenericParameters
                .Where(p => !parentParams.Contains(p.TypeName))
                .Select(p => p.SugaredTypeName)
                .ToList();
            return ownParams.Count > 0 ? $"<{string.Join(", ", ownParams)}>" : "";
        }

        /// <summary>
        /// The receiver a free-function async wrapper names for a static member or constructor call:
        /// the module-qualified parent, plus its generic parameters when it has any. The free function
        /// declares those parameters itself, and nothing else in its scope lets Swift infer them —
        /// a no-argument initializer or a static that never mentions them would not compile bare.
        /// </summary>
        private string BuildStaticCallReceiver(SwiftTypeName parentTypeName)
        {
            if (_env.ParentDecl is not TypeDecl { IsGeneric: true } parentType)
                return parentTypeName.ModuleQualifiedName;
            var arguments = string.Join(", ", parentType.GenericParameters.Select(p =>
                string.IsNullOrEmpty(p.SugaredTypeName) ? p.TypeName : p.SugaredTypeName));
            return $"{parentTypeName.ModuleQualifiedName}<{arguments}>";
        }

        /// <summary>
        /// Emits the Async task.
        /// </summary>
        /// <param name="csWriter">The IndentedTextWriter instance.</param>
        private void EmitAsync(CSharpWriter csWriter, SwiftWriter swiftWriter)
        {
            if (!_requiresSwiftAsync)
                return;

            bool isEmptyTuple = _env.MethodDecl.CSSignature.First().SwiftTypeSpec.IsEmptyTuple;
            // Async constructors are emitted as static CreateAsync() factories — no self retention needed
            bool isAsyncConstructor = _env.MethodDecl.IsConstructor;
            // Free functions (ParentDecl is ModuleDecl, not TypeDecl) have no self — never treat as instance.
            // Global functions may have MethodType != Static in ABI metadata, but they're not instance methods.
            bool isInstanceMethod = _env.MethodDecl.MethodType != MethodType.Static && !isAsyncConstructor && _env.ParentDecl is TypeDecl;
            bool isSwiftClass = _env.ParentDecl is ClassDecl;

            // Detect String return type - requires UTF-8 marshalling via SBW_Utf8Slice
            // SBW_Utf8Slice and SBW_Free are emitted at module level (ModuleHandler.EmitSwiftImports)
            var returnTypeSpec = _env.MethodDecl.CSSignature.First().SwiftTypeSpec;
            bool isStringReturn = !isEmptyTuple && returnTypeSpec.ToString() == "Swift.String";

            // Detect Array<String> return type - requires flat buffer marshalling
            bool isArrayStringReturn = !isEmptyTuple && IsArrayOfString(returnTypeSpec);

            // Existential heap buffers backing an existential container are appended to the typed
            // holder's ExistentialHeaps list at their marshalling site (EmitExistentialContainerMarshalling
            // → _asyncCallHolder.ExistentialHeaps.Add(...)); the async-callback cleanup frees each
            // NativeMemory.Alloc buffer. For an async instance method the foreground wrapper has no
            // finally block (NeedsTryFinallyForMethod returns false), so without this the heap leaks;
            // for static async / async constructors the foreground finally would otherwise free the
            // buffer while Swift still reads it on the continuation thread (UAF) — deferring to the
            // callback via the holder fixes both.

            // Identify parameters that need copy-buffer treatment for async safety.
            // Non-frozen types always need this. Enum types also need it regardless of
            // frozen status because they're projected as managed C# classes with SafeHandle
            // payload, which can't be passed directly through P/Invoke with Swift calling convention.
            var nonFrozenParams = _env.MethodDecl.CSSignature
                .Skip(1)
                .Where(p => !p.IsGeneric && !_env.BoundGenericsHandler.IsBoundGeneric(p) && !_env.ClosureHandler.IsClosure(p) && !_env.TupleHandler.IsTuple(p) && !_env.ExistentialHandler.IsExistential(p.SwiftTypeSpec))
                .Where(p =>
                {
                    var typeRecord = _env.TypeDatabase.GetTypeRecordOrThrow(p.SwiftTypeSpec);
                    // C4: ObjC-bridged types (UIViewController, etc.), ObjC-rooted types
                    // (PaymentApiClient, etc.), and ObjC-bridgeable value types (URL) are .NET
                    // GC-managed objects — they don't need copy-buffer treatment and emitting
                    // SwiftObjectHelper<T> for them causes CS0311/CS1061/CS0128.
                    if (MarshallingHelpers.IsObjCBridged(typeRecord) || MarshallingHelpers.IsObjCRooted(typeRecord)
                        || MarshallingHelpers.IsObjCBridgeable(typeRecord))
                        return false;
                    // Simple enums are C# value types — they don't need copy-buffer treatment
                    if (typeRecord.Kind == TypeRecordKind.Enum &&
                        (typeRecord.Flags & TypeRecordFlags.SimpleEnum) != 0)
                        return false;
                    return !MarshallingHelpers.IsTypeFrozen(typeRecord) || typeRecord.Kind == TypeRecordKind.Enum;
                })
                .ToList();

            // Identify frozen blittable struct params that need heap allocation for async safety.
            // In sync methods, these use stackalloc (fast, stack-lifetime is sufficient).
            // In async methods, stackalloc is unsafe across await boundaries — use NativeMemory.Alloc.
            // These are params that EmitCdeclFrozenStructMarshalling would normally handle with stackalloc.
            var frozenBlittableAsyncParams = _env.MethodDecl.UsesCdeclWrapper
                ? _env.MethodDecl.CSSignature.Skip(1)
                    .Where(p => WrapperValidation.IsNonPrimitiveFrozenStructParam(p, _env.TypeDatabase))
                    .Where(p =>
                    {
                        // Same skip conditions as EmitCdeclFrozenStructMarshalling.
                        // SIMD bound-generic aliases (Swift.SIMD2/3/4<Float>) are the
                        // exception: PInvokeEmitter wires them through CdeclFrozenStruct
                        // so the param is IntPtr at the call site. Skipping them here
                        // would leave the async wrapper passing the raw Vector value at a
                        // slot now typed as IntPtr, producing a CS-side type mismatch.
                        if (_env.BoundGenericsHandler.IsBoundGeneric(p) &&
                            !(p.SwiftTypeSpec is NamedTypeSpec simdBgWrap && CdeclParamMapper.IsSimdVectorType(simdBgWrap)))
                            return false;
                        if (_env.ClosureHandler.IsClosure(p)) return false;
                        if (MarshallingHelpers.IsConvertibleType(p.SwiftTypeSpec)) return false;
                        if (_env.TypeConversionHandler.HasNativeTypeRemapping(p.SwiftTypeSpec)) return false;
                        var typeRecord = _env.TypeDatabase.GetTypeRecordOrAnyType(p.SwiftTypeSpec);
                        // Only blittable frozen structs (not those with RequiresMemoryManagement —
                        // those use DangerousGetHandle() which is already heap-allocated)
                        return !MarshallingHelpers.RequiresMemoryManagement(typeRecord);
                    })
                    .ToList()
                : new List<ArgumentDecl>();

            // Identify large Optional params that need UnsafeRawPointer widening (separate from non-frozen)
            var largeOptionalParams = _env.MethodDecl.CSSignature.Skip(1)
                .Where(p => _env.BoundGenericsHandler.IsLargeOptionalParam(p.SwiftTypeSpec) ||
                            _env.BoundGenericsHandler.IsLargeOptionalProtocolParam(p.SwiftTypeSpec))
                .ToList();
            bool hasReadCode = nonFrozenParams.Count > 0 || largeOptionalParams.Count > 0 || frozenBlittableAsyncParams.Count > 0;

            // For non-frozen parameters, create proper copies using InitializeWithCopy FIRST
            // (before the holder is created), so the copy buffer pointers can be stored in the holder.
            // Swift reads via .pointee (bitwise copy). Original params kept alive to maintain ref count.
            if (nonFrozenParams.Count > 0)
            {
                // Create copy buffers for non-frozen parameters
                foreach (var p in nonFrozenParams)
                {
                    // Use normalized C# name (prefers PrivateName over ABI Name)
                    // to match the method signature emitted by WrapperEmitter.Marshalling
                    var csName = NameProvider.GetMarshallingBaseName(p);
                    var typeRecord = _env.TypeDatabase.GetTypeRecordOrThrow(p.SwiftTypeSpec);
                    var typeName = typeRecord.CSharpTypeName.FullyQualifiedName;
                    // Swift classes project to an instance pointer payload, so
                    // InitializeWithCopy needs the address of a local IntPtr
                    // (&selfPtr pattern). Non-frozen structs / enums project to a
                    // buffer payload, so the buffer address is already the value
                    // pointer and we pass Payload directly.
                    bool isClassPayload = typeRecord.Kind == TypeRecordKind.Class;

                    // For native-remapped types (e.g., byte[] -> Swift.Foundation.Data), we need to
                    // convert to the Swift type first before copying. The wrapper signature uses the
                    // native type but the underlying Swift type is what we need to copy.
                    if (!_env.MethodDecl.IsAccessor && _env.TypeConversionHandler.HasNativeTypeRemapping(p.SwiftTypeSpec))
                    {
                        // Convert native type to Swift type, then copy from Swift type
                        var conversion = _env.TypeConversionHandler.GetNativeParameterConversion(csName, p.SwiftTypeSpec);
                        var srcExpr = isClassPayload
                            ? $"&{csName}SelfPtr"
                            : $"(void*){csName}SwiftTemp.Payload.DangerousGetHandle()";
                        var selfPtrDecl = isClassPayload
                            ? $"IntPtr {csName}SelfPtr = {csName}SwiftTemp.Payload.DangerousGetHandle();\n"
                            : "";
                        csWriter.WriteLines($"""
                            var {csName}Metadata = SwiftObjectHelper<{typeName}>.GetTypeMetadata();
                            IntPtr {csName}CopyBuffer = (IntPtr)NativeMemory.Alloc({csName}Metadata.Size);
                            using var {csName}SwiftTemp = {conversion};
                            {selfPtrDecl}{csName}Metadata.ValueWitnessTable->InitializeWithCopy(
                                (void*){csName}CopyBuffer,
                                {srcExpr},
                                {csName}Metadata);
                            IntPtr {csName}Handle = {csName}CopyBuffer;
                            var {csName}CopyBufferWrapper = new CopyBufferWithType({csName}CopyBuffer, {csName}Metadata);
                            """);
                    }
                    else
                    {
                        var srcExpr = isClassPayload
                            ? $"&{csName}SelfPtr"
                            : $"(void*){csName}.Payload.DangerousGetHandle()";
                        var selfPtrDecl = isClassPayload
                            ? $"IntPtr {csName}SelfPtr = {csName}.Payload.DangerousGetHandle();\n"
                            : "";
                        csWriter.WriteLines($"""
                            var {csName}Metadata = SwiftObjectHelper<{typeName}>.GetTypeMetadata();
                            IntPtr {csName}CopyBuffer = (IntPtr)NativeMemory.Alloc({csName}Metadata.Size);
                            {selfPtrDecl}{csName}Metadata.ValueWitnessTable->InitializeWithCopy(
                                (void*){csName}CopyBuffer,
                                {srcExpr},
                                {csName}Metadata);
                            IntPtr {csName}Handle = {csName}CopyBuffer;
                            var {csName}CopyBufferWrapper = new CopyBufferWithType({csName}CopyBuffer, {csName}Metadata);
                            """);
                    }
                }
            }

            // Heap-allocate frozen blittable struct params for async safety.
            // In sync methods, EmitCdeclFrozenStructMarshalling uses stackalloc (fast but stack-lifetime).
            // In async methods, the stack frame may be gone by the time the callback fires.
            // Use NativeMemory.Alloc + MarshalToSwift instead, with cleanup via CopyBufferWithType in holder.
            if (frozenBlittableAsyncParams.Count > 0)
            {
                foreach (var p in frozenBlittableAsyncParams)
                {
                    var csName = NameProvider.GetMarshallingBaseName(p);
                    var typeRecord = _env.TypeDatabase.GetTypeRecordOrAnyType(p.SwiftTypeSpec);
                    var csTypeName = typeRecord.CSharpTypeName.FullyQualifiedName;
                    csWriter.WriteLines($"""
                        var {csName}Metadata = TypeMetadata.GetTypeMetadataOrThrow<{csTypeName}>();
                        IntPtr {csName}HeapBuffer = (IntPtr)NativeMemory.Alloc({csName}Metadata.Size);
                        var {csName}Span = new Span<byte>((byte*){csName}HeapBuffer, (int){csName}Metadata.Size);
                        SwiftMarshal.MarshalToSwift({csName}, ref {csName}Span);
                        IntPtr {csName}Ptr = {csName}HeapBuffer;
                        var {csName}CopyBufferWrapper = new CopyBufferWithType({csName}HeapBuffer, {csName}Metadata);
                        """);
                }
            }

            if (nonFrozenParams.Count > 0 || frozenBlittableAsyncParams.Count > 0)
            {
                // Now create the holder with copy buffer pointers AND original parameters AND self (for instance methods)
                // Original parameters must be kept alive to prevent GC from calling Destroy on them
                // while the async task is still running (InitializeWithCopy increments ref count,
                // but if original is destroyed, the internal storage could be freed prematurely)
                // Also keep 'this' alive for instance methods since SwiftSelf doesn't prevent GC
                // Include both non-frozen and frozen blittable copy buffer wrappers for cleanup
                var allCopyBufferWrappers = nonFrozenParams.Select(p => $"{NameProvider.GetMarshallingBaseName(p)}CopyBufferWrapper")
                    .Concat(frozenBlittableAsyncParams.Select(p => $"{NameProvider.GetMarshallingBaseName(p)}CopyBufferWrapper"));
                var copyBufferList = string.Join(", ", allCopyBufferWrappers);
                var originalParamList = string.Join(", ", nonFrozenParams.Select(p => $"(object){NameProvider.GetMarshallingBaseName(p)}"));

                // For Swift classes, retain the self pointer before the async call via the
                // isa-dispatching UnknownObjectRetain: 'self' may be an @objc:NSObject-rooted class
                // (objc_retain) or a pure-Swift class (swift_retain), and the kind-agnostic
                // RetainedSelfPtr cleanup releases it via UnknownObjectRelease — a native-only
                // swift_release over-releases an @objc self (issue #40). SwiftSelf passes a
                // raw pointer with no ARC semantics; by the time Swift's Task{} closure runs 'self'
                // may be deallocated, so the retain ensures Swift ARC tracks it.
                // Receiver handling: the single SelfRetain (class) or DeferredSelfHandle (struct)
                // field, plus a (object)this keep-alive. Static methods set neither.
                string selfFieldInit;
                string selfKeepAlive;
                bool isObjCRootedClass = isSwiftClass && _env.ParentDecl is ClassDecl asyncClassDecl && asyncClassDecl.IsObjCRooted;
                if (isInstanceMethod && isObjCRootedClass)
                {
                    // ObjC-rooted classes: Handle IS the Swift object pointer (no _payload buffer)
                    csWriter.WriteLines($$"""
            IntPtr _selfPtr = {{LiveHandleExpressions.ObjCSelf()}};
            global::Swift.Runtime.Arc.UnknownObjectRetain(_selfPtr);
            """);
                    selfFieldInit = "SelfRetain = new RetainedSelfPtr(_selfPtr)";
                    selfKeepAlive = "(object)this";
                }
                else if (isInstanceMethod && isSwiftClass)
                {
                    // For Swift classes, retain self and store a RetainedSelfPtr marker
                    // SwiftClassHandle: DangerousGetHandle() IS the Swift object pointer (no dereference)
                    // DangerousAddRef prevents concurrent finalizer from releasing handle before Arc.Retain
                    csWriter.WriteLines($$"""
            bool _selfSuccess = false;
            _handle.DangerousAddRef(ref _selfSuccess);
            IntPtr _selfPtr = _handle.DangerousGetHandle();
            global::Swift.Runtime.Arc.UnknownObjectRetain(_selfPtr);
            _handle.DangerousRelease();
            """);
                    selfFieldInit = "SelfRetain = new RetainedSelfPtr(_selfPtr)";
                    selfKeepAlive = "(object)this";
                }
                else if (isInstanceMethod)
                {
                    // For structs, keep 'this' alive and defer SafeHandle release until callback
                    selfFieldInit = "DeferredSelfHandle = new DeferredSafeHandleRelease(_payload)";
                    selfKeepAlive = "(object)this";
                }
                else
                {
                    selfFieldInit = "";
                    selfKeepAlive = "";
                }

                // Keep-alives: the receiver 'this' (instance methods) plus the original non-frozen
                // parameter objects — pinned so GC can't Destroy them while the async task runs
                // (InitializeWithCopy bumped the refcount, but a destroyed original could free the
                // internal storage prematurely). originalParamList is empty when only frozen
                // blittable params exist.
                string keepAliveList = AsyncHarnessEmitter.CombineKeepAlives(selfKeepAlive, originalParamList);
                // Async deferred-dispose containers (SwiftArray<T> / SwiftSet<T> /
                // SwiftDictionary<K,V>) are allocated below by EmitTypeConversions and
                // appended to _asyncDeferredList so their lifetime extends past tcs.Task —
                // the Swift continuation reads the buffer on its own thread after the
                // foreground wrapper has returned. Without this hand-off the container's
                // 'using var' would dispose the buffer before Swift dereferences it.
                bool needsDeferredList = RequiresAsyncDeferredDisposeList();
                csWriter.WriteLines($$"""
            TaskCompletionSource{{(isEmptyTuple ? "" : $"<{_wrapperSignature.ReturnType}>")}} _tcs = new TaskCompletionSource{{(isEmptyTuple ? "" : $"<{_wrapperSignature.ReturnType}>")}}(global::System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            """);
                if (needsDeferredList)
                    csWriter.WriteLine("AsyncDeferredDisposeList _asyncDeferredList = new AsyncDeferredDisposeList();");
                csWriter.WriteLine(AsyncHarnessEmitter.BuildTypedHolderConstruction(
                    "_asyncCallHolder", "_tcs", selfFieldInit,
                    needsDeferredList ? "_asyncDeferredList" : null, copyBufferList, keepAliveList));
                csWriter.WriteLine($"GCHandle {AsyncHandleName} = GCHandle.Alloc(_asyncCallHolder, GCHandleType.Normal);");
            }
            else if (isInstanceMethod)
            {
                // No non-frozen parameters, but still need to keep 'this' alive for instance methods
                // For Swift classes, also retain self to prevent deallocation during async execution
                bool isObjCRootedClassNoParams = isSwiftClass && _env.ParentDecl is ClassDecl asyncClassDeclNoParams && asyncClassDeclNoParams.IsObjCRooted;
                bool needsDeferredList = RequiresAsyncDeferredDisposeList();
                string selfFieldInit;
                if (isObjCRootedClassNoParams)
                {
                    // ObjC-rooted classes: Handle IS the Swift object pointer (no _payload buffer)
                    csWriter.WriteLines($$"""
            TaskCompletionSource{{(isEmptyTuple ? "" : $"<{_wrapperSignature.ReturnType}>")}} _tcs = new TaskCompletionSource{{(isEmptyTuple ? "" : $"<{_wrapperSignature.ReturnType}>")}}(global::System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            IntPtr _selfPtr = {{LiveHandleExpressions.ObjCSelf()}};
            global::Swift.Runtime.Arc.UnknownObjectRetain(_selfPtr);
            """);
                    selfFieldInit = "SelfRetain = new RetainedSelfPtr(_selfPtr)";
                }
                else if (isSwiftClass)
                {
                    // SwiftClassHandle: DangerousGetHandle() IS the Swift object pointer (no dereference)
                    // DangerousAddRef prevents concurrent finalizer from releasing handle before Arc.Retain
                    csWriter.WriteLines($$"""
            TaskCompletionSource{{(isEmptyTuple ? "" : $"<{_wrapperSignature.ReturnType}>")}} _tcs = new TaskCompletionSource{{(isEmptyTuple ? "" : $"<{_wrapperSignature.ReturnType}>")}}(global::System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            bool _selfSuccess = false;
            _handle.DangerousAddRef(ref _selfSuccess);
            IntPtr _selfPtr = _handle.DangerousGetHandle();
            global::Swift.Runtime.Arc.UnknownObjectRetain(_selfPtr);
            _handle.DangerousRelease();
            """);
                    selfFieldInit = "SelfRetain = new RetainedSelfPtr(_selfPtr)";
                }
                else
                {
                    // For structs, keep 'this' alive and defer SafeHandle release until callback
                    csWriter.WriteLines($$"""
            TaskCompletionSource{{(isEmptyTuple ? "" : $"<{_wrapperSignature.ReturnType}>")}} _tcs = new TaskCompletionSource{{(isEmptyTuple ? "" : $"<{_wrapperSignature.ReturnType}>")}}(global::System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            """);
                    selfFieldInit = "DeferredSelfHandle = new DeferredSafeHandleRelease(_payload)";
                }
                if (needsDeferredList)
                    csWriter.WriteLine("AsyncDeferredDisposeList _asyncDeferredList = new AsyncDeferredDisposeList();");
                csWriter.WriteLine(AsyncHarnessEmitter.BuildTypedHolderConstruction(
                    "_asyncCallHolder", "_tcs", selfFieldInit,
                    needsDeferredList ? "_asyncDeferredList" : null, copyBufferList: "", keepAliveList: "(object)this"));
                csWriter.WriteLine($"GCHandle {AsyncHandleName} = GCHandle.Alloc(_asyncCallHolder, GCHandleType.Normal);");
            }
            else
            {
                // Static method with no non-frozen parameters
                bool needsDeferredList = RequiresAsyncDeferredDisposeList();
                csWriter.WriteLines($$"""
            TaskCompletionSource{{(isEmptyTuple ? "" : $"<{_wrapperSignature.ReturnType}>")}} _tcs = new TaskCompletionSource{{(isEmptyTuple ? "" : $"<{_wrapperSignature.ReturnType}>")}}(global::System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            """);
                if (needsDeferredList)
                    csWriter.WriteLine("AsyncDeferredDisposeList _asyncDeferredList = new AsyncDeferredDisposeList();");
                csWriter.WriteLine(AsyncHarnessEmitter.BuildTypedHolderConstruction(
                    "_asyncCallHolder", "_tcs", selfFieldInit: "",
                    needsDeferredList ? "_asyncDeferredList" : null, copyBufferList: "", keepAliveList: ""));
                csWriter.WriteLine($"GCHandle {AsyncHandleName} = GCHandle.Alloc(_asyncCallHolder, GCHandleType.Normal);");
            }

            // Pre-cancel check: if token is already cancelled, clean up and return immediately —
            // Swift is never called, so a Canceled Task is the truth.
            // Once launched, the token only REQUESTS cancellation (SBW_CancelTask cancels the Swift
            // task); it never settles the Task. Swift cancellation is cooperative, so the Swift
            // function's own outcome settles it through the success/error callbacks: a value that
            // Swift committed after the request still completes the Task, CancellationError cancels
            // it, any other error faults it. That keeps the callbacks the TCS's only writer, so a
            // committed result is always delivered, never dropped behind a Canceled Task.
            var tcsTypeParam = isEmptyTuple ? "" : $"<{_wrapperSignature.ReturnType}>";
            var cancelTaskPrefix = AsyncCallbackPrefix;
            var preCancelCleanup = BuildHolderCleanupCode("_asyncCallHolder", "    ");
            csWriter.WriteLines($$"""
            if ({{CancellationTokenName}}.IsCancellationRequested)
            {
                // Clean up resources that were allocated for the async call
            """);
            csWriter.WriteLines(preCancelCleanup);
            csWriter.WriteLines($$"""
                {{AsyncHandleName}}.Free();
                return global::System.Threading.Tasks.Task.FromCanceled{{tcsTypeParam}}({{CancellationTokenName}});
            }
            long _sbwCancelKey = SwiftAsyncCancellation.NextCancelKey();
            if ({{CancellationTokenName}}.CanBeCanceled)
            {
                var _cancelRegistration = {{CancellationTokenName}}.Register(
                    static state => {{cancelTaskPrefix}}SBW_CancelTask((long)state!),
                    _sbwCancelKey);
                _asyncCallHolder.CancellationRegistration = new CancellationRegistrationHolder(_cancelRegistration, {{CancellationTokenName}});
            }
            """);

            // Open a try { around the foreground marshalling and the P/Invoke launch so that
            // an exception from a parameter conversion (e.g., SwiftArray<T>.FromEnumerable
            // when the user's IEnumerable enumerator throws — or any second-container conversion
            // that throws after the first container was already appended to _asyncDeferredList)
            // doesn't leak the GCHandle, the holder slots (RetainedSelfPtr, DeferredSafeHandleRelease,
            // CopyBufferWithType, CancellationRegistrationHolder, AsyncDeferredDisposeList items)
            // or the cancellation registration's SBW_CancelTask delegate (which would otherwise
            // fire against a freed handle). The matching catch + return _tcs.Task; pair is
            // emitted by EmitAsyncForegroundCleanupAndReturn, called from EmitReturnMethod
            // immediately before the async return.
            csWriter.WriteLine("try");
            csWriter.WriteLine("{");
            csWriter.Indent++;

            // Build parameter string - non-frozen types use UnsafeRawPointer in Swift wrapper
            // For tuple returns, flatten the tuple elements into separate callback parameters
            // because @convention(c) doesn't support Swift tuples
            var returnTypeArg = _env.MethodDecl.CSSignature.First();
            var tupleTypeSpecForCheck = _env.TupleHandler.IsTuple(returnTypeArg.SwiftTypeSpec)
                ? (TupleTypeSpec)returnTypeArg.SwiftTypeSpec : null;
            var isTupleReturn = tupleTypeSpecForCheck != null &&
                                (_env.TupleHandler.IsSupportedTuple(tupleTypeSpecForCheck) ||
                                 _env.TupleHandler.IsSupportedTuple(tupleTypeSpecForCheck, _genericContext));

            string callbackParams;
            string callbackResultArgs;
            string stringMarshalCode = "";  // UTF-8 marshalling for String returns
            if (isEmptyTuple)
            {
                callbackParams = "";
                callbackResultArgs = "";
            }
            else if (isTupleReturn)
            {
                // Flatten tuple elements for @convention(c) compatibility
                var tupleTypeSpec = (TupleTypeSpec)returnTypeArg.SwiftTypeSpec;
                var resultVar = $"result{_env.MethodDecl.Name}";

                // A NAMED tuple return — `(quotient: Int32, remainder: Int32)` — carries its
                // element labels in each element's TypeLabel, which TypeSpec.ToString() renders
                // as a `label: ` prefix. That is legal in a tuple TYPE but ILLEGAL in a
                // @convention(c) FUNCTION-type parameter list ("function types cannot have
                // argument labels"). Render the bare element type by transiently clearing the
                // label (single-threaded emit; restored immediately) so the flattened callback
                // param list and any MemoryLayout<...> reference use the unlabeled type.
                static string UnlabeledType(TypeSpec ts)
                {
                    var saved = ts.TypeLabel;
                    if (saved is null)
                        return ts.ToString();
                    ts.TypeLabel = null;
                    try { return ts.ToString(); }
                    finally { ts.TypeLabel = saved; }
                }

                // Build callback param types and invocation args, handling VALUE TYPES that
                // can't be passed by value in @convention(c) callbacks.
                // Non-primitive value types (Foundation.Data, Swift.String, frozen structs)
                // may have ABI issues: ObjC bridging, Mono JIT struct parameter bugs, or
                // size mismatches. Heap-allocate and pass via pointer to avoid these issues.
                //
                // Class types cross as their object pointers and Optional<Class> as itself; neither
                // is heap-allocated — the C# side unmarshals them as direct object pointers
                // (GetNSObject<T>, etc.).
                var elementTypes = new List<string>();
                var callbackArgParts = new List<string>();
                var heapAllocLines = new List<string>();
                var heapCleanupLines = new List<string>();
                // Build Swift generic param lookup for resolving τ_0_0 → T in tuple elements
                var swiftGenericParamLookup = new Dictionary<string, string>();
                foreach (var gp in _env.MethodDecl.GenericParameters)
                    swiftGenericParamLookup[gp.TypeName] = gp.SugaredTypeName;

                for (int i = 0; i < tupleTypeSpec.Elements.Count; i++)
                {
                    var element = tupleTypeSpec.Elements[i];
                    bool needsHeapAlloc = false;
                    bool isGenericTypeParam = TypeSpecHelpers.IsGenericTypeParameter(element);

                    // ObjCBridgeable value type (e.g., Foundation.URL → NSUrl): pass an opaque
                    // ObjC pointer through @convention(c) instead of raw struct bytes. Heap-alloc
                    // for raw bytes would force the C# side to MarshalFromSwift<NSUrl> from
                    // Foundation.URL layout, which neither matches the type nor implements ISwiftObject.
                    bool isElementObjCBridgeableValue = false;
                    bool isElementOptionalObjCBridgeableValue = false;
                    if (element is NamedTypeSpec _scanNamed)
                    {
                        if (_env.TypeDatabase.TryGetTypeRecord(_scanNamed, out var _scanRec)
                            && (_scanRec.Kind == TypeRecordKind.Struct || _scanRec.Kind == TypeRecordKind.Enum)
                            && MarshallingHelpers.IsObjCBridgeable(_scanRec))
                        {
                            isElementObjCBridgeableValue = true;
                        }
                        else if (_scanNamed.ContainsGenericParameters
                                 && _scanNamed.Name == "Swift.Optional"
                                 && _scanNamed.GenericParameters.Count > 0
                                 && _scanNamed.GenericParameters[0] is NamedTypeSpec _scanOptInner
                                 && _env.TypeDatabase.TryGetTypeRecord(_scanOptInner, out var _scanOptInnerRec)
                                 && (_scanOptInnerRec.Kind == TypeRecordKind.Struct || _scanOptInnerRec.Kind == TypeRecordKind.Enum)
                                 && MarshallingHelpers.IsObjCBridgeable(_scanOptInnerRec))
                        {
                            isElementOptionalObjCBridgeableValue = true;
                        }
                    }

                    // A simple enum crosses as the scalar its synchronous return crosses as (the C#
                    // constant of its case, or its raw value), which the C# callback parameter is
                    // typed as (GetPInvokeTypeForTupleElement). A heap copy's pointer would reach C#
                    // as the enum's value.
                    if (!isGenericTypeParam && element is NamedTypeSpec)
                    {
                        var (elementMapping, _) = CdeclReturnMapping.Classify(element, _env.TypeDatabase);
                        if (elementMapping.Kind == CdeclReturnKind.SimpleEnum)
                        {
                            elementTypes.Add(elementMapping.CdeclReturnType);
                            callbackArgParts.Add(CdeclReturnRenderer.SimpleEnumScalarExpression(
                                $"{resultVar}.{i}", element, _env.TypeDatabase, elementMapping));
                            continue;
                        }
                    }

                    // One predicate decides for both sides whether the C# side reads an element from
                    // a heap copy or as the value itself (IsAsyncTupleElementHeapCopied): a generic
                    // parameter, an existential and a non-primitive value are copied; a class and an
                    // Optional of one are already raw pointers in @convention(c), and ObjC-bridgeable
                    // values cross as retained object pointers.
                    needsHeapAlloc = IsAsyncTupleElementHeapCopied(element);

                    if (isElementObjCBridgeableValue)
                    {
                        // Inline retain-and-bridge: produces a +1 retained ObjC pointer that C#
                        // takes ownership of (GetNSObject + DangerousRelease balances the +1).
                        elementTypes.Add("Swift.UnsafeMutableRawPointer");
                        callbackArgParts.Add($"Swift.Unmanaged.passRetained({resultVar}.{i} as Swift.AnyObject).toOpaque()");
                        continue;
                    }
                    if (isElementOptionalObjCBridgeableValue)
                    {
                        // Optional<ObjCBridgeable>: nil → null pointer, .some → +1 retained ObjC pointer.
                        elementTypes.Add("Swift.UnsafeMutableRawPointer?");
                        callbackArgParts.Add($"{resultVar}.{i}.map {{ Swift.Unmanaged.passRetained($0 as Swift.AnyObject).toOpaque() }}");
                        continue;
                    }

                    if (needsHeapAlloc)
                    {
                        // Non-primitive value type or generic type param: heap-allocate and pass via pointer.
                        // C# reads the struct from the pointer via MarshalFromSwift or direct cast.
                        // Resolve generic type params (τ_0_0) to Swift sugared names (T) for MemoryLayout.
                        var rawName = UnlabeledType(element);
                        var swiftTypeName = swiftGenericParamLookup.TryGetValue(rawName, out var sugared)
                            ? sugared : rawName;
                        var ptrVar = $"_tupleBuf{i}";
                        elementTypes.Add("Swift.UnsafeMutableRawPointer");
                        callbackArgParts.Add(ptrVar);
                        // Protocol existential tuple elements need `(any P).self`, not `any P.self`.
                        var elementMetatype = swiftTypeName.StartsWith("any ")
                            ? $"({swiftTypeName}).self" : $"{swiftTypeName}.self";
                        heapAllocLines.Add(
                            $"let {ptrVar} = Swift.UnsafeMutableRawPointer.allocate(byteCount: Swift.MemoryLayout<{swiftTypeName}>.size, alignment: Swift.MemoryLayout<{swiftTypeName}>.alignment)\n" +
                            $"                        {ptrVar}.initializeMemory(as: {elementMetatype}, repeating: {resultVar}.{i}, count: 1)");
                        heapCleanupLines.Add(
                            $"{ptrVar}.assumingMemoryBound(to: {elementMetatype}).deinitialize(count: 1)\n" +
                            $"                        {ptrVar}.deallocate()");
                    }
                    else if (IsAsyncTupleClassElement(element))
                    {
                        // A @convention(c) parameter cannot name a Swift class that is not @objc, so
                        // a class crosses as its object pointer, which the C# side reads as IntPtr.
                        // The retain C# adopts is taken below (retainLines).
                        elementTypes.Add("Swift.UnsafeMutableRawPointer");
                        callbackArgParts.Add($"Swift.Unmanaged.passUnretained({resultVar}.{i} as Swift.AnyObject).toOpaque()");
                    }
                    else
                    {
                        elementTypes.Add(UnlabeledType(element));
                        callbackArgParts.Add($"{resultVar}.{i}");
                    }
                }
                callbackParams = string.Join(", ", elementTypes) + ", ";
                callbackResultArgs = string.Join(", ", callbackArgParts) + ", ";

                // Retain ObjC class objects in tuple elements for C# ownership.
                // When an ObjC class is passed through @convention(c), Swift passes the raw pointer
                // WITHOUT adding an extra ARC retain. C#'s GetNSObject<T> takes ownership of one
                // retain count, so we must add it explicitly here.
                // Bridgeable value types (e.g., Foundation.Data → NSData) are automatically bridged
                // with +1 retain by Swift, so they don't need this treatment.
                var retainLines = new List<string>();
                for (int i = 0; i < tupleTypeSpec.Elements.Count; i++)
                {
                    var element = tupleTypeSpec.Elements[i];
                    bool needsRetain = false;
                    bool isOptional = false;

                    if (element is NamedTypeSpec named)
                    {
                        if (named.ContainsGenericParameters)
                        {
                            // Check for Optional<ObjCClass> — inner type needs conditional retain
                            var baseName = SwiftTypeName.FromModuleQualifiedName(named.Name);
                            if (_env.TypeDatabase.TryGetTypeRecord(baseName, out var baseRec) &&
                                baseRec.CSharpTypeName.Name == "SwiftOptional" &&
                                named.GenericParameters.Count > 0 &&
                                named.GenericParameters[0] is NamedTypeSpec innerNamed)
                            {
                                if (_env.TypeDatabase.TryGetTypeRecord(innerNamed, out var innerRec) &&
                                    innerRec.Kind == TypeRecordKind.Class)
                                {
                                    needsRetain = true;
                                    isOptional = true;
                                }
                            }
                        }
                        else if (!IsSwiftPrimitive(named.ToString()))
                        {
                            // Non-primitive, non-generic: retain if it's a class type
                            if (_env.TypeDatabase.TryGetTypeRecord(named, out var rec) &&
                                rec.Kind == TypeRecordKind.Class)
                            {
                                needsRetain = true;
                            }
                        }
                    }

                    if (needsRetain)
                    {
                        var resultAccess = $"{resultVar}.{i}";
                        if (isOptional)
                        {
                            retainLines.Add(
                                $"if let _tupleObj{i} = {resultAccess} {{ _ = Swift.Unmanaged<Swift.AnyObject>.passRetained(_tupleObj{i} as Swift.AnyObject) }}");
                        }
                        else
                        {
                            retainLines.Add(
                                $"_ = Swift.Unmanaged<Swift.AnyObject>.passRetained({resultAccess} as Swift.AnyObject)");
                        }
                    }
                }
                // Build stringMarshalCode: data buffer allocation + ObjC retain lines
                var marshalParts = new List<string>();

                // Non-primitive types: allocate heap buffer before callback, cleanup via defer
                if (heapAllocLines.Count > 0)
                {
                    marshalParts.Add(
                        "// Heap-allocate non-primitive types for @convention(c) callback (avoids ABI issues)\n" +
                        "                        " + string.Join("\n                        ", heapAllocLines) + "\n" +
                        "                        defer {\n" +
                        "                            " + string.Join("\n                            ", heapCleanupLines) + "\n" +
                        "                        }");
                }

                if (retainLines.Count > 0)
                {
                    marshalParts.Add(
                        "// Retain ObjC class objects for C# ownership (GetNSObject takes ownership of this retain)\n" +
                        "                        " + string.Join("\n                        ", retainLines));
                }

                if (marshalParts.Count > 0)
                {
                    stringMarshalCode = string.Join("\n                        ", marshalParts);
                }
            }
            else if (isStringReturn)
            {
                // String return: pass UTF-8 (ptr, len) directly for @convention(c) compatibility
                // Custom structs aren't allowed in @convention(c) params, only primitives and pointers
                // Swift allocates UTF-8 buffer, C# copies and frees via SBW_Free
                callbackParams = "Swift.UnsafeMutablePointer<Swift.UInt8>, Swift.Int, ";
                callbackResultArgs = "_slicePtr, _sliceLen, ";
                var resultVar = $"result{_env.MethodDecl.Name}";
                // Always allocate (even empty strings get 1 byte) for simplicity.
                // C# always frees via SBW_Free - even 1-byte empty allocations are harmless.
                stringMarshalCode =
                    $"// Marshal String to UTF-8 (C# will free via SBW_Free)\n" +
                    $"                        var _utf8 = Swift.Array({resultVar}.utf8)\n" +
                    $"                        let _sliceLen = _utf8.count\n" +
                    $"                        let _slicePtr = Swift.UnsafeMutablePointer<Swift.UInt8>.allocate(capacity: Swift.max(_sliceLen, 1))\n" +
                    $"                        if _sliceLen > 0 {{\n" +
                    $"                            _slicePtr.initialize(from: &_utf8, count: _sliceLen)\n" +
                    $"                        }}";
            }
            else if (isArrayStringReturn)
            {
                // Array<String> return: serialize to flat buffer [count][lengths...][data...]
                // Same callback signature as String - just (ptr, len)
                callbackParams = "Swift.UnsafeMutablePointer<Swift.UInt8>, Swift.Int, ";
                callbackResultArgs = "_bufferPtr, _bufferLen, ";
                var resultVar = $"result{_env.MethodDecl.Name}";
                // Serialize array to flat buffer using explicit Int64 for wire format consistency
                // (avoids platform-sized Int ambiguity between Swift and C#)
                stringMarshalCode =
                    $"// Marshal Swift.Array<Swift.String> to flat buffer (C# will free via SBW_Free)\n" +
                    $"                        let _count = Swift.Int64({resultVar}.count)\n" +
                    $"                        var _lengths = [Swift.Int64]()\n" +
                    $"                        var _totalDataLen = 0\n" +
                    $"                        for _s in {resultVar} {{\n" +
                    $"                            let _utf8 = Swift.Array(_s.utf8)\n" +
                    $"                            _lengths.append(Swift.Int64(_utf8.count))\n" +
                    $"                            _totalDataLen += _utf8.count\n" +
                    $"                        }}\n" +
                    $"                        let _headerSize = Swift.MemoryLayout<Swift.Int64>.size * (1 + Swift.Int(_count))\n" +
                    $"                        let _bufferLen = _headerSize + _totalDataLen\n" +
                    $"                        let _bufferPtr = Swift.UnsafeMutablePointer<Swift.UInt8>.allocate(capacity: Swift.max(_bufferLen, 1))\n" +
                    $"                        // Write header: count followed by lengths (all Swift.Int64)\n" +
                    $"                        _bufferPtr.withMemoryRebound(to: Swift.Int64.self, capacity: 1 + Swift.Int(_count)) {{ _intPtr in\n" +
                    $"                            _intPtr[0] = _count\n" +
                    $"                            for _i in 0..<Swift.Int(_count) {{\n" +
                    $"                                _intPtr[1 + _i] = _lengths[_i]\n" +
                    $"                            }}\n" +
                    $"                        }}\n" +
                    $"                        // Write string data after header\n" +
                    $"                        var _dataOffset = _headerSize\n" +
                    $"                        for _s in {resultVar} {{\n" +
                    $"                            var _utf8 = Swift.Array(_s.utf8)\n" +
                    $"                            if !_utf8.isEmpty {{\n" +
                    $"                                (_bufferPtr + _dataOffset).initialize(from: &_utf8, count: _utf8.count)\n" +
                    $"                            }}\n" +
                    $"                            _dataOffset += _utf8.count\n" +
                    $"                        }}";
            }
            else if (returnTypeArg.IsGeneric)
            {
                callbackParams = _env.MethodDecl.GenericParameters[0].SugaredTypeName + ", ";
                callbackResultArgs = $"result{_env.MethodDecl.Name} as! {_env.MethodDecl.GenericParameters[0].SugaredTypeName}, ";
            }
            else
            {
                // For non-primitive types (classes, enums, structs), @convention(c) doesn't allow
                // passing Swift types directly. We must use OpaquePointer and allocate memory.
                var returnTypeName = returnTypeSpec.ToString();
                bool isComplexType = !IsSwiftPrimitive(returnTypeName);

                if (isComplexType)
                {
                    // Complex types: allocate memory, store result, pass pointer
                    callbackParams = "Swift.OpaquePointer, ";
                    callbackResultArgs = "_resultPtr, ";
                    var resultVar = $"result{_env.MethodDecl.Name}";
                    var swiftReturnType = returnTypeSpec.ToString();

                    // DynamicSelf (Self return type): resolve to the parent class type.
                    // Async wrappers are emitted as free functions where bare "Self" is invalid.
                    // DynamicSelf is only allowed for class parents (validation gate in WrapperValidation),
                    // so we can safely treat it as a class and use the parent type name.
                    if (returnTypeSpec.IsDynamicSelf && _env.ParentDecl is TypeDecl dynamicSelfParent)
                    {
                        swiftReturnType = dynamicSelfParent.SwiftTypeName.ModuleQualifiedName;
                    }

                    // Check if this is a class type (needs retain to prevent ARC deallocation)
                    _env.TypeDatabase.TryGetTypeRecord(returnTypeSpec, out var complexReturnTypeRecord);
                    bool isClassType = complexReturnTypeRecord?.Kind == TypeRecordKind.Class
                                       || returnTypeSpec.IsDynamicSelf;

                    // ObjC-bridgeable value types (Foundation.URL → NSUrl, URLRequest → NSUrlRequest,
                    // Decimal → NSDecimalNumber): bridge to a +1 retained NS pointer via `as AnyObject`,
                    // mirroring the class-type ABI (8-byte carrier holding a pointer, not struct bytes).
                    // Without this, `initializeMemory(as: URL.self, ...)` stamps Swift URL bytes into
                    // the carrier and the C# side reads it via SwiftObjectHelper<NSUrl> — failing
                    // CS0311 because NSUrl does not implement ISwiftObject.
                    bool isObjCBridgeableValue = !isClassType && complexReturnTypeRecord != null
                        && MarshallingHelpers.IsObjCBridgeable(complexReturnTypeRecord)
                        && (complexReturnTypeRecord.Kind == TypeRecordKind.Struct
                            || complexReturnTypeRecord.Kind == TypeRecordKind.Enum);

                    // Optional<ClassType>: unwrap optional, retain if .some, store nil if .none.
                    // Uses the same nullable pointer ABI as sync @_cdecl wrappers (OptionalClassPointer).
                    // Must check AFTER isClassType since isClassType handles non-optional classes.
                    bool isOptionalClassType = !isClassType && !isObjCBridgeableValue &&
                        CdeclParamMapper.IsOptionalWithReferenceInner(returnTypeSpec, _env.TypeDatabase);

                    // Optional<Container<ObjCBridgeable>> (Bug #5): bridges through `as AnyObject` to
                    // NSArray/NSDictionary/NSSet exactly the way sync ObjCBridge container returns
                    // already do. Shares the Swift wrapper code with isOptionalClassType — both produce
                    // a +1 retained pointer or 0 for nil. The C# side branches on TryGetOptionalMarshalType
                    // returning containerBridgeConversion. Without this branch the wrapper would emit a
                    // raw copyMemory of Swift's Array<URL> storage pointer, which is Foundation._SwiftURL
                    // — not an NSObject — so ArrayFromHandle crashes the ObjC registrar at runtime.
                    bool isOptionalObjCContainer = !isClassType && !isObjCBridgeableValue && !isOptionalClassType &&
                        IsOptionalObjCBridgeContainerReturn(returnTypeSpec);

                    // Top-level non-optional Container<ObjCBridgeable> (e.g. `[URL]`, `Set<URL>`,
                    // `[String: URL]`): same `as AnyObject` bridge as the optional variant, minus
                    // the unwrap. Without this branch we'd `initializeMemory(as: Array<URL>.self,
                    // ...)` — stamping `_ContiguousArrayStorage<URL>` bits into the carrier — and
                    // the C# side would feed that pointer to `ArrayFromHandleFunc<NSUrl>(_ptr, ...)`,
                    // which crashes because `_SwiftURL` is not an NSObject. Pairs with the
                    // `usesObjCContainerBridge` branch in TryGetCollectionAsyncInfo.
                    bool isTopLevelObjCContainer = !isClassType && !isObjCBridgeableValue && !isOptionalClassType &&
                        !isOptionalObjCContainer &&
                        IsTopLevelObjCBridgeContainerReturn(returnTypeSpec);

                    // Allocate memory and place a properly-initialized Swift value in it.
                    // `storeBytes(of:as:)` requires BitwiseCopyable (Swift 6+). `copyMemory`
                    // produces raw bits aliased to the source, which is unsafe for non-trivial
                    // value witnesses (weak/unowned storage, resilient fields). `initializeMemory`
                    // is the documented pattern for structs/enums — it runs the value's copy
                    // witness, so the carrier holds its own +1 on internal references.
                    // The C# callback then VWT-InitializeWithCopies into a NativeMemory-owned
                    // buffer and runs VWT Destroy on this carrier before SBW_Free.
                    // Protocol existential metatypes need parentheses: `(any P).self`, not
                    // `any P.self` (the latter parses as `any (P.self)` and fails to compile,
                    // silently stripping the wrapper). Concrete returns keep the bare form.
                    var structEnumMetatype = swiftReturnType.StartsWith("any ")
                        ? $"({swiftReturnType}).self" : $"{swiftReturnType}.self";

                    // `initializeMemory(as:repeating:count:)` is declared on a Copyable element — it
                    // repeats the value, so a ~Copyable return type does not satisfy its constraint
                    // and the wrapper stops compiling, which costs the member its binding. The
                    // move-initializing form takes the result instead of repeating it, which is what
                    // this carrier wants anyway: the harness owns the allocation outright and the C#
                    // side takes the value straight back out of it. Restricted to ~Copyable returns
                    // so every copyable member keeps the exact wrapper text it has today.
                    bool returnIsNonCopyable = WrapperValidation.IsNonCopyableType(
                        returnTypeSpec, _env.TypeDatabase, _env.MethodDecl.ModuleDecl);

                    string structEnumCopyCode = returnIsNonCopyable
                        ? $"                            let _typedPtr = Swift.UnsafeMutablePointer<{swiftReturnType}>.allocate(capacity: 1)\n" +
                          $"                            _typedPtr.initialize(to: {resultVar})\n" +
                          $"                            let _rawPtr = Swift.UnsafeMutableRawPointer(_typedPtr)\n"
                        : $"                            let _rawPtr = Swift.UnsafeMutableRawPointer.allocate(\n" +
                          $"                                byteCount: Swift.MemoryLayout<{swiftReturnType}>.size,\n" +
                          $"                                alignment: Swift.MemoryLayout<{swiftReturnType}>.alignment)\n" +
                          $"                            _rawPtr.initializeMemory(as: {structEnumMetatype}, repeating: {resultVar}, count: 1)\n";

                    stringMarshalCode =
                        $"// Marshal complex type to pointer for C# callback\n" +
                        $"                        let _resultPtr: Swift.OpaquePointer\n" +
                        $"                        do {{\n" +
                        ((isClassType || isObjCBridgeableValue || isTopLevelObjCContainer)
                            ? // Classes and top-level ObjC-bridge containers: retain and store the
                              // opaque pointer directly. For classes, `as AnyObject` is a no-op
                              // pointer cast; for `[URL]` / `Set<URL>` / `[String: URL]` it dispatches
                              // through `_ObjectiveCBridgeable` to produce a real NSArray/NSDictionary/NSSet
                              // with +1 retain (NOT the raw `_ContiguousArrayStorage` / `Foundation._SwiftURL`,
                              // which crash ObjC registrar lookup). `Unmanaged.passRetained` increments
                              // refcount; `toOpaque()` returns UnsafeMutableRawPointer which IS BitwiseCopyable,
                              // avoiding the storeBytes restriction. C# reads the IntPtr from the 8-byte
                              // carrier and either MarshalFromSwift (class) or ArrayFromHandle/GetINativeObject
                              // (container) takes ownership of the +1 retain.
                              $"                            let _rawPtr = Swift.UnsafeMutableRawPointer.allocate(\n" +
                              $"                                byteCount: Swift.MemoryLayout<Swift.UnsafeMutableRawPointer>.size,\n" +
                              $"                                alignment: Swift.MemoryLayout<Swift.UnsafeMutableRawPointer>.alignment)\n" +
                              $"                            _rawPtr.storeBytes(of: Swift.Unmanaged.passRetained({resultVar} as Swift.AnyObject).toOpaque(), as: Swift.UnsafeMutableRawPointer.self)\n"
                            : (isOptionalClassType || isOptionalObjCContainer)
                              ? // Optional<ClassType> and Optional<Container<ObjCBridgeable>> share this shape:
                                // unwrap, retain if .some, store zero (nil) if .none. The `as AnyObject` cast
                                // is the bridging hook — for class inners it's a no-op pointer cast, for
                                // ObjC-bridge containers it dispatches through _ObjectiveCBridgeable to produce
                                // a real NSArray/NSDictionary/NSSet with +1 retain (NOT the raw Swift storage
                                // class). C# reads pointer from buffer, checks for IntPtr.Zero (nil), then
                                // either MarshalFromSwift (class inner) or ArrayFromHandle (container inner).
                                $"                            let _rawPtr = Swift.UnsafeMutableRawPointer.allocate(\n" +
                                $"                                byteCount: Swift.MemoryLayout<Swift.UnsafeMutableRawPointer>.size,\n" +
                                $"                                alignment: Swift.MemoryLayout<Swift.UnsafeMutableRawPointer>.alignment)\n" +
                                $"                            if let _unwrapped = {resultVar} {{\n" +
                                $"                                _rawPtr.storeBytes(of: Swift.Unmanaged.passRetained(_unwrapped as Swift.AnyObject).toOpaque(), as: Swift.UnsafeMutableRawPointer.self)\n" +
                                $"                            }} else {{\n" +
                                $"                                _rawPtr.storeBytes(of: 0, as: Swift.Int.self)\n" +
                                $"                            }}\n"
                              : structEnumCopyCode) +
                        $"                            _resultPtr = Swift.OpaquePointer(_rawPtr)\n" +
                        $"                        }}";
                }
                else
                {
                    // Primitive types can be passed directly through @convention(c)
                    callbackParams = returnTypeArg.SwiftTypeSpec + ", ";
                    callbackResultArgs = $"result{_env.MethodDecl.Name}, ";
                }
            }

            // Unified wire format: a single 6-param error callback shape covers
            // typed-throws, plain-throws cascade, and untyped-throws fallback. Param order:
            //   (errorPtr?, errorSize, messagePtr?, isCancellation, _sbwTask, errorTypeId)
            // Optional pointers so cancellation / untyped / fallthrough branches can pass nil.
            // errorTypeId is the wire discriminator: 0 = untyped fallback (bare SwiftException),
            // > 0 = registry id resolved to SwiftException<TError> by the per-module C# helper.
            // The typed-throws path uses a static error type known at compile time and ignores
            // errorTypeId / errorSize on the C# side; it still emits the unified shape so the
            // generated delegate type is identical across the three branches.
            const string UnifiedSwiftCallbackSignature =
                "(Swift.UnsafeRawPointer?, Swift.Int, Swift.UnsafePointer<Swift.CChar>?, Swift.Int32, Swift.Int64, Swift.Int32) -> Swift.Void";
            string errorCallbackSwiftParam =
                $"errorCallback: @escaping @convention(c) {UnifiedSwiftCallbackSignature}";

            // Pre-compute the Swift catch block body for typed vs cascade vs untyped throws
            // (all branches emit the unified-shape callback invocation; only the body around
            // it differs — typed allocates a static-typed buffer, cascade delegates to the
            // module dispatcher, untyped passes nil/0 for the unused payload fields).
            string swiftCatchBody = BuildSwiftCatchBody("                        ");
            string swiftCatchBodyExt = BuildSwiftCatchBody("                            ");

            bool usesCdecl = _env.MethodDecl.UsesCdeclMethodWrapper;
            // For @_cdecl: param labels become `_` (unlabeled), remove @escaping from @convention(c)
            string cdeclErrorCallback =
                $"_ errorCallback: @convention(c) {UnifiedSwiftCallbackSignature}";
            var baseParams = usesCdecl
                ? new[]
                {
                    $"_ callback: @convention(c) ({callbackParams}Swift.Int64) -> Swift.Void",
                    cdeclErrorCallback,
                    "_ _sbwTask: Swift.Int64",
                    "_ _sbwCancelKey: Swift.Int64"
                }
                : new[]
                {
                    $"callback: @escaping @convention(c) ({callbackParams}Swift.Int64) -> Swift.Void",
                    errorCallbackSwiftParam,
                    "_sbwTask: Swift.Int64",
                    "_sbwCancelKey: Swift.Int64"
                };

            // Reconstruction code for @_cdecl converted params (emitted before Task {})
            var cdeclReconstructionLines = new List<string>();

            // Baseline async closure params (throwing + non-throwing): routed
            // through the dedicated Swift-side adapter bridge. Collected here so
            // both the param list and method-call arg list can special-case them,
            // and the outer wrapper can inject the adapter construction before the
            // `try await` line.
            var baselineAsyncClosureParams = usesCdecl
                ? _env.MethodDecl.CSSignature.Skip(1)
                    .Where(p => p.SwiftTypeSpec is ClosureTypeSpec cts
                        && _env.ClosureHandler.IsBaselineAsyncClosure(cts))
                    .ToList()
                : new List<ArgumentDecl>();

            // Sibling bindings so a reserved-name escape in the @_cdecl catchall below also dodges a
            // sibling user param. Captured by the projection lambda.
            var asyncSiblings = CdeclParamMapper.CollectSiblingBindingNames(_env.MethodDecl.CSSignature.Skip(1));

            // Non-async closure params — bare @escaping AND Optional<Closure> — ride the same
            // (funcPtr, context) pointer pair the synchronous @_cdecl closure wrapper uses, so the
            // async path adds no carrier of its own. The gate is shared with
            // WrapperValidation.IsAsyncCdeclEligible: a param it admits here is exactly a param the
            // C# side widened into MarshalledType.CdeclClosureFuncPtr + CdeclClosureContext, and a
            // param it rejects made the whole method ineligible for async @_cdecl promotion (so it
            // is reported as a skip rather than emitted against a mismatched signature).
            var syncClosureParams = usesCdecl
                ? _env.MethodDecl.CSSignature.Skip(1)
                    .Where(p => WrapperValidation.IsAsyncCdeclBridgeableSyncClosure(_env, p))
                    .ToList()
                : new List<ArgumentDecl>();
            // Adapter construction lines, emitted with the other pre-Task reads: the adapter must
            // exist before `Task {}` so the task body can capture it.
            var syncClosureAdapterLines = new List<string>();
            // Swift binding name per bridged closure param. The FuncPtr/Context params, the adapter
            // variable and the call-site reference all derive from this one string so they cannot
            // drift apart. Built off the same PrivateName-or-Name raw label the sibling set was
            // collected from, so the self-exclusion inside BuildSwiftBindingName lines up.
            //
            // Keyed by PARAMETER IDENTITY, not by `Name`: `Name` is the external Swift label, and
            // Swift permits two parameters to share one (`f(x callback: ((Int32) -> Void)?, x
            // trailing: Int32)` typechecks). A label-keyed map both collides two closures onto one
            // entry and makes an unrelated later parameter that happens to share the label match
            // the closure arm. ArgumentDecl is a `record`, so value equality would collide equally
            // shaped siblings — reference identity is the only stable key.
            var syncClosureBindingNames =
                new Dictionary<ArgumentDecl, string>(ReferenceEqualityComparer.Instance);
            foreach (var scp in syncClosureParams)
            {
                var scpRawLabel = !string.IsNullOrEmpty(scp.PrivateName) ? scp.PrivateName : scp.Name;
                syncClosureBindingNames[scp] =
                    CdeclParamMapper.BuildSwiftBindingName(scpRawLabel, asyncSiblings);
            }

            var methodParams = _env.MethodDecl.CSSignature
                .Skip(1)
                .Select(p =>
                {
                    // Check if this is a non-frozen parameter that needs UnsafeRawPointer
                    if (nonFrozenParams.Any(nfp => ReferenceEquals(nfp, p)))
                    {
                        return usesCdecl ? $"_ {p.Name}: Swift.UnsafeRawPointer" : $"{p.Name}: Swift.UnsafeRawPointer";
                    }
                    if (p.IsGeneric)
                    {
                        return $"{p.Name}: {_env.MethodDecl.GenericParameters.Find(g => g.TypeName == p.SwiftTypeSpec.ToString())!.SugaredTypeName}";
                    }
                    // Baseline async-throwing closure param: widen to (contextPtr, startFunc)
                    // pair matching the C# P/Invoke. The handoff struct (Sendable shim) must
                    // be constructed BEFORE Task {} so the task can capture it — raw pointers
                    // are non-Sendable in Swift 6. The adapter closure itself is built inside
                    // Task {} via adapterSetupCode before the try-await call.
                    if (baselineAsyncClosureParams.Any(bp => ReferenceEquals(bp, p)))
                    {
                        cdeclReconstructionLines.Add(ClosureEmitter.BuildAsyncClosureHandoffInit(p.Name));
                        // Per-arity @convention(c) startFunc: args widen the middle of the signature
                        // (ctx, box, A0_abi, A1_abi, …, successFP, errorFP).
                        return ClosureEmitter.BuildAsyncClosureBridgeParameters(
                            p.Name, (ClosureTypeSpec)p.SwiftTypeSpec, _env.ClosureHandler);
                    }
                    // Non-async closure param on a @_cdecl async wrapper — bare @escaping or
                    // Optional<Closure>. Widen to the same (funcPtr, context) pointer pair the
                    // synchronous @_cdecl closure wrapper uses and rebuild a native Swift closure
                    // from it, so the C# P/Invoke and this signature agree word for word. Emitted
                    // ahead of the `p.SwiftTypeSpec is ClosureTypeSpec` arm below (which declares a
                    // native Swift closure and is only reachable on the non-cdecl @_silgen_name
                    // path) and ahead of the @_cdecl catchall (which would lower an
                    // Optional<Closure> to a single UnsafeRawPointer and dereference the incoming
                    // function-pointer word as an Optional<closure>).
                    if (syncClosureBindingNames.TryGetValue(p, out var syncClosureName))
                    {
                        var syncClosureSpec = _env.ClosureHandler.GetClosureTypeSpec(p)!;
                        bool syncClosureIsOptional = _env.ClosureHandler.IsOptionalClosure(p.SwiftTypeSpec);
                        // Always true here: IsAsyncCdeclBridgeableSyncClosure admits only
                        // effectively-escaping closures, because the adapter is captured by the
                        // detached Task and invoked after this @_cdecl has already returned.
                        bool syncClosureIsEscaping = WrapperValidation.IsEffectivelyEscaping(
                            syncClosureSpec, p.SwiftTypeSpec, _env.ClosureHandler);
                        if (syncClosureIsEscaping)
                            ClosureContextHelperEmitter.EmitIfNeeded(swiftWriter, _emissionContext);
                        syncClosureAdapterLines.AddRange(ClosureEmitter.GetSwiftClosureAdapterCode(
                            syncClosureName, syncClosureSpec, _env.ClosureHandler,
                            syncClosureIsOptional, syncClosureIsEscaping,
                            swiftWriter, _emissionContext,
                            _env.MethodDecl.ModuleDecl?.Name ?? "SwiftBindings"));
                        return $"_ {syncClosureName}FuncPtr: Swift.UnsafeMutableRawPointer?, "
                             + $"_ {syncClosureName}Context: Swift.UnsafeMutableRawPointer?";
                    }
                    // For closure parameters in async wrappers, closures are captured by Task {}
                    // which requires @escaping (outlives function) and @Sendable (concurrency safety).
                    if (p.SwiftTypeSpec is ClosureTypeSpec)
                    {
                        var swiftType = ExistentialBypassEmitter.RenderSwiftTypeSpec(p.SwiftTypeSpec);
                        if (!swiftType.StartsWith("@escaping"))
                        {
                            swiftType = !swiftType.Contains("@Sendable")
                                ? $"@escaping @Sendable {swiftType}"
                                : $"@escaping {swiftType}";
                        }
                        else if (!swiftType.Contains("@Sendable"))
                        {
                            swiftType = swiftType.Replace("@escaping ", "@escaping @Sendable ");
                        }
                        return $"{p.Name}: {swiftType}";
                    }
                    // Large Optional params: accept UnsafeRawPointer, dereference before Task {}
                    if (largeOptionalParams.Any(lop => ReferenceEquals(lop, p)))
                    {
                        return usesCdecl ? $"_ {p.Name}: Swift.UnsafeRawPointer" : $"{p.Name}: Swift.UnsafeRawPointer";
                    }
                    // @_cdecl catchall: convert to C-compatible types via GetCdeclParamMapping
                    if (usesCdecl)
                    {
                        var label = !string.IsNullOrEmpty(p.PrivateName) ? p.PrivateName : p.Name;
                        var (cdeclParam, reconstruction, _) =
                            CdeclParamMapper.Map(p, label, _env, omitLabels: true, reservedSiblings: asyncSiblings);
                        if (reconstruction != null) cdeclReconstructionLines.Add(reconstruction);
                        return cdeclParam;
                    }
                    return $"{p.Name}: {p.SwiftTypeSpec}";
                });

            // Compute parent type info early — needed by multiple decisions below.
            var parentTypeName = (_env.ParentDecl as TypeDecl)?.SwiftTypeName;
            var isAsyncInstanceMethod = parentTypeName != null && isInstanceMethod && _env.MethodDecl.MethodType != MethodType.Static;
            bool isGenericParentType = _env.ParentDecl is TypeDecl { IsGeneric: true };
            bool useExtensionForGenericAsync = isAsyncInstanceMethod && isGenericParentType && !usesCdecl;

            // For async instance methods, add _self parameter so the wrapper operates on
            // the correct instance (not hardcoded .shared for singleton classes).
            // @_cdecl uses UnsafeMutableRawPointer; @_silgen_name uses OpaquePointer.
            // Extension methods (generic parent types) don't need _self — self is implicit in ABI.
            var needsSelfParam = _env.ParentDecl is TypeDecl && isInstanceMethod
                && _env.MethodDecl.MethodType != MethodType.Static
                && !useExtensionForGenericAsync;
            var selfParam = needsSelfParam
                ? (usesCdecl ? new[] { "_ _self: Swift.UnsafeMutableRawPointer" } : new[] { "_self: Swift.OpaquePointer" })
                : Array.Empty<string>();

            string parameters = string.Join(", ", baseParams.Concat(methodParams).Concat(selfParam));

            // For extension methods, generic params come from the extension scope — don't redeclare them.
            // Only add generic params for method-own generics (not parent-type generics).
            var genericParams = _env.MethodDecl.IsGeneric switch
            {
                true when !useExtensionForGenericAsync =>
                    $"<{string.Join(", ", _env.MethodDecl.GenericParameters.Select(p => p.SugaredTypeName))}>",
                true when useExtensionForGenericAsync && WrapperValidation.HasMethodOwnGenericParameters(_env.MethodDecl) =>
                    BuildMethodOwnGenericParams(_env.MethodDecl),
                _ => ""
            };

            var whereClause = (!useExtensionForGenericAsync && _env.MethodDecl.IsGeneric)
                ? WrapperEmitterHelpers.BuildSwiftWhereClause(_env.MethodDecl.GenericParameters)
                : "";

            // Generate code to read non-frozen parameters via .pointee
            // C# created proper copies using InitializeWithCopy (handles reference counting).
            // Read non-frozen parameters via .pointee (bitwise copy, doesn't affect ref count).
            // The copy buffer created by C#'s InitializeWithCopy owns a proper reference.
            // C# will call Destroy on the copy buffer after callback completes.
            var readCode = nonFrozenParams.Count > 0
                ? string.Join("\n        ", nonFrozenParams.Select(p =>
                {
                    var swiftTypeName = SwiftTypeNameHelper.GetSwiftTypeNameForMetatype(p.SwiftTypeSpec);
                    var isExistential = _env.ExistentialHandler.IsExistential(p.SwiftTypeSpec);
                    return isExistential
                        ? $"let {p.Name}Value = {p.Name}.load(as: {swiftTypeName}.self)"
                        : $"let {p.Name}Value = {p.Name}.assumingMemoryBound(to: {swiftTypeName}.self).pointee";
                }))
                : "";

            // Append large optional param deref lines (read before Task {} for async safety)
            if (largeOptionalParams.Count > 0)
            {
                var optDeref = string.Join("\n        ", largeOptionalParams.Select(p =>
                    OptionalPointerWrapperEmitter.GetDerefCode(p, p.Name, p.Name, _env.TypeDatabase)));
                readCode = readCode.Length > 0
                    ? readCode + "\n        " + optDeref
                    : optDeref;
            }

            // Append @_cdecl reconstruction lines (read before Task {} for async safety)
            if (cdeclReconstructionLines.Count > 0)
            {
                var cdeclDeref = string.Join("\n        ", cdeclReconstructionLines);
                readCode = readCode.Length > 0
                    ? readCode + "\n        " + cdeclDeref
                    : cdeclDeref;
                hasReadCode = true;
            }

            // Rebuild the native Swift closure from the (funcPtr, context) pair BEFORE Task {} —
            // the task body captures `_adapted_{name}`, so the adapter has to already exist, and
            // the raw pointers it is built from are non-Sendable and must not cross into the task.
            if (syncClosureAdapterLines.Count > 0)
            {
                var syncClosureSetup = string.Join("\n        ", syncClosureAdapterLines);
                readCode = readCode.Length > 0
                    ? readCode + "\n        " + syncClosureSetup
                    : syncClosureSetup;
                hasReadCode = true;
            }

            // Generate argument list for the actual Swift method call: each argument's label and value,
            // kept apart so a call by full name can move the labels into the callee.
            var methodCallArgs = _env.MethodDecl.CSSignature.Skip(1)
                .Select(p => SwiftOverloadCallPinning.SplitCallArgLabel(p, BuildMethodCallArg(p))).ToList();
            methodCallArgs = WithPinnedOmittedDefaults(_env.MethodDecl, methodCallArgs, _env.TypeDatabase);
            string BuildMethodCallArg(ArgumentDecl p)
            {
                // In @_cdecl mode, the function parameter uses PrivateName (Swift internal name)
                // while Name is the Swift external label. Use the correct variable name.
                var varName = (usesCdecl && !string.IsNullOrEmpty(p.PrivateName)) ? p.PrivateName : p.Name;
                // CdeclParamMapper.Map escapes this binding when it collides with an injected
                // synthetic (resultPtr/_self/…) OR a sibling user binding; mirror that here so
                // the call references the same (possibly renamed) binding. No-op when there's no
                // collision. Self-excluded from the sibling set (same as Map).
                if (usesCdecl)
                    varName = NameProvider.EscapeReservedSwiftWrapperLabel(
                        varName, CdeclParamMapper.ExcludeSelf(asyncSiblings, varName));
                // Provenance-aware call label (canonical builder) — preserves labels that
                // genuinely begin with '_' (e.g. _self) and backtick-escapes keywords.
                var argName = $"{CdeclParamMapper.BuildSwiftCallArgLabel(p)}{varName}";

                // For baseline async-throwing closure params, the adapter closure built
                // inside Task {} substitutes for the original closure arg at the call site.
                if (baselineAsyncClosureParams.Any(bp => ReferenceEquals(bp, p)))
                {
                    // Provenance-aware call label (canonical builder) — preserves labels that
                    // genuinely begin with '_' (e.g. _self) and backtick-escapes keywords.
                    var label = CdeclParamMapper.BuildSwiftCallArgLabel(p);
                    return $"{label}{SwiftClosureArgument.Render(ClosureEmitter.GetAdaptedClosureVarName(p.Name), _env.ClosureHandler.GetClosureTypeSpec(p))}";
                }
                // Bridged non-async closure param: pass the adapter rebuilt from the
                // (funcPtr, context) pair, never the raw pointers.
                if (syncClosureBindingNames.TryGetValue(p, out var syncClosureCallName))
                {
                    var label = CdeclParamMapper.BuildSwiftCallArgLabel(p);
                    return $"{label}{SwiftClosureArgument.Render($"_adapted_{syncClosureCallName}", _env.ClosureHandler.GetClosureTypeSpec(p))}";
                }
                // For non-frozen params, use the captured value
                if (nonFrozenParams.Any(nfp => ReferenceEquals(nfp, p)))
                {
                    // Provenance-aware call label (canonical builder) — preserves labels that
                    // genuinely begin with '_' (e.g. _self) and backtick-escapes keywords.
                    var label = CdeclParamMapper.BuildSwiftCallArgLabel(p);
                    return $"{label}{p.Name}Value";
                }
                // For large optional params, use the deref'd value
                if (largeOptionalParams.Any(lop => ReferenceEquals(lop, p)))
                {
                    // Provenance-aware call label (canonical builder) — preserves labels that
                    // genuinely begin with '_' (e.g. _self) and backtick-escapes keywords.
                    var label = CdeclParamMapper.BuildSwiftCallArgLabel(p);
                    return $"{label}{p.Name}Val";
                }
                // For @_cdecl-converted params, use the reconstructed value
                if (usesCdecl && cdeclReconstructionLines.Count > 0)
                {
                    // Map names the reconstructed value `{escapedLabel}Val`, so escape here too
                    // (sibling-aware, self-excluded — same as Map) to find and reference the
                    // same line. No-op when there's no collision.
                    var rawLabel_ = !string.IsNullOrEmpty(p.PrivateName) ? p.PrivateName : p.Name;
                    var label_ = NameProvider.EscapeReservedSwiftWrapperLabel(
                        rawLabel_, CdeclParamMapper.ExcludeSelf(asyncSiblings, rawLabel_));
                    // Reconstruction lines appear in two shapes: `let NameVal = ...` (no type
                    // annotation) and `let NameVal: Type = ...` (existential path). Match both.
                    if (cdeclReconstructionLines.Any(line =>
                            line.Contains($"let {label_}Val ") || line.Contains($"let {label_}Val:")))
                    {
                        // Provenance-aware call label (canonical builder) — preserves labels
                        // that genuinely begin with '_' (e.g. _self) and escapes keywords.
                        var argLabel = CdeclParamMapper.BuildSwiftCallArgLabel(p);
                        return $"{argLabel}{label_}Val";
                    }
                }
                return argName;
            }

            // For async instance methods on Swift classes, C# calls Arc.UnknownObjectRetain on self
            // before invoking this wrapper (isa-dispatch: objc_retain for an @objc:NSObject-rooted
            // self, swift_retain for pure-Swift), ensuring Swift ARC keeps self alive through the
            // Task closure. The matching Arc.UnknownObjectRelease is called in the C# callback after
            // async completion (issue #40).
            var selfComment = (isInstanceMethod && isSwiftClass)
                ? "// selfInstance is safe - C# UnknownObjectRetain'd it before invoking this method"
                : "";

            // Determine how to call the method:
            // - Static methods: ClassName.method()
            // - Async instance methods on generic types (extension): self.method()
            // - Async instance methods (free function): __self.method() (convert _self pointer)
            // - Regular instance methods: self.method()
            string selfConversion;
            string methodCallPrefix;
            if (_env.MethodDecl.MethodType == MethodType.Static || isAsyncConstructor)
            {
                // The wrapper is a free function (see isExtension below), so it names the parent
                // explicitly — with its generic arguments spelled out, which nothing else in a free
                // function's scope would let Swift infer.
                selfConversion = "";
                methodCallPrefix = parentTypeName != null ? $"{BuildStaticCallReceiver(parentTypeName)}." : "";
            }
            else if (useExtensionForGenericAsync)
            {
                // Generic parent type: extension provides generic context via implicit self.
                // @_silgen_name ABI passes self as the last implicit parameter.
                selfConversion = "";
                methodCallPrefix = "self.";
            }
            else if (isAsyncInstanceMethod)
            {
                // Non-singleton async instance method: convert _self pointer to type reference
                if (isSwiftClass)
                {
                    // For classes: @_cdecl uses UnsafeMutableRawPointer, @_silgen_name uses OpaquePointer
                    selfConversion = usesCdecl
                        ? $"let __self = Swift.Unmanaged<{parentTypeName!.ModuleQualifiedName}>.fromOpaque(_self).takeUnretainedValue()"
                        : $"let __self = Swift.unsafeBitCast(_self, to: {parentTypeName!.ModuleQualifiedName}.self)";
                }
                else if (_env.MethodDecl.IsMutating)
                {
                    // Mutating receiver on a value type: bind to a typed mutable pointer (no .pointee)
                    // and call through __self.pointee so the mutation writes back to the original
                    // storage. Dereferencing into a `let` would copy the struct into the Task closure
                    // and discard the mutation, which is fatal for AsyncIteratorProtocol.next() and
                    // any other `mutating async` method (the iterator would never advance).
                    // UnsafeMutablePointer.pointee uses unsafeMutableAddress, not _modify, so the
                    // call expression does not hold an exclusive borrow across the await boundary.
                    selfConversion = usesCdecl
                        ? $"let __self = _self.assumingMemoryBound(to: {parentTypeName!.ModuleQualifiedName}.self)"
                        : $"let __self = Swift.UnsafeMutablePointer<{parentTypeName!.ModuleQualifiedName}>(_self)";
                }
                else
                {
                    // For structs: the pointer points TO the struct data, dereference it
                    selfConversion = usesCdecl
                        ? $"let __self = _self.assumingMemoryBound(to: {parentTypeName!.ModuleQualifiedName}.self).pointee"
                        : $"let __self = Swift.UnsafePointer<{parentTypeName!.ModuleQualifiedName}>(_self).pointee";
                }
                methodCallPrefix = (!isSwiftClass && _env.MethodDecl.IsMutating) ? "__self.pointee." : "__self.";
            }
            else if (parentTypeName != null)
            {
                selfConversion = "";
                methodCallPrefix = "self.";
            }
            else
            {
                // Free function — no self
                selfConversion = "";
                methodCallPrefix = "";
            }

            // Generate the Swift wrapper — 3 scope variants (free function, extension, top-level free function)
            // collapsed into a single parameterized template.
            // @_cdecl can't be used in extensions, so force free function for @_cdecl.
            // Async instance methods on generic parent types use extension to inherit generic context.
            //
            // A static or constructor wrapper is always a free function. As a `static func` in an
            // extension of a class it would take the class metatype in the self register — the C#
            // side passes no self, so it would read whatever that register held, and on a generic
            // class recover its generic arguments from it. A free function has no self register:
            // it takes exactly the arguments and generic metadata the P/Invoke passes, the same
            // shape as its @_cdecl variant.
            bool isExtension = useExtensionForGenericAsync && !usesCdecl;
            var catchBody = isExtension ? swiftCatchBodyExt : swiftCatchBody;

            // Skip Swift wrapper for methods with method-own generic parameters.
            // Generic types can't be used in @convention(c) callbacks, and raw type
            // parameter references (τ_0_0) leak into generated code as invalid identifiers.
            // The C# async code above (handle, _tcs, callbacks) is still emitted correctly.
            if (WrapperValidation.HasMethodOwnGenericParameters(_env.MethodDecl))
                return;

            // Determine if wrapper needs @MainActor annotation (only for @MainActor, not custom actors)
            bool needsMainActor = WrapperValidation.NeedsMainActorAnnotation(
                _env.ParentDecl, _env.MethodDecl.IsMainActorIsolated, _env.MethodDecl.IsNonisolated);

            // Build adapter setup code for any baseline async-throwing closure params, and
            // emit the module-level bridge preamble + per-(module,T) continuation box.
            // The preamble/box are deduped by ModuleEmissionContext across the whole module.
            var adapterSetupCode = "";
            if (baselineAsyncClosureParams.Count > 0)
            {
                // baselineAsyncClosureParams is populated only when usesCdecl is true
                // (see the collection above), and isExtension is forced false whenever
                // usesCdecl is true. The extension branch of the indent ternary was
                // therefore unreachable — use the free-function indent directly.
                var adapterIndent = "            ";
                var moduleName = _env.MethodDecl.ModuleDecl!.Name;
                ClosureEmitter.EmitAsyncClosureBridgePreambleIfNeeded(swiftWriter, _emissionContext);
                // The async wrapper bypasses MethodWrapperEmitter (see the
                // TryAddMethodWrapperSymbol note below), so the _sbWrapClosureContext
                // helper that the handoff init references is not emitted on this path
                // unless we emit it here. Required for the owner-token box; idempotent per module.
                ClosureContextHelperEmitter.EmitIfNeeded(swiftWriter, _emissionContext);
                var adapterParts = new List<string>();
                foreach (var bp in baselineAsyncClosureParams)
                {
                    var closureSpec = (ClosureTypeSpec)bp.SwiftTypeSpec;
                    var swiftReturnType = SwiftTypeNameHelper.GetSwiftTypeName(closureSpec.ReturnType);
                    var isClosureThrowing = closureSpec.Throws;
                    ClosureEmitter.EmitAsyncClosureBoxIfNeeded(
                        swiftWriter, moduleName, swiftReturnType, _emissionContext,
                        isThrowing: isClosureThrowing);
                    // Per-arity arg info: ParamName (a0, a1, …), Swift-side signature type,
                    // @convention(c) ABI type and the category that drives the adapter's marshal expression.
                    var adapterArgs = ClosureEmitter.BuildAsyncClosureArgInfos(closureSpec, _env.ClosureHandler);
                    adapterParts.Add(ClosureEmitter.BuildAsyncClosureAdapter(
                        bp.Name, moduleName, swiftReturnType, adapterArgs, adapterIndent,
                        isThrowing: isClosureThrowing));
                }
                adapterSetupCode = string.Join("\n", adapterParts) + "\n";
            }

            // Register the @_cdecl async wrapper symbol with the per-module
            // emission context so the wrapper-symbol contract check (in
            // PInvokeEmitter / PInvokeEmitHelper) can verify binding-emit isn't
            // referencing an unproduced symbol. The async wrapper template
            // bypasses MethodWrapperEmitter, so registration has to happen
            // alongside the WriteLine that emits the Swift wrapper.
            // The async wrapper bypasses MethodWrapperEmitter; the method's mangled name
            // is unique per overload, and `IsAsync` gating ensures this path is mutually
            // exclusive with the sync MethodWrapperEmitter path for the same method.
            // Per-kind method bucket is collision-safe.
            if (_emissionContext != null && _env.MethodDecl.UsesCdeclMethodWrapper)
            {
                _emissionContext.TryAddMethodWrapperSymbol(NameProvider.GetMangledName(_env.EmissionSymbol, _env.MethodDecl), DeclIdFactory.ForMethod(_env.MethodDecl));
            }

            swiftWriter.WriteLine(BuildSwiftAsyncWrapperCode(
                isExtension: isExtension,
                parentTypeName: parentTypeName,
                genericParams: genericParams,
                parameters: parameters,
                whereClause: whereClause,
                hasReadCode: hasReadCode,
                readCode: readCode,
                selfConversion: selfConversion,
                selfComment: selfComment,
                isEmptyTuple: isEmptyTuple,
                methodCallArgs: methodCallArgs,
                methodCallPrefix: methodCallPrefix,
                stringMarshalCode: stringMarshalCode,
                callbackResultArgs: callbackResultArgs,
                catchBody: catchBody,
                needsMainActor: needsMainActor,
                adapterSetupCode: adapterSetupCode));
        }

        /// <summary>
        /// Returns true when the method's async return is a top-level non-optional
        /// <c>Array/Set/Dictionary</c> whose element projection bridges through NSObject
        /// (e.g. <c>[URL]</c>, <c>Set&lt;URL&gt;</c>, <c>[String: URL]</c>). Used by the
        /// Swift @_cdecl wrapper emitter to pick the single-pointer carrier shape (store
        /// a +1 retained NSArray / NSDictionary / NSSet pointer via <c>as AnyObject</c>)
        /// instead of the raw <c>initializeMemory(as:repeating:)</c> path, which would
        /// stamp Swift's <c>_ContiguousArrayStorage&lt;T&gt;</c> / <c>Foundation._SwiftURL</c>
        /// bits into the buffer — those are NOT toll-free bridged, and feeding their
        /// pointers into <c>ArrayFromHandle</c> / <c>GetINativeObject</c> crashes the
        /// ObjC registrar.
        /// </summary>
        private bool IsTopLevelObjCBridgeContainerReturn(TypeSpec returnSpec)
        {
            var projection = ProjectReturn(returnSpec);
            return projection switch
            {
                ArrayProjection ap => ap.UsesObjCContainerBridge,
                DictionaryProjection dp => dp.UsesObjCContainerBridge,
                SetProjection sp => sp.UsesObjCContainerBridge,
                _ => false
            };
        }

        /// <summary>
        /// Returns true when the method's async return is <c>Optional&lt;Array/Set/Dictionary&lt;ObjCBridgeable&gt;&gt;</c>.
        /// Used by the Swift @_cdecl wrapper emitter to pick the nullable-pointer ABI shape
        /// (bridge to NS collection via <c>as AnyObject</c>) instead of the raw <c>copyMemory</c>
        /// path, which would store a Swift storage class pointer that the C# side cannot use
        /// as an NSArray handle (Foundation._SwiftURL crashes ObjC registrar lookup).
        /// </summary>
        private bool IsOptionalObjCBridgeContainerReturn(TypeSpec returnSpec)
        {
            if (returnSpec is not NamedTypeSpec { Name: "Swift.Optional", GenericParameters.Count: 1 })
                return false;
            return ProjectReturn(returnSpec) is OptionalProjection op
                && op.InnerProjection.UsesObjCContainerBridge;
        }

        /// <summary>
        /// Builds the standard return-projection context for the current async method.
        /// Centralizes the <c>IsParameter=false, IsAsync=false</c> setup so callers don't have
        /// to duplicate it (and so the projection-cache key stays consistent across uses).
        /// </summary>
        private ITypeProjection? ProjectReturn(TypeSpec returnSpec)
        {
            var ctx = new ProjectionContext
            {
                TypeDatabase = _env.TypeDatabase,
                IsParameter = false,
                IsAsync = false
            };
            return s_projectionFactory.Project(returnSpec, ctx);
        }

        /// <summary>
        /// Builds the Swift catch block body for typed/cascade/untyped throws, parameterized by indent.
        /// </summary>
        private string BuildSwiftCatchBody(string indent)
        {
            if (useTypedErrorCallback)
            {
                // Nil payload represents cancellation or a missing typed refinement.
                // Check the dynamic type before allocating/retaining any payload; the
                // managed receiver uses the message for a noncancellation nil payload.
                var payload = ErrorRegistryHelperEmitter.PayloadIsObject(typedErrorShapeAsync)
                    ? $"let _ptr = Swift.Unmanaged.passRetained(_typedError as Swift.AnyObject).toOpaque()\n" +
                      $"{indent}    errorMessage.withCString {{ _msgPtr in\n" +
                      $"{indent}        errorCallback(Swift.UnsafeRawPointer(_ptr), 0, _msgPtr, 0, _sbwTask, 0)\n" +
                      $"{indent}    }}"
                    : $"let _errSize = Swift.MemoryLayout<{typedThrowsSwiftErrorType}>.size\n" +
                      $"{indent}    let _errPtr = Swift.UnsafeMutableRawPointer.allocate(\n" +
                      $"{indent}        byteCount: Swift.max(_errSize, 1), alignment: Swift.MemoryLayout<{typedThrowsSwiftErrorType}>.alignment)\n" +
                      $"{indent}    _errPtr.initializeMemory(as: {typedThrowsSwiftErrorType}.self, repeating: _typedError, count: 1)\n" +
                      $"{indent}    errorMessage.withCString {{ _msgPtr in\n" +
                      $"{indent}        errorCallback(Swift.UnsafeRawPointer(_errPtr), _errSize, _msgPtr, 0, _sbwTask, 0)\n" +
                      $"{indent}    }}";
                return
                    $"let _isCancelled: Swift.Int32 = (error is _Concurrency.CancellationError) ? 1 : 0\n" +
                    $"{indent}let errorMessage = Swift.String(describing: error)\n" +
                    $"{indent}if _isCancelled == 0, let _typedError = error as? {typedThrowsSwiftErrorType} {{\n" +
                    $"{indent}    {payload}\n" +
                    $"{indent}}} else {{\n" +
                    $"{indent}    errorMessage.withCString {{ _msgPtr in\n" +
                    $"{indent}        errorCallback(nil, 0, _msgPtr, _isCancelled, _sbwTask, 0)\n" +
                    $"{indent}    }}\n" +
                    $"{indent}}}";
            }
            else if (useCascadeErrorCallback)
            {
                // Plain-throws cascade: delegate to the per-module dispatcher helper
                // (_SBW_dispatchSwiftError_{Module}) which handles cancellation, the
                // alphabetical `as?` cascade against registered error types, typed-buffer
                // allocation, and the unified 6-param callback invocation. The helper falls
                // through to errorTypeId 0 when no registered type matches; C# treats id 0
                // as untyped SwiftException fallback.
                var moduleName = _env.MethodDecl.ModuleDecl?.Name
                    ?? throw new InvalidOperationException("MethodDecl.ModuleDecl required for cascade catch body");
                var dispatchSymbol = ErrorRegistryHelperEmitter.GetSwiftDispatchSymbolName(moduleName);
                return $"{dispatchSymbol}(error, _sbwTask, errorCallback)";
            }
            else
            {
                // Untyped fallback: the module has no registered Error-conforming types so
                // the cascade has nothing to dispatch against. Pass the unified shape with
                // nil payload pointer, zero size, and errorTypeId 0 — the C# body reads only
                // the message field, but the wire matches the typed/cascade delegate type.
                return
                    $"let _isCancelled: Swift.Int32 = (error is _Concurrency.CancellationError) ? 1 : 0\n" +
                    $"{indent}let errorMessage = Swift.String(describing: error)\n" +
                    $"{indent}errorMessage.withCString {{ _msgPtr in\n" +
                    $"{indent}    errorCallback(nil, 0, _msgPtr, _isCancelled, _sbwTask, 0)\n" +
                    $"{indent}}}";
            }
        }

        /// <summary>
        /// Builds the Swift async wrapper code for all 3 scope variants (free function, extension, top-level).
        /// Parameterized by isExtension and hasReadCode to collapse 6 templates into 1.
        /// </summary>
        private string BuildSwiftAsyncWrapperCode(
            bool isExtension,
            SwiftTypeName? parentTypeName,
            string genericParams,
            string parameters,
            string whereClause,
            bool hasReadCode,
            string readCode,
            string selfConversion,
            string selfComment,
            bool isEmptyTuple,
            IReadOnlyList<(string Label, string Value)> methodCallArgs,
            string methodCallPrefix,
            string stringMarshalCode,
            string callbackResultArgs,
            string catchBody,
            bool needsMainActor = false,
            string adapterSetupCode = "")
        {
            var mangledName = NameProvider.GetMangledName(_env.EmissionSymbol, _env.MethodDecl);
            var pInvokeName = NameProvider.GetPInvokeName(_env.EmissionSymbol, _env.MethodDecl);
            var resultAssign = isEmptyTuple ? "" : $"let result{_env.MethodDecl.Name} = ";

            // Extension adds 4-space indent to everything inside the extension { } block
            var i = isExtension ? "    " : "";

            // Build the function body lines
            var readCodeBlock = hasReadCode
                ? $"""
                {i}    // Read non-frozen parameters via .pointee (bitwise copy)
                {i}    // C# created copies using InitializeWithCopy (owns a proper reference)
                {i}    {readCode}
                {i}    {selfConversion}
                {i}    {selfComment}

                """
                : (selfConversion != "" || selfComment != ""
                    ? $"""
                {i}    {selfConversion}
                {i}    {selfComment}
                """
                    : "");

            // Ensure readCodeBlock ends with a newline so _entry starts on its own line
            if (readCodeBlock.Length > 0 && !readCodeBlock.EndsWith("\n"))
                readCodeBlock += "\n";

            var mainActorLine = needsMainActor ? $"{i}@MainActor\n" : "";
            // @MainActor functions: Task { } doesn't inherit actor context, so we need
            // Task { @MainActor in } to access actor-isolated members within the task body.
            var taskOpen = needsMainActor
                ? $"{SwiftConcurrencyNames.Task} {{ @MainActor in"
                : $"{SwiftConcurrencyNames.Task} {{";
            var annotation = _env.MethodDecl.UsesCdeclMethodWrapper ? "@_cdecl" : "@_silgen_name";

            // Async @_cdecl wrappers don't inherit the enclosing type's availability,
            // so emit @available lines explicitly when the method or any ancestor type
            // is gated behind an OS version (e.g., StoreKit Product APIs gated to iOS 15+).
            var availability = WrapperEmitterHelpers.MergeAvailabilityFromAncestors(
                _env.MethodDecl.AvailabilityAnnotations, _env.ParentDecl);
            var availabilityLines = BuildAvailabilityLines(availability, i);

            // Async property getters use property access syntax (no parens), not method call syntax.
            // A method is called by its Swift spelling: the parser holds a C#-keyword name with an
            // underscore in front (`checked` as `_checked`), which names nothing in Swift. An
            // initializer is called as `.init(...)`, which a keyword escape would break.
            var asyncPropertyName = _env.MethodDecl.AsyncPropertyName;
            var calledName = _env.MethodDecl.IsConstructor ? "init" : NameProvider.ParserNameToSwift(_env.MethodDecl);
            // A synchronous member lifted to async by its isolation is called by its full name, which a
            // declared-async sibling Swift prefers in this async body cannot share
            // (SwiftOverloadCallPinning.CallsByFullName).
            var callExpression = asyncPropertyName != null
                ? $"{methodCallPrefix}{asyncPropertyName}"
                : SwiftOverloadCallPinning.CallsByFullName(_env.MethodDecl)
                    ? SwiftOverloadCallPinning.SpellAwaitedCall(_env.MethodDecl, $"{methodCallPrefix}{calledName}", methodCallArgs)
                    : $"{methodCallPrefix}{calledName}(\n{i}                {string.Join(", ", methodCallArgs.Select(a => a.Label + a.Value))}\n{i}            )";

            // Non-throwing async: use plain `await` without do/catch wrapper
            // to avoid "no calls to throwing functions occur within 'try' expression" warning.
            bool throws = _env.MethodDecl.Throws;
            var awaitKeyword = throws ? "try await" : "await";

            string funcBody;
            if (throws)
            {
                funcBody = $$"""
            {{availabilityLines}}{{mainActorLine}}{{i}}{{annotation}}("{{mangledName}}")
            {{i}}public func {{pInvokeName}}{{genericParams}}({{parameters}}){{whereClause}}{
            {{readCodeBlock}}{{i}}    let _entry = _SBWTaskEntry()
            {{i}}    _sbwRegisterTask(_sbwCancelKey, _entry)
            {{i}}    let _sbwLaunchedTask = {{taskOpen}}
            {{i}}        defer {
            {{i}}            _sbwUnregisterTask(_sbwCancelKey)
            {{i}}        }
            {{i}}        do {
            {{adapterSetupCode}}{{i}}            {{resultAssign}}{{awaitKeyword}} {{callExpression}}
            {{i}}            {{stringMarshalCode}}
            {{i}}            callback({{callbackResultArgs}}_sbwTask)
            {{i}}        } catch {
            {{i}}            {{catchBody}}
            {{i}}        }
            {{i}}    }
            {{i}}    if _sbwAssignTask(_entry, _sbwLaunchedTask) { _sbwLaunchedTask.cancel() }
            {{i}}}
            """;
            }
            else
            {
                funcBody = $$"""
            {{availabilityLines}}{{mainActorLine}}{{i}}{{annotation}}("{{mangledName}}")
            {{i}}public func {{pInvokeName}}{{genericParams}}({{parameters}}){{whereClause}}{
            {{readCodeBlock}}{{i}}    let _entry = _SBWTaskEntry()
            {{i}}    _sbwRegisterTask(_sbwCancelKey, _entry)
            {{i}}    let _sbwLaunchedTask = {{taskOpen}}
            {{i}}        defer {
            {{i}}            _sbwUnregisterTask(_sbwCancelKey)
            {{i}}        }
            {{adapterSetupCode}}{{i}}        {{resultAssign}}{{awaitKeyword}} {{callExpression}}
            {{i}}        {{stringMarshalCode}}
            {{i}}        callback({{callbackResultArgs}}_sbwTask)
            {{i}}    }
            {{i}}    if _sbwAssignTask(_entry, _sbwLaunchedTask) { _sbwLaunchedTask.cancel() }
            {{i}}}
            """;
            }

            // A @_silgen_name wrapper is bound from C# with the Swift convention: describe it from the
            // declaration just built, so the binding's transition carries its facts.
            if (!_env.MethodDecl.UsesCdeclMethodWrapper)
                _emissionContext.RegisterSyntheticSwiftDeclaration(
                    [funcBody],
                    SwiftWrapperSynthesizer.AsyncBridge,
                    PInvokeEmitHelper.ResolveWrapperLibrary(_env.TypeDatabase),
                    forwards: _env.EmissionSymbol,
                    declaringType: isExtension
                        ? SyntheticSwiftDeclaringType.Of((TypeDecl)_env.ParentDecl!)
                        : null,
                    availability: SyntheticSwiftFunction.FloorsOf(availability));

            if (isExtension)
            {
                // Extension declarations on nested types inside OS-gated outer types
                // (e.g. `extension TipKit.Tips.Event`, where `TipKit.Tips` is iOS 17+)
                // must themselves carry availability — Swift treats a bare
                // `extension Foo.Bar { @available(...) func ... }` as using `Foo.Bar`
                // outside its window and emits `'Foo' is only available in …`.
                // Use ONLY ancestor annotations (not the method's own) so a method
                // introduced later than its containing type (e.g. iOS 26 on a Tips.Event)
                // doesn't produce a more-restrictive extension than the inner method claims,
                // which Swift rejects as "instance method cannot be more available than enclosing scope".
                var ancestorAvailability = WrapperEmitterHelpers.MergeAvailabilityFromAncestors(
                    null, _env.ParentDecl);
                var extensionAvailabilityLines = BuildAvailabilityLines(ancestorAvailability, "");
                var extensionWhereClause = WrapperEmitterHelpers.BuildParentSameTypeExtensionWhere(
                    _env.MethodDecl, _env.ParentDecl as TypeDecl);
                // The async wrapper inside is symbol-bearing, but this enclosing plain extension is
                // not — a failure on the `extension ... {` header tiles to the coarse module scope.
                // The anchor, led ahead of the extension's availability lines, pins the symbol-less
                // extension to the member that owns it; the post-processor strips it with the block.
                var originAnchor = OriginAnchorEmitter.LineForWrapper(_env.MethodDecl);
                return $$"""
            {{originAnchor}}
            {{extensionAvailabilityLines}}extension {{parentTypeName!.ModuleQualifiedName}}{{extensionWhereClause}} {
            {{funcBody}}
            }
            """;
            }
            return funcBody;
        }

        /// <summary>
        /// Builds Swift @available annotation lines for the async wrapper template.
        /// Returns a string with each annotation on its own line (terminated by a newline) so it can
        /// be inlined directly in front of the @MainActor / @_cdecl line in the async wrapper template.
        /// Returns an empty string when there are no annotations.
        /// </summary>
        private static string BuildAvailabilityLines(IReadOnlyList<AvailabilityAnnotation>? annotations, string indent)
        {
            // Route through the shared helper so per-platform deduplication and the
            // macCatalyst-tracks-iOS lift apply uniformly to every wrapper variant.
            var keys = WrapperEmitterHelpers.CollectStrictestAvailabilityKeys(annotations);
            if (keys.Count == 0)
                return "";

            var sb = new System.Text.StringBuilder();
            foreach (var key in keys)
                sb.Append(indent).Append("@available(").Append(key).Append(", *)\n");
            return sb.ToString();
        }

        /// <summary>
        /// Emits the holder-cleanup call for freeing async call resources. Thin delegate to
        /// <see cref="AsyncHarnessEmitter.BuildHolderCleanupCode"/> — both async emission paths
        /// (this wrapper and the harness callbacks) now share the typed holder's instance
        /// <c>Cleanup()</c>, which owns the field walk and is exception-safe + idempotent. Retained
        /// as a named method (rather than calling the harness helper directly at the call sites) so
        /// the unit suite can still assert the two async paths emit identical cleanup.
        /// </summary>
        /// <param name="holderVar">The variable name for the holder (e.g., "holder" or "_asyncCallHolder").</param>
        /// <param name="indent">The whitespace indent prefix for the emitted line.</param>
        internal static string BuildHolderCleanupCode(string holderVar, string indent)
            => AsyncHarnessEmitter.BuildHolderCleanupCode(holderVar, indent);

        /// <summary>
        /// Determines if a TypeSpec represents Swift.Array&lt;Swift.String&gt;.
        /// Used to detect array-of-string returns that need flat buffer serialization in async callbacks.
        /// </summary>
        /// <summary>
        /// Whether an async tuple element is a non-generic class, which the bridge hands the callback
        /// as its object pointer. An Optional of a class keeps its typed parameter: the C# side reads
        /// it as an Optional, which this pointer is not.
        /// </summary>
        private bool IsAsyncTupleClassElement(TypeSpec element) =>
            element is NamedTypeSpec { ContainsGenericParameters: false } named
            && _env.TypeDatabase.TryGetTypeRecord(named, out var record)
            && record.Kind == TypeRecordKind.Class;

        private bool IsArrayOfString(TypeSpec typeSpec)
        {
            if (typeSpec is not NamedTypeSpec namedType)
                return false;

            // Guard against DynamicSelf or unqualified names
            if (!namedType.Name.Contains('.'))
                return false;

            // Check if it's Swift.Array
            var typeName = SwiftTypeName.FromTypeSpec(namedType);
            if (typeName.ModuleQualifiedName != "Swift.Array")
                return false;

            // Check if it has exactly one generic parameter
            if (namedType.GenericParameters.Count != 1)
                return false;

            // Check if the generic parameter is Swift.String
            var elementType = namedType.GenericParameters[0];
            return elementType.ToString() == "Swift.String";
        }

        /// <summary>
        /// Checks if a Swift type name is a primitive type that can be passed directly
        /// through @convention(c) callbacks without pointer indirection.
        /// Delegates to the canonical implementation in ClosureEmitter.
        /// </summary>
        private static bool IsSwiftPrimitive(string swiftTypeName)
            => ClosureEmitter.IsSwiftPrimitive(swiftTypeName);

        /// <summary>
        /// The call arguments of a reduced-arity overload's async wrapper, which awaits the full
        /// declaration itself rather than through the overload's shim: the kept arguments in the
        /// declaration's order, plus every omitted default the shim's call plan
        /// (<see cref="SwiftOverloadCallPinning.Plan"/>) spells out so the call stays on that
        /// declaration. Without them Swift may resolve the shortened call to a same-named sibling,
        /// a declared-async one in particular when the declaration is lifted to async by its
        /// isolation. Any other call is returned unchanged.
        /// </summary>
        internal static List<(string Label, string Value)> WithPinnedOmittedDefaults(
            MethodDecl method, List<(string Label, string Value)> keptArguments, ITypeDatabase typeDatabase)
        {
            if (method.DefaultArgumentsOmittedFrom is not { } declaration || method.OmittedArgumentIndices is not { } omitted)
                return keptArguments;
            var declared = declaration.CSSignature.Skip(1).ToList();
            if (declared.Count - omitted.Count != keptArguments.Count)
                return keptArguments;
            var omittedArgs = new HashSet<ArgumentDecl>(omitted.Where(i => i < declared.Count).Select(i => declared[i]),
                ReferenceEqualityComparer.Instance);
            var plan = SwiftOverloadCallPinning.Plan(declaration, omittedArgs.Contains, typeDatabase);
            if (plan.IsRefused || plan.PinCount == 0)
                return keptArguments;
            var arguments = new List<(string Label, string Value)>(declared.Count);
            int kept = 0;
            foreach (var arg in declared)
            {
                if (!omittedArgs.Contains(arg))
                    arguments.Add(keptArguments[kept++]);
                else if (plan.PinFor(arg) is { } pin)
                    arguments.Add(SwiftOverloadCallPinning.SplitCallArgLabel(arg, pin));
            }
            return arguments;
        }
    }
}
