// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using static BindingsGeneration.ExtensionMarshallingHelper;

namespace BindingsGeneration;

/// <summary>
/// Class-receiver trampoline path for <see cref="CrossModuleExtensionEmitter"/>.
///
/// The simple direct-CallConvSwift path in <see cref="CrossModuleExtensionEmitter"/>
/// covers methods whose ABI shape lets the .NET runtime dispatch the original
/// swiftcc symbol from a P/Invoke alone (void / primitive / ObjC class / Swift
/// class returns + primitive / ObjC class / Swift class params). Closure
/// parameters fall outside that shape because swiftcc passes a closure as a
/// (function pointer, captured-context pointer) pair through registers in a
/// layout the .NET runtime cannot synthesize from a P/Invoke signature.
///
/// This path emits a per-method <c>@_cdecl</c> Swift trampoline into the current
/// module's wrapper library (same dylib the in-module <see cref="WrapperEmitter"/>
/// writes to). The trampoline:
///
/// - Receives <c>self</c> as <c>UnsafeRawPointer</c> and resurrects the receiver
///   via <c>Unmanaged&lt;T&gt;.fromOpaque(self_).takeUnretainedValue()</c>
///   (Swift class) or via the equivalent ObjC bridge (ObjC-rooted class).
/// - Accepts each closure parameter as a <c>@convention(c)</c> function pointer
///   plus a context <c>UnsafeRawPointer</c>; the body wraps the raw context in
///   a Swift-ARC owned <c>_SBClosureCtx</c> box via <c>_sbWrapClosureContext</c>
///   (idempotently emitted by <see cref="ClosureContextHelperEmitter"/>) and
///   captures the box in the adapter closure with an explicit <c>[_box]</c>
///   capture list plus an observability statement. When Swift releases the
///   captured closure (synchronously or async-deferred), the box deinit fires
///   the runtime-registered destroy callback exactly once and the C# GCHandle
///   is freed — closing the use-after-free window for escaping completions.
/// - Calls the extension method on <c>__self</c>.
///
/// The C# side allocates a <see cref="System.Runtime.InteropServices.GCHandle"/>
/// per closure, passes its raw pointer as the context, and only frees the
/// handle itself in the failure path before Swift takes ownership (the
/// <c>__{name}Transferred</c> flag). On the success path Swift's box deinit
/// becomes the sole owner of the GCHandle lifetime. A per-method
/// <c>UnmanagedCallersOnly</c> static callback is emitted to bridge the cdecl
/// signature back into the user's strongly typed delegate.
///
/// Supported shape:
/// - Instance method on a pure Swift class (<c>self.Payload.DangerousGetHandle()</c>)
///   OR an ObjC-rooted class (<c>self.Handle</c>).
/// - One or more closure parameters, all <c>@escaping (Args...) -&gt; Void</c>
///   where each Args entry is a primitive scalar.
/// - Other params: primitive / ObjC class / Swift class.
/// - Return type: void / primitive / ObjC class / Swift class.
/// - Non-mutating, non-generic, non-async, non-throws.
///
/// Async-throws overloads, static <c>@objc class func</c>, String parameter
/// marshalling, and Optional&lt;class&gt; closure arguments will be layered
/// onto this scaffold in follow-up changes — the trampoline shape is the
/// foundation for all of them.
/// </summary>
public static partial class CrossModuleExtensionEmitter
{
    /// <summary>
    /// Attempts to emit a class-receiver extension method via the trampoline path
    /// when the simple direct-CallConvSwift path rejected it. Returns true when
    /// emitted; false to indicate the method shape is still unsupported.
    /// </summary>
    private static bool TryEmitClosureMethodExtensionTrampoline(
        CSharpWriter csWriter,
        SwiftWriter swiftWriter,
        MethodDecl method,
        ClassDecl classDecl,
        string origCSharpType,
        string origSwiftTypeQualified,
        string wrapperLibPath,
        string currentModule,
        ITypeDatabase typeDatabase,
        ExtensionSignatureClaims emittedSignatures,
        List<ClassTrampolinePInvokeInfo> pinvokeDecls,
        TypeHandlerContext? context,
        ILogger logger)
    {
        // Hard gates — out of scope for this trampoline path.
        if (method.IsGeneric || method.IsAsync || method.Throws || method.IsMutating || method.IsAccessor)
            return false;

        // A member whose entry point the wrapper library already owns (DebugParam, ArraySlice and
        // the other rewriting paths) must keep naming the symbol that path promoted for it. This
        // trampoline mints its own SBW_ entry point, so taking such a member would silently point
        // the P/Invoke at a symbol the promoted one was chosen instead of — a link-time failure at
        // first call, not a compile error. The per-member wrapper emitters refuse the same shape.
        if (method.UsesWrapperLibrary)
            return false;

        // A `_const` parameter must be handed a compile-time constant literal at the call site and
        // an `inout` one must be forwarded through a mutable binding with `&`. This body declares
        // ordinary immutable parameters and forwards them by value, so either modifier produces
        // Swift that does not compile. The parameter classifier cannot see either flag (it is
        // handed only the type), so the refusal belongs here.
        //
        // This is a choice between two routes that both work, not a stand-in for the compiler:
        // the sync non-throwing fallback carries both shapes today, so declining keeps the member
        // rather than trading a late withdrawal for an early one. The throwing and async arms are
        // reached by a different emitter that has no such fallback, so the same refusal there
        // would turn a reported withdrawal into a silent drop; those shapes stay with the
        // verify-recover loop, which reports what it removes.
        for (int i = 1; i < method.CSSignature.Count; i++)
        {
            if (method.CSSignature[i].IsConstLiteral || method.CSSignature[i].IsInOut)
                return false;
        }

        bool isStatic = method.MethodType == MethodType.Static;

        // Return shape. Void / primitive / class returns cross the cdecl boundary as themselves.
        // A resilient struct additionally gets a result-pointer parameter: the trampoline body
        // writes the returned value into memory the caller supplied, so how Swift hands the value
        // back internally never reaches the boundary. A frozen struct has no lane here — its C#
        // projection is not a carrier that can adopt a buffer — and stays with the shapes this
        // path declines.
        var returnTypeSpec = method.CSSignature.Count > 0 ? method.CSSignature[0].SwiftTypeSpec : null;
        var returnCategory = ClassifyReturnType(returnTypeSpec, typeDatabase);
        if (returnCategory == null)
            return false;
        if (returnCategory.Value == ReturnKind.FrozenStruct)
            return false;
        bool returnsThroughResultBuffer = returnCategory.Value == ReturnKind.NonFrozenStruct;
        if (returnsThroughResultBuffer &&
            (!MaterializesFromResultBuffer(returnTypeSpec, typeDatabase) ||
             !IsCopyableIntoResultBuffer(returnTypeSpec, typeDatabase)))
            return false;

        // Classify every parameter. The trampoline path is the fallback for any
        // shape the simple direct-CallConvSwift path rejected — closure params,
        // String params, static methods, etc. An unsupported shape on any
        // parameter (FrozenStruct, SimpleEnum, ...) still disqualifies.
        var parameters = new List<ClassTrampolineParamInfo>();
        for (int i = 1; i < method.CSSignature.Count; i++)
        {
            var arg = method.CSSignature[i];
            var name = NameProvider.GetCSharpParameterName(arg);
            var info = TryClassifyClosureTrampolineParam(name, arg.SwiftTypeSpec, typeDatabase);
            if (info == null)
                return false;
            parameters.Add(info);
        }

        // Claim against the simple path's signature key shape so a trampoline overload never
        // lands on a simple-path emission's C# signature.
        var staticPrefix = isStatic ? "static:" : "instance:";
        var methodName = emittedSignatures.ClaimMethod(method, input =>
        {
            var name = NameProvider.ToPascalCase(input);
            return (name, $"{staticPrefix}{name}({string.Join(",", ClaimedParameterTypes(method, typeDatabase)!)})");
        });
        if (methodName is null)
            return false;

        // Deterministic, overload-safe symbol naming — hash the mangled name when
        // available (preferred — guarantees overload distinction) and fall back
        // to a structural signature hash for synthetic methods.
        var hashSeed = !string.IsNullOrEmpty(method.MangledName)
            ? method.MangledName
            : $"{currentModule}|{origSwiftTypeQualified}|{method.Name}|{string.Join(",", parameters.Select(p => p.SwiftTypeRendering))}";
        var symbolHash = EmitterUtility.DeterministicHash8(hashSeed);
        var symbolName = $"SBW_{currentModule}_ClsExt_{SafeTypeName(classDecl.Name)}_{method.Name}_{symbolHash}";
        var pinvokeName = $"PInvoke_{methodName}_{symbolHash}";

        var csharpReturnType = returnCategory.Value == ReturnKind.Void || returnTypeSpec == null
            ? "void"
            : ResolveCSharpTypeName(returnTypeSpec, typeDatabase);
        var publicReturnType = MapBoolType(csharpReturnType);

        // Per-closure UnmanagedCallersOnly callback method names. These are
        // emitted as static members of the enclosing extension class and
        // referenced by `&MethodName` at the call site.
        var closureParams = parameters.Where(p => p.Kind == ClassTrampolineParamKind.Closure).ToList();
        var closureCallbackNames = new Dictionary<string, string>(); // paramName -> C# callback name
        foreach (var cp in closureParams)
        {
            closureCallbackNames[cp.Name] = $"__{methodName}_{cp.BareName}_Callback_{symbolHash}";
        }

        // ====== Emit public C# extension method ======
        // The receiver is minted against the projected parameter names first, so a member that
        // spells `self` as an argument label keeps its own parameter and the receiver moves aside
        // instead of duplicating it.
        var receiverScope = BuildReceiverScope(parameters.Select(p => p.Name));
        csWriter.WriteLine();
        var publicParams = new List<string>();
        if (!isStatic)
            publicParams.Add($"this {origCSharpType} {receiverScope.ReceiverName}");
        foreach (var p in parameters)
        {
            publicParams.Add($"{p.PublicCSharpType} {p.Name}");
        }
        csWriter.WriteLine($"public static unsafe {publicReturnType} {methodName}({string.Join(", ", publicParams)})");
        RecordExtensionMember(context?.GetEmissionContext(), classDecl, currentModule, methodName, publicParams, method, symbolName, typeDatabase);
        csWriter.WriteLine("{");
        csWriter.Indent++;

        // Pin each closure with a GCHandle and pass its raw pointer as the cdecl
        // context. The Swift trampoline wraps the raw pointer in a Swift-ARC
        // owned _SBClosureCtx box whose deinit fires the runtime-registered
        // destroy callback (Swift.Runtime SwiftClosureContext.DestroyClosureContext),
        // which frees the GCHandle exactly once when Swift drops its last reference.
        //
        // Lifetime contract:
        //  - Transferred=false until the P/Invoke returns successfully; if anything
        //    throws before that point, the alloc-but-no-call leak window is closed
        //    by freeing the GCHandle in the C# `finally`.
        //  - Transferred=true after the P/Invoke returns; from that moment Swift
        //    owns the GCHandle via the box and C# MUST NOT free it (the box deinit
        //    is the sole authoritative release).
        foreach (var cp in closureParams)
        {
            csWriter.WriteLine($"var __{cp.BareName}Handle = global::System.Runtime.InteropServices.GCHandle.Alloc({cp.Name});");
            csWriter.WriteLine($"bool __{cp.BareName}Transferred = false;");
        }

        csWriter.WriteLine("try");
        csWriter.WriteLine("{");
        csWriter.Indent++;

        // String params marshal across the cdecl boundary as (UTF-8 byte pointer,
        // length). Encode each Swift.String param up front (outside the `fixed`
        // block so the byte[] is rooted) and stage the pointer var names that
        // GetClosureTrampolineNativeArgExpr will reference.
        var stringParams = parameters.Where(p => p.Kind == ClassTrampolineParamKind.String).ToList();
        foreach (var sp in stringParams)
        {
            csWriter.WriteLine($"var __{sp.BareName}Bytes = global::System.Text.Encoding.UTF8.GetBytes({sp.Name} ?? string.Empty);");
        }

        // Open one combined `fixed` over every String byte[] so all pointers are
        // pinned for the duration of the native call. Empty byte arrays pin to
        // a non-null address with length 0 (CLR contract), so the Swift side can
        // unconditionally treat the pointer as non-nil when length > 0.
        if (stringParams.Count > 0)
        {
            var fixedDecls = string.Join(", ",
                stringParams.Select(sp => $"__{sp.BareName}Ptr = __{sp.BareName}Bytes"));
            csWriter.WriteLine($"fixed (byte* {fixedDecls})");
            csWriter.WriteLine("{");
            csWriter.Indent++;
        }

        // Build native call argument list in the order the Swift trampoline expects.
        var nativeArgs = new List<string>();
        foreach (var p in parameters)
        {
            if (p.Kind == ClassTrampolineParamKind.Closure)
            {
                nativeArgs.Add($"&{closureCallbackNames[p.Name]}");
                nativeArgs.Add($"global::System.Runtime.InteropServices.GCHandle.ToIntPtr(__{p.BareName}Handle)");
            }
            else
            {
                nativeArgs.Add(GetClosureTrampolineNativeArgExpr(p));
            }
        }
        if (!isStatic)
        {
            var selfExpr = classDecl.IsObjCRooted
                ? $"{receiverScope.ReceiverName}.Handle"
                : $"{receiverScope.ReceiverName}.Payload.DangerousGetHandle()";
            nativeArgs.Add(selfExpr);
        }

        // A resilient struct return prepends the caller-supplied result pointer; every other shape
        // calls with the arguments alone. The buffer's local name is only known inside the buffered
        // return, so the call is composed there rather than up front.
        string BuildNativeCall(string? resultBufferArg) =>
            $"NativeMethods.{pinvokeName}({string.Join(", ", resultBufferArg is null ? nativeArgs : nativeArgs.Prepend(resultBufferArg))})";

        // Receiver-pin guard: pure Swift class receivers go through DangerousAddRef
        // so a concurrent dispose can't hand Swift a freed pointer mid-call. Static methods have
        // no instance receiver to pin. An Objective-C-rooted receiver and every object argument
        // pass a bare pointer that only their wrappers own, so each is held until the call
        // returns: under a precise collector a wrapper is collectable after its pointer is read,
        // and its finalizer would release the object mid-call.
        var pinsPayload = !isStatic && !classDecl.IsObjCRooted;
        var held = (!isStatic && classDecl.IsObjCRooted ? new[] { receiverScope.ReceiverName } : Array.Empty<string>())
            .Concat(parameters.Where(p => p.Kind is ClassTrampolineParamKind.ObjCClass or ClassTrampolineParamKind.SwiftClass).Select(p => p.Name))
            .ToList();
        if (!pinsPayload && held.Count == 0)
        {
            EmitClosureCallSiteReturnWithTransfer(csWriter, returnCategory.Value, BuildNativeCall, publicReturnType, closureParams, receiverScope.BodyScope);
        }
        else
        {
            if (pinsPayload)
            {
                csWriter.WriteLine("bool __payloadPinned = false;");
                csWriter.WriteLine($"{receiverScope.ReceiverName}.Payload.DangerousAddRef(ref __payloadPinned);");
            }
            csWriter.WriteLine("try");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            EmitClosureCallSiteReturnWithTransfer(csWriter, returnCategory.Value, BuildNativeCall, publicReturnType, closureParams, receiverScope.BodyScope);
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine("finally");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            if (pinsPayload)
                csWriter.WriteLine($"if (__payloadPinned) {receiverScope.ReceiverName}.Payload.DangerousRelease();");
            LiveHandleExpressions.WriteArgumentKeepAlives(csWriter, held);
            csWriter.Indent--;
            csWriter.WriteLine("}");
        }

        if (stringParams.Count > 0)
        {
            csWriter.Indent--;
            csWriter.WriteLine("}");
        }

        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.WriteLine("finally");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        foreach (var cp in closureParams)
        {
            csWriter.WriteLine($"if (!__{cp.BareName}Transferred && __{cp.BareName}Handle.IsAllocated) __{cp.BareName}Handle.Free();");
        }
        csWriter.Indent--;
        csWriter.WriteLine("}");

        csWriter.Indent--;
        csWriter.WriteLine("}");

        // ====== Emit per-closure UnmanagedCallersOnly callbacks ======
        foreach (var cp in closureParams)
        {
            EmitClosureCallback(csWriter, cp, closureCallbackNames[cp.Name]);
        }

        // ====== Task overload for a completion handler ======
        TryEmitCompletionTaskExtension(
            csWriter, method, classDecl, origCSharpType, parameters, methodName, publicReturnType,
            isStatic, currentModule, symbolName, typeDatabase, emittedSignatures, context?.GetEmissionContext());

        // ====== Collect P/Invoke declaration for emission in NativeMethods block ======
        var pinvokeParams = new List<string>();
        if (returnsThroughResultBuffer)
        {
            // Minted against the member's own identifiers: a Swift signature is free to spell a
            // parameter `resultPtr`, and two parameters of that name make the declaration illegal.
            pinvokeParams.Add($"IntPtr {receiverScope.BodyScope.Mint(SwiftResultPointerBinding)}");
        }
        foreach (var p in parameters)
        {
            if (p.Kind == ClassTrampolineParamKind.Closure)
            {
                pinvokeParams.Add($"delegate* unmanaged[Cdecl]<{p.ClosureCSharpCdeclSig}> {p.Name}Fn");
                pinvokeParams.Add($"IntPtr {p.Name}Ctx");
            }
            else
            {
                pinvokeParams.Add(BuildClosureTrampolinePInvokeParam(p, typeDatabase));
            }
        }
        if (!isStatic)
            pinvokeParams.Add("IntPtr __self");

        pinvokeDecls.Add(new ClassTrampolinePInvokeInfo(
            EntryPoint: symbolName,
            MethodName: pinvokeName,
            ReturnType: GetClosureTrampolinePInvokeReturnType(returnTypeSpec, returnCategory.Value, typeDatabase),
            Parameters: pinvokeParams));

        // ====== Emit the Swift @_cdecl trampoline ======
        // Ensure the per-module _sbWrapClosureContext helper is present (idempotent).
        ClosureContextHelperEmitter.EmitIfNeeded(swiftWriter, context?.GetEmissionContext());

        EmitSwiftClosureTrampoline(
            swiftWriter, method, classDecl, origSwiftTypeQualified,
            symbolName, parameters, returnTypeSpec, returnCategory.Value, typeDatabase, isStatic);

        logger.LogDebug(
            "Emitted closure-bearing cross-module class extension trampoline {Symbol} for {Type}.{Method}",
            symbolName, classDecl.Name, method.Name);
        return true;
    }

    /// <summary>
    /// Emits the Task overload a completion-handler member gets in the class's own body
    /// (<see cref="MethodHandler.TryEmitCompletionHandlerOverload"/>) for a member this path binds as
    /// an extension: <c>{Name}Async(this Receiver, …, CancellationToken)</c>, forwarding to the
    /// primary just emitted with the same callback lambda, so a value completes the Task and an
    /// error faults it with the exception a throwing member of the module raises for it.
    /// </summary>
    /// <remarks>
    /// Every value this path's callback hands over outlives the call: a class value arrives with
    /// its own retain and an error as an owned <c>NSError</c> (<see cref="BuildCSharpCallbackInvokeArg"/>),
    /// so no shape it binds has to be withheld for a borrowed value. The overload yields its name to
    /// any declared member (<see cref="ExtensionSignatureClaims.TryClaimSynthesized"/>), as the
    /// in-body one yields to a native <c>async</c> twin.
    /// </remarks>
    private static void TryEmitCompletionTaskExtension(
        CSharpWriter csWriter,
        MethodDecl method,
        ClassDecl classDecl,
        string origCSharpType,
        List<ClassTrampolineParamInfo> parameters,
        string methodName,
        string publicReturnType,
        bool isStatic,
        string currentModule,
        string entrySymbol,
        ITypeDatabase typeDatabase,
        ExtensionSignatureClaims emittedSignatures,
        ModuleEmissionContext? emissionContext)
    {
        if (publicReturnType != "void" || parameters.Count == 0)
            return;
        var completion = parameters[^1];
        if (completion.Kind != ClassTrampolineParamKind.Closure
            || completion.TypeSpec is not ClosureTypeSpec closureSpec
            || parameters.Take(parameters.Count - 1).Any(p => p.Kind == ClassTrampolineParamKind.Closure)
            || !CompletionHandlerDetector.IsCompletionHandlerClosure(closureSpec))
            return;

        var shape = CompletionHandlerDetector.GetCallbackShape(closureSpec);
        string? resultType = shape switch
        {
            CompletionHandlerDetector.CallbackShape.SingleResult
                or CompletionHandlerDetector.CallbackShape.ResultWithError => completion.ClosureArgInfos[0].CSharpType,
            CompletionHandlerDetector.CallbackShape.VoidResult
                or CompletionHandlerDetector.CallbackShape.ErrorOnly => null,
            _ => "",
        };
        if (resultType == "")
            return; // a Result has no arm in this path's callback classifier

        var forwarded = parameters.Take(parameters.Count - 1).ToList();
        var asyncName = methodName + "Async";
        // The overload claims its signature in the shape a declared member of the same kind claims
        // it (an instance member's key omits the receiver, an async one's ends in the token), so a
        // declared `…Async` renamed onto this name is seen. Every member of the extension class is a
        // C# static method and `this` does not tell two apart, so an instance overload also claims
        // its full C# parameter list, receiver first, the key a static overload over the same
        // parameters claims.
        var forwardedTypes = forwarded.Select(p => p.PublicCSharpType).ToList();
        string SignatureKey(string prefix, IEnumerable<string> types)
            => $"{prefix}{asyncName}({string.Join(",", types.Append("global::System.Threading.CancellationToken"))})";
        var keys = isStatic
            ? new[] { SignatureKey("static:", forwardedTypes) }
            : new[] { SignatureKey("instance:", forwardedTypes), SignatureKey("static:", forwardedTypes.Prepend(origCSharpType)) };
        if (!emittedSignatures.TryClaimSynthesized(asyncName, keys, method))
            return;

        var receiverScope = BuildReceiverScope(forwarded.Select(p => p.Name));
        var scope = new SyntheticNameScope(forwarded.Select(p => p.Name).Append(receiverScope.ReceiverName));
        var ctName = scope.Reserve("cancellationToken");
        var names = new MethodHandler.CompletionLambdaNames(
            scope.Reserve("tcs"), scope.Reserve("result"), scope.Reserve("error"), scope.Reserve("err"),
            scope.Reserve("success"), scope.Reserve("value"));
        var lambda = MethodHandler.BuildCompletionLambdaBody(
            shape, names,
            CompletionHandlerDetector.ReportsError(shape)
                ? CompletionErrorExceptionEmitter.UseHelper(
                    currentModule, emissionContext, CompletionErrorExceptionEmitter.ErrorCarrier.NSError)
                : null);
        if (lambda == null)
            return;

        var publicParams = new List<string>();
        if (!isStatic)
            publicParams.Add($"this {origCSharpType} {receiverScope.ReceiverName}");
        publicParams.AddRange(forwarded.Select(p => $"{p.PublicCSharpType} {p.Name}"));
        publicParams.Add($"global::System.Threading.CancellationToken {ctName} = default");

        var taskType = resultType != null
            ? $"global::System.Threading.Tasks.Task<{resultType}>"
            : "global::System.Threading.Tasks.Task";
        var tcsType = $"global::System.Threading.Tasks.TaskCompletionSource<{resultType ?? "bool"}>";
        // The primary is called as this class's own static method, through the class's name, with
        // the lambda typed as its delegate, so neither a member of the receiver's class with the
        // same name (which an extension call would lose to), nor a parameter spelled like the
        // method, nor a sibling primary taking another delegate can bind it.
        var callee = $"{classDecl.Name}{currentModule}Extensions.{methodName}";
        var callArgs = string.Join(", ",
            (isStatic ? forwarded.Select(p => p.Name) : forwarded.Select(p => p.Name).Prepend(receiverScope.ReceiverName))
                .Append($"({completion.PublicCSharpType})({lambda})"));

        csWriter.WriteLine();
        csWriter.WriteLine("/// <summary>");
        csWriter.WriteLine($"/// Task-returning overload for <c>{methodName}</c>.");
        csWriter.WriteLine("/// </summary>");
        if (!isStatic)
            csWriter.WriteLine(XmlDocCommentEmitter.ParamTag(receiverScope.ReceiverName, $"The receiver of <c>{methodName}</c>."));
        foreach (var p in forwarded)
            csWriter.WriteLine(XmlDocCommentEmitter.ParamTag(p.Name, $"Passed to <c>{methodName}</c>."));
        csWriter.WriteLine(XmlDocCommentEmitter.ParamTag(ctName, XmlDocCommentEmitter.CompletionHandlerTokenParamText));
        XmlDocCommentEmitter.EmitCompletionHandlerTokenRemarks(csWriter);
        RecordExtensionMember(emissionContext, classDecl, currentModule, asyncName, publicParams, method, entrySymbol, typeDatabase);
        // The token can only stop the call before it starts; after that the completion handler is
        // the Task's only writer (see MethodHandler.TryEmitCompletionHandlerOverload).
        csWriter.WriteLines($$"""
            public static async {{taskType}} {{asyncName}}({{string.Join(", ", publicParams)}})
            {
                {{ctName}}.ThrowIfCancellationRequested();
                var {{names.Tcs}} = new {{tcsType}}(global::System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                {{callee}}({{callArgs}});
                {{(resultType != null ? "return " : "")}}await {{names.Tcs}}.Task;
            }
            """);
    }

    private static void EmitClosureCallSiteReturnWithTransfer(
        CSharpWriter csWriter,
        ReturnKind category,
        Func<string?, string> buildNativeCall,
        string csharpReturnType,
        List<ClassTrampolineParamInfo> closureParams,
        SyntheticNameScope bodyScope)
    {
        var nativeCall = buildNativeCall(null);

        // The Transferred flag must be set immediately after a successful
        // P/Invoke return so the outer `finally` knows Swift has accepted
        // ownership of the GCHandle via the _SBClosureCtx box and must
        // not double-free it. For non-void returns we materialize the
        // result first, mark Transferred, then return the materialized
        // value — keeping the transfer-on-success guarantee even when
        // marshalling the return throws.
        void EmitMarkTransferred()
        {
            foreach (var cp in closureParams)
            {
                csWriter.WriteLine($"__{cp.BareName}Transferred = true;");
            }
        }

        switch (category)
        {
            case ReturnKind.Void:
                csWriter.WriteLine($"{nativeCall};");
                EmitMarkTransferred();
                break;
            case ReturnKind.Primitive:
                csWriter.WriteLine($"var __r = {nativeCall};");
                EmitMarkTransferred();
                csWriter.WriteLine($"return __r;");
                break;
            case ReturnKind.ObjCClass:
                csWriter.WriteLine($"var __r = {nativeCall};");
                EmitMarkTransferred();
                // Swift trampoline returns the result via Unmanaged.passRetained(...).toOpaque(),
                // so the C# side owns the +1 retain and must release it through the ObjC bridge.
                csWriter.WriteLine($"return {MarshallingHelpers.FormatObjCBridgeCall(csharpReturnType, "__r", nonNull: true, ownsReference: true)};");
                break;
            case ReturnKind.SwiftClass:
                csWriter.WriteLine($"var __r = {nativeCall};");
                EmitMarkTransferred();
                csWriter.WriteLine($"return ({csharpReturnType})SwiftMarshal.MarshalFromSwift<{csharpReturnType}>(__r);");
                break;
            case ReturnKind.NonFrozenStruct:
                // The trampoline writes the value into this buffer and returns void, so the
                // transfer flag flips on the call statement itself — the same point the other
                // arms flip it, before anything that can throw while marshalling the result.
                EmitResultBufferedReturn(csWriter, csharpReturnType, bodyScope, bufferLocal =>
                {
                    csWriter.WriteLine($"{buildNativeCall(bufferLocal)};");
                    EmitMarkTransferred();
                });
                break;
        }
    }

    private static void EmitClosureCallback(
        CSharpWriter csWriter,
        ClassTrampolineParamInfo closure,
        string callbackName)
    {
        // C# callback signature uses cdecl-level types (IntPtr for class refs).
        // The body bridges each arg back to the public delegate's signature
        // (e.g. IntPtr -> PaymentToken? for Optional<ObjCClass>) and invokes the
        // user-supplied Action<...>.
        var sigParts = new List<string>();
        for (int i = 0; i < closure.ClosureArgInfos.Count; i++)
        {
            sigParts.Add($"{closure.ClosureArgInfos[i].CSharpCdeclType} arg{i}");
        }
        sigParts.Add("IntPtr ctx");

        csWriter.WriteLine();
        csWriter.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
        csWriter.WriteLine($"private static void {callbackName}({string.Join(", ", sigParts)})");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        // A managed exception unwinding across this [UnmanagedCallersOnly] boundary into
        // native Swift is undefined behaviour — the process aborts with a corrupted stack.
        // This non-throwing closure callback has no error channel back to Swift, so convert
        // any escape into a controlled FailFast carrying the original exception. Mirrors the
        // protocol-proxy receiver guard.
        csWriter.WriteLine("try");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine("var __handle = global::System.Runtime.InteropServices.GCHandle.FromIntPtr(ctx);");
        csWriter.WriteLine($"var __del = ({closure.ClosureCSharpDelegateType})__handle.Target!;");
        var invokeArgs = string.Join(", ",
            closure.ClosureArgInfos.Select((info, i) => BuildCSharpCallbackInvokeArg(info, $"arg{i}")));
        csWriter.WriteLine($"__del({invokeArgs});");
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.WriteLine("catch (global::System.Exception __uco_ex)");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine("global::Swift.Runtime.SwiftClosureMarshaller.FailFastUnhandledClosureException(__uco_ex);");
        csWriter.WriteLine("throw;");
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.Indent--;
        csWriter.WriteLine("}");
    }

    private static void EmitSwiftClosureTrampoline(
        SwiftWriter swiftWriter,
        MethodDecl method,
        ClassDecl classDecl,
        string origSwiftTypeQualified,
        string symbolName,
        List<ClassTrampolineParamInfo> parameters,
        TypeSpec? returnTypeSpec,
        ReturnKind returnCategory,
        ITypeDatabase typeDatabase,
        bool isStatic)
    {
        // Seed each param's sibling-aware Swift binding before any SwiftBindingName read, so a
        // reserved-name escape (self_/…) also dodges a sibling user binding.
        var siblingBindings = CollectTrampolineSiblingBindings(parameters.Select(p => p.Name));
        foreach (var p in parameters)
            p.ResolveSwiftBinding(siblingBindings);

        var swiftParams = new List<string>();
        if (returnCategory == ReturnKind.NonFrozenStruct)
        {
            // The result pointer leads the signature so the C# side can prepend one argument
            // without reordering the rest. A user parameter spelling it is escaped aside by
            // ResolveSwiftBinding — the name is one of the reserved wrapper bindings.
            swiftParams.Add($"_ {SwiftResultPointerBinding}: Swift.UnsafeMutableRawPointer");
        }
        foreach (var p in parameters)
        {
            if (p.Kind == ClassTrampolineParamKind.Closure)
            {
                swiftParams.Add($"_ {p.SwiftBindingName}Fn: {p.ClosureSwiftCdeclSig}");
                swiftParams.Add($"_ {p.SwiftBindingName}Ctx: Swift.UnsafeRawPointer");
            }
            else if (p.Kind == ClassTrampolineParamKind.String)
            {
                // Swift.String marshals as a (UTF-8 byte pointer, length) pair.
                // The C# side pins a byte[] via `fixed` for the duration of the
                // native call; the Swift body re-materializes a Swift.String
                // from the buffer before calling the user method.
                swiftParams.Add($"_ {p.SwiftBindingName}Ptr: Swift.UnsafePointer<Swift.UInt8>?");
                swiftParams.Add($"_ {p.SwiftBindingName}Len: Swift.Int");
            }
            else
            {
                swiftParams.Add($"_ {p.SwiftBindingName}: {RenderClosureTrampolineSwiftParamType(p)}");
            }
        }
        if (!isStatic)
            swiftParams.Add("_ self_: Swift.UnsafeRawPointer");

        string swiftReturn = returnCategory switch
        {
            ReturnKind.Void => "",
            ReturnKind.Primitive => " -> " + ExistentialBypassEmitter.RenderSwiftTypeSpec(returnTypeSpec!),
            ReturnKind.ObjCClass or ReturnKind.SwiftClass => " -> Swift.UnsafeMutableRawPointer",
            _ => "",
        };

        swiftWriter.WriteLine();
        swiftWriter.WriteLine($"// Cross-module class-extension @_cdecl trampoline for {origSwiftTypeQualified}.{method.Name}");
        // Carry the member's availability floors and main-actor isolation onto the trampoline.
        // The wrapper is a separate module compiled against its own deployment target, so a
        // member introduced above that floor stops compiling here and is withdrawn with the
        // accessor group; a main-actor member called from a nonisolated entry point is rejected
        // outright. Both were invisible while this path only took closure-bearing members.
        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, symbolName,
            WrapperValidation.NeedsMainActorAnnotation(classDecl, method.IsMainActorIsolated, method.IsNonisolated),
            WrapperEmitterHelpers.MergeAvailability(method.AvailabilityAnnotations, classDecl));
        swiftWriter.WriteLine($"public func _sbw_clsext_{symbolName}({string.Join(", ", swiftParams)}){swiftReturn} {{");
        swiftWriter.Indent++;

        // Reconstruct receiver. ObjC-rooted classes arrive as an Objective-C
        // pointer registered in the ObjC runtime; bridging back goes through
        // the AnyObject Unmanaged path with a downcast to the Swift class.
        // Pure Swift classes round-trip through Unmanaged<T>. Static methods
        // have no receiver — the call dispatches against the type metatype
        // directly.
        if (!isStatic)
        {
            if (classDecl.IsObjCRooted)
            {
                swiftWriter.WriteLine($"let __self = (Swift.Unmanaged<Swift.AnyObject>.fromOpaque(self_).takeUnretainedValue() as! {origSwiftTypeQualified})");
            }
            else
            {
                swiftWriter.WriteLine($"let __self = Swift.Unmanaged<{origSwiftTypeQualified}>.fromOpaque(self_).takeUnretainedValue()");
            }
        }

        // Build local Swift closures that forward into the cdecl function-pointer
        // pair. The raw context pointer is wrapped in a Swift-ARC owned box
        // (_SBClosureCtx) so its lifetime tracks the closure: when Swift drops
        // the last reference (synchronously OR after an async @escaping
        // capture), the box deinit fires the runtime-registered destroy
        // callback exactly once and the C# GCHandle is freed. The closure
        // captures the box explicitly with [_box_{name}] and pins it inside
        // the body via `_ = _box_{name}` so Swift's optimizer cannot elide
        // the capture and shorten the lifetime.
        //
        // Per-arg conversion (Swift Optional<class> → optional pointer, etc.)
        // is delegated to BuildSwiftClosureCdeclArg so the rules stay in sync
        // with the C# callback side's bridging logic.
        foreach (var cp in parameters.Where(p => p.Kind == ClassTrampolineParamKind.Closure))
        {
            var sigArgs = string.Join(", ",
                cp.ClosureArgInfos.Select((info, i) => $"arg{i}: {info.SwiftType}"));
            var boxName = $"_box_{cp.SwiftBindingName}";
            swiftWriter.WriteLine($"let {boxName}: Swift.AnyObject = {ClosureContextHelperEmitter.WrapFunctionName}(Swift.UnsafeMutableRawPointer(mutating: {cp.SwiftBindingName}Ctx))");
            swiftWriter.WriteLine($"let {cp.SwiftBindingName}: {cp.ClosureSwiftSig} = {{ [{boxName}] ({sigArgs}) in");
            swiftWriter.Indent++;
            swiftWriter.WriteLine($"_ = {boxName}");
            var convertedArgs = cp.ClosureArgInfos
                .Select((info, i) => BuildSwiftClosureCdeclArg(info, $"arg{i}"))
                .Concat(new[] { $"{cp.SwiftBindingName}Ctx" });
            swiftWriter.WriteLine($"{cp.SwiftBindingName}Fn({string.Join(", ", convertedArgs)})");
            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
        }

        // Call args with external labels matching the original method signature, via the
        // canonical builder (CdeclParamMapper.BuildSwiftCallArgLabel) rather than a local
        // auto-generated-name check — it also backtick-escapes a keyword-spelled label,
        // which the raw ArgumentDecl.Name here does not.
        var callArgsForMethod = new List<string>();
        for (int i = 1; i < method.CSSignature.Count; i++)
        {
            var argDecl = method.CSSignature[i];
            var p = parameters[i - 1];
            var valueExpr = p.Kind == ClassTrampolineParamKind.Closure
                ? SwiftClosureArgument.Render(p.SwiftBindingName, p.TypeSpec)
                : ConvertClosureTrampolineCdeclArg(p);
            callArgsForMethod.Add($"{CdeclParamMapper.BuildSwiftCallArgLabel(argDecl)}{valueExpr}");
        }

        // Static class func dispatches on the type metatype; instance methods
        // dispatch on the resurrected __self receiver.
        var dispatchTarget = isStatic ? origSwiftTypeQualified : "__self";
        // A read-only extension-default property surfaced as a synthetic getter method
        // (IsExtensionPropertyGetter, set by ProtocolExtensionEmitter's swiftinterface-derived
        // synthesis) is READ, not called: `target.name`, no parens — mirrors the identical
        // struct-receiver fix in CrossModuleExtensionEmitter.Struct.cs.
        var methodSwiftName = NameProvider.EscapeSwiftKeyword(method.GetSwiftName());
        var callExpr = method.IsExtensionPropertyGetter
            ? $"{dispatchTarget}.{methodSwiftName}"
            : $"{dispatchTarget}.{methodSwiftName}({string.Join(", ", callArgsForMethod)})";

        switch (returnCategory)
        {
            case ReturnKind.Void:
                swiftWriter.WriteLine(callExpr);
                break;
            case ReturnKind.Primitive:
                swiftWriter.WriteLine($"return {callExpr}");
                break;
            case ReturnKind.ObjCClass:
            case ReturnKind.SwiftClass:
                swiftWriter.WriteLine($"let __r = {callExpr}");
                swiftWriter.WriteLine("return Swift.Unmanaged.passRetained(__r).toOpaque()");
                break;
            case ReturnKind.NonFrozenStruct:
                // initializeMemory VWT-copies the value into the caller's buffer, retaining any
                // reference fields it carries — a bitwise store would hand back fields the callee
                // releases on the way out. The buffer is sized from the same type's metadata on the
                // C# side, and the carrier there adopts it.
                swiftWriter.WriteLine($"let __r = {callExpr}");
                swiftWriter.WriteLine(
                    $"{SwiftResultPointerBinding}.initializeMemory(as: {ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(returnTypeSpec!)}.self, repeating: __r, count: 1)");
                break;
        }

        swiftWriter.Indent--;
        swiftWriter.WriteLine("}");
    }

    // ===== Param classification + helpers =====

    private static ClassTrampolineParamInfo? TryClassifyClosureTrampolineParam(
        string paramName,
        TypeSpec typeSpec,
        ITypeDatabase typeDatabase)
    {
        if (typeSpec is ClosureTypeSpec closure)
        {
            return TryClassifyClosureSpec(paramName, closure, typeDatabase);
        }

        // Swift.String marshals across the cdecl boundary as a (UTF-8 byte
        // pointer, length) pair. ClassifyParameterType returns null for String
        // because the simple direct-CallConvSwift path can't synthesize the
        // two-word _StringObject value layout — that's exactly why this
        // trampoline path picks it up.
        if (typeSpec is NamedTypeSpec named && named.Name == "Swift.String")
        {
            return new ClassTrampolineParamInfo
            {
                Name = paramName,
                Kind = ClassTrampolineParamKind.String,
                CSharpType = "string",
                SwiftTypeRendering = "Swift.String",
                TypeSpec = typeSpec,
            };
        }

        var paramCategory = ClassifyParameterType(typeSpec, typeDatabase);
        if (paramCategory == null || paramCategory == ParamKind.FrozenStruct || paramCategory == ParamKind.SimpleEnum)
            return null;

        var csharpType = ResolveCSharpTypeName(typeSpec, typeDatabase);
        var swiftType = ExistentialBypassEmitter.RenderSwiftTypeSpec(typeSpec);

        return new ClassTrampolineParamInfo
        {
            Name = paramName,
            Kind = paramCategory.Value switch
            {
                ParamKind.Primitive => ClassTrampolineParamKind.Primitive,
                ParamKind.ObjCClass => ClassTrampolineParamKind.ObjCClass,
                ParamKind.SwiftClass => ClassTrampolineParamKind.SwiftClass,
                _ => ClassTrampolineParamKind.Primitive,
            },
            CSharpType = csharpType,
            SwiftTypeRendering = swiftType,
            TypeSpec = typeSpec,
        };
    }

    private static ClassTrampolineParamInfo? TryClassifyClosureSpec(
        string paramName,
        ClosureTypeSpec closure,
        ITypeDatabase typeDatabase)
    {
        // Restrict to void-return closures for this drop.
        if (!closure.ReturnType.IsEmptyTuple)
        {
            if (!(closure.ReturnType is NamedTypeSpec ret && (ret.Name == "()" || ret.Name == "Swift.Void")))
                return null;
        }

        // Walk closure arguments. Each is classified individually; the supported
        // shapes are: primitive scalars, non-optional class references (ObjC or
        // pure Swift), Optional<class>, and Optional<any Error> (the standard
        // async completion-block shape). Anything else (frozen struct,
        // existential container, generic, etc.) disqualifies the closure.
        var argSpecs = ExtractClosureArgSpecs(closure);
        var argInfos = new List<ClosureArgInfo>();

        foreach (var argSpec in argSpecs)
        {
            var info = TryClassifyClosureArg(argSpec, typeDatabase);
            if (info == null)
                return null;
            argInfos.Add(info);
        }

        var swiftArgTypes = argInfos.Select(a => a.SwiftType).ToList();
        var csharpArgTypes = argInfos.Select(a => a.CSharpType).ToList();
        var cdeclSwiftArgTypes = argInfos.Select(a => a.SwiftCdeclType).ToList();
        var cdeclCSharpArgTypes = argInfos.Select(a => a.CSharpCdeclType).ToList();

        var swiftClosureSig = swiftArgTypes.Count == 0
            ? "() -> Swift.Void"
            : $"({string.Join(", ", swiftArgTypes)}) -> Swift.Void";
        // Per-call ctx is appended as the last cdecl arg of the function pointer.
        var swiftCdeclSig = $"@convention(c) ({string.Join(", ", cdeclSwiftArgTypes.Concat(new[] { "Swift.UnsafeRawPointer" }))}) -> Swift.Void";

        var csharpDelegateType = csharpArgTypes.Count == 0
            ? "global::System.Action"
            : $"global::System.Action<{string.Join(", ", csharpArgTypes)}>";
        var csharpCdeclSig = string.Join(", ", cdeclCSharpArgTypes.Concat(new[] { "IntPtr", "void" }));

        return new ClassTrampolineParamInfo
        {
            Name = paramName,
            Kind = ClassTrampolineParamKind.Closure,
            CSharpType = csharpDelegateType,
            SwiftTypeRendering = swiftClosureSig,
            TypeSpec = closure,
            ClosureCSharpDelegateType = csharpDelegateType,
            ClosureCSharpCdeclSig = csharpCdeclSig,
            ClosureSwiftCdeclSig = swiftCdeclSig,
            ClosureSwiftSig = swiftClosureSig,
            ClosureArgSwiftTypes = swiftArgTypes,
            ClosureArgCSharpTypes = csharpArgTypes,
            ClosureArgInfos = argInfos,
        };
    }

    /// <summary>
    /// Classifies a single closure argument TypeSpec into a model that captures
    /// every type rendering needed downstream (public Swift / C# / cdecl). The
    /// supported argument shapes are kept in sync with the cross-module class
    /// trampoline's adapter code below — any new kind added here MUST add the
    /// matching forward/back conversion to <see cref="BuildSwiftClosureCdeclArg"/>
    /// and <see cref="BuildCSharpCallbackInvokeArg"/>.
    /// </summary>
    private static ClosureArgInfo? TryClassifyClosureArg(TypeSpec argSpec, ITypeDatabase typeDatabase)
    {
        // Optional<inner>. The Swift parser models this as
        // NamedTypeSpec "Swift.Optional" with a single generic param.
        if (argSpec is NamedTypeSpec opt && opt.Name == "Swift.Optional" &&
            opt.ContainsGenericParameters && opt.GenericParameters.Count == 1 &&
            opt.GenericParameters[0] is TypeSpec inner)
        {
            // Optional<any Error> — bridged to Foundation.NSError on the C# side
            // via the AnyObject existential coercion (`error as AnyObject?`).
            if (inner is NamedTypeSpec namedInner && namedInner.IsAny && namedInner.Name == "Swift.Error")
            {
                return new ClosureArgInfo
                {
                    Kind = ClosureArgKind.OptionalError,
                    SwiftType = "(any Swift.Error)?",
                    CSharpType = "global::Foundation.NSError?",
                    SwiftCdeclType = "Swift.UnsafeMutableRawPointer?",
                    CSharpCdeclType = "IntPtr",
                    InnerSwiftType = "any Swift.Error",
                    InnerCSharpType = "global::Foundation.NSError",
                };
            }

            var innerCat = ClassifyParameterType(inner, typeDatabase);
            if (innerCat == ParamKind.ObjCClass || innerCat == ParamKind.SwiftClass)
            {
                var innerCs = ResolveCSharpTypeName(inner, typeDatabase);
                var innerSw = ExistentialBypassEmitter.RenderSwiftTypeSpec(inner);
                return new ClosureArgInfo
                {
                    Kind = innerCat == ParamKind.ObjCClass
                        ? ClosureArgKind.OptionalObjCClass
                        : ClosureArgKind.OptionalSwiftClass,
                    SwiftType = $"{innerSw}?",
                    CSharpType = $"{innerCs}?",
                    SwiftCdeclType = "Swift.UnsafeMutableRawPointer?",
                    CSharpCdeclType = "IntPtr",
                    InnerSwiftType = innerSw,
                    InnerCSharpType = innerCs,
                };
            }

            return null;
        }

        // Non-optional shapes.
        var cat = ClassifyParameterType(argSpec, typeDatabase);
        if (cat == null)
            return null;

        var swiftType = ExistentialBypassEmitter.RenderSwiftTypeSpec(argSpec);
        var csharpType = ResolveCSharpTypeName(argSpec, typeDatabase);

        return cat.Value switch
        {
            ParamKind.Primitive => new ClosureArgInfo
            {
                Kind = ClosureArgKind.Primitive,
                SwiftType = swiftType,
                CSharpType = MapBoolType(csharpType),
                SwiftCdeclType = swiftType,
                CSharpCdeclType = MapBoolType(csharpType),
                InnerSwiftType = swiftType,
                InnerCSharpType = csharpType,
            },
            ParamKind.ObjCClass => new ClosureArgInfo
            {
                Kind = ClosureArgKind.ObjCClass,
                SwiftType = swiftType,
                CSharpType = csharpType,
                SwiftCdeclType = "Swift.UnsafeMutableRawPointer",
                CSharpCdeclType = "IntPtr",
                InnerSwiftType = swiftType,
                InnerCSharpType = csharpType,
            },
            ParamKind.SwiftClass => new ClosureArgInfo
            {
                Kind = ClosureArgKind.SwiftClass,
                SwiftType = swiftType,
                CSharpType = csharpType,
                SwiftCdeclType = "Swift.UnsafeMutableRawPointer",
                CSharpCdeclType = "IntPtr",
                InnerSwiftType = swiftType,
                InnerCSharpType = csharpType,
            },
            _ => null,
        };
    }

    private enum ClosureArgKind
    {
        Primitive,
        ObjCClass,
        SwiftClass,
        OptionalObjCClass,
        OptionalSwiftClass,
        OptionalError,
    }

    private sealed class ClosureArgInfo
    {
        public required ClosureArgKind Kind { get; init; }
        // Type as it appears in the Swift native closure signature
        // (e.g. "Module.ResultType?", "(any Swift.Error)?").
        public required string SwiftType { get; init; }
        // Type as it appears in the C# Action<...> public delegate signature.
        public required string CSharpType { get; init; }
        // @convention(c) cdecl arg type used between Swift trampoline and C# callback.
        public required string SwiftCdeclType { get; init; }
        // C# unmanaged callback / function-pointer cdecl arg type.
        public required string CSharpCdeclType { get; init; }
        // Inner (unwrapped) type names, useful for optional bridging code.
        public required string InnerSwiftType { get; init; }
        public required string InnerCSharpType { get; init; }
    }

    /// <summary>
    /// Builds the Swift expression that forwards a closure arg from its native
    /// Swift type (e.g. <c>PaymentToken?</c>) to the cdecl signature (e.g.
    /// <c>UnsafeMutableRawPointer?</c>) when invoking the C# callback.
    /// Class-typed args use <c>passRetained</c> so the C# wrapper owns +1 (its
    /// SafeHandle finalizer releases). <c>passUnretained</c> would let Swift
    /// drop the only retain when the closure returns, leaving C# pointing at
    /// freed memory once user code reads the wrapper after the callback.
    /// </summary>
    private static string BuildSwiftClosureCdeclArg(ClosureArgInfo info, string sourceExpr) => info.Kind switch
    {
        ClosureArgKind.Primitive => sourceExpr,
        ClosureArgKind.ObjCClass => $"Swift.Unmanaged.passRetained({sourceExpr}).toOpaque()",
        ClosureArgKind.SwiftClass => $"Swift.Unmanaged.passRetained({sourceExpr}).toOpaque()",
        ClosureArgKind.OptionalObjCClass => $"{sourceExpr}.map {{ Swift.Unmanaged.passRetained($0).toOpaque() }}",
        ClosureArgKind.OptionalSwiftClass => $"{sourceExpr}.map {{ Swift.Unmanaged.passRetained($0).toOpaque() }}",
        // any Error is bridged through the AnyObject coercion which preserves
        // the underlying NSError pointer on Apple platforms.
        ClosureArgKind.OptionalError => $"({sourceExpr} as Swift.AnyObject?).map {{ Swift.Unmanaged.passRetained($0).toOpaque() }}",
        _ => sourceExpr,
    };

    /// <summary>
    /// Builds the C# expression that converts a cdecl callback arg back into the
    /// public delegate's parameter type (e.g. <c>IntPtr</c> → <c>PaymentToken?</c>).
    /// Class wrappers take ownership of the +1 the Swift adapter produced via
    /// <c>passRetained</c> — finalizer / Dispose drops it back to zero.
    /// </summary>
    private static string BuildCSharpCallbackInvokeArg(ClosureArgInfo info, string sourceExpr) => info.Kind switch
    {
        ClosureArgKind.Primitive => sourceExpr,
        ClosureArgKind.ObjCClass => MarshallingHelpers.FormatObjCBridgeCall(info.InnerCSharpType, sourceExpr, nonNull: true, ownsReference: true),
        ClosureArgKind.SwiftClass => $"({info.InnerCSharpType})global::Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwift<{info.InnerCSharpType}>({sourceExpr})",
        ClosureArgKind.OptionalObjCClass => $"({sourceExpr} == IntPtr.Zero ? null : {MarshallingHelpers.FormatObjCBridgeCall(info.InnerCSharpType, sourceExpr, nonNull: true, ownsReference: true)})",
        ClosureArgKind.OptionalSwiftClass => $"({sourceExpr} == IntPtr.Zero ? null : ({info.InnerCSharpType})global::Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwift<{info.InnerCSharpType}>({sourceExpr}))",
        ClosureArgKind.OptionalError => $"({sourceExpr} == IntPtr.Zero ? null : {MarshallingHelpers.FormatObjCBridgeCall("global::Foundation.NSError", sourceExpr, nonNull: true, ownsReference: true)})",
        _ => sourceExpr,
    };

    private static IEnumerable<TypeSpec> ExtractClosureArgSpecs(ClosureTypeSpec closure)
    {
        if (!closure.HasArguments())
            return Array.Empty<TypeSpec>();
        if (closure.Arguments is TupleTypeSpec tts)
            return tts.Elements;
        return new[] { closure.Arguments };
    }

    private static string GetClosureTrampolineNativeArgExpr(ClassTrampolineParamInfo p) => p.Kind switch
    {
        ClassTrampolineParamKind.Primitive => p.Name,
        ClassTrampolineParamKind.ObjCClass => $"{p.Name}.Handle",
        ClassTrampolineParamKind.SwiftClass => $"{p.Name}.Payload.DangerousGetHandle()",
        // String: emit two comma-joined tokens — the pinned byte pointer and
        // the byte-array length. The enclosing C# body pre-encoded the bytes
        // and opened a `fixed` block over __{name}Bytes producing __{name}Ptr.
        ClassTrampolineParamKind.String => $"__{p.BareName}Ptr, (nint)__{p.BareName}Bytes.Length",
        _ => p.Name,
    };

    private static string BuildClosureTrampolinePInvokeParam(ClassTrampolineParamInfo p, ITypeDatabase typeDatabase) => p.Kind switch
    {
        ClassTrampolineParamKind.Primitive => p.TypeSpec is NamedTypeSpec n && n.Name == "Swift.Bool"
            ? $"{MarshallingHelpers.BoolPInvokeParamAttribute} bool {p.Name}"
            : $"{ResolveCSharpTypeName(p.TypeSpec, typeDatabase)} {p.Name}",
        ClassTrampolineParamKind.ObjCClass => $"IntPtr {p.Name}",
        ClassTrampolineParamKind.SwiftClass => $"IntPtr {p.Name}",
        // String: two comma-joined P/Invoke parameters matching the Swift
        // trampoline's (UnsafePointer<UInt8>?, Int) shape.
        ClassTrampolineParamKind.String => $"byte* {p.Name}Ptr, nint {p.Name}Len",
        _ => $"IntPtr {p.Name}",
    };

    private static string GetClosureTrampolinePInvokeReturnType(
        TypeSpec? returnTypeSpec,
        ReturnKind category,
        ITypeDatabase typeDatabase) => category switch
        {
            ReturnKind.Void => "void",
            ReturnKind.Primitive => returnTypeSpec is NamedTypeSpec n && n.Name == "Swift.Bool"
                ? "bool"
                : ResolveCSharpTypeName(returnTypeSpec!, typeDatabase),
            ReturnKind.ObjCClass => "IntPtr",
            ReturnKind.SwiftClass => "IntPtr",
            // A resilient struct leaves through the result pointer, not the return register.
            ReturnKind.NonFrozenStruct => "void",
            _ => "void",
        };

    private static string RenderClosureTrampolineSwiftParamType(ClassTrampolineParamInfo p) => p.Kind switch
    {
        ClassTrampolineParamKind.Primitive => p.SwiftTypeRendering,
        ClassTrampolineParamKind.ObjCClass => "Swift.UnsafeMutableRawPointer",
        ClassTrampolineParamKind.SwiftClass => "Swift.UnsafeMutableRawPointer",
        // String emits its own pair of Swift params directly in
        // EmitSwiftClosureTrampoline; this helper isn't consulted for it.
        _ => "Swift.UnsafeMutableRawPointer",
    };

    // References the Swift @_cdecl binding (SwiftBindingName), not the C# param name (Name):
    // these tokens appear in the Swift trampoline body and must match the escaped param decls.
    private static string ConvertClosureTrampolineCdeclArg(ClassTrampolineParamInfo p) => p.Kind switch
    {
        ClassTrampolineParamKind.Primitive => p.SwiftBindingName,
        ClassTrampolineParamKind.ObjCClass => $"(Swift.Unmanaged<Swift.AnyObject>.fromOpaque({p.SwiftBindingName}).takeUnretainedValue() as! {p.SwiftTypeRendering})",
        ClassTrampolineParamKind.SwiftClass => $"Swift.Unmanaged<{p.SwiftTypeRendering}>.fromOpaque({p.SwiftBindingName}).takeUnretainedValue()",
        // String: reconstitute a Swift.String from the pinned UTF-8 buffer.
        // The C# side guarantees a non-nil pointer for non-empty inputs (the
        // CLR returns a non-null pinned address even for zero-length arrays),
        // so the force-unwrap on Ptr is safe when Len > 0; empty buffers fall
        // through to an empty String literal.
        ClassTrampolineParamKind.String => $"({p.SwiftBindingName}Len > 0 ? Swift.String(decoding: Swift.UnsafeBufferPointer(start: {p.SwiftBindingName}Ptr!, count: {p.SwiftBindingName}Len), as: Swift.UTF8.self) : \"\")",
        _ => p.SwiftBindingName,
    };

    // =================================================================
    //  Async / throws / async-throws trampoline
    // =================================================================
    //
    // `async throws` cross-module extension shape: `extension Module.ConcreteType { public func method(arg:)
    // async throws -> ReturnType }`. The Swift side `async throws` collapses to
    // a synthetic completion-handler @_cdecl signature:
    //
    //     (Args..., completionFn, completionCtx, self_) -> Void
    //
    // The trampoline spawns a Task that awaits the original method, then calls
    // completionFn with (result, nil, 0) on success, (default, NSError*, 0)
    // on failure, or (default, nil, 1) when the awaited call threw
    // CancellationError. The C# side stages a holder (TaskCompletionSource +
    // cancel registration) in a GCHandle and unpacks it from the completion
    // callback, raising SwiftException for the failure leg and cancelling the
    // Task for the cancellation leg. The GCHandle is freed inside the C#
    // completion callback (one-shot lifetime — completion always fires from
    // the Swift do/catch).
    //
    // Async shapes take a trailing defaulted CancellationToken: a pre-cancelled
    // token short-circuits without crossing the native boundary; a later cancel
    // task-cancels the suspended Swift producer through the shared per-module
    // cancel registry (a process-monotonic Int64 key, never the recyclable
    // GCHandle cookie); the Swift function's own outcome then settles the Task.
    //
    // Supported shapes in this drop:
    //  - Instance method on a pure Swift class OR an ObjC-rooted class.
    //  - Params: primitive / SimpleEnum / ObjC class / Swift class.
    //  - Return: void / primitive / ObjC class / Swift class.
    //  - Modifiers: { async, throws, async + throws }. Sync non-throws is
    //    already handled by the simple direct-CallConvSwift path.
    //  - Not handled: generic, mutating, accessor, static, FrozenStruct
    //    params/returns, String params, closure params.
    private static bool TryEmitAsyncOrThrowsExtensionTrampoline(
        CSharpWriter csWriter,
        SwiftWriter swiftWriter,
        MethodDecl method,
        ClassDecl classDecl,
        string origCSharpType,
        string origSwiftTypeQualified,
        string wrapperLibPath,
        string currentModule,
        ITypeDatabase typeDatabase,
        ExtensionSignatureClaims emittedSignatures,
        List<ClassTrampolinePInvokeInfo> pinvokeDecls,
        TypeHandlerContext? context,
        ILogger logger)
    {
        if (!method.IsAsync && !method.Throws)
            return false;
        if (method.IsGeneric || method.IsMutating || method.IsAccessor)
            return false;
        if (method.MethodType == MethodType.Static)
            return false;

        var returnTypeSpec = method.CSSignature.Count > 0 ? method.CSSignature[0].SwiftTypeSpec : null;
        var returnCategory = ClassifyReturnType(returnTypeSpec, typeDatabase);
        if (returnCategory == null)
            return false;
        if (returnCategory.Value == ReturnKind.FrozenStruct || returnCategory.Value == ReturnKind.NonFrozenStruct)
            return false;

        // Parameter classification — closures, FrozenStruct, SimpleEnum, and
        // unsupported shapes bounce out. SimpleEnum is excluded from this drop
        // because the rawValue scalar isn't available on the bare NamedTypeSpec
        // without re-querying the TypeRecord.
        var parameters = new List<AsyncTrampolineParamInfo>();
        for (int i = 1; i < method.CSSignature.Count; i++)
        {
            var arg = method.CSSignature[i];
            var pk = ClassifyParameterType(arg.SwiftTypeSpec, typeDatabase);
            if (pk == null || pk == ParamKind.FrozenStruct || pk == ParamKind.SimpleEnum)
                return false;
            var pname = NameProvider.GetCSharpParameterName(arg);
            var pctype = ResolveCSharpTypeName(arg.SwiftTypeSpec, typeDatabase);
            parameters.Add(new AsyncTrampolineParamInfo
            {
                Name = pname,
                CSharpType = pctype,
                Kind = pk.Value,
                TypeSpec = arg.SwiftTypeSpec,
                // Pre-rendered "label: " (or "" when unlabeled/keyword-escaped) via the canonical
                // builder — see the call-site note below for why the raw ArgumentDecl.Name is not
                // used directly.
                ArgLabel = CdeclParamMapper.BuildSwiftCallArgLabel(arg).TrimEnd(':', ' '),
            });
        }

        bool isAsync = method.IsAsync;
        bool isThrowing = method.Throws;

        var modeKey = (isAsync, isThrowing) switch
        {
            (true, true) => "asyncthrows",
            (true, false) => "async",
            (false, true) => "throws",
            _ => "sync",
        };
        // The claim key is the C# signature alone, in the shape every other path of this receiver
        // claims: a throwing `foo(a:)` and a plain `foo(b:)` over the same parameter type declare
        // the same C# method whatever their Swift effects. An async member's `Async` suffix is part
        // of its name and its trailing CancellationToken part of its parameters, so a synchronous
        // `fooAsync(_:)` over the same types declares a different method and keeps its name.
        var claimedParameterTypes = ClaimedParameterTypes(method, typeDatabase)!.ToList();
        if (isAsync)
            claimedParameterTypes.Add("global::System.Threading.CancellationToken");
        var publicMethodName = emittedSignatures.ClaimMethod(method, input =>
        {
            var name = NameProvider.ToPascalCase(input);
            if (isAsync && !name.EndsWith("Async", StringComparison.Ordinal))
                name += "Async";
            return (name, $"instance:{name}({string.Join(",", claimedParameterTypes)})");
        });
        if (publicMethodName is null)
            return false;

        var hashSeed = !string.IsNullOrEmpty(method.MangledName)
            ? method.MangledName + "|" + modeKey
            : $"{currentModule}|{origSwiftTypeQualified}|{method.Name}|{modeKey}|{string.Join(",", parameters.Select(p => p.CSharpType))}";
        var symbolHash = EmitterUtility.DeterministicHash8(hashSeed);
        var symbolName = $"SBW_{currentModule}_ClsExtAT_{SafeTypeName(classDecl.Name)}_{method.Name}_{symbolHash}";
        var pinvokeName = $"PInvoke_{publicMethodName}_{symbolHash}";
        var completionCallbackName = $"__{publicMethodName}_Completion_{symbolHash}";

        var csharpReturnType = returnCategory.Value == ReturnKind.Void || returnTypeSpec == null
            ? "void"
            : ResolveCSharpTypeName(returnTypeSpec, typeDatabase);
        var publicReturnType = MapBoolType(csharpReturnType);
        var emissionContext = context?.GetEmissionContext();
        var errorRegistryRef = isThrowing
            ? ErrorRegistryHelperEmitter.GetSyncDispatchHelperReference(method.ModuleDecl?.Name, emissionContext)
            : null;

        // The trampoline hands the callback a retained Swift error box, not an NSError
        // ownership transfer. Emit the same description/release infrastructure used by the
        // ordinary synchronous error-register path so the callback can preserve that box on
        // SwiftException (and classify it through this module's registry when available).
        if (isThrowing)
            ErrorDescriptionEmitter.EmitIfNeeded(swiftWriter, currentModule, emissionContext);

        // Public-facing return: Task for async, Task<T> for async-with-value,
        // T for sync-throws, void for sync-throws-void.
        string publicWrapperReturn;
        if (isAsync)
            publicWrapperReturn = returnCategory.Value == ReturnKind.Void
                ? "global::System.Threading.Tasks.Task"
                : $"global::System.Threading.Tasks.Task<{publicReturnType}>";
        else
            publicWrapperReturn = publicReturnType;

        // ---------- C# public extension method ----------
        // The receiver is minted against the projected parameter names first, so a member that
        // spells `self` as an argument label keeps its own parameter and the receiver moves aside
        // instead of duplicating it. The synthetic CancellationToken then reserves against both:
        // async shapes take a trailing defaulted token (matching every other async marshaller) and
        // a Swift param literally named `cancellationToken` must not shadow it (CS0136).
        var receiverScope = BuildReceiverScope(parameters.Select(p => p.Name));
        var syntheticScope = receiverScope.BodyScope;
        string ctParamName = syntheticScope.Reserve("cancellationToken");

        csWriter.WriteLine();
        var publicParams = new List<string> { $"this {origCSharpType} {receiverScope.ReceiverName}" };
        foreach (var p in parameters)
            publicParams.Add($"{p.PublicCSharpType} {p.Name}");
        if (isAsync)
        {
            publicParams.Add($"global::System.Threading.CancellationToken {ctParamName} = default");
            XmlDocCommentEmitter.EmitCancellationTokenRemarks(csWriter);
        }
        csWriter.WriteLine($"public static unsafe {publicWrapperReturn} {publicMethodName}({string.Join(", ", publicParams)})");
        RecordExtensionMember(context?.GetEmissionContext(), classDecl, currentModule, publicMethodName, publicParams, method, symbolName, typeDatabase);
        csWriter.WriteLine("{");
        csWriter.Indent++;

        // Pre-cancel short-circuit: an already-cancelled token never crosses the
        // native boundary — no TCS, no GCHandle, no Swift Task.
        string taskTypeParam = returnCategory.Value == ReturnKind.Void ? "" : $"<{publicReturnType}>";
        if (isAsync)
        {
            csWriter.WriteLine($"if ({ctParamName}.IsCancellationRequested)");
            csWriter.Indent++;
            csWriter.WriteLine($"return global::System.Threading.Tasks.Task.FromCanceled{taskTypeParam}({ctParamName});");
            csWriter.Indent--;
        }

        // TaskCompletionSource (or its non-generic form for void async) is what
        // the completion callback unpacks. It rides slot 0 of an object[] holder
        // (slot 1: the cancel registration, async only) pinned by the GCHandle for
        // the native boundary; ownership transfers to Swift on a successful
        // P/Invoke and the C# completion callback frees it after the TCS is resolved.
        string tcsType = returnCategory.Value == ReturnKind.Void
            ? "global::System.Threading.Tasks.TaskCompletionSource"
            : $"global::System.Threading.Tasks.TaskCompletionSource<{publicReturnType}>";
        csWriter.WriteLine($"var __tcs = new {tcsType}(global::System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);");
        if (isAsync)
        {
            // Producer-cancel registry key (distinct from the GCHandle cookie — handles
            // recycle, the monotonic key never does). A cancellable token registers a
            // callback that only REQUESTS cancellation — it task-cancels the suspended Swift
            // producer and never settles the TCS. The terminal callback settles it from the
            // Swift function's own outcome (a value committed after the request still
            // completes the Task; CancellationError cancels it), so a committed result is
            // never dropped behind a Canceled Task.
            csWriter.WriteLine("long __sbwCancelKey = global::Swift.Runtime.SwiftAsyncCancellation.NextCancelKey();");
            csWriter.WriteLine("global::System.Threading.CancellationTokenRegistration __cancelRegistration = default;");
            csWriter.WriteLine($"if ({ctParamName}.CanBeCanceled)");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine($"__cancelRegistration = {ctParamName}.Register(");
            csWriter.Indent++;
            csWriter.WriteLine("static state => NativeMethods.SBW_CancelTask((long)state!),");
            csWriter.WriteLine("__sbwCancelKey);");
            csWriter.Indent--;
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine($"var __ctxHolder = new object[] {{ __tcs, __cancelRegistration, {ctParamName} }};");
        }
        else
        {
            // Sync-throws: same holder layout, no cancel registration slot.
            csWriter.WriteLine("var __ctxHolder = new object[] { __tcs };");
        }
        csWriter.WriteLine("var __ctxHandle = global::System.Runtime.InteropServices.GCHandle.Alloc(__ctxHolder);");
        csWriter.WriteLine("bool __ctxTransferred = false;");
        csWriter.WriteLine("try");
        csWriter.WriteLine("{");
        csWriter.Indent++;

        var selfExpr = classDecl.IsObjCRooted
            ? $"{receiverScope.ReceiverName}.Handle"
            : $"{receiverScope.ReceiverName}.Payload.DangerousGetHandle()";

        var nativeArgs = new List<string>();
        foreach (var p in parameters)
            nativeArgs.Add(GetPInvokeArgExpression(p.Name, p.Kind));
        nativeArgs.Add($"&{completionCallbackName}");
        nativeArgs.Add("global::System.Runtime.InteropServices.GCHandle.ToIntPtr(__ctxHandle)");
        nativeArgs.Add(selfExpr);
        if (isAsync)
            nativeArgs.Add("__sbwCancelKey");

        if (!classDecl.IsObjCRooted)
        {
            csWriter.WriteLine("bool __payloadPinned = false;");
            csWriter.WriteLine($"{receiverScope.ReceiverName}.Payload.DangerousAddRef(ref __payloadPinned);");
            csWriter.WriteLine("try");
            csWriter.WriteLine("{");
            csWriter.Indent++;
        }

        csWriter.WriteLine($"NativeMethods.{pinvokeName}({string.Join(", ", nativeArgs)});");
        // For async, the P/Invoke returns immediately and Swift owns the
        // GCHandle for the duration of the Task; the completion callback frees
        // it. For sync throws, the P/Invoke does not return until the Swift
        // method completes — by then completion has already fired (and freed
        // the GCHandle), so the transfer flag prevents the outer `finally`
        // from double-freeing.
        csWriter.WriteLine("__ctxTransferred = true;");
        // The call borrowed the receiver's and each object argument's pointer: hold them until it returns.
        LiveHandleExpressions.WriteArgumentKeepAlives(csWriter,
            (classDecl.IsObjCRooted ? new[] { receiverScope.ReceiverName } : Array.Empty<string>())
                .Concat(parameters.Where(p => PassesBorrowedHandle(p.Kind)).Select(p => p.Name)));

        if (!classDecl.IsObjCRooted)
        {
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine("finally");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine($"if (__payloadPinned) {receiverScope.ReceiverName}.Payload.DangerousRelease();");
            csWriter.Indent--;
            csWriter.WriteLine("}");
        }

        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.WriteLine("finally");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine("if (!__ctxTransferred && __ctxHandle.IsAllocated)");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        if (isAsync)
        {
            // The P/Invoke threw before Swift could launch: no callback will ever fire,
            // so dispose the cancel registration here and reclaim any cancellation
            // tombstone a token that fired in the synchronous window left in the
            // Swift-side registry (no-op when none).
            csWriter.WriteLine("__cancelRegistration.Dispose();");
            csWriter.WriteLine("NativeMethods.SBW_UnregisterTask(__sbwCancelKey);");
        }
        csWriter.WriteLine("__ctxHandle.Free();");
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.Indent--;
        csWriter.WriteLine("}");

        // Return shape — Task for async, materialize sync result for non-async.
        if (isAsync)
        {
            csWriter.WriteLine("return __tcs.Task;");
        }
        else
        {
            // Sync throws — block on the Task. The P/Invoke synchronously calls
            // completionFn inside the Swift trampoline before returning, so the
            // TCS is already resolved by the time we read it.
            if (returnCategory.Value == ReturnKind.Void)
                csWriter.WriteLine("__tcs.Task.GetAwaiter().GetResult();");
            else
                csWriter.WriteLine("return __tcs.Task.GetAwaiter().GetResult();");
        }

        csWriter.Indent--;
        csWriter.WriteLine("}");

        // ---------- Completion callback (UnmanagedCallersOnly) ----------
        string resultCdeclType = returnCategory.Value switch
        {
            ReturnKind.Void => "byte",
            ReturnKind.Primitive => publicReturnType == "bool" ? "byte" : publicReturnType,
            ReturnKind.ObjCClass => "IntPtr",
            ReturnKind.SwiftClass => "IntPtr",
            _ => "byte",
        };

        csWriter.WriteLine();
        csWriter.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
        // For non-throwing shapes, the errorPtr/isCancellation parameters are
        // still emitted by the Swift trampoline (always nil/0) to keep the cdecl
        // signature stable across the throws/non-throws shapes — a single
        // completion shape lets the runtime route all paths through the same
        // callback type.
        csWriter.WriteLine($"private static void {completionCallbackName}({resultCdeclType} result, IntPtr errorPtr, int isCancellation, IntPtr ctx)");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine("var __h = global::System.Runtime.InteropServices.GCHandle.FromIntPtr(ctx);");
        csWriter.WriteLine("try");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine($"var __holder = (object[])__h.Target!;");
        csWriter.WriteLine($"var __tcs = ({tcsType})__holder[0];");
        if (isAsync)
        {
            csWriter.WriteLine("if (isCancellation != 0)");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            // Swift reported CancellationError: cancel (not fault) the Task, attaching the
            // caller's token. It is stored itself, not read back off the registration: a token
            // that fires between the pre-cancel check and Register runs the callback inline and
            // leaves a default registration whose Token is None.
            csWriter.WriteLine("global::System.Threading.CancellationToken __token = default;");
            csWriter.WriteLine("if (__holder.Length > 2 && __holder[2] is global::System.Threading.CancellationToken __callerToken) __token = __callerToken;");
            csWriter.WriteLine("__tcs.TrySetCanceled(__token);");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine("else if (errorPtr != IntPtr.Zero)");
        }
        else
        {
            // Sync-throws trampolines always pass isCancellation = 0 — no cancel branch.
            csWriter.WriteLine("_ = isCancellation;");
            csWriter.WriteLine("if (errorPtr != IntPtr.Zero)");
        }
        csWriter.WriteLine("{");
        csWriter.Indent++;
        if (errorRegistryRef != null)
        {
            csWriter.WriteLine($"var __exception = {errorRegistryRef}.CreateSyncException(errorPtr, NativeMethods.SBW_GetErrorDescription(errorPtr), NativeMethods.SBW_ReleaseError);");
        }
        else
        {
            csWriter.WriteLine("var __message = global::Swift.Runtime.InteropServices.SwiftMarshal.ReadErrorDescription(NativeMethods.SBW_GetErrorDescription(errorPtr));");
            csWriter.WriteLine("var __exception = global::Swift.Runtime.InteropServices.SwiftMarshal.CreateSwiftError(__message, errorPtr, NativeMethods.SBW_ReleaseError);");
        }
        csWriter.WriteLine("__tcs.TrySetException(__exception);");
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.WriteLine("else");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        switch (returnCategory.Value)
        {
            case ReturnKind.Void:
                csWriter.WriteLine("__tcs.TrySetResult();");
                break;
            case ReturnKind.Primitive:
                if (publicReturnType == "bool")
                    csWriter.WriteLine("__tcs.TrySetResult(result != 0);");
                else
                    csWriter.WriteLine("__tcs.TrySetResult(result);");
                break;
            case ReturnKind.ObjCClass:
                csWriter.WriteLine($"__tcs.TrySetResult({MarshallingHelpers.FormatObjCBridgeCall(publicReturnType, "result", nonNull: true, ownsReference: true)});");
                break;
            case ReturnKind.SwiftClass:
                csWriter.WriteLine($"__tcs.TrySetResult(({publicReturnType})global::Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwift<{publicReturnType}>(result));");
                break;
        }
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.Indent--;
        csWriter.WriteLine("}");
        // [UnmanagedCallersOnly] callbacks must not let exceptions escape — the runtime
        // fail-fasts the process on an unhandled managed exception at the native
        // boundary. Route any unexpected throw (e.g. a bridge failure) into the TCS so
        // the awaiting caller sees a faulted Task instead of a crash.
        csWriter.WriteLine("catch (global::System.Exception __ex)");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine("try");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine($"if (__h.IsAllocated && __h.Target is object[] __holder2 && __holder2[0] is {tcsType} __tcs2) __tcs2.TrySetException(__ex);");
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.WriteLine("catch { /* cannot escape UnmanagedCallersOnly */ }");
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.WriteLine("finally");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        // Dispose the cancel registration before freeing the handle: once the Task has
        // settled, a later token cancel must not reach the registry for this key.
        if (isAsync)
            csWriter.WriteLine("if (__h.IsAllocated && __h.Target is object[] __holderR && __holderR.Length > 1 && __holderR[1] is global::System.Threading.CancellationTokenRegistration __reg) __reg.Dispose();");
        csWriter.WriteLine("if (__h.IsAllocated) __h.Free();");
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.Indent--;
        csWriter.WriteLine("}");

        // ---------- P/Invoke declaration ----------
        var pinvokeParams = new List<string>();
        foreach (var p in parameters)
            pinvokeParams.Add($"{ResolvePInvokeParamType(p.TypeSpec, p.Kind, typeDatabase)} {p.Name}");
        pinvokeParams.Add($"delegate* unmanaged[Cdecl]<{resultCdeclType}, IntPtr, int, IntPtr, void> completionFn");
        pinvokeParams.Add("IntPtr completionCtx");
        pinvokeParams.Add("IntPtr __self");
        if (isAsync)
            pinvokeParams.Add("long cancelKey");

        pinvokeDecls.Add(new ClassTrampolinePInvokeInfo(
            EntryPoint: symbolName,
            MethodName: pinvokeName,
            ReturnType: "void",
            Parameters: pinvokeParams));

        // The callback receives a +1 error box from Unmanaged.passRetained. These helpers read
        // it without consuming and provide the release delegate stored on SwiftException, making
        // the exception the sole owner on typed, untyped, and typed-conversion-fallback paths. The
        // callback's error branch is written for every async member too, throwing or not, so the
        // helpers it names are declared for those as well.
        if ((isThrowing || isAsync) && !pinvokeDecls.Any(d => d.MethodName == "SBW_GetErrorDescription"))
        {
            pinvokeDecls.Add(new ClassTrampolinePInvokeInfo(
                EntryPoint: ErrorDescriptionEmitter.GetDescriptionSymbolName(currentModule),
                MethodName: "SBW_GetErrorDescription",
                ReturnType: "IntPtr",
                Parameters: new List<string> { "IntPtr error" }));
            pinvokeDecls.Add(new ClassTrampolinePInvokeInfo(
                EntryPoint: ErrorDescriptionEmitter.GetReleaseSymbolName(currentModule),
                MethodName: "SBW_ReleaseError",
                ReturnType: "void",
                Parameters: new List<string> { "IntPtr error" }));
        }

        // Cancel-registry P/Invokes — one pair per extension class (the emitted list is
        // per-class, so a simple membership check dedups across its async members).
        if (isAsync && !pinvokeDecls.Any(d => d.MethodName == "SBW_CancelTask"))
        {
            pinvokeDecls.Add(new ClassTrampolinePInvokeInfo(
                EntryPoint: CancellationTaskEmitter.GetCancelSymbolName(currentModule),
                MethodName: "SBW_CancelTask",
                ReturnType: "void",
                Parameters: new List<string> { "long taskId" }));
            pinvokeDecls.Add(new ClassTrampolinePInvokeInfo(
                EntryPoint: CancellationTaskEmitter.GetUnregisterSymbolName(currentModule),
                MethodName: "SBW_UnregisterTask",
                ReturnType: "void",
                Parameters: new List<string> { "long taskId" }));
        }

        // ---------- Swift @_cdecl trampoline ----------
        // Async shapes register the launched Task with the shared per-module producer-cancel
        // registry; emit that infrastructure once per module first (no-op when a regular
        // async method already emitted it — same writer, same Swift file, so the private
        // file-scope helpers are visible here).
        if (isAsync)
            CancellationTaskEmitter.EmitIfNeeded(swiftWriter, currentModule, context?.GetEmissionContext());
        EmitSwiftAsyncOrThrowsTrampoline(
            swiftWriter, method, classDecl, origSwiftTypeQualified,
            symbolName, parameters, returnTypeSpec, returnCategory.Value,
            resultCdeclType, isAsync, isThrowing, typeDatabase);

        logger.LogDebug(
            "Emitted {Mode} cross-module class extension trampoline {Symbol} for {Type}.{Method}",
            modeKey, symbolName, classDecl.Name, method.Name);
        return true;
    }

    private static void EmitSwiftAsyncOrThrowsTrampoline(
        SwiftWriter swiftWriter,
        MethodDecl method,
        ClassDecl classDecl,
        string origSwiftTypeQualified,
        string symbolName,
        List<AsyncTrampolineParamInfo> parameters,
        TypeSpec? returnTypeSpec,
        ReturnKind returnCategory,
        string resultCdeclType,
        bool isAsync,
        bool isThrowing,
        ITypeDatabase typeDatabase)
    {
        swiftWriter.WriteLine();
        swiftWriter.WriteLine($"// Cross-module class-extension {(isAsync ? "async " : "")}{(isThrowing ? "throws " : "")}trampoline for {origSwiftTypeQualified}.{method.Name}");
        // The async arms hop through `Task { await ... }`, which re-enters the member's own
        // isolation, so their entry point is correctly nonisolated. The sync-throws arm calls the
        // member inline on whatever thread entered the trampoline, so it needs the isolation
        // stated on the entry point exactly as the simple trampoline does — a main-actor member
        // called from a nonisolated context is refused, and the trampoline is withdrawn with it.
        // Availability is carried on both: the wrapper is a separate module compiled against its
        // own deployment target, so a member introduced above that floor would not build.
        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, symbolName,
            !isAsync && WrapperValidation.NeedsMainActorAnnotation(
                classDecl, method.IsMainActorIsolated, method.IsNonisolated),
            WrapperEmitterHelpers.MergeAvailability(method.AvailabilityAnnotations, classDecl));

        // Seed each param's sibling-aware Swift binding before any SwiftBindingName read, so a
        // reserved-name escape (completionFn/completionCtx/self_) also dodges a sibling user
        // binding.
        var siblingBindings = CollectTrampolineSiblingBindings(parameters.Select(p => p.Name));
        foreach (var p in parameters)
            p.ResolveSwiftBinding(siblingBindings);

        // Swift cdecl signature
        var swiftParams = new List<string>();
        foreach (var p in parameters)
            swiftParams.Add($"_ {p.SwiftBindingName}: {RenderAsyncTrampolineSwiftParam(p)}");
        var completionResultType = returnCategory switch
        {
            ReturnKind.Void => "Swift.UInt8", // unused
            ReturnKind.Primitive => MapResolvedToSwiftScalar(returnTypeSpec!),
            ReturnKind.ObjCClass => "Swift.UnsafeMutableRawPointer",
            ReturnKind.SwiftClass => "Swift.UnsafeMutableRawPointer",
            _ => "Swift.UInt8",
        };
        swiftParams.Add($"_ completionFn: @convention(c) ({completionResultType}, Swift.UnsafeMutableRawPointer?, Swift.Int32, Swift.UnsafeRawPointer) -> Swift.Void");
        swiftParams.Add("_ completionCtx: Swift.UnsafeRawPointer");
        swiftParams.Add("_ self_: Swift.UnsafeRawPointer");
        if (isAsync)
            swiftParams.Add("_ cancelKey: Swift.Int64");

        var swiftFuncName = $"_sbw_clsextAT_{symbolName.Substring("SBW_".Length)}";
        swiftWriter.WriteLine($"public func {swiftFuncName}({string.Join(", ", swiftParams)}) {{");
        swiftWriter.Indent++;

        // Resurrect receiver
        if (classDecl.IsObjCRooted)
        {
            swiftWriter.WriteLine($"let __self = Swift.Unmanaged<Swift.AnyObject>.fromOpaque(self_).takeUnretainedValue() as! {origSwiftTypeQualified}");
        }
        else
        {
            swiftWriter.WriteLine($"let __self = Swift.Unmanaged<{origSwiftTypeQualified}>.fromOpaque(self_).takeUnretainedValue()");
        }

        // Build call arg list (in-Swift call to method)
        var callArgs = new List<(string Label, string Value)>();
        for (int i = 0; i < parameters.Count; i++)
        {
            var p = parameters[i];
            var converted = ConvertAsyncTrampolineCdeclArg(p);
            // p.ArgLabel is already the canonical pre-rendered label (empty when unlabeled).
            callArgs.Add((string.IsNullOrEmpty(p.ArgLabel) ? "" : $"{p.ArgLabel}: ", converted));
        }

        // Build the success/failure marshalling for completionFn args. The third arg is the
        // isCancellation flag (0 = normal completion, 1 = CancellationError swallowed here).
        // - Void success → completionFn(0, nil, 0, completionCtx)
        // - Primitive success → completionFn(scalar, nil, 0, completionCtx)
        // - ObjC/Swift class → completionFn(passRetained(result).toOpaque(), nil, 0, completionCtx)
        // Bool primitive: Swift result is `Bool` but the cdecl boundary uses `UInt8`
        // (see MapResolvedToSwiftScalar), so widen on the way out.
        bool returnIsBool = returnCategory == ReturnKind.Primitive
            && returnTypeSpec is NamedTypeSpec rnts && rnts.Name == "Swift.Bool";
        string primitiveSuccessArg = returnIsBool ? "__r ? 1 : 0" : "__r";
        string successCompletionCall = returnCategory switch
        {
            ReturnKind.Void => "completionFn(0, nil, 0, completionCtx)",
            ReturnKind.Primitive => $"completionFn({primitiveSuccessArg}, nil, 0, completionCtx)",
            ReturnKind.ObjCClass => "completionFn(Swift.Unmanaged.passRetained(__r as Swift.AnyObject).toOpaque(), nil, 0, completionCtx)",
            ReturnKind.SwiftClass => "completionFn(Swift.Unmanaged.passRetained(__r).toOpaque(), nil, 0, completionCtx)",
            _ => "completionFn(0, nil, 0, completionCtx)",
        };
        // Failure default for the value slot — we want a benign value, the C# side ignores it when errorPtr != nil.
        string failureDefaultArg = returnCategory switch
        {
            ReturnKind.Void => "0",
            ReturnKind.Primitive => $"{completionResultType}(0)",
            ReturnKind.ObjCClass => "Swift.UnsafeMutableRawPointer(bitPattern: -1)!",
            ReturnKind.SwiftClass => "Swift.UnsafeMutableRawPointer(bitPattern: -1)!",
            _ => "0",
        };

        // Same IsExtensionPropertyGetter carve-out as the sync class trampoline above — an
        // async/throwing extension-default property getter (if one is ever synthesized) is
        // still READ, not called.
        var asyncMethodSwiftName = NameProvider.EscapeSwiftKeyword(method.GetSwiftName());
        // A member lifted to async by its isolation is awaited by its full name where it can be, so
        // a same-named async sibling (this module's, or one the receiver's own module declares)
        // cannot take the call (SwiftOverloadCallPinning).
        var callExpr = method.IsExtensionPropertyGetter
            ? $"__self.{asyncMethodSwiftName}"
            : SwiftOverloadCallPinning.SpellAwaitedCall(method, $"__self.{asyncMethodSwiftName}", callArgs);

        if (isAsync && isThrowing)
        {
            // Register with the producer-cancel registry so a C# CancellationToken can task-cancel
            // the launched Task; the `defer` unregisters on every exit, and `_sbwAssignTask` reports
            // a cancel that raced ahead of assignment so it can be replayed onto the launched task.
            swiftWriter.WriteLine("let _entry = _SBWTaskEntry()");
            swiftWriter.WriteLine("_sbwRegisterTask(cancelKey, _entry)");
            swiftWriter.WriteLine($"let _sbwLaunchedTask = {SwiftConcurrencyNames.Task} {{");
            swiftWriter.Indent++;
            swiftWriter.WriteLine("defer { _sbwUnregisterTask(cancelKey) }");
            swiftWriter.WriteLine("do {");
            swiftWriter.Indent++;
            if (returnCategory == ReturnKind.Void)
                swiftWriter.WriteLine($"_ = try await {callExpr}");
            else
                swiftWriter.WriteLine($"let __r = try await {callExpr}");
            swiftWriter.WriteLine(successCompletionCall);
            swiftWriter.Indent--;
            // A cancelled Swift task throws CancellationError; surface it as a cancelled Task on
            // the C# side (isCancellation = 1), not a faulted one. Every other error boxes and
            // flows through the normal fault path.
            swiftWriter.WriteLine("} catch is _Concurrency.CancellationError {");
            swiftWriter.Indent++;
            swiftWriter.WriteLine($"completionFn({failureDefaultArg}, nil, 1, completionCtx)");
            swiftWriter.Indent--;
            swiftWriter.WriteLine("} catch {");
            swiftWriter.Indent++;
            swiftWriter.WriteLine($"completionFn({failureDefaultArg}, Swift.Unmanaged.passRetained(error as Swift.AnyObject).toOpaque(), 0, completionCtx)");
            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
            swiftWriter.WriteLine("if _sbwAssignTask(_entry, _sbwLaunchedTask) { _sbwLaunchedTask.cancel() }");
        }
        else if (isAsync)
        {
            // Non-throwing async can still be task-cancelled, but the method itself cannot throw
            // CancellationError — cancellation only takes effect if the body cooperatively checks
            // it. Register anyway so cancel reaches the Task; completion always reports success.
            swiftWriter.WriteLine("let _entry = _SBWTaskEntry()");
            swiftWriter.WriteLine("_sbwRegisterTask(cancelKey, _entry)");
            swiftWriter.WriteLine($"let _sbwLaunchedTask = {SwiftConcurrencyNames.Task} {{");
            swiftWriter.Indent++;
            swiftWriter.WriteLine("defer { _sbwUnregisterTask(cancelKey) }");
            if (returnCategory == ReturnKind.Void)
                swiftWriter.WriteLine($"_ = await {callExpr}");
            else
                swiftWriter.WriteLine($"let __r = await {callExpr}");
            swiftWriter.WriteLine(successCompletionCall);
            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
            swiftWriter.WriteLine("if _sbwAssignTask(_entry, _sbwLaunchedTask) { _sbwLaunchedTask.cancel() }");
        }
        else if (isThrowing)
        {
            // Sync throws — call inline.
            swiftWriter.WriteLine("do {");
            swiftWriter.Indent++;
            if (returnCategory == ReturnKind.Void)
                swiftWriter.WriteLine($"_ = try {callExpr}");
            else
                swiftWriter.WriteLine($"let __r = try {callExpr}");
            swiftWriter.WriteLine(successCompletionCall);
            swiftWriter.Indent--;
            swiftWriter.WriteLine("} catch {");
            swiftWriter.Indent++;
            swiftWriter.WriteLine($"completionFn({failureDefaultArg}, Swift.Unmanaged.passRetained(error as Swift.AnyObject).toOpaque(), 0, completionCtx)");
            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
        }

        swiftWriter.Indent--;
        swiftWriter.WriteLine("}");
    }

    private static string RenderAsyncTrampolineSwiftParam(AsyncTrampolineParamInfo p) => p.Kind switch
    {
        ParamKind.Primitive => RenderPrimitiveSwiftType(p.TypeSpec),
        ParamKind.ObjCClass => "Swift.UnsafeMutableRawPointer",
        ParamKind.SwiftClass => "Swift.UnsafeMutableRawPointer",
        _ => "Swift.UnsafeMutableRawPointer",
    };

    // References the Swift @_cdecl binding (SwiftBindingName), not the C# param name (Name):
    // these tokens appear in the Swift trampoline body and must match the escaped param decl.
    private static string ConvertAsyncTrampolineCdeclArg(AsyncTrampolineParamInfo p) => p.Kind switch
    {
        ParamKind.Primitive => p.SwiftBindingName,
        ParamKind.ObjCClass => $"(Swift.Unmanaged<Swift.AnyObject>.fromOpaque({p.SwiftBindingName}).takeUnretainedValue() as! {RenderSwiftTypeName(p.TypeSpec)})",
        ParamKind.SwiftClass => $"Swift.Unmanaged<{RenderSwiftTypeName(p.TypeSpec)}>.fromOpaque({p.SwiftBindingName}).takeUnretainedValue()",
        _ => p.SwiftBindingName,
    };

    private static string RenderPrimitiveSwiftType(TypeSpec spec)
    {
        // Keep the module: a bare stdlib scalar name in the wrapper can be captured by a
        // same-named declaration of the bound module.
        if (spec is NamedTypeSpec n)
            return n.Name;
        return "Swift.Int";
    }

    private static string RenderSwiftTypeName(TypeSpec spec)
    {
        if (spec is NamedTypeSpec n)
            return n.Name;
        return "Swift.AnyObject";
    }

    private static string MapResolvedToSwiftScalar(TypeSpec spec)
    {
        if (spec is NamedTypeSpec n && n.Name == "Swift.Bool")
            return "Swift.UInt8";
        return RenderPrimitiveSwiftType(spec);
    }

    /// <summary>
    /// Whether the trampoline can write this return value into the caller's buffer. The write is a
    /// value-witness copy, so a noncopyable value has no way across — Swift rejects it at the
    /// copy, not at the boundary, which would surface as a wrapper that does not compile rather
    /// than as a declined member.
    /// </summary>
    private static bool IsCopyableIntoResultBuffer(TypeSpec? returnTypeSpec, ITypeDatabase typeDatabase)
    {
        if (returnTypeSpec is not NamedTypeSpec namedType)
            return false;

        try
        {
            var swiftTypeName = SwiftTypeName.FromModuleQualifiedName(namedType.Name);
            if (!typeDatabase.TryGetTypeRecord(swiftTypeName, out var typeRecord))
                return false;
            return !typeRecord.Flags.HasFlag(TypeRecordFlags.NonCopyable);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Name of the synthesized leading parameter a trampoline whose member returns a resilient
    /// struct takes the caller's result buffer under, on both sides of the boundary. It is one of
    /// <see cref="NameProvider.ReservedSwiftWrapperParamNames"/>, so a user parameter that spells
    /// it is escaped aside rather than colliding with it.
    /// </summary>
    private const string SwiftResultPointerBinding = "resultPtr";

    /// <summary>
    /// The raw (pre-escape) sibling binding names for a cross-module-extension trampoline — its
    /// params bind to <c>Escape(Name)</c>, so the canonical binding is the param <c>Name</c>. Fed
    /// to each param's <c>ResolveSwiftBinding</c> so a reserved-name escape also dodges a sibling
    /// user binding. Shared by the Class and Struct partials.
    /// </summary>
    private static IReadOnlySet<string> CollectTrampolineSiblingBindings(IEnumerable<string> names)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (!string.IsNullOrEmpty(name))
                set.Add(name);
        }
        return set;
    }

    private sealed class AsyncTrampolineParamInfo
    {
        public required string Name { get; init; }
        public required ParamKind Kind { get; init; }
        public required string CSharpType { get; init; }
        public required TypeSpec TypeSpec { get; init; }
        public required string ArgLabel { get; init; }
        public string PublicCSharpType => MapBoolType(CSharpType);

        private string? _swiftBindingName;

        // Swift @_cdecl binding spelling: escapes Name when it collides with a synthetic
        // injected into the async trampoline signature (completionFn/completionCtx/self_) OR a
        // sibling user binding. Positional FFI lets the Swift binding differ from the C#
        // param name (Name); the external Swift call label is ArgLabel, so this rename is
        // source-local and safe. Falls back to the synthetic-only escape until
        // ResolveSwiftBinding seeds the sibling-aware form (once the full param list is known).
        public string SwiftBindingName => _swiftBindingName ?? NameProvider.EscapeReservedSwiftWrapperLabel(Name);

        // Seed the sibling-aware binding once the full param list is known. Idempotent; the
        // emit method calls it for every param before reading any SwiftBindingName.
        public void ResolveSwiftBinding(IReadOnlySet<string>? siblings) =>
            _swiftBindingName = NameProvider.EscapeReservedSwiftWrapperLabel(
                Name, CdeclParamMapper.ExcludeSelf(siblings, Name));
    }

    private enum ClassTrampolineParamKind
    {
        Primitive,
        ObjCClass,
        SwiftClass,
        Closure,
        String,
    }

    private sealed class ClassTrampolineParamInfo
    {
        public required string Name { get; init; }

        // Name with any verbatim `@` prefix removed. Name itself is what the public C# signature
        // declares and what every reference to the value spells, so it must keep the escape when
        // the Swift label is a C# keyword (`object` -> `@object`). Scratch locals derived by
        // PREPENDING onto it (`__{...}Handle`, `__{...}Bytes`, the callback method name) must use
        // this instead: `@` is only legal as an identifier's first character, so `__@objectHandle`
        // does not parse and takes the whole generated file down with it. Escaping is injective,
        // so de-escaping cannot make two siblings' derived locals collide.
        public string BareName => NameProvider.StripVerbatimPrefix(Name);
        public required ClassTrampolineParamKind Kind { get; init; }
        public required string CSharpType { get; init; }
        public required string SwiftTypeRendering { get; init; }
        public required TypeSpec TypeSpec { get; init; }

        private string? _swiftBindingName;

        // Swift @_cdecl binding spelling: escapes Name when it collides with a synthetic
        // injected into the trampoline signature (e.g. the `self_` receiver) OR a sibling user
        // binding. The C# P/Invoke is matched positionally, so the Swift binding may
        // differ from the C# param name (Name) without affecting the ABI; the public C# method
        // keeps the faithful Name. Falls back to the synthetic-only escape until
        // ResolveSwiftBinding seeds the sibling-aware form (once the full param list is known).
        public string SwiftBindingName => _swiftBindingName ?? NameProvider.EscapeReservedSwiftWrapperLabel(Name);

        // Seed the sibling-aware binding once the full param list is known. Idempotent; the
        // emit method calls it for every param before reading any SwiftBindingName.
        public void ResolveSwiftBinding(IReadOnlySet<string>? siblings) =>
            _swiftBindingName = NameProvider.EscapeReservedSwiftWrapperLabel(
                Name, CdeclParamMapper.ExcludeSelf(siblings, Name));

        // Public C# signature type (Bool mapped to bool, closure mapped to Action<...>).
        public string PublicCSharpType => Kind == ClassTrampolineParamKind.Closure
            ? ClosureCSharpDelegateType!
            : MapBoolType(CSharpType);

        // Closure-only fields. Populated when Kind == Closure.
        public string? ClosureCSharpDelegateType { get; init; }
        public string? ClosureCSharpCdeclSig { get; init; } // arg types + "IntPtr" + "void"
        public string? ClosureSwiftCdeclSig { get; init; }  // @convention(c) (..., UnsafeRawPointer) -> Void
        public string? ClosureSwiftSig { get; init; }       // (Swift args) -> Void
        public List<string> ClosureArgSwiftTypes { get; init; } = new();
        public List<string> ClosureArgCSharpTypes { get; init; } = new();
        public List<ClosureArgInfo> ClosureArgInfos { get; init; } = new();
    }

    private readonly record struct ClassTrampolinePInvokeInfo(
        string EntryPoint,
        string MethodName,
        string ReturnType,
        List<string> Parameters);
}
