// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Provides methods for emitting closure-related code, including callback functions
/// and marshalling setup for Swift closures.
/// </summary>
public static partial class ClosureEmitter
{
    /// <summary>
    /// Records a Swift-convention reverse callback for the module's transition ledger: the facts of
    /// the closure Swift calls it as, and the forward callee the closure is an argument of. A
    /// C-convention callback is not a Swift transition and records nothing; neither does a callback
    /// rendered without an emission context, which the ledger then lists as unplanned.
    /// </summary>
    private static void RecordSwiftCallback(
        ClosureHandler closureHandler, string callbackName, ClosureTypeSpec closureTypeSpec,
        string parameterName, string ownerSymbol, bool useCdecl)
    {
        if (useCdecl || closureHandler.EmissionContext is not { } context)
            return;
        context.RecordSwiftCallback(SwiftCallbackRecord.For(callbackName, closureTypeSpec, parameterName, ownerSymbol, context));
    }

    /// <summary>
    /// Records a forward <c>calli</c> through an <c>unmanaged[Swift]</c> pointer for the module's
    /// transition ledger: the pointer type rendered for the call and the facts of the closure it calls.
    /// </summary>
    private static void RecordSwiftCalli(ClosureHandler closureHandler, ClosureTypeSpec closureTypeSpec, string functionPointerType)
    {
        if (closureHandler.EmissionContext is not { } context)
            return;
        context.RecordSwiftCalli(new SwiftCalliRecord
        {
            FunctionPointerType = functionPointerType,
            Facts = context.SwiftCallFacts.DescribeClosure(
                closureTypeSpec, SwiftCalliRecord.ClosurePointerSource(closureTypeSpec.ToString(true)), [], module: null),
        });
    }

    /// <summary>
    /// Finding 53: project the public existential type for <paramref name="typeSpec"/>, or — when
    /// the resolver can't (it returns <c>null</c> or the bare <c>object</c> fallback) — record a
    /// SWIFTBIND026 object-degradation and return <c>"object"</c>. Replaces the silent
    /// <c>?? "object"</c> fallbacks at closure parameter/return positions so a member that ends up
    /// typed as bare <c>object</c> is observable rather than invisible.
    /// </summary>
    private static string ResolveClosureExistentialOrDegrade(ClosureHandler closureHandler, TypeSpec typeSpec)
    {
        var publicType = closureHandler.GetPublicExistentialType(typeSpec);
        if (!string.IsNullOrEmpty(publicType) && publicType != "object")
            return publicType;

        ReportCollector.RecordObjectDegradation(typeSpec?.ToString() ?? "<unknown>");
        return "object";
    }

    /// <summary>
    /// Emits an [UnmanagedCallersOnly] callback function that can be used as a Swift closure's
    /// function pointer. The callback extracts the delegate from the context and invokes it.
    /// </summary>
    /// <param name="csWriter">The C# writer.</param>
    /// <param name="methodName">The name of the method containing the closure parameter.</param>
    /// <param name="parameterName">The name of the closure parameter.</param>
    /// <param name="closureTypeSpec">The closure type specification.</param>
    /// <param name="closureHandler">The closure handler for type translation.</param>
    /// <param name="mangledName">The mangled name of the method (for callback disambiguation).</param>
    /// <param name="useCdecl">When true, emit CallConvCdecl with IntPtr context instead of CallConvSwift with SwiftSelf.</param>
    public static void EmitEscapingClosureCallback(
        CSharpWriter csWriter,
        string methodName,
        string parameterName,
        ClosureTypeSpec closureTypeSpec,
        ClosureHandler closureHandler,
        string mangledName,
        bool useCdecl = false,
        bool useBoxedContext = false)
    {
        var callbackName = ClosureHandler.GetCallbackFunctionName(methodName, parameterName, mangledName);
        RecordSwiftCallback(closureHandler, callbackName, closureTypeSpec, parameterName, mangledName, useCdecl);
        var delegateType = closureHandler.GetCSharpDelegateType(closureTypeSpec);

        // Cdecl closures with indirect return: the Swift adapter passes a result buffer as
        // the first parameter. The callback writes the result to this buffer instead of returning it.
        // Swift adapter: cdecl_func(resultBuf, [args...], context) → reads result from buffer.
        // Without this, the callback signature mismatches the @convention(c) type, causing
        // the result buffer pointer to be interpreted as the context → crash in swift_cvw_initWithCopyImpl.
        bool isIndirectReturn = useCdecl && closureHandler.UsesCdeclIndirectReturn(closureTypeSpec);

        // Build parameter list for the callback (arguments + context as last param)
        var parameters = new List<string>();
        var argTypes = new List<TypeSpec>();

        // Indirect return: result buffer is first parameter (matches Swift adapter's @convention(c) layout)
        if (isIndirectReturn)
        {
            parameters.Add("IntPtr resultBuffer");
        }

        int argIndex = 0;
        foreach (var arg in closureTypeSpec.EachArgument())
        {
            // UnsafeRawBufferPointer / UnsafeMutableRawBufferPointer: split into (ptr, len) pair
            // to match the Swift @convention(c) decomposition. C# callback reconstructs the
            // 16-byte struct before invoking the user delegate.
            if (useCdecl && MarshallingHelpers.IsAnyUnsafeRawBufferPointer(arg))
            {
                parameters.Add($"void* arg{argIndex}");
                parameters.Add($"nint arg{argIndex}_len");
            }
            else
            {
                var paramType = GetCallbackParameterType(arg, closureHandler, useCdecl);
                parameters.Add($"{paramType} arg{argIndex}");
                // Direct lane: a loadable argument arrives exploded across registers, so declare the
                // words past the first as their own parameters.
                AppendDirectLaneExtraWordParameters(parameters, arg, argIndex, closureHandler, useCdecl);
                // Write-back cell for an `inout` argument: uninitialized storage the Swift adapter
                // allocated and this callback initializes with the value the block left in its slot.
                if (useCdecl && arg.IsInOut)
                    parameters.Add($"IntPtr arg{argIndex}_out");
            }
            argTypes.Add(arg);
            argIndex++;
        }
        // Cdecl: context is a plain IntPtr parameter.
        // Swift: context is passed in the Swift "self" register via SwiftSelf, placed by the shared
        // reverse order.
        if (useCdecl)
            parameters.Add("IntPtr contextPtr");
        else
            parameters = ReverseSwiftCallbackSignature.Parameters(parameters, throws: false);

        var returnType = isIndirectReturn
            ? "void"
            : GetEscapingClosureCallbackReturnType(closureTypeSpec, closureHandler);

        var parametersString = string.Join(", ", parameters);

        // Existential-argument proxy suppression: if any argument needs a protocol proxy whose
        // EveryProtocol conformance was suppressed (no concrete proxy class is emitted), the
        // Swift-vended existential cannot be marshalled into the user delegate — there is no type
        // to construct. This is a helper-emitted [UnmanagedCallersOnly] trampoline, so the decision
        // must be a local check-and-branch: a throw across the native boundary aborts the process
        // (SIGABRT), and the member-body checkpoint throw/rollback used by the closure-RETURN sites
        // would desync the Swift writer / symbol claims here (Hazard D). Emit a no-op body instead
        // of referencing the absent proxy. The argument cell is borrowed (see GetInvokeArgExpression),
        // so skipping the conversion leaks nothing; the delegate's GCHandle is freed by the caller.
        if (argTypes.Any(closureHandler.IsProxyReferenceSuppressed))
        {
            var suppressedCallConv = useCdecl
                ? "typeof(global::System.Runtime.CompilerServices.CallConvCdecl)"
                : "typeof(global::System.Runtime.CompilerServices.CallConvSwift)";
            // Even a no-op UCO body must route through the try/catch envelope: the corpus invariant
            // (CatchFreeUcoValidatorTests) requires EVERY [UnmanagedCallersOnly] callback to be guarded
            // so a managed exception can never unwind across the Swift boundary. The try body is the
            // documented no-op (the user delegate silently does not fire); the catch is the standard
            // FailFast (matching the non-suppressed path below); the trailing return — placed AFTER the
            // catch so the normal no-op fallthrough reaches it — satisfies CS0161 for a value-returning
            // callback.
            var noopReturn = returnType == "void" ? "" : "\n    return default;";
            csWriter.WriteLines($$"""
                [global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { {{suppressedCallConv}} })]
                private static unsafe {{returnType}} {{callbackName}}({{parametersString}})
                {
                    try
                    {
                        // Protocol proxy unavailable — no-op callback: a required existential argument's
                        // proxy class was suppressed (its EveryProtocol conformance was not emitted), so the
                        // Swift-vended existential cannot be marshalled into the user delegate.
                    }
                    catch (global::System.Exception __ex)
                    {
                        SwiftClosureMarshaller.FailFastUnhandledClosureException(__ex);
                        throw;
                    }{{noopReturn}}
                }
                """);
            return;
        }

        // Build argument list for invoking the delegate
        // Handle type conversions: byte->bool, void*->struct marshalling
        var invokeArgs = new List<string>();
        // An `inout` argument is handed to the consumer as a mutable slot rather than a value, and
        // whatever the block leaves in it is published to Swift after the block returns.
        var inOutSlotLines = new List<string>();
        var inOutWriteBackLines = new List<string>();
        for (int i = 0; i < argIndex; i++)
        {
            var argExpr = GetInvokeArgExpression(argTypes[i], i, closureHandler, useCdecl);
            if (useCdecl && argTypes[i].IsInOut)
            {
                var slotVar = $"__inout{i}";
                var slotType = closureHandler.GetCSharpClosureArgumentType(argTypes[i]);
                inOutSlotLines.Add($"var {slotVar} = new {slotType}({argExpr});");
                inOutWriteBackLines.Add(BuildInOutWriteBackStatement(argTypes[i], i, closureHandler, slotVar));
                argExpr = slotVar;
            }
            invokeArgs.Add(argExpr);
        }
        var invokeArgsString = string.Join(", ", invokeArgs);

        var hasReturn = !closureTypeSpec.ReturnType.IsEmptyTuple;

        // With a write-back pending, the delegate's result is held in a local so the mutations land
        // in Swift's cells before the callback returns or writes its own result buffer.
        var delegateCallExpr = $"del({invokeArgsString})";
        var inOutPrologue = string.Empty;
        if (inOutWriteBackLines.Count > 0)
        {
            var statements = new List<string>(inOutSlotLines);
            if (hasReturn)
            {
                statements.Add($"var __delegateResult = {delegateCallExpr};");
                statements.AddRange(inOutWriteBackLines);
                delegateCallExpr = "__delegateResult";
            }
            else
            {
                statements.Add($"{delegateCallExpr};");
                statements.AddRange(inOutWriteBackLines);
                delegateCallExpr = string.Empty;
            }

            inOutPrologue = string.Join("\n" + InOutStatementIndent, statements) + "\n" + InOutStatementIndent;
        }

        // Build the return statement using the shared conversion logic
        string returnStatement;
        if (!hasReturn)
        {
            // The void case already ran the delegate inside the prologue when a write-back was
            // pending; otherwise the call is the whole statement.
            returnStatement = delegateCallExpr.Length == 0 ? string.Empty : $"{delegateCallExpr};";
        }
        else if (isIndirectReturn)
        {
            returnStatement = BuildCallbackIndirectReturnStatement(
                closureTypeSpec.ReturnType,
                delegateCallExpr,
                closureHandler);
        }
        else
        {
            returnStatement = BuildCallbackReturnStatement(
                closureTypeSpec.ReturnType,
                delegateCallExpr,
                closureHandler,
                returnType);
        }

        var callConvType = useCdecl ? "typeof(global::System.Runtime.CompilerServices.CallConvCdecl)" : "typeof(global::System.Runtime.CompilerServices.CallConvSwift)";
        var contextExtraction = useCdecl ? "contextPtr" : "new IntPtr(context.Value)";

        // Callback never frees the GCHandle — the calling method's finally block handles cleanup
        // for non-escaping closures. Escaping closures may fire multiple times
        // (e.g., callMultipleTimes), so freeing in the callback would crash on the second
        // invocation. Escaping-closure GCHandle leaks are closed via the Swift-side
        // _SBClosureCtx box deinit upcall — for cdecl the Swift wrapper unboxes before
        // calling C# (raw GCHandle ptr arrives here); for the legacy SwiftClosureData
        // path the context slot stores the box pointer itself, so the trampoline calls
        // GetDelegateFromBoxedContext to resolve it via SwiftClosureContext.GetCtx.
        var extractCall = useBoxedContext
            ? $"SwiftClosureMarshaller.GetDelegateFromBoxedContext<{delegateType}>({contextExtraction})"
            : $"SwiftClosureMarshaller.GetDelegateFromContext<{delegateType}>({contextExtraction})";
        // Non-throwing closure: there is no error channel back to Swift, so a managed
        // exception escaping this [UnmanagedCallersOnly] callback would unwind into native
        // Swift and abort the process (SIGABRT). Wrap the body so any unhandled exception
        // becomes a controlled FailFast with the original exception attached. FailFast is
        // [DoesNotReturn], but C#'s end-point-reachability analysis (CS0161) does NOT honor
        // [DoesNotReturn] — only nullable/definite-assignment flow does — so a value-returning
        // callback whose catch ends in the FailFast call still trips "not all code paths
        // return a value". The trailing `throw;` gives the catch a definite terminator; it is
        // unreachable at runtime (FailFast already aborted) and type-agnostic, so it works for
        // both void and value-returning callbacks.
        var argPrologue = BuildDirectLaneWordBufferPrologue(closureTypeSpec, closureHandler, useCdecl);
        csWriter.WriteLines($$"""
            [global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { {{callConvType}} })]
            private static unsafe {{returnType}} {{callbackName}}({{parametersString}})
            {
                try
                {
                    {{argPrologue}}var del = {{extractCall}};
                    {{inOutPrologue}}{{returnStatement}}
                }
                catch (global::System.Exception __ex)
                {
                    SwiftClosureMarshaller.FailFastUnhandledClosureException(__ex);
                    throw;
                }
            }
            """);
    }

    /// <summary>
    /// Emits the static field that holds the function pointer for the callback.
    /// </summary>
    /// <param name="csWriter">The C# writer.</param>
    /// <param name="methodName">The name of the method containing the closure parameter.</param>
    /// <param name="parameterName">The name of the closure parameter.</param>
    /// <param name="closureTypeSpec">The closure type specification.</param>
    /// <param name="closureHandler">The closure handler for type translation.</param>
    /// <param name="mangledName">The mangled name of the method (for callback disambiguation).</param>
    /// <param name="useCdecl">When true, emit Cdecl function pointer type with IntPtr context.</param>
    public static void EmitClosureCallbackPointer(
        CSharpWriter csWriter,
        string methodName,
        string parameterName,
        ClosureTypeSpec closureTypeSpec,
        ClosureHandler closureHandler,
        string mangledName,
        bool useCdecl = false)
    {
        var callbackName = ClosureHandler.GetCallbackFunctionName(methodName, parameterName, mangledName);
        var funcPtrTypeWithContext = BuildEscapingClosureCallbackFunctionPointerType(closureTypeSpec, closureHandler, useCdecl);

        csWriter.WriteLine($"private static unsafe readonly {funcPtrTypeWithContext} s_{callbackName} = &{callbackName};");
    }

    /// <summary>
    /// Emits code to create closure data from a delegate for escaping closures.
    /// </summary>
    /// <param name="csWriter">The C# writer.</param>
    /// <param name="methodName">The name of the method containing the closure parameter.</param>
    /// <param name="parameterName">The name of the closure parameter.</param>
    /// <param name="closureHandler">The closure handler.</param>
    /// <param name="mangledName">The mangled name of the method (for callback disambiguation).</param>
    public static void EmitEscapingClosureMarshallingSetup(
        CSharpWriter csWriter,
        string methodName,
        string parameterName,
        ClosureHandler closureHandler,
        string mangledName)
    {
        var callbackName = ClosureHandler.GetCallbackFunctionName(methodName, parameterName, mangledName);
        var closureDataVar = $"{parameterName}ClosureData";
        var handleVar = $"{parameterName}Handle";

        csWriter.WriteLines($$"""
            var {{handleVar}} = GCHandle.Alloc({{parameterName}});
            var {{closureDataVar}} = new SwiftClosureData((IntPtr)s_{{callbackName}}, GCHandle.ToIntPtr({{handleVar}}));
            """);
    }

    /// <summary>
    /// Emits code to clean up escaping closure resources in a finally block.
    /// </summary>
    /// <param name="csWriter">The C# writer.</param>
    /// <param name="parameterName">The name of the closure parameter.</param>
    public static void EmitEscapingClosureCleanup(
        CSharpWriter csWriter,
        string parameterName)
    {
        var handleVar = $"{parameterName}Handle";

        csWriter.WriteLine($"if ({handleVar}.IsAllocated) {handleVar}.Free();");
    }

    /// <summary>
    /// Emits code to convert a SwiftClosureData return value into a C# delegate.
    /// When an invoke thunk is available, creates a nested invoker class that calls the
    /// @_cdecl invoke thunk via [LibraryImport] P/Invoke. The delegate is created via
    /// method group (invoker.Invoke) to avoid lambdas — lambdas create display classes,
    /// and Mono JIT crashes when native calls happen from display class methods.
    /// </summary>
    /// <param name="csWriter">The C# writer.</param>
    /// <param name="closureTypeSpec">The closure type specification.</param>
    /// <param name="closureHandler">The closure handler for type translation.</param>
    /// <param name="resultVariableName">The name of the variable holding the SwiftClosureData result.</param>
    /// <param name="invokeThunkEntryPoint">Optional @_cdecl entry point name for the invoke thunk.</param>
    /// <param name="invokeThunkLibrary">The framework library name for the invoke thunk (e.g., "SwiftBindings").
    /// Required when invokeThunkEntryPoint is non-null.</param>
    /// <param name="invokeThunkHelper">The name of the [LibraryImport] P/Invoke method for the thunk.
    /// Required when invokeThunkEntryPoint is non-null.</param>
    /// <param name="invokerQualifier">Member-access prefix the invoker class is reachable through
    /// (empty/null when it is nested in the member's own type; <c>"{Parent}_PInvoke."</c> when it
    /// had to be hoisted out of a generic parent, where a [DllImport] is illegal).</param>
    public static void EmitClosureReturnMarshalling(
        CSharpWriter csWriter,
        ClosureTypeSpec closureTypeSpec,
        ClosureHandler closureHandler,
        string resultVariableName = "result",
        string? invokeThunkEntryPoint = null,
        string? invokeThunkLibrary = null,
        string? invokeThunkHelper = null,
        string? invokerQualifier = null)
    {
        var delegateType = closureHandler.GetCSharpDelegateType(closureTypeSpec);

        // When an invoke thunk is available, use the pre-emitted invoker class instead of a lambda.
        // Mono JIT crashes with assertion `!ji->async` when ANY native call mechanism is invoked
        // from a lambda/display class method. The invoker class has a regular Invoke method —
        // the delegate is created via method group, eliminating the display class entirely.
        if (invokeThunkEntryPoint != null && invokeThunkHelper != null)
        {
            var invokerClassName = $"{invokerQualifier}{GetInvokerClassName(invokeThunkHelper)}";

            csWriter.WriteLines($$"""
                // Wrap Swift closure in SwiftEscapingClosure for ARC management
                var _closureWrapper = SwiftEscapingClosure<{{delegateType}}>.FromSwift({{resultVariableName}}.FunctionPointer, {{resultVariableName}}.Context);

                // Use invoker class instead of lambda — Mono JIT crashes with !ji->async when
                // native calls happen from display class methods (lambdas create display classes).
                var _inv = new {{invokerClassName}}((nint)_closureWrapper.FunctionPointer, (nint)_closureWrapper.Context, _closureWrapper);
                {{delegateType}} _invoker = _inv.Invoke;

                return _invoker;
                """);
            return;
        }

        // No invoke thunk: there is no correct way to call the closure. The member hands it back
        // through typed memory, where Swift keeps it in its most general form, so a direct
        // Swift-convention call through its function pointer passes indirect arguments and results
        // in the wrong place — and crashes Mono outright. Validation refuses every such member;
        // reaching here is a generator bug, and failing the member is the only safe answer.
        throw new InvalidOperationException(
            $"Returned closure '{closureTypeSpec}' has no invoke thunk; the member should have been refused before emission.");
    }

    /// <summary>
    /// A borrowed existential with no proxy class handed to a C# delegate: <c>Any</c> unboxes to its
    /// value, anything else is copied into an owning box (the callback only lends the container,
    /// which dangles once it returns if the delegate kept the raw bytes).
    /// </summary>
    private static string BorrowedNoProxyExistentialArg(ClosureHandler closureHandler, TypeSpec typeSpec, string containerAccess)
    {
        if (closureHandler.IsZeroWitnessExistentialParam(typeSpec))
            return $"global::Swift.Runtime.ExistentialContainer0.Unbox({containerAccess})";
        var containerType = closureHandler.GetPInvokeExistentialType(typeSpec);
        if (!ExistentialHandler.IsOwnedExistentialContainerType(containerType))
            return $"(object){containerAccess}";
        return ExistentialHandler.NoProxyExistentialRead("object", containerType, containerAccess,
            closureHandler.IsClassBoundArity1Existential(typeSpec), owned: false);
    }

    /// <summary>
    /// The C# expression that hands a closure's existential result to Swift as its container, or
    /// null when <paramref name="returnType"/> is not an existential the callback converts. A
    /// direct callback returns it; a @_cdecl callback whose adapter passes a result buffer writes it
    /// there (<see cref="BuildCallbackIndirectReturnStatement"/>), so both lanes mint the same +1.
    /// </summary>
    internal static string? BuildCallbackExistentialReturnExpression(
        TypeSpec returnType,
        string resultExpr,
        ClosureHandler closureHandler)
    {
        // A well-known existential (any Error) lends its container; Swift takes the result at +1.
        if (closureHandler.NeedsWellKnownProtocolWrapping(returnType, out var wellKnownType))
            return ExistentialHandler.WellKnownOwnedHandOff(wellKnownType, resultExpr)
                ?? $"{resultExpr}.GetExistentialContainer()";

        if (closureHandler.NeedsProxyWrapping(returnType, out _))
        {
            if (closureHandler.ShouldUseGetOrCreate(returnType))
            {
                var pt = ResolveClosureExistentialOrDegrade(closureHandler, returnType);
                var qp = closureHandler.GetQualifiedProxyClassName(returnType);
                // A closure return is +1-owned by Swift, so mint an independent reference rather
                // than borrow the proxy's construction +1 (R0). After this callback returns the
                // existential by value, there is no C# statement left to GC.KeepAlive the proxy,
                // so a borrowed (GetOrCreate) container would let a GC finalize the proxy and
                // release R0 before Swift retains the value. CreateOwnedExistential1 mints the +1
                // Swift takes ownership of and is internally keep-alive-safe across the mint.
                return qp != null
                    ? $"Swift.Runtime.ExistentialContainerFactory.CreateOwnedExistential1<{pt}>({resultExpr}, static __v => new {qp}(__v))"
                    : $"Swift.Runtime.ExistentialContainerFactory.CreateOwnedExistential1<{pt}>({resultExpr})";
            }
            var ct = closureHandler.GetPInvokeExistentialType(returnType);
            // EC2+ composition return (any P & Q…): ShouldUseGetOrCreate is EC1-only, so a composition
            // existential falls here. Its only conformer is a Swift-vended proxy whose
            // GetExistentialContainer() BORROWS the proxy's stored bytes — returning that borrowed alias
            // at +1 would double-release the proxy's sole construction +1 (R0) once Swift's owned
            // release and the proxy's release both fire. Mint an independent +1 via the always-mint
            // composition sibling of CreateOwnedExistential1 (no boxable composition conformer exists,
            // so there is no donate arm). Same owned-closure-return rationale as the EC1 branch above.
            if (ExistentialHandler.IsOwnedExistentialContainerType(ct) &&
                ct != "Swift.Runtime.ExistentialContainer1")
            {
                var pt = ResolveClosureExistentialOrDegrade(closureHandler, returnType);
                return $"Swift.Runtime.ExistentialContainerFactory.CreateOwnedCompositionExistential<{pt}, {ct}>({resultExpr})";
            }
            return $"((Swift.Runtime.ISwiftExistentialConvertible<{ct}>){resultExpr}).GetExistentialContainer()";
        }

        if (closureHandler.IsExistentialParam(returnType))
        {
            var ct = closureHandler.GetPInvokeExistentialType(returnType);
            // Swift takes the result at +1, and the C# value is the owning box a read returned (or a
            // boxable conformer), so mint the result's own reference rather than unbox the box.
            return ExistentialHandler.NoProxyExistentialToOwnedContainer(
                       ct, resultExpr, closureHandler.IsClassBoundArity1Existential(returnType))
                ?? $"({ct}){resultExpr}";
        }

        return null;
    }

    /// <summary>
    /// Builds the return statement for a closure callback that marshals the result value
    /// from C# types to P/Invoke types. Shared between escaping and throwing callback emitters
    /// to ensure all return type cases are handled consistently.
    /// </summary>
    /// <param name="returnType">The closure's return TypeSpec.</param>
    /// <param name="resultExpr">The expression that produces the result (e.g., "del(args)" or "swiftResult.Success").</param>
    /// <param name="closureHandler">The closure handler for type translation.</param>
    /// <param name="callbackReturnType">The callback's declared return type string (e.g., "void*", "byte").</param>
    /// <returns>One or more lines of C# code for the return statement.</returns>
    /// <remarks>
    /// A returned reference carries its own +1 on both lanes: Swift owns a closure's result, and the
    /// <c>@_cdecl</c> adapter takes the pointer retained. A +0 handle would leave the object alive only
    /// as long as the managed wrapper, which nothing references once the callback returns.
    /// </remarks>
    internal static string BuildCallbackReturnStatement(
        TypeSpec returnType,
        string resultExpr,
        ClosureHandler closureHandler,
        string callbackReturnType)
    {
        if (MarshallingHelpers.IsBoolType(returnType))
            return $"return (byte)({resultExpr} ? 1 : 0);";

        if (BuildCallbackExistentialReturnExpression(returnType, resultExpr, closureHandler) is { } existentialResult)
            return $"return {existentialResult};";

        if (callbackReturnType == "void*" && returnType is NamedTypeSpec retNamedType && TypeDatabaseExtensions.IsPointerType(retNamedType))
            return $"return (void*){resultExpr};";

        if (callbackReturnType == "void*" &&
            (closureHandler.IsReferenceType(returnType) || IsOptionalReferenceReturn(returnType, closureHandler)))
            return BuildOwnedReferenceReturn(returnType, resultExpr, closureHandler);

        // ObjC-bridgeable value (URL, URLRequest, …, or its Optional): hand the Foundation peer back
        // at +1 — the @_cdecl adapter consumes that reference and bridges the object back into the
        // Swift value. A +0 handle would leave the object's lifetime to this peer's finalizer.
        if (callbackReturnType == "void*" &&
            (closureHandler.IsObjCBridgeableValue(returnType) || closureHandler.IsOptionalObjCBridgeableValue(returnType)))
        {
            return $$"""
                var _bridgedPeer = {{resultExpr}};
                        {{BuildBridgedPeerHandOver("_bridgedPeer", "_bridgedHandle", closureHandler.IsOptionalObjCBridgeableValue(returnType))}}
                        return (void*)_bridgedHandle;
                """;
        }

        if (returnType is TupleTypeSpec retTuple &&
            retTuple.Elements.Any(e => closureHandler.NeedsWellKnownProtocolWrapping(e, out _) ||
                                        closureHandler.NeedsProxyWrapping(e, out _) ||
                                        closureHandler.IsExistentialParam(e) ||
                                        closureHandler.IsSimpleEnum(e)))
        {
            var elems = new List<string>();
            for (int i = 0; i < retTuple.Elements.Count; i++)
            {
                var elem = retTuple.Elements[i];
                var acc = $"_tupleResult.Item{i + 1}";
                if (closureHandler.NeedsWellKnownProtocolWrapping(elem, out var wellKnownElement))
                    elems.Add(ExistentialHandler.WellKnownOwnedHandOff(wellKnownElement, acc)
                              ?? $"{acc}.GetExistentialContainer()");
                else if (closureHandler.NeedsProxyWrapping(elem, out _))
                {
                    if (closureHandler.ShouldUseGetOrCreate(elem))
                    {
                        var pt = ResolveClosureExistentialOrDegrade(closureHandler, elem);
                        var qp = closureHandler.GetQualifiedProxyClassName(elem);
                        // Returned tuple element is +1-owned by Swift — mint an independent
                        // reference (see the scalar-return case above for the full rationale).
                        elems.Add(qp != null
                            ? $"Swift.Runtime.ExistentialContainerFactory.CreateOwnedExistential1<{pt}>({acc}, static __v => new {qp}(__v))"
                            : $"Swift.Runtime.ExistentialContainerFactory.CreateOwnedExistential1<{pt}>({acc})");
                    }
                    else
                    {
                        var ct = closureHandler.GetPInvokeExistentialType(elem);
                        // EC2+ composition tuple element: mint an independent +1 (see the scalar-return
                        // case above) — a returned borrowed alias would double-release the proxy's R0.
                        if (ExistentialHandler.IsOwnedExistentialContainerType(ct) &&
                            ct != "Swift.Runtime.ExistentialContainer1")
                        {
                            var pt = ResolveClosureExistentialOrDegrade(closureHandler, elem);
                            elems.Add($"Swift.Runtime.ExistentialContainerFactory.CreateOwnedCompositionExistential<{pt}, {ct}>({acc})");
                        }
                        else
                        {
                            elems.Add($"((Swift.Runtime.ISwiftExistentialConvertible<{ct}>){acc}).GetExistentialContainer()");
                        }
                    }
                }
                else if (closureHandler.IsExistentialParam(elem))
                {
                    var ct = closureHandler.GetPInvokeExistentialType(elem);
                    elems.Add(ExistentialHandler.NoProxyExistentialToOwnedContainer(
                                  ct, acc, closureHandler.IsClassBoundArity1Existential(elem))
                              ?? $"({ct}){acc}");
                }
                else if (closureHandler.IsSimpleEnum(elem))
                {
                    var underlyingType = closureHandler.GetSimpleEnumInfo(elem)?.csUnderlying ?? "int";
                    elems.Add(SimpleEnumCaseFloors.ToNative(closureHandler.GetSimpleEnumCaseFloorGuard(elem), underlyingType, acc));
                }
                else
                    elems.Add(acc);
            }
            return $"""
                    var _tupleResult = {resultExpr};
                            return ({string.Join(", ", elems)});
                """;
        }

        // A floored case the callback returns is refused before Swift rebuilds the enum from it,
        // which on an OS below the floor finds no such case (a nil init(rawValue:) under the
        // adapter's force unwrap, or a tag the OS does not have). A throwing closure's callback
        // turns the refusal into the Swift error its adapter throws; a non-throwing one has no
        // channel back, so its envelope ends the process with the refusal's message.
        if (closureHandler.IsSimpleEnum(returnType))
        {
            var underlyingType = closureHandler.GetSimpleEnumInfo(returnType)?.csUnderlying ?? "int";
            return $"return {SimpleEnumCaseFloors.ToNative(closureHandler.GetSimpleEnumCaseFloorGuard(returnType), underlyingType, resultExpr)};";
        }

        // String returns need special handling: System.String doesn't have Swift TypeMetadata,
        // so the generic MarshalToSwift path fails. Convert to SwiftString first, which has
        // proper Swift metadata, then marshal that.
        if (callbackReturnType == "void*" && WitnessDispatchEmitter.IsStringType(returnType))
        {
            return $"""
                    var _result = {resultExpr};
                            using var _swiftStr = new Swift.SwiftString(_result);
                            var _resultMetadata = Swift.Runtime.SwiftObjectHelper<Swift.SwiftString>.GetTypeMetadata();
                            var _resultBuffer = (void*)NativeMemory.Alloc(_resultMetadata.Size);
                            var _resultSpan = new Span<byte>(_resultBuffer, (int)_resultMetadata.Size);
                            ((Swift.Runtime.ISwiftObject)_swiftStr).MarshalToSwift(ref _resultSpan);
                            return _resultBuffer;
                """;
        }

        // `[String]` returns are the container form of the same hole: the delegate is declared to
        // return IReadOnlyList<string>, an interface with no Swift metadata at all, so the generic
        // branch below would ask for metadata on it and fail at runtime on code that compiled
        // cleanly. Convert element-wise into the SwiftArray<SwiftString> carrier — the same
        // conversion the indirect-return path performs — so the escaping and throwing return paths
        // agree with the delegate's own type.
        if (callbackReturnType == "void*" && ClosureHandler.IsStringArray(returnType))
        {
            return $$"""
                    var _result = {{resultExpr}};
                            using var _swiftArray = new Swift.SwiftArray<Swift.SwiftString>();
                            foreach (var _item in _result)
                            {
                                using var _str = new Swift.SwiftString(_item);
                                _swiftArray.Append(_str);
                            }
                            var _resultMetadata = TypeMetadata.GetTypeMetadataOrThrow<Swift.SwiftArray<Swift.SwiftString>>();
                            var _resultBuffer = (void*)NativeMemory.Alloc(_resultMetadata.Size);
                            var _resultSpan = new Span<byte>(_resultBuffer, (int)_resultMetadata.Size);
                            SwiftMarshal.MarshalToSwift(_swiftArray, ref _resultSpan);
                            return _resultBuffer;
                """;
        }

        // Optional<resilient struct / payload enum> in a returned buffer: same reason as the
        // indirect-return writer — `T?` is an annotation over the wrapper class, so the buffer must be
        // filled through Optional<T>, empty case included.
        if (callbackReturnType == "void*" && closureHandler.IsOptionalValueWrapper(returnType, out var optionalPayload))
        {
            var payloadType = closureHandler.TranslateTypeSpecToCSharp(optionalPayload);
            return $$"""
                    var _result = {{resultExpr}};
                            using var _resultOpt = _result is null ? SwiftOptional<{{payloadType}}>.NewNone() : SwiftOptional<{{payloadType}}>.NewSome(_result);
                            var _resultMetadata = TypeMetadata.GetTypeMetadataOrThrow<SwiftOptional<{{payloadType}}>>();
                            var _resultBuffer = (void*)NativeMemory.Alloc(_resultMetadata.Size);
                            var _resultSpan = new Span<byte>(_resultBuffer, (int)_resultMetadata.Size);
                            SwiftMarshal.MarshalToSwift(_resultOpt, ref _resultSpan);
                            return _resultBuffer;
                """;
        }

        // Optional primitive in a returned buffer: the managed `T?` is Nullable<T>, which has neither
        // Swift metadata nor Swift's Optional layout, so the buffer is filled through Optional<T>.
        if (callbackReturnType == "void*" && closureHandler.IsOptionalBlittablePrimitive(returnType, out var primitivePayload))
        {
            var payloadType = closureHandler.TranslateTypeSpecToCSharp(primitivePayload);
            return $$"""
                    var _result = {{resultExpr}};
                            using var _resultOpt = _result is { } _resultValue ? SwiftOptional<{{payloadType}}>.NewSome(_resultValue) : SwiftOptional<{{payloadType}}>.NewNone();
                            var _resultMetadata = TypeMetadata.GetTypeMetadataOrThrow<SwiftOptional<{{payloadType}}>>();
                            var _resultBuffer = (void*)NativeMemory.Alloc(_resultMetadata.Size);
                            var _resultSpan = new Span<byte>(_resultBuffer, (int)_resultMetadata.Size);
                            SwiftMarshal.MarshalToSwift(_resultOpt, ref _resultSpan);
                            return _resultBuffer;
                """;
        }

        if (callbackReturnType == "void*" && !closureHandler.CanUseDirectCallbackReturn(returnType))
        {
            var csharpRetType = closureHandler.TranslateTypeSpecToCSharp(returnType, isReturnType: true);
            return $"""
                    var _result = {resultExpr};
                            var _resultMetadata = TypeMetadata.GetTypeMetadataOrThrow<{csharpRetType}>();
                            var _resultBuffer = (void*)NativeMemory.Alloc(_resultMetadata.Size);
                            var _resultSpan = new Span<byte>(_resultBuffer, (int)_resultMetadata.Size);
                            SwiftMarshal.MarshalToSwift(_result, ref _resultSpan);
                            return _resultBuffer;
                """;
        }

        return $"return {resultExpr};";
    }

    /// <summary>
    /// Return statement for a reference result: the handle Swift receives carries a +1 of its own, taken while the managed wrapper is still alive. A Swift class is retained with
    /// <c>swift_retain</c>, an Objective-C object with <c>swift_unknownObjectRetain</c>; a <c>null</c>
    /// Optional returns the null pointer that is Swift's empty case.
    /// </summary>
    private static string BuildOwnedReferenceReturn(TypeSpec returnType, string resultExpr, ClosureHandler closureHandler)
    {
        var isOptional = IsOptionalReferenceReturn(returnType, closureHandler);
        var referenceType = isOptional ? ((NamedTypeSpec)returnType).GenericParameters[0] : returnType;
        var isSwiftClass = closureHandler.IsClassType(referenceType);
        var handleRead = isSwiftClass
            ? "_ownedResult.Payload.DangerousGetHandle()"
            : "(global::System.IntPtr)_ownedResult.Handle";
        var retain = isSwiftClass ? "global::Swift.Runtime.Arc.Retain" : "global::Swift.Runtime.Arc.UnknownObjectRetain";
        var nullCheck = isOptional ? "if (_ownedResult is null) return null;\n        " : string.Empty;
        return $$"""
            var _ownedResult = {{resultExpr}};
                    {{nullCheck}}var _ownedHandle = {{handleRead}};
                    {{retain}}(_ownedHandle);
                    global::System.GC.KeepAlive(_ownedResult);
                    return (void*)_ownedHandle;
            """;
    }

    /// <summary>
    /// One line of statements that reads the native handle of the Foundation peer held in
    /// <paramref name="peerLocal"/> into a new <c>IntPtr</c> local <paramref name="handleLocal"/> and
    /// takes the +1 reference the <c>@_cdecl</c> adapter consumes when it bridges the object back into
    /// an ObjC-bridgeable Swift value. The peer is kept alive until the retain has happened, so its
    /// finalizer cannot release the object in between. An absent Optional yields a null handle.
    /// </summary>
    private static string BuildBridgedPeerHandOver(string peerLocal, string handleLocal, bool isOptional)
    {
        var read = isOptional
            ? $"global::System.IntPtr {handleLocal} = {peerLocal} is null ? global::System.IntPtr.Zero : (global::System.IntPtr){peerLocal}.Handle;"
            : $"global::System.IntPtr {handleLocal} = (global::System.IntPtr){peerLocal}.Handle;";
        return $"{read} if ({handleLocal} != global::System.IntPtr.Zero) {MarshallingHelpers.ObjCHandleHandOverStatement(handleLocal)} global::System.GC.KeepAlive({peerLocal});";
    }

    /// <summary>
    /// Builds the body statement for a Cdecl closure callback with indirect return.
    /// Instead of returning the result, writes the marshalled value to the caller-provided
    /// result buffer (passed as the first parameter by the Swift @convention(c) adapter).
    /// The Swift adapter then loads the value from the buffer via .move().
    /// </summary>
    /// <param name="returnType">The closure's return TypeSpec.</param>
    /// <param name="resultExpr">The expression that produces the C# result (e.g., "del(args)").</param>
    /// <param name="closureHandler">The closure handler for type translation.</param>
    /// <returns>One or more lines of C# code that write the result to resultBuffer.</returns>
    internal static string BuildCallbackIndirectReturnStatement(
        TypeSpec returnType,
        string resultExpr,
        ClosureHandler closureHandler,
        string bufferExpr = "resultBuffer",
        string localPrefix = "_result",
        string? csharpTypeOverride = null)
    {
        var local = localPrefix;
        var spanLocal = $"{localPrefix}Span";
        var metadataLocal = $"{localPrefix}Metadata";

        // Opaque protocol existential: the adapter sized the buffer as MemoryLayout<any P>, the
        // layout of this container, and moves the value out, taking the +1 minted here.
        if (closureHandler.IsCdeclIndirectExistentialReturn(returnType) &&
            BuildCallbackExistentialReturnExpression(returnType, resultExpr, closureHandler) is { } existentialResult)
        {
            var container = closureHandler.GetPInvokeExistentialType(returnType);
            return $"*({container}*)(void*){bufferExpr} = {existentialResult};";
        }

        // Class type: the adapter moves the pointer out of the buffer, taking a +1, so the handle
        // written there is retained while the wrapper is still alive.
        if (closureHandler.IsClassType(returnType))
        {
            return $$"""
                    var {{local}} = {{resultExpr}};
                            var {{local}}Handle = {{local}}.Payload.DangerousGetHandle();
                            global::Swift.Runtime.Arc.Retain({{local}}Handle);
                            global::System.GC.KeepAlive({{local}});
                            *(IntPtr*)(void*){{bufferExpr}} = {{local}}Handle;
                """;
        }

        // ObjC-bridgeable value (URL, URLRequest, …, or its Optional): the adapter sized the buffer
        // for one nullable object pointer and bridges the peer back into the value, consuming a +1.
        if (closureHandler.IsObjCBridgeableValue(returnType) || closureHandler.IsOptionalObjCBridgeableValue(returnType))
        {
            return $$"""
                    var {{local}} = {{resultExpr}};
                            {{BuildBridgedPeerHandOver(local, $"{local}Handle", closureHandler.IsOptionalObjCBridgeableValue(returnType))}}
                            *(IntPtr*)(void*){{bufferExpr}} = {{local}}Handle;
                """;
        }

        // ObjC-bridged class: same +1 hand-over as a Swift class, through the unknown-object retain.
        if (closureHandler.IsObjCBridgedClass(returnType))
        {
            return $$"""
                    var {{local}} = {{resultExpr}};
                            var {{local}}Handle = (global::System.IntPtr){{local}}.Handle;
                            global::Swift.Runtime.Arc.UnknownObjectRetain({{local}}Handle);
                            global::System.GC.KeepAlive({{local}});
                            *(IntPtr*)(void*){{bufferExpr}} = {{local}}Handle;
                """;
        }

        // String: marshal SwiftString bytes to buffer
        if (WitnessDispatchEmitter.IsStringType(returnType))
        {
            return $$"""
                    var {{local}} = {{resultExpr}};
                            using var {{local}}Str = new Swift.SwiftString({{local}});
                            var {{spanLocal}} = new Span<byte>((void*){{bufferExpr}}, (int)Swift.Runtime.SwiftObjectHelper<Swift.SwiftString>.GetTypeMetadata().Size);
                            ((Swift.Runtime.ISwiftObject){{local}}Str).MarshalToSwift(ref {{spanLocal}});
                """;
        }

        // Optional of a simple enum crossing by identity: write the whole Optional in Swift's layout,
        // which the SwiftOptional builds through the enum's case codec (refusing a value that names
        // no case). The C# value's own bytes are not its Swift case.
        if (csharpTypeOverride is null &&
            SimpleEnumCrossing.GetOptionalCodecMap(returnType, closureHandler.TypeDatabase) is not null)
        {
            var enumType = closureHandler.TranslateTypeSpecToCSharp(((NamedTypeSpec)returnType).GenericParameters[0]);
            return $$"""
                    var {{local}} = {{resultExpr}};
                            using var {{local}}Opt = {{local}} is { } {{local}}Value ? SwiftOptional<{{enumType}}>.NewSome({{local}}Value) : SwiftOptional<{{enumType}}>.NewNone();
                            var {{spanLocal}} = new Span<byte>((void*){{bufferExpr}}, (int)TypeMetadata.GetTypeMetadataOrThrow<SwiftOptional<{{enumType}}>>().Size);
                            SwiftMarshal.MarshalToSwift({{local}}Opt, ref {{spanLocal}});
                """;
        }

        // Optional<resilient struct / payload enum>: the buffer is an Optional<T>, but the managed
        // `T?` is only an annotation over the wrapper class, so the generic write below would use T's
        // metadata and never store the empty case. Build the whole Optional and copy it in.
        if (csharpTypeOverride is null && closureHandler.IsOptionalValueWrapper(returnType, out var optionalPayload))
        {
            var payloadType = closureHandler.TranslateTypeSpecToCSharp(optionalPayload);
            return $$"""
                    var {{local}} = {{resultExpr}};
                            using var {{local}}Opt = {{local}} is null ? SwiftOptional<{{payloadType}}>.NewNone() : SwiftOptional<{{payloadType}}>.NewSome({{local}});
                            var {{spanLocal}} = new Span<byte>((void*){{bufferExpr}}, (int)TypeMetadata.GetTypeMetadataOrThrow<SwiftOptional<{{payloadType}}>>().Size);
                            SwiftMarshal.MarshalToSwift({{local}}Opt, ref {{spanLocal}});
                """;
        }

        // Optional primitive: the managed `T?` is Nullable<T>, which has neither Swift metadata nor
        // Swift's Optional layout, so the buffer is written through Optional<T>, empty case included.
        if (csharpTypeOverride is null && closureHandler.IsOptionalBlittablePrimitive(returnType, out var primitivePayload))
        {
            var payloadType = closureHandler.TranslateTypeSpecToCSharp(primitivePayload);
            return $$"""
                    var {{local}} = {{resultExpr}};
                            using var {{local}}Opt = {{local}} is { } {{local}}Value ? SwiftOptional<{{payloadType}}>.NewSome({{local}}Value) : SwiftOptional<{{payloadType}}>.NewNone();
                            var {{spanLocal}} = new Span<byte>((void*){{bufferExpr}}, (int)TypeMetadata.GetTypeMetadataOrThrow<SwiftOptional<{{payloadType}}>>().Size);
                            SwiftMarshal.MarshalToSwift({{local}}Opt, ref {{spanLocal}});
                """;
        }

        // General struct/value type: use SwiftMarshal.MarshalToSwift to write to buffer
        var csharpRetType = csharpTypeOverride
            ?? closureHandler.TranslateTypeSpecToCSharp(returnType, isReturnType: true);
        return $$"""
                var {{local}} = {{resultExpr}};
                        var {{metadataLocal}} = TypeMetadata.GetTypeMetadataOrThrow<{{csharpRetType}}>();
                        var {{spanLocal}} = new Span<byte>((void*){{bufferExpr}}, (int){{metadataLocal}}.Size);
                        SwiftMarshal.MarshalToSwift({{local}}, ref {{spanLocal}});
            """;
    }

    /// <summary>
    /// Statement that publishes an <c>inout</c> argument's final value back to Swift: it closes the
    /// consumer's slot, takes the value the block left in it, and initializes the Swift-allocated
    /// write-back cell with it. The cell is fresh, uninitialized storage, so this is the same
    /// "initialize a Swift buffer from a managed value" operation an indirect closure return
    /// performs — and it is built by the same code so the two cannot drift apart.
    /// </summary>
    /// <param name="argType">The closure argument's type.</param>
    /// <param name="argIndex">The argument's position in the closure signature.</param>
    /// <param name="closureHandler">The closure handler for type translation.</param>
    /// <param name="slotVar">Name of the local holding the consumer's slot.</param>
    /// <returns>The write-back statement.</returns>
    /// <summary>
    /// Expression that reads an <c>inout</c> argument's seeded value out of the cell the Swift
    /// adapter handed over. The adapter value-witness-copies the parameter into that cell and keeps
    /// ownership of it, so every arm here takes an independent copy rather than adopting the buffer.
    /// The inverse of <see cref="BuildInOutWriteBackStatement"/>.
    /// </summary>
    /// <param name="typeSpec">The closure argument's type.</param>
    /// <param name="argIndex">The argument's position in the closure signature.</param>
    /// <param name="closureHandler">The closure handler for type translation.</param>
    /// <returns>An expression of the argument's projected C# type.</returns>
    private static string BuildInOutArgReadExpression(
        TypeSpec typeSpec,
        int argIndex,
        ClosureHandler closureHandler)
    {
        var address = $"new IntPtr(arg{argIndex})";

        // Bool is a byte in memory; the projection is C#'s bool.
        if (MarshallingHelpers.IsBoolType(typeSpec))
            return $"*(byte*)arg{argIndex} != 0";

        // A no-payload enum sits in the cell as its underlying integer.
        if (closureHandler.IsSimpleEnum(typeSpec))
        {
            var enumType = closureHandler.TranslateTypeSpecToCSharp(typeSpec);
            var csUnderlying = closureHandler.GetSimpleEnumInfo(typeSpec)?.csUnderlying ?? "int";
            return $"({enumType})(*({csUnderlying}*)arg{argIndex})";
        }

        if (typeSpec is NamedTypeSpec named)
        {
            // The cell holds the pointer VALUE, so the read loads it rather than taking the cell's
            // own address — the one carrier where those two are the same shape and not the same
            // thing. (An `inout` pointer is declined at admission for want of a write-back path;
            // this arm stays correct so the by-value classifier it shares can rely on it.)
            if (TypeDatabaseExtensions.IsPointerType(named))
                return $"*(IntPtr*)arg{argIndex}";

            // System.String carries no Swift metadata — read the SwiftString and project it, the
            // same asymmetry the write-back side resolves in the other direction.
            if (WitnessDispatchEmitter.IsStringType(named))
                return $"SwiftMarshal.MarshalCallbackArg<Swift.SwiftString>({address}).ToString()";

            // Scalars are read straight out of the cell at their projected width.
            if (MarshallingHelpers.IsSwiftPrimitive(named.Name))
            {
                var primitiveType = closureHandler.TranslateTypeSpecToCSharp(typeSpec);
                return $"*({primitiveType}*)arg{argIndex}";
            }
        }

        // Everything else is a wrapper over Swift storage: the ONE classifier decides how to read a
        // borrowed cell for it, and every arm it picks takes an independent copy — which is what
        // makes it safe for the adapter to release the cell when the block returns.
        var delegateType = closureHandler.TranslateTypeSpecToCSharp(typeSpec);
        return closureHandler.BorrowedCallbackArgMarshal(
            typeSpec, delegateType, address, nonNullObjCBridge: true);
    }

    private static string BuildInOutWriteBackStatement(
        TypeSpec argType,
        int argIndex,
        ClosureHandler closureHandler,
        string slotVar)
    {
        // A no-payload enum's cell carries the underlying scalar, not the enum — Swift stores the
        // enum as a compact case tag whose width and numbering are unrelated to the raw value this
        // side reads and writes, so the boundary carries the scalar in both directions (the read
        // side takes the same view). Writing it through the metadata-sized marshal below would put
        // raw-value bytes into a tag-sized slot, so this one carrier writes the scalar directly.
        if (closureHandler.IsSimpleEnum(argType))
        {
            var csUnderlying = closureHandler.GetSimpleEnumInfo(argType)?.csUnderlying ?? "int";
            return $"*({csUnderlying}*)(void*)arg{argIndex}_out = ({csUnderlying}){slotVar}.Close();";
        }

        return BuildCallbackIndirectReturnStatement(
            argType,
            $"{slotVar}.Close()",
            closureHandler,
            bufferExpr: $"arg{argIndex}_out",
            localPrefix: $"_inout{argIndex}",
            // The slot is typed with the argument's PARAMETER projection, which is the type the
            // consumer's delegate stores, so the write-back has to name that same type — the return
            // projection of the same carrier is not guaranteed to be the same string.
            csharpTypeOverride: closureHandler.TranslateTypeSpecToCSharp(argType));
    }

    /// <summary>
    /// Gets the C# type for a closure callback parameter.
    /// Delegates to ClosureHandler.TranslateTypeSpecToPInvokeType for consistency
    /// between the callback signature and function pointer type declaration.
    /// For cdecl callbacks, existential params become void* because the Swift adapter
    /// passes a pointer to a heap-allocated ExistentialContainer{N}; the native
    /// @convention(c) ABI cannot receive Swift existential containers by value.
    /// </summary>
    /// <summary>
    /// Leading whitespace for the second and later statements of the <c>inout</c> slot prologue.
    /// The prologue is interpolated at one statement depth inside the callback's <c>try</c>, and the
    /// writer indents a rendered line by whatever it already carries, so only the first line
    /// inherits the template's indentation.
    /// </summary>
    private const string InOutStatementIndent = "        ";

    private static string GetCallbackParameterType(TypeSpec typeSpec, ClosureHandler closureHandler, bool useCdecl = false)
    {
        // Cdecl existential: Swift adapter passes a UnsafeMutableRawPointer (void*) to a
        // heap-allocated ExistentialContainer{N}. Both forms reach here: ProtocolListTypeSpec
        // (multi-proto) and NamedTypeSpec { IsAny = true } (single-proto parser output).
        if (useCdecl && (typeSpec is ProtocolListTypeSpec || typeSpec is NamedTypeSpec { IsAny: true }))
            return "void*";

        // An `inout` arg arrives as the address of the adapter's own copy of the value Swift
        // seeded, whatever the carrier is — the two-pointer lowering is uniform, so the by-value
        // translation below never describes it.
        if (useCdecl && typeSpec.IsInOut)
            return "void*";

        return closureHandler.TranslateTypeSpecToPInvokeType(typeSpec);
    }

    /// <summary>
    /// Generates the expression to pass an argument when invoking the delegate.
    /// Handles type conversions:
    /// - byte -> bool for Swift.Bool
    /// - void* -> struct marshalling for complex types
    /// </summary>
    /// <param name="typeSpec">The TypeSpec for the argument.</param>
    /// <param name="argIndex">The argument index.</param>
    /// <param name="closureHandler">The closure handler for type translation.</param>
    /// <returns>The expression string to use when invoking the delegate.</returns>
    internal static string GetInvokeArgExpression(TypeSpec typeSpec, int argIndex, ClosureHandler closureHandler, bool useCdecl = false)
    {
        // `inout`: the slot's seeded value is read from the address the adapter handed over, which
        // is the same shape for every carrier. Runs before every arm below because those read the
        // by-value lowering the two-pointer ABI replaces.
        if (useCdecl && typeSpec.IsInOut)
            return BuildInOutArgReadExpression(typeSpec, argIndex, closureHandler);

        // UnsafeRawBufferPointer / UnsafeMutableRawBufferPointer: reconstruct the 16-byte
        // struct from the (ptr, len) pair the Swift @convention(c) callback handed us.
        if (useCdecl && MarshallingHelpers.IsAnyUnsafeRawBufferPointer(typeSpec))
        {
            var bufferType = MarshallingHelpers.IsUnsafeMutableRawBufferPointer(typeSpec)
                ? "global::Swift.UnsafeMutableRawBufferPointer"
                : "global::Swift.UnsafeRawBufferPointer";
            return $"new {bufferType}(arg{argIndex}, arg{argIndex}_len)";
        }

        // Cdecl existential: Swift adapter handed us a void* pointer to a heap-allocated
        // ExistentialContainer{N}. Dereference and wrap with the appropriate proxy/runtime type.
        // Both forms reach here: ProtocolListTypeSpec (multi-proto) and
        // NamedTypeSpec { IsAny = true } (single-proto parser output).
        if (useCdecl && (typeSpec is ProtocolListTypeSpec || typeSpec is NamedTypeSpec { IsAny: true }))
        {
            var containerType = closureHandler.GetPInvokeExistentialType(typeSpec);
            // A class-bound (single AnyObject-/superclass-constrained) existential is a compact
            // 2-word [classRef][witnessTable] heap cell (16 bytes), not the 5-word opaque container
            // (40 bytes); dereferencing the wider type over-reads 24 bytes past the allocation.
            // This is a borrow (the callback owns the cell), so no extra retain.
            var containerAccess = closureHandler.IsClassBoundArity1Existential(typeSpec)
                ? $"global::Swift.Runtime.ClassExistentialContainer1.ReadHeapCell((IntPtr)arg{argIndex})"
                : $"*(global::{containerType}*)arg{argIndex}";
            if (closureHandler.NeedsWellKnownProtocolWrapping(typeSpec, out var cdeclWrapType))
                return $"new {cdeclWrapType}({containerAccess})";
            if (closureHandler.NeedsProxyWrapping(typeSpec, out var cdeclProxyName))
            {
                var qp = closureHandler.GetQualifiedProxyClassName(typeSpec) ?? cdeclProxyName;
                return $"new {qp}({containerAccess})";
            }
            // Zero-witness existential: the delegate takes the plain value. The adapter still owns
            // the container, so Unbox borrows it.
            if (closureHandler.IsZeroWitnessExistentialParam(typeSpec))
                return $"global::Swift.Runtime.ExistentialContainer0.Unbox({containerAccess})";
            // No proxy class: the delegate takes an owning box. The callback only lends the
            // container, so the box takes its own reference and stays valid if the delegate keeps it.
            return ExistentialHandler.NoProxyExistentialRead("object", containerType, containerAccess,
                closureHandler.IsClassBoundArity1Existential(typeSpec), owned: false);
        }

        // Bool requires byte->bool conversion. Read bit 0 only: on the direct CallConvSwift lane Swift
        // passes Bool as an i1 whose other bits are undefined (a C caller's bool is already 0 or 1).
        if (MarshallingHelpers.IsBoolType(typeSpec))
            return $"(arg{argIndex} & 1) != 0";

        // Simple enum: callback receives underlying integer, delegate expects C# enum → cast
        if (closureHandler.IsSimpleEnum(typeSpec))
        {
            var delegateType = closureHandler.TranslateTypeSpecToCSharp(typeSpec);
            return $"({delegateType})arg{argIndex}";
        }

        // Tuple with existential elements: decompose and convert each element
        if (typeSpec is TupleTypeSpec tupleSpec)
        {
            bool needsConversion = tupleSpec.Elements.Any(e =>
                closureHandler.NeedsWellKnownProtocolWrapping(e, out _) ||
                closureHandler.NeedsProxyWrapping(e, out _) ||
                closureHandler.IsExistentialParam(e) ||
                closureHandler.IsSimpleEnum(e));
            if (needsConversion)
            {
                var elements = new List<string>();
                for (int i = 0; i < tupleSpec.Elements.Count; i++)
                {
                    var elem = tupleSpec.Elements[i];
                    var accessor = $"arg{argIndex}.Item{i + 1}";
                    if (closureHandler.NeedsWellKnownProtocolWrapping(elem, out var wt))
                        elements.Add($"new {wt}({accessor})");
                    else if (closureHandler.NeedsProxyWrapping(elem, out var pn))
                        elements.Add($"new {pn}({accessor})");
                    else if (closureHandler.IsExistentialParam(elem))
                        elements.Add(BorrowedNoProxyExistentialArg(closureHandler, elem, accessor));
                    else if (closureHandler.IsSimpleEnum(elem))
                    {
                        var enumType = closureHandler.TranslateTypeSpecToCSharp(elem);
                        elements.Add($"({enumType}){accessor}");
                    }
                    else
                        elements.Add(accessor);
                }
                return $"({string.Join(", ", elements)})";
            }
        }

        // Check if this parameter needs marshalling from void*
        var callbackType = GetCallbackParameterType(typeSpec, closureHandler);
        if (callbackType == "void*" && typeSpec is NamedTypeSpec namedType)
        {
            // On the direct lane a loadable argument arrives BY VALUE in registers, so the value's
            // memory image lives in the trampoline's own parameters (rebuilt into a stack buffer by
            // the emitted prologue for multi-word shapes) rather than at the address arg0 happens to
            // hold. Every arm below that marshals FROM AN ADDRESS reads it from here so the exploded
            // and genuinely-indirect cases share one marshalling path; the arms that treat the
            // register as the value itself (pointers, class references) keep the literal parameter.
            var valueAddress = DirectLaneArgAddress(typeSpec, argIndex, closureHandler, useCdecl);
            var isExploded = !useCdecl &&
                closureHandler.ClassifyDirectClosureArg(typeSpec).Abi == DirectClosureArgAbi.ExplodedWords;

            // Optional<any Error> on the cdecl adapter is nil-or-pointer to Swift's
            // compact one-word boxed-error payload. Rebuild the managed container from
            // that single word while Swift's temporary remains alive. Reading a full
            // five-word opaque existential here would overrun the Swift allocation.
            if (useCdecl && MethodClosureBridge.IsOptionalAnyErrorExistential(namedType))
            {
                AppleSupplementReferences.Record(
                    "Foundation.AnyError", "ClosureEmitter.InvokeArg:OptionalAnyError");
                return $"arg{argIndex} == null ? null : new global::Swift.Foundation.AnyError(new global::Swift.Runtime.ExistentialContainer1 {{ Payload0 = *(IntPtr*)arg{argIndex} }})";
            }

            if (TypeDatabaseExtensions.IsPointerType(namedType))
            {
                // Pointer types (OpaquePointer, UnsafeRawPointer, etc.) are void* in the callback
                // but IntPtr in the delegate — just cast.
                return $"new IntPtr(arg{argIndex})";
            }

            // Optional<String>: TranslateTypeSpecToCSharp projects to "string?" but
            // System.String has no Swift metadata, so MarshalCallbackArg<string>
            // crashes. Marshal as SwiftString and call ToString() — same shape as the
            // top-level String path. Must run before IsOptionalFrozenStructParam since
            // Swift.String is a frozen struct and would otherwise hit that branch.
            if (namedType.ContainsGenericParameters &&
                namedType.Name == "Swift.Optional" &&
                namedType.GenericParameters.Count == 1 &&
                namedType.GenericParameters[0] is NamedTypeSpec optInnerStr &&
                WitnessDispatchEmitter.IsStringType(optInnerStr))
            {
                // Optional<String> is String's own extra-inhabitant encoding, not a nullable pointer:
                // the SECOND word carries the discriminator and is zero only for .none. Every real
                // String — the empty string included — has a non-zero second word, so testing the
                // first word (or the register as a pointer) reports .none for a valid empty string.
                var stringNoneTest = isExploded
                    ? $"arg{argIndex}_w1 == null"
                    : $"arg{argIndex} == null";
                return $"{stringNoneTest} ? null : SwiftMarshal.MarshalCallbackArg<Swift.SwiftString>({valueAddress}).ToString()";
            }

            // Optional<Foundation.Data>: same shape as the top-level Foundation.Data
            // path — projected delegate type is "byte[]?" but byte[] has no Swift metadata.
            if (namedType.ContainsGenericParameters &&
                namedType.Name == "Swift.Optional" &&
                namedType.GenericParameters.Count == 1 &&
                namedType.GenericParameters[0] is NamedTypeSpec optInnerData &&
                optInnerData.Name == "Foundation.Data")
            {
                // The closure-delegate translation maps Foundation.Data straight to byte[],
                // bypassing the projection path that records the supplement reference. Record
                // here so a module whose ONLY Foundation.Data use is a callback argument still
                // emits the SwiftBindings.Apple PackageReference; otherwise the generated
                // invoker references Swift.Foundation.Data with no project ref.
                AppleSupplementReferences.Record("Foundation.Data", "ClosureEmitter.InvokeArg:OptionalFoundationData");
                return $"arg{argIndex} != null ? SwiftMarshal.MarshalCallbackArg<Swift.Foundation.Data>(new IntPtr(arg{argIndex})).ToByteArray() : null";
            }

            // A Result on the ordinary @_cdecl adapter (IsSupportedResultErrorCallbackInput) arrives at
            // an initialized Swift value. MarshalFromSwift performs the required metadata-driven
            // heap copy; the resulting SwiftResult owns that copy after Swift destroys its
            // temporary. The borrowed helper is deliberately not used because suppressing the
            // copied SafeHandle would leak the Result payload.
            if (useCdecl && ClosureEmitter.IsSupportedResultErrorCallbackInput(namedType, closureHandler))
            {
                var resultType = closureHandler.TranslateTypeSpecToCSharp(namedType);
                return $"SwiftMarshal.MarshalFromSwift<{resultType}>({valueAddress})";
            }

            // Optional<Array/Dictionary/Set/ContiguousArray> arriving by value: the register IS the
            // container's buffer reference, and Swift spells .none as a zero word. Marshalling the
            // zero word instead of testing it yields a live wrapper over a null buffer, which reads
            // as "an empty collection was delivered" rather than "nothing was". An empty container
            // is a non-zero shared singleton, so the test separates absent from empty.
            if ((isExploded || useCdecl) && closureHandler.IsOptionalSingleWordContainerArg(namedType))
            {
                var containerSpec = useCdecl ? namedType.GenericParameters[0] : typeSpec;
                var containerType = closureHandler.TranslateTypeSpecToCSharp(containerSpec);
                var containerMarshal = closureHandler.BorrowedCallbackArgMarshal(
                    containerSpec, containerType, valueAddress, nonNullObjCBridge: true);
                return $"arg{argIndex} != null ? {containerMarshal} : null";
            }

            // Optional<ObjC-bridgeable value> (URL?, URLRequest?) on the @_cdecl adapter: the adapter
            // bridged the payload with `as AnyObject`, so the slot is a nullable +0 object pointer to
            // the Foundation peer, and GetNSObject takes the managed peer's own reference.
            if (useCdecl && closureHandler.IsOptionalObjCBridgeableValue(namedType) &&
                closureHandler.HasObjCNativeRemap(namedType.GenericParameters[0], out var optionalPeerType))
            {
                var peerRead = MarshallingHelpers.FormatObjCBridgeCall(optionalPeerType, $"new IntPtr(arg{argIndex})");
                return $"arg{argIndex} != null ? {peerRead} : null";
            }

            // Optional<Class>: void* → null check → MarshalCallbackArg or null
            // Callback parameters are borrowed references — use the borrowed marshal path
            // to prevent double-release when the GC collects the wrapper.
            if (IsOptionalReferenceParam(namedType, closureHandler))
            {
                // The inner is a true reference, so the non-nil slot holds a bare object pointer —
                // the same shape the non-optional arm below receives. Both delegate to the ONE
                // classifier so the optional and non-optional lanes cannot drift: pure-Swift class →
                // owning MarshalBorrowedClassFromSwift; ObjC-rooted generator-bound class → isa-aware
                // MarshalCallbackArg (it carries Swift class metadata); native-remapped or otherwise
                // ObjC-bridged peer (e.g. URLResponse? → NSUrlResponse?) → FormatObjCBridgeCall, which
                // dispatches GetNSObject / GetINativeObject against the Microsoft.iOS peer.
                var inner = namedType.GenericParameters[0];
                var innerType = closureHandler.TranslateTypeSpecToCSharp(inner);
                var innerMarshal = closureHandler.BorrowedCallbackArgMarshal(
                    inner, innerType, $"new IntPtr(arg{argIndex})");
                return $"arg{argIndex} != null ? {innerMarshal} : null";
            }

            // Optional<resilient struct / payload enum> on the direct lane: Swift passes the address of
            // its own Optional (the payload is address-only, so the Optional is too). The delegate
            // spelling `T?` is a nullable-reference annotation over a wrapper class, so the generic
            // borrowed read would treat the Optional as its payload and read an empty one as a value.
            // The runtime reads the case through Optional<T>'s metadata and copies the payload out.
            if (!useCdecl &&
                closureHandler.ClassifyDirectClosureArg(typeSpec).Abi == DirectClosureArgAbi.Indirect &&
                closureHandler.IsOptionalValueWrapper(namedType, out var wrappedPayload))
            {
                var payloadType = closureHandler.TranslateTypeSpecToCSharp(wrappedPayload);
                return $"SwiftMarshal.MarshalOptionalCallbackArg<{payloadType}>({valueAddress})";
            }

            // Optional<Bool/SimpleEnum>: nil-for-none pointer ABI (null = .none, non-null = pointer to inner value)
            if (IsOptionalNilForNoneParam(namedType, closureHandler))
            {
                var inner = namedType.GenericParameters[0];
                var innerType = closureHandler.TranslateTypeSpecToCSharp(inner);
                if (MarshallingHelpers.IsBoolType(inner))
                    return $"arg{argIndex} != null ? ({innerType}?)(*(byte*)arg{argIndex} != 0) : null";
                // Simple enum: read underlying integer from pointer, cast to enum type
                var enumInfo = closureHandler.GetSimpleEnumInfo(inner);
                var csUnderlying = enumInfo?.csUnderlying ?? "int";
                return $"arg{argIndex} != null ? ({innerType}?)({innerType})(*({csUnderlying}*)arg{argIndex}) : null";
            }

            // Optional<FrozenStruct>: nil-for-none pointer ABI. Swift unwraps and
            // allocates the inner struct via initializeMemory (deallocated after callback).
            // C# reads the borrowed struct value via MarshalCallbackArg — Swift
            // still owns the heap memory, so no Dispose is issued here.
            if (IsOptionalFrozenStructParam(namedType, closureHandler))
            {
                var inner = namedType.GenericParameters[0];
                var innerType = closureHandler.TranslateTypeSpecToCSharp(inner);
                return $"arg{argIndex} != null ? ({innerType}?)SwiftMarshal.MarshalCallbackArg<{innerType}>(new IntPtr(arg{argIndex})) : null";
            }

            // Optional<NumericPrimitive>: the @_cdecl adapter hands over a heap Optional's address,
            // while the direct lane delivers the same memory image in registers — the payload word
            // followed by a tag byte, rebuilt into the stack buffer valueAddress points at. Both
            // reach MarshalOptionalFromSwift<T> the same way because the image is identical; only
            // where it lives differs.
            if (IsOptionalValueParam(namedType, closureHandler))
            {
                var inner = namedType.GenericParameters[0];
                var innerType = closureHandler.TranslateTypeSpecToCSharp(inner);
                return $"SwiftMarshal.MarshalOptionalFromSwift<{innerType}>({valueAddress})";
            }

            // String parameter: System.String has no Swift metadata, so MarshalFromSwift<string> fails.
            // Marshal as SwiftString (which implements ISwiftObject) and convert to string.
            if (WitnessDispatchEmitter.IsStringType(namedType))
                return $"SwiftMarshal.MarshalCallbackArg<Swift.SwiftString>({valueAddress}).ToString()";

            // Foundation.Data → byte[] projection: TranslateTypeSpecToCSharp projects
            // Foundation.Data to byte[], but byte[] has no Swift metadata, so the default
            // MarshalCallbackArg<byte[]> path crashes with NotSupportedException.
            // Marshal as Swift.Foundation.Data first, then call ToByteArray() — same shape
            // as DataProjection's ReturnPlan.Direct (".ToByteArray()" on the marshalled value).
            if (namedType.Name == "Foundation.Data")
            {
                // Same supplement-reference bypass as the Optional<Foundation.Data> arm above.
                AppleSupplementReferences.Record("Foundation.Data", "ClosureEmitter.InvokeArg:FoundationData");
                return $"SwiftMarshal.MarshalCallbackArg<Swift.Foundation.Data>({valueAddress}).ToByteArray()";
            }

            // ObjC-bridgeABLE value type carrying an explicit native remap (Foundation.URL →
            // Foundation.NSUrl, URLRequest, IndexPath, …): a Swift STRUCT whose XML entry sets
            // nativeType=, so TranslateTypeSpecToCSharp returns the ObjC peer name and only the
            // bridge call can produce that type. This is NOT the ObjC-bridged CLASS case — a
            // remapped class (Foundation.URLResponse → Foundation.NSUrlResponse) carries no
            // nativeType and is classified below by BorrowedCallbackArgMarshal instead. The slot is
            // an object pointer only because the @_cdecl adapter bridged the value with
            // `as AnyObject` before the call; the direct CallConvSwift lane hands over the Swift
            // struct itself, which is why ClassifyDirectClosureArg refuses the shape there. The
            // argument is non-optional (the Optional arms above take the nil case), so the
            // bridged peer is never null and the delegate's non-nullable parameter takes it as is.
            if (closureHandler.HasObjCNativeRemap(namedType, out var nativeRemapType))
                return MarshallingHelpers.FormatObjCBridgeCall(nativeRemapType, $"new IntPtr(arg{argIndex})", nonNull: true);

            // Non-frozen struct cdecl param: the Swift adapter VWT-copies the value onto a
            // malloc-compatible heap buffer (UnsafeMutableRawPointer.allocate → swift_slowAlloc
            // → malloc on Darwin) and hands ownership to the C# callback — no Swift-side
            // defer. MarshalFromSwift<T> wraps the buffer in a SwiftSafeHandle whose
            // ReleaseHandle pairs VWT.Destroy + NativeMemory.Free. This makes it safe for the
            // callback to escape the wrapper (store it in a field, return it, etc.) without
            // UAF. The borrowed wrapper that used to live here would dangle the moment the
            // callback returned.
            if (useCdecl && closureHandler.IsNonFrozenStruct(namedType))
            {
                var ownedType = closureHandler.TranslateTypeSpecToCSharp(typeSpec);
                return $"SwiftMarshal.MarshalFromSwift<{ownedType}>(new IntPtr(arg{argIndex}))";
            }

            // Complex enums and ClassWithBufferStruct frozen structs are also heap-allocated
            // by the Swift adapter (Wrapper emits allocate + initializeMemory), and ownership
            // is transferred to the C# callback. `MarshalFromSwift<T>` constructs the
            // ISwiftObject wrapper whose SafeHandle pairs VWT.Destroy + NativeMemory.Free.
            // Without owning-transfer, capture-out of the borrowed wrapper UAFs on the next
            // GC cycle (or sooner under GC stress).
            if (useCdecl && (closureHandler.IsComplexEnum(namedType) ||
                             closureHandler.IsFrozenStructWithRefFields(namedType)))
            {
                var ownedType = closureHandler.TranslateTypeSpecToCSharp(typeSpec);
                return $"SwiftMarshal.MarshalFromSwift<{ownedType}>(new IntPtr(arg{argIndex}))";
            }

            // The callback receives void* but the delegate expects the actual type. Callback
            // parameters are borrowed references, and the ONE classifier decides how to read the
            // slot: a class wrapper handed to the user's closure body routes through
            // MarshalBorrowedClassFromSwift so an explicit Dispose in that body is balanced by a real
            // +1; an ObjC-bridged peer (a Microsoft.iOS binding with no Swift metadata, e.g.
            // Foundation.NSUrlResponse for a NON-optional URLResponse) bridges through
            // GetNSObject/GetINativeObject, because the borrowed marshal would dereference the object
            // pointer a second time and wrap its isa word; value wrappers take independent copies
            // through the runtime's construction-semantics reader.
            var delegateType = closureHandler.TranslateTypeSpecToCSharp(typeSpec);
            return closureHandler.BorrowedCallbackArgMarshal(
                typeSpec, delegateType, valueAddress, nonNullObjCBridge: true);
        }

        // Well-known protocol wrapping (e.g., any Swift.Error → AnyError)
        if (closureHandler.NeedsWellKnownProtocolWrapping(typeSpec, out var wrapType))
            return $"new {wrapType}(arg{argIndex})";

        // Direct existential params: P/Invoke type is ExistentialContainer (blittable),
        // but delegate type is now the protocol interface. Wrap with proxy constructor.
        if (closureHandler.NeedsProxyWrapping(typeSpec, out var proxyName))
            return $"new {proxyName}(arg{argIndex})";

        // Unknown protocol: the delegate takes an owning copy of the borrowed container.
        if (closureHandler.IsExistentialParam(typeSpec))
            return BorrowedNoProxyExistentialArg(closureHandler, typeSpec, $"arg{argIndex}");

        return $"arg{argIndex}";
    }

    /// <summary>
    /// Checks if a type is Optional&lt;class&gt; with single-nullable-pointer ABI (parameter direction).
    /// Gated by <see cref="ClosureHandler.IsOptionalReferenceArg"/> — true only for a true reference
    /// inner, which Swift passes to the closure as one object pointer the C# callback reads directly.
    /// An <c>Optional&lt;value-type&gt;</c> closure arg (even ObjC-bridgeable, e.g. <c>URL?</c>) is NOT
    /// included: on the direct CallConvSwift path Swift passes its value representation, not an object
    /// pointer, so it falls through to the value/frozen-struct arms instead of being read via the ObjC
    /// bridge.
    /// </summary>
    private static bool IsOptionalReferenceParam(NamedTypeSpec namedType, ClosureHandler closureHandler)
        => closureHandler.IsOptionalReferenceArg(namedType);

    /// <summary>
    /// Checks if a type is Optional&lt;Bool/SimpleEnum&gt; with nil-for-none pointer ABI.
    /// Swift unwraps the optional, passes pointer to inner value (null for .none).
    /// </summary>
    private static bool IsOptionalNilForNoneParam(NamedTypeSpec namedType, ClosureHandler closureHandler)
    {
        return namedType.ContainsGenericParameters &&
               namedType.Name == "Swift.Optional" &&
               namedType.GenericParameters.Count == 1 &&
               namedType.GenericParameters[0] is NamedTypeSpec inner &&
               (MarshallingHelpers.IsBoolType(inner) ||
                closureHandler.IsSimpleEnum(inner));
    }

    /// <summary>
    /// Checks if a type is Optional&lt;FrozenStruct&gt; with nil-for-none pointer ABI.
    /// Swift unwraps the optional, passes pointer to the inner struct value (null for .none).
    /// C# reads the inner struct via MarshalCallbackArg.
    /// Excludes reference types (classes, ObjC-bridged) which use Optional-reference ABI.
    /// </summary>
    private static bool IsOptionalFrozenStructParam(NamedTypeSpec namedType, ClosureHandler closureHandler)
    {
        if (!namedType.ContainsGenericParameters ||
            namedType.Name != "Swift.Optional" ||
            namedType.GenericParameters.Count != 1 ||
            namedType.GenericParameters[0] is not NamedTypeSpec inner)
            return false;
        if (closureHandler.IsClassType(inner) || closureHandler.IsObjCBridgedClass(inner))
            return false;
        // Primitives (Int32, Double, etc.) are frozen structs in stdlib but use the
        // heap-allocated full-Optional path, not nil-for-none pointer ABI.
        // Bool is excluded too — it has its own nil-for-none branch upstream.
        if (MarshallingHelpers.IsSwiftPrimitive(inner.Name) || inner.Name == "Swift.Bool")
            return false;
        if (inner.Name.Contains("Pointer") || inner.Name == "Swift.OpaquePointer")
            return false;
        return closureHandler.IsFrozenStruct(inner);
    }

    /// <summary>
    /// Checks if a type is Optional&lt;NumericPrimitive&gt; with full Optional on heap (tag-byte layout).
    /// Excludes Bool and SimpleEnum which use nil-for-none pointer ABI instead.
    /// </summary>
    private static bool IsOptionalValueParam(NamedTypeSpec namedType, ClosureHandler closureHandler)
    {
        return namedType.ContainsGenericParameters &&
               namedType.Name == "Swift.Optional" &&
               namedType.GenericParameters.Count == 1 &&
               namedType.GenericParameters[0] is NamedTypeSpec inner &&
               CdeclParamMapper.IsBlittablePrimitiveSwiftType(inner.Name);
    }

    /// <summary>
    /// Checks if a return type is Optional&lt;class&gt; with single-nullable-pointer ABI. Gated by
    /// <see cref="ClosureHandler.IsOptionalReferenceArg"/> — true only for a true reference inner, which
    /// the C# callback can hand back to Swift as one object pointer. An <c>Optional&lt;value-type&gt;</c>
    /// return crosses the closure boundary by its Swift value representation (no <c>as AnyObject</c>
    /// bridge on the direct path), so it is excluded.
    /// </summary>
    private static bool IsOptionalReferenceReturn(TypeSpec typeSpec, ClosureHandler closureHandler)
        => closureHandler.IsOptionalReferenceArg(typeSpec);


    /// <summary>
    /// Adds SwiftSelf context parameter to a function pointer type string.
    /// SwiftSelf is used because Swift passes closure context in the "self" register.
    /// FORWARD calls only (C# invoking a closure Swift handed back), where the special parameters
    /// trail. A reverse callback's pointer type comes from <see cref="ReverseSwiftCallbackSignature"/>.
    /// </summary>
    private static string AddContextToFunctionPointerType(string funcPtrType)
    {
        // Transform "delegate* unmanaged[Swift]<int, void>" to "delegate* unmanaged[Swift]<int, SwiftSelf, void>"
        // The context is the last parameter before the return type

        int lastAngle = funcPtrType.LastIndexOf('>');
        if (lastAngle == -1)
            return funcPtrType;

        // Use nesting-aware search to skip commas inside generic type arguments
        int lastComma = EmitterUtility.FindLastTopLevelComma(funcPtrType, lastAngle);
        if (lastComma == -1)
        {
            // No parameters, just return type: "delegate* unmanaged[Swift]<void>"
            int openAngle = funcPtrType.IndexOf('<');
            if (openAngle == -1)
                return funcPtrType;

            return funcPtrType.Insert(openAngle + 1, "SwiftSelf, ");
        }

        return funcPtrType.Insert(lastComma + 1, " SwiftSelf,");
    }

    /// <summary>
    /// Gets the return type for escaping/throwing closure callbacks.
    /// Frozen structs and primitive scalars can return by value directly.
    /// </summary>
    private static string GetEscapingClosureCallbackReturnType(
        ClosureTypeSpec closureTypeSpec,
        ClosureHandler closureHandler)
    {
        if (closureTypeSpec.ReturnType.IsEmptyTuple)
            return "void";

        if (MarshallingHelpers.IsBoolType(closureTypeSpec.ReturnType))
            return "byte";

        // Simple enum returns use their underlying integer type (blittable)
        if (closureHandler.IsSimpleEnum(closureTypeSpec.ReturnType))
        {
            var enumInfo = closureHandler.GetSimpleEnumInfo(closureTypeSpec.ReturnType);
            return enumInfo?.csUnderlying ?? "int";
        }

        if (closureHandler.CanUseDirectCallbackReturn(closureTypeSpec.ReturnType))
            return closureHandler.TranslateTypeSpecToCSharp(closureTypeSpec.ReturnType, isReturnType: true);

        return GetCallbackParameterType(closureTypeSpec.ReturnType, closureHandler);
    }

    /// <summary>
    /// Builds the function pointer type for an escaping closure callback, context included. Mirrors
    /// <see cref="EmitEscapingClosureCallback"/>'s parameter list on both lanes.
    /// </summary>
    private static string BuildEscapingClosureCallbackFunctionPointerType(
        ClosureTypeSpec closureTypeSpec,
        ClosureHandler closureHandler,
        bool useCdecl = false)
    {
        // Cdecl closures with indirect return: prepend IntPtr (result buffer) and use void return.
        // Must match the @convention(c) type generated by GetSwiftConventionCType which inserts
        // UnsafeMutableRawPointer as the first param and returns Void for indirect return closures.
        bool isIndirectReturn = useCdecl && closureHandler.UsesCdeclIndirectReturn(closureTypeSpec);

        var types = new List<string>();

        if (isIndirectReturn)
        {
            types.Add("IntPtr"); // result buffer — first parameter
        }

        foreach (var arg in closureTypeSpec.EachArgument())
        {
            // UnsafeRawBufferPointer / UnsafeMutableRawBufferPointer split into (void*, nint)
            // — must mirror EmitEscapingClosureCallback's parameter expansion exactly.
            if (useCdecl && MarshallingHelpers.IsAnyUnsafeRawBufferPointer(arg))
            {
                types.Add("void*");
                types.Add("nint");
            }
            else
            {
                types.Add(GetCallbackParameterType(arg, closureHandler, useCdecl));
                AppendDirectLaneExtraWordTypes(types, arg, closureHandler, useCdecl);
                // Write-back cell for an `inout` argument — mirrors the adapter's two-slot lowering
                // and EmitEscapingClosureCallback's parameter expansion.
                if (useCdecl && arg.IsInOut)
                    types.Add("IntPtr");
            }
        }

        var returnType = isIndirectReturn ? "void" : GetEscapingClosureCallbackReturnType(closureTypeSpec, closureHandler);
        if (!useCdecl)
            return ReverseSwiftCallbackSignature.FunctionPointerType(types, throws: false, returnType);

        // Cdecl: the context is a trailing IntPtr.
        types.Add("IntPtr");
        types.Add(returnType);
        return $"delegate* unmanaged[Cdecl]<{string.Join(", ", types)}>";
    }

    /// <summary>
    /// Builds the function pointer type for a throwing closure callback, context included. Mirrors
    /// <see cref="EmitThrowingClosureCallback"/>'s parameter list on both lanes.
    /// </summary>
    private static string BuildThrowingClosureCallbackFunctionPointerType(
        ClosureTypeSpec closureTypeSpec,
        ClosureHandler closureHandler,
        bool useCdecl = false)
    {
        var types = new List<string>();
        foreach (var arg in closureTypeSpec.EachArgument())
        {
            if (useCdecl && MarshallingHelpers.IsAnyUnsafeRawBufferPointer(arg))
            {
                types.Add("void*");
                types.Add("nint");
            }
            else
            {
                types.Add(GetCallbackParameterType(arg, closureHandler, useCdecl));
                AppendDirectLaneExtraWordTypes(types, arg, closureHandler, useCdecl);
            }
        }

        var swiftIndirectResult = IsSwiftLaneIndirectResult(closureTypeSpec, closureHandler, useCdecl);
        var returnType = closureTypeSpec.ReturnType.IsEmptyTuple || swiftIndirectResult
            ? "void"
            : GetEscapingClosureCallbackReturnType(closureTypeSpec, closureHandler);
        if (!useCdecl)
            return ReverseSwiftCallbackSignature.FunctionPointerType(types, throws: true, returnType, indirectResult: swiftIndirectResult);

        // Cdecl: the @_cdecl adapter's C order — arguments, error out-parameter, IntPtr context.
        types.Add("SwiftError*");
        types.Add("IntPtr");
        types.Add(returnType);
        return $"delegate* unmanaged[Cdecl]<{string.Join(", ", types)}>";
    }

    /// <summary>
    /// Adds IntPtr context parameter to a Cdecl function pointer type string.
    /// Used for closure Cdecl wrapper path where context is a plain IntPtr (not SwiftSelf).
    /// </summary>
    internal static string AddCdeclContextToFunctionPointerType(string funcPtrType)
    {
        // Transform "delegate* unmanaged[Cdecl]<int, void>" to "delegate* unmanaged[Cdecl]<int, IntPtr, void>"
        int lastAngle = funcPtrType.LastIndexOf('>');
        if (lastAngle == -1)
            return funcPtrType;

        // Use nesting-aware search to skip commas inside generic type arguments
        int lastComma = EmitterUtility.FindLastTopLevelComma(funcPtrType, lastAngle);
        if (lastComma == -1)
        {
            // No parameters, just return type: "delegate* unmanaged[Cdecl]<void>"
            int openAngle = funcPtrType.IndexOf('<');
            if (openAngle == -1)
                return funcPtrType;

            return funcPtrType.Insert(openAngle + 1, "IntPtr, ");
        }

        return funcPtrType.Insert(lastComma + 1, " IntPtr,");
    }

    /// <summary>
    /// Generates the expression to convert a C# argument to Swift-compatible form when invoking a Swift closure.
    /// </summary>
    /// <param name="useNintCast">When true, casts to nint (safe context, invoke thunk P/Invoke).
    /// When false, casts to void* (unsafe context, fallback lambda with function pointers).</param>
    private static string GetSwiftInvokeArgExpression(TypeSpec typeSpec, int argIndex, ClosureHandler? closureHandler = null, bool useNintCast = false, List<string>? keepAliveVars = null)
    {
        // Bool requires bool -> byte conversion
        if (MarshallingHelpers.IsBoolType(typeSpec))
            return $"(byte)(_arg{argIndex} ? 1 : 0)";

        // Simple enum: delegate passes C# enum, Swift function pointer expects underlying int
        if (closureHandler != null && closureHandler.IsSimpleEnum(typeSpec))
        {
            var underlyingType = closureHandler.GetSimpleEnumInfo(typeSpec)?.csUnderlying ?? "int";
            return SimpleEnumCaseFloors.ToNative(closureHandler.GetSimpleEnumCaseFloorGuard(typeSpec), underlyingType, $"_arg{argIndex}");
        }

        // Complex enum: extract payload handle for P/Invoke or function pointer
        if (closureHandler != null && closureHandler.IsComplexEnum(typeSpec))
        {
            var castType = useNintCast ? "nint" : "void*";
            return $"({castType})_arg{argIndex}.Payload.DangerousGetHandle()";
        }

        // Well-known protocol types: unwrap to ExistentialContainer for function pointer
        if (closureHandler != null && closureHandler.NeedsWellKnownProtocolWrapping(typeSpec, out _))
            return $"_arg{argIndex}.GetExistentialContainer()";

        // Known protocol: extract container from interface for function pointer
        if (closureHandler != null && closureHandler.NeedsProxyWrapping(typeSpec, out _))
        {
            if (closureHandler.ShouldUseGetOrCreate(typeSpec))
            {
                var pt = ResolveClosureExistentialOrDegrade(closureHandler, typeSpec);
                var qp = closureHandler.GetQualifiedProxyClassName(typeSpec);
                if (qp != null)
                {
                    // +0 borrowed existential closure ARG (design change 4 / mechanism 3): the
                    // auto-wrapped EC1 aliases the proxy's sole R0, which under B2's weak proxy
                    // registration a GC could release while the Swift function pointer borrows it.
                    // When the caller supplies a keepAliveVars sink, capture the proxy via the keepAlive
                    // GetOrCreate overload so the caller can GC.KeepAlive it after the native call. The
                    // qp == null path roots via the already-convertible/boxable _arg itself (no auto-wrap).
                    if (keepAliveVars != null)
                    {
                        var kaVar = $"_arg{argIndex}__ka";
                        keepAliveVars.Add(kaVar);
                        return $"Swift.Runtime.ExistentialContainerFactory.GetOrCreate<{pt}>(_arg{argIndex}, static __v => new {qp}(__v), out _, out var {kaVar})";
                    }
                    return $"Swift.Runtime.ExistentialContainerFactory.GetOrCreate<{pt}>(_arg{argIndex}, static __v => new {qp}(__v))";
                }
                return $"Swift.Runtime.ExistentialContainerFactory.GetOrCreate<{pt}>(_arg{argIndex})";
            }
            var ct = closureHandler.GetPInvokeExistentialType(typeSpec);
            // +0 borrowed EC2+ composition closure ARG: no auto-wrap exists (a composition interface is
            // only implemented by the Swift-vended proxy), so _arg{argIndex} IS the proxy aliasing its
            // sole R0. Pin it across the native function-pointer call when a sink is supplied — the EC2+
            // analogue of the EC1 GetOrCreate keepAlive above (design change 4 / mechanism 3).
            if (keepAliveVars != null)
                keepAliveVars.Add($"_arg{argIndex}");
            return $"((Swift.Runtime.ISwiftExistentialConvertible<{ct}>)_arg{argIndex}).GetExistentialContainer()";
        }

        // Unknown protocol: unbox object to container for function pointer
        if (closureHandler != null && closureHandler.IsExistentialParam(typeSpec))
        {
            var ct = closureHandler.GetPInvokeExistentialType(typeSpec);
            return $"({ct})_arg{argIndex}";
        }

        // Tuple with existential/enum elements: decompose and convert each element to P/Invoke type
        if (typeSpec is TupleTypeSpec invTupleSpec && closureHandler != null)
        {
            bool needsConversion = invTupleSpec.Elements.Any(e =>
                closureHandler.NeedsWellKnownProtocolWrapping(e, out _) ||
                closureHandler.NeedsProxyWrapping(e, out _) ||
                closureHandler.IsExistentialParam(e) ||
                closureHandler.IsSimpleEnum(e));
            if (needsConversion)
            {
                var elements = new List<string>();
                for (int i = 0; i < invTupleSpec.Elements.Count; i++)
                {
                    var elem = invTupleSpec.Elements[i];
                    var acc = $"_arg{argIndex}.Item{i + 1}";
                    if (closureHandler.NeedsWellKnownProtocolWrapping(elem, out _))
                        elements.Add($"{acc}.GetExistentialContainer()");
                    else if (closureHandler.NeedsProxyWrapping(elem, out _))
                    {
                        if (closureHandler.ShouldUseGetOrCreate(elem))
                        {
                            var pt = ResolveClosureExistentialOrDegrade(closureHandler, elem);
                            var qp = closureHandler.GetQualifiedProxyClassName(elem);
                            if (qp != null && keepAliveVars != null)
                            {
                                // +0 borrowed existential tuple-element closure ARG — pin the auto-wrapped
                                // proxy across the native call (design change 4 / mechanism 3). The out var
                                // declared in the nested tuple literal is in scope at the hoisted call site.
                                var kaVar = $"_arg{argIndex}_e{i}__ka";
                                keepAliveVars.Add(kaVar);
                                elements.Add($"Swift.Runtime.ExistentialContainerFactory.GetOrCreate<{pt}>({acc}, static __v => new {qp}(__v), out _, out var {kaVar})");
                            }
                            else
                            {
                                elements.Add(qp != null
                                    ? $"Swift.Runtime.ExistentialContainerFactory.GetOrCreate<{pt}>({acc}, static __v => new {qp}(__v))"
                                    : $"Swift.Runtime.ExistentialContainerFactory.GetOrCreate<{pt}>({acc})");
                            }
                        }
                        else
                        {
                            var ct = closureHandler.GetPInvokeExistentialType(elem);
                            // +0 borrowed EC2+ composition tuple-element closure ARG — pin the proxy
                            // ({acc} is the element accessor, which IS the proxy: no auto-wrap for
                            // compositions) across the native call (design change 4 / mechanism 3).
                            if (keepAliveVars != null)
                                keepAliveVars.Add(acc);
                            elements.Add($"((Swift.Runtime.ISwiftExistentialConvertible<{ct}>){acc}).GetExistentialContainer()");
                        }
                    }
                    else if (closureHandler.IsExistentialParam(elem))
                    {
                        var ct = closureHandler.GetPInvokeExistentialType(elem);
                        elements.Add($"({ct}){acc}");
                    }
                    else if (closureHandler.IsSimpleEnum(elem))
                    {
                        var underlyingType = closureHandler.GetSimpleEnumInfo(elem)?.csUnderlying ?? "int";
                        elements.Add(SimpleEnumCaseFloors.ToNative(closureHandler.GetSimpleEnumCaseFloorGuard(elem), underlyingType, acc));
                    }
                    else
                        elements.Add(acc);
                }
                return $"({string.Join(", ", elements)})";
            }
        }

        // Class types: extract handle as void* for function pointer invocation
        if (closureHandler?.IsClassType(typeSpec) == true)
            return $"(void*)_arg{argIndex}.Payload.DangerousGetHandle()";

        // ObjC bridged class types: extract .Handle as void* for function pointer invocation
        if (closureHandler?.IsObjCBridgedClass(typeSpec) == true)
            return $"(void*)_arg{argIndex}.Handle";

        return $"_arg{argIndex}";
    }
}
