// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Swift-side emission for async-closure bridge helpers.
///
/// Baseline scope: <c>@escaping () async throws -&gt; T</c> closure parameters
/// on async-throwing outer methods where T is a BitwiseCopyable primitive.
/// Emits three tiers:
///   (1) per Swift module — SwiftBindingsBridgeError + Sendable handoff shim,
///   (2) per (module, T) — continuation box class + success/error @_cdecl callbacks,
///   (3) per closure site — handoff init outside Task {} and an adapter closure
///       inside it that routes the Swift side back into the C# start thunk.
/// Dedup lives on <see cref="ModuleEmissionContext"/> (per-module).
/// </summary>
public static partial class ClosureEmitter
{
    /// <summary>
    /// Emits <c>SwiftBindingsBridgeError</c> and the <c>_SBW_AsyncClosureHandoff</c>
    /// Sendable shim once per Swift module. No-op on subsequent calls.
    /// </summary>
    public static bool EmitAsyncClosureBridgePreambleIfNeeded(SwiftWriter swiftWriter, ModuleEmissionContext ctx)
    {
        if (ctx.AsyncClosureBridgeErrorEmitted)
            return false;

        swiftWriter.WriteLines("""
            // Error type bridged back into Swift when a C# async closure throws.
            // `LocalizedError` makes `error.localizedDescription` surface the C#
            // exception message cleanly at Swift call sites.
            public struct SwiftBindingsBridgeError: LocalizedError, Swift.CustomStringConvertible {
                public let description: Swift.String
                public var errorDescription: Swift.String? { description }
                public init(_ description: Swift.String) { self.description = description }
            }

            // Sendable shim for the (contextPtr, startFuncPtr) pair that C# passes in
            // place of an async closure. Swift.UnsafeMutableRawPointer is non-Sendable in
            // Swift 6, so we ferry the pair across Task {} via this @unchecked
            // Sendable struct. Safe because: (a) the context pointer's lifetime is
            // owned by the `ctxOwner` box below (Swift ARC), held as long as any
            // copy of this handoff (and thus the adapter closure) is alive, (b) the
            // start function is a stable @_cdecl symbol with no mutable captured state.
            // startFuncPtr is opaque — each adapter site unsafeBitCasts it to its
            // own per-arity @convention(c) signature.
            //
            // ctxOwner is an `_SBClosureCtx` box wrapping `contextPtr` (the C#
            // GCHandle pointer). Held for the lifetime of every adapter closure that
            // captures this handoff; when Swift ARC releases the last reference —
            // after the final `await closure()` for an inline-await callee, or when a
            // stored escaping closure is dropped — the box deinits and upcalls the C#
            // free trampoline, releasing the GCHandle exactly once. Degrades to a
            // no-deinit fallback (the prior per-call leak) when
            // libSwiftBindingsRuntime is absent. Fixes the per-call async-closure
            // GCHandle leak; mirrors the sync escaping path.
            private struct _SBW_AsyncClosureHandoff: @unchecked Swift.Sendable {
                let contextPtr: Swift.UnsafeMutableRawPointer
                let startFuncPtr: Swift.UnsafeMutableRawPointer
                let ctxOwner: Swift.AnyObject
            }

            """);

        ctx.AsyncClosureBridgeErrorEmitted = true;
        return true;
    }

    /// <summary>
    /// Emits the continuation box class and success/error <c>@_cdecl</c> resume
    /// callbacks for a given (module, T, isThrowing) triple. Non-throwing variants
    /// use <c>CheckedContinuation&lt;T, Never&gt;</c> and emit no <c>_error</c>
    /// symbol — the C# side <c>Environment.FailFast</c>s on unhandled exceptions.
    /// Deduped via <see cref="ModuleEmissionContext.TryAddAsyncClosureSwiftWrapperKey"/>
    /// with a T/NT discriminator so mixed throwing/non-throwing closures of the
    /// same return type coexist without symbol collision.
    /// </summary>
    public static bool EmitAsyncClosureBoxIfNeeded(
        SwiftWriter swiftWriter,
        string moduleName,
        string swiftReturnType,
        ModuleEmissionContext ctx,
        bool isThrowing = true)
    {
        var sanitizedModule = SanitizeModuleName(moduleName);
        var hash = EmitterUtility.DeterministicHash8(swiftReturnType);
        var isDataReturn = IsDataReturnType(swiftReturnType);
        var isStringReturn = IsStringReturnType(swiftReturnType);
        // Dedup key keys on (module, hash, throwing, shape). Shape suffixes:
        //   D — Foundation.Data (bytesPtr+length success ABI)
        //   S — Swift.String (UTF-8 bytesPtr+length success ABI via StringAsyncClosureHelper)
        //   P — primitive / generic T (resultPtr success ABI)
        // Separate shapes avoid success-callback symbol collision when hashes overlap.
        var throwingSuffix = isThrowing ? "T" : "NT";
        var shapeSuffix = isDataReturn ? "D" : isStringReturn ? "S" : "P";
        var dedupKey = $"{sanitizedModule}|{hash}|{throwingSuffix}|{shapeSuffix}";
        if (!ctx.TryAddAsyncClosureSwiftWrapperKey(dedupKey))
            return false;

        var boxClassName = GetAsyncClosureBoxClassName(sanitizedModule, hash, isThrowing, isDataReturn, isStringReturn);
        var symbolRoot = GetAsyncClosureSymbolRoot(sanitizedModule, hash, isThrowing, isDataReturn, isStringReturn);

        if (isDataReturn)
        {
            // Foundation.Data uses a (boxPtr, bytesPtr, length) success ABI that
            // mirrors DataAsyncClosureHelper.RunDataAsync — C# pins a byte[], Swift
            // copies into a Data before resuming. Data is non-BitwiseCopyable so the
            // primitive-box `resultPtr.load(as: T.self)` path is unusable here.
            swiftWriter.WriteLines($$"""
                // Continuation box for async-throwing closures returning Foundation.Data.
                // The C# helper pins a byte[] and invokes the success callback with
                // (boxPtr, bytesPtr, length); Swift copies the bytes into a new Data.
                private final class {{boxClassName}} {
                    let cont: {{SwiftConcurrencyNames.CheckedContinuation}}<Foundation.Data, Swift.Error>
                    init(_ cont: {{SwiftConcurrencyNames.CheckedContinuation}}<Foundation.Data, Swift.Error>) { self.cont = cont }
                }

                @_cdecl("{{symbolRoot}}_success")
                internal func {{symbolRoot}}_success(
                    _ boxPtr: Swift.UnsafeMutableRawPointer,
                    _ bytesPtr: Swift.UnsafePointer<Swift.UInt8>,
                    _ length: Swift.Int
                ) {
                    let box = Swift.Unmanaged<{{boxClassName}}>.fromOpaque(boxPtr).takeRetainedValue()
                    let value = Foundation.Data(bytes: bytesPtr, count: length)
                    box.cont.resume(returning: value)
                }

                @_cdecl("{{symbolRoot}}_error")
                internal func {{symbolRoot}}_error(
                    _ boxPtr: Swift.UnsafeMutableRawPointer,
                    _ msgPtr: Swift.UnsafePointer<Swift.CChar>
                ) {
                    let box = Swift.Unmanaged<{{boxClassName}}>.fromOpaque(boxPtr).takeRetainedValue()
                    box.cont.resume(throwing: SwiftBindingsBridgeError(Swift.String(cString: msgPtr)))
                }

                """);
        }
        else if (isStringReturn)
        {
            // Swift.String uses a (boxPtr, bytesPtr, length) success ABI backed by
            // StringAsyncClosureHelper — C# pins UTF-8 bytes; Swift decodes them into
            // a native String before resuming. Swift.String is not BitwiseCopyable so
            // the primitive-box `resultPtr.load(as: T.self)` path is unusable here.
            swiftWriter.WriteLines($$"""
                // Continuation box for async-throwing closures returning Swift.String.
                // The C# helper pins a UTF-8 byte array and invokes the success callback
                // with (boxPtr, bytesPtr, length); Swift decodes to String before resuming.
                private final class {{boxClassName}} {
                    let cont: {{SwiftConcurrencyNames.CheckedContinuation}}<Swift.String, Swift.Error>
                    init(_ cont: {{SwiftConcurrencyNames.CheckedContinuation}}<Swift.String, Swift.Error>) { self.cont = cont }
                }

                @_cdecl("{{symbolRoot}}_success")
                internal func {{symbolRoot}}_success(
                    _ boxPtr: Swift.UnsafeMutableRawPointer,
                    _ bytesPtr: Swift.UnsafePointer<Swift.UInt8>,
                    _ length: Swift.Int
                ) {
                    let box = Swift.Unmanaged<{{boxClassName}}>.fromOpaque(boxPtr).takeRetainedValue()
                    let buffer = Swift.UnsafeBufferPointer(start: bytesPtr, count: length)
                    let value = Swift.String(decoding: buffer, as: Swift.UTF8.self)
                    box.cont.resume(returning: value)
                }

                @_cdecl("{{symbolRoot}}_error")
                internal func {{symbolRoot}}_error(
                    _ boxPtr: Swift.UnsafeMutableRawPointer,
                    _ msgPtr: Swift.UnsafePointer<Swift.CChar>
                ) {
                    let box = Swift.Unmanaged<{{boxClassName}}>.fromOpaque(boxPtr).takeRetainedValue()
                    box.cont.resume(throwing: SwiftBindingsBridgeError(Swift.String(cString: msgPtr)))
                }

                """);
        }
        else if (isThrowing)
        {
            swiftWriter.WriteLines($$"""
                // Continuation box retained across the C# start-thunk call. The C#
                // helper resumes exactly once via the paired success/error symbols.
                private final class {{boxClassName}} {
                    let cont: {{SwiftConcurrencyNames.CheckedContinuation}}<{{swiftReturnType}}, Swift.Error>
                    init(_ cont: {{SwiftConcurrencyNames.CheckedContinuation}}<{{swiftReturnType}}, Swift.Error>) { self.cont = cont }
                }

                @_cdecl("{{symbolRoot}}_success")
                internal func {{symbolRoot}}_success(
                    _ boxPtr: Swift.UnsafeMutableRawPointer,
                    _ resultPtr: Swift.UnsafeMutableRawPointer
                ) {
                    let box = Swift.Unmanaged<{{boxClassName}}>.fromOpaque(boxPtr).takeRetainedValue()
                    let value = resultPtr.load(as: {{swiftReturnType}}.self)
                    box.cont.resume(returning: value)
                }

                @_cdecl("{{symbolRoot}}_error")
                internal func {{symbolRoot}}_error(
                    _ boxPtr: Swift.UnsafeMutableRawPointer,
                    _ msgPtr: Swift.UnsafePointer<Swift.CChar>
                ) {
                    let box = Swift.Unmanaged<{{boxClassName}}>.fromOpaque(boxPtr).takeRetainedValue()
                    box.cont.resume(throwing: SwiftBindingsBridgeError(Swift.String(cString: msgPtr)))
                }

                """);
        }
        else
        {
            // Non-throwing variant: CheckedContinuation<T, Never> has no error
            // channel. The C# helper Environment.FailFasts on unhandled exceptions
            // so there is no path that ever produces a Swift error to resume with.
            swiftWriter.WriteLines($$"""
                // Continuation box retained across the C# start-thunk call. Non-throwing
                // closures use _Concurrency.CheckedContinuation<T, Swift.Never> — the C# helper
                // Environment.FailFasts on exceptions, so no error resume symbol exists.
                private final class {{boxClassName}} {
                    let cont: {{SwiftConcurrencyNames.CheckedContinuation}}<{{swiftReturnType}}, Swift.Never>
                    init(_ cont: {{SwiftConcurrencyNames.CheckedContinuation}}<{{swiftReturnType}}, Swift.Never>) { self.cont = cont }
                }

                @_cdecl("{{symbolRoot}}_success")
                internal func {{symbolRoot}}_success(
                    _ boxPtr: Swift.UnsafeMutableRawPointer,
                    _ resultPtr: Swift.UnsafeMutableRawPointer
                ) {
                    let box = Swift.Unmanaged<{{boxClassName}}>.fromOpaque(boxPtr).takeRetainedValue()
                    let value = resultPtr.load(as: {{swiftReturnType}}.self)
                    box.cont.resume(returning: value)
                }

                """);
        }

        return true;
    }

    /// <summary>
    /// Swift line that materialises the <c>_SBW_AsyncClosureHandoff</c> struct
    /// for a single closure parameter. Emit BEFORE <c>Task { }</c> — the task
    /// closure must capture a Sendable value; capturing the raw
    /// UnsafeMutableRawPointer directly would be a Swift 6 concurrency error.
    /// </summary>
    public static string BuildAsyncClosureHandoffInit(string paramName)
    {
        var handoffVar = GetAsyncClosureHandoffVarName(paramName);
        // The typed @convention(c) startFunc arrives with a per-arity signature. Erase
        // it to a raw pointer here so the Sendable shim has a single shape across all
        // call sites; each adapter casts back to its own signature.
        //
        // ctxOwner wraps contextPtr in an ARC-owned `_SBClosureCtx` box so the C#
        // GCHandle is freed when Swift releases the adapter. The raw
        // contextPtr is still what flows to typedStart — the box only governs the
        // free, so C#-side recovery (GCHandle.FromIntPtr) is unchanged.
        return $"let {handoffVar} = _SBW_AsyncClosureHandoff("
             + $"contextPtr: {paramName}ContextPtr, "
             + $"startFuncPtr: Swift.unsafeBitCast({paramName}StartFunc, to: Swift.UnsafeMutableRawPointer.self), "
             + $"ctxOwner: {ClosureContextHelperEmitter.WrapFunctionName}({paramName}ContextPtr))";
    }

    /// <summary>
    /// The two <c>@_cdecl</c> parameters that carry an async closure parameter named
    /// <paramref name="paramName"/>: the C# state's context pointer and the per-arity
    /// <c>@convention(c)</c> start function <c>(ctx, box, A0_abi, …, successFP, errorFP)</c>. Shared by
    /// the async method wrapper and the constructor wrapper, so both declare exactly the pair the
    /// C# P/Invoke passes (<c>MarshalledType.AsyncThrowingContext</c> + <c>AsyncThrowingStartFunc</c>).
    /// </summary>
    public static string BuildAsyncClosureBridgeParameters(string paramName, ClosureTypeSpec closureSpec, ClosureHandler closureHandler)
    {
        var sigParts = new List<string> { "Swift.UnsafeMutableRawPointer", "Swift.UnsafeMutableRawPointer" };
        foreach (var arg in closureSpec.EachArgument())
            sigParts.Add(closureHandler.GetAsyncThrowingArgSwiftAbiType(arg));
        sigParts.Add("Swift.UnsafeMutableRawPointer");
        sigParts.Add("Swift.UnsafeMutableRawPointer");
        return $"_ {paramName}ContextPtr: Swift.UnsafeMutableRawPointer, "
             + $"_ {paramName}StartFunc: @convention(c) ({string.Join(", ", sigParts)}) -> Swift.Void";
    }

    /// <summary>
    /// The adapter's per-argument info for <paramref name="closureSpec"/>: <c>a0</c>, <c>a1</c>, … with
    /// the Swift signature type, the startFunc ABI type and the category that picks the marshal
    /// expression. Shared by every emitter that builds an adapter with <see cref="BuildAsyncClosureAdapter"/>.
    /// </summary>
    public static List<AsyncClosureArgInfo> BuildAsyncClosureArgInfos(ClosureTypeSpec closureSpec, ClosureHandler closureHandler)
    {
        var closureArgs = closureSpec.EachArgument().ToList();
        var infos = new List<AsyncClosureArgInfo>(closureArgs.Count);
        for (int i = 0; i < closureArgs.Count; i++)
        {
            var arg = closureArgs[i];
            infos.Add(new AsyncClosureArgInfo(
                paramName: $"a{i}",
                swiftSignatureType: SwiftTypeNameHelper.GetSwiftTypeName(arg),
                abiType: closureHandler.GetAsyncThrowingArgSwiftAbiType(arg),
                category: closureHandler.GetAsyncThrowingArgCategory(arg)));
        }
        return infos;
    }

    /// <summary>
    /// Info for a single async-throwing closure arg used when building the Swift
    /// adapter body. Populated from <see cref="ClosureHandler.GetAsyncThrowingArgCategory"/>.
    /// <list type="bullet">
    /// <item><c>ParamName</c>: Swift-side parameter name (<c>a0</c>, <c>a1</c>, …) bound inside the adapter.</item>
    /// <item><c>SwiftSignatureType</c>: type as rendered in the adapter's Swift signature (<c>String</c>, <c>MyClass</c>, <c>Int32</c>).</item>
    /// <item><c>AbiType</c>: type in the <c>@convention(c)</c> startFunc signature (<c>UnsafeMutableRawPointer</c> for reference/string, else primitive).</item>
    /// <item><c>Category</c>: drives the marshalling expression inside <c>withCheckedThrowingContinuation</c>.</item>
    /// </list>
    /// </summary>
    public readonly struct AsyncClosureArgInfo
    {
        public string ParamName { get; }
        public string SwiftSignatureType { get; }
        public string AbiType { get; }
        public ClosureHandler.AsyncThrowingArgCategory Category { get; }

        public AsyncClosureArgInfo(
            string paramName,
            string swiftSignatureType,
            string abiType,
            ClosureHandler.AsyncThrowingArgCategory category)
        {
            ParamName = paramName;
            SwiftSignatureType = swiftSignatureType;
            AbiType = abiType;
            Category = category;
        }
    }

    /// <summary>
    /// Swift block that constructs the <c>adapted_&lt;name&gt;</c> closure inside
    /// <c>Task { }</c>, before the <c>try await &lt;target&gt;</c> line. The
    /// adapter routes Swift's <c>(A0, A1, …) async throws -&gt; T</c> into the C#
    /// start thunk via <c>withCheckedThrowingContinuation</c>. Args are marshalled
    /// synchronously inside the continuation body (primitive: pass-through, String:
    /// nested <c>withUnsafePointer</c>, class: <c>Unmanaged.passUnretained.toOpaque</c>).
    /// </summary>
    /// <param name="indent">Whitespace prefix applied to every emitted line.</param>
    /// <param name="isThrowing">
    /// When false, emits a non-throwing adapter (<c>@Sendable (…) async -&gt; T</c>)
    /// backed by <c>withCheckedContinuation</c> and the NT-suffixed box class.
    /// The Start thunk ABI is still uniform (trailing errorFP slot), but we pass
    /// a sentinel pointer for errorFP — the C# helper never invokes it.
    /// </param>
    public static string BuildAsyncClosureAdapter(
        string paramName,
        string moduleName,
        string swiftReturnType,
        IReadOnlyList<AsyncClosureArgInfo> args,
        string indent,
        bool isThrowing = true)
    {
        var sanitizedModule = SanitizeModuleName(moduleName);
        var hash = EmitterUtility.DeterministicHash8(swiftReturnType);
        var isDataReturn = IsDataReturnType(swiftReturnType);
        var isStringReturn = IsStringReturnType(swiftReturnType);
        var boxClassName = GetAsyncClosureBoxClassName(sanitizedModule, hash, isThrowing, isDataReturn, isStringReturn);
        var symbolRoot = GetAsyncClosureSymbolRoot(sanitizedModule, hash, isThrowing, isDataReturn, isStringReturn);
        var handoffVar = GetAsyncClosureHandoffVarName(paramName);
        var adaptedVar = GetAdaptedClosureVarName(paramName);

        // Per-arity @Sendable closure signature. Zero args -> `()`, otherwise `(A0, A1, …)`.
        var closureParamList = args.Count == 0
            ? "()"
            : "(" + string.Join(", ", args.Select(a => a.SwiftSignatureType)) + ")";
        var closureParamBindings = args.Count == 0
            ? ""
            : "(" + string.Join(", ", args.Select(a => a.ParamName)) + ") in ";

        // Per-arity @convention(c) startFunc ABI type. Args appear BETWEEN (ctx, box)
        // and (successFP, errorFP) to match the C# Start thunk layout.
        var startAbiParams = "Swift.UnsafeMutableRawPointer, Swift.UnsafeMutableRawPointer";
        foreach (var a in args)
            startAbiParams += ", " + a.AbiType;
        startAbiParams += ", Swift.UnsafeMutableRawPointer, Swift.UnsafeMutableRawPointer";

        // Each arg's call-site expression and the set of `withUnsafePointer` nests we
        // need to wrap the final startFunc call in (only Strings need one).
        var argCallExprs = new List<string>();
        var stringNests = new List<AsyncClosureArgInfo>();
        foreach (var a in args)
        {
            switch (a.Category)
            {
                case ClosureHandler.AsyncThrowingArgCategory.Primitive:
                case ClosureHandler.AsyncThrowingArgCategory.Bool:
                    argCallExprs.Add(a.ParamName);
                    break;
                case ClosureHandler.AsyncThrowingArgCategory.SwiftString:
                    stringNests.Add(a);
                    argCallExprs.Add($"Swift.UnsafeMutableRawPointer(mutating: {a.ParamName}Ptr)");
                    break;
                case ClosureHandler.AsyncThrowingArgCategory.SwiftClass:
                case ClosureHandler.AsyncThrowingArgCategory.ObjCClass:
                    argCallExprs.Add($"Swift.Unmanaged.passUnretained({a.ParamName}).toOpaque()");
                    break;
                default:
                    throw new InvalidOperationException(
                        $"AsyncClosureArgInfo '{a.ParamName}' has unsupported category {a.Category}");
            }
        }

        var callArgList = string.Join(", ", argCallExprs);
        var innerIndent = indent + "        ";

        // Emit the innermost call: typedStart(ctx, box, a0_raw, a1_raw, …, successFP, errorFP)
        string callLine;
        if (args.Count == 0)
        {
            callLine = $"{innerIndent}typedStart({handoffVar}.contextPtr, boxPtr, successFP, errorFP)";
        }
        else
        {
            callLine = $"{innerIndent}typedStart({handoffVar}.contextPtr, boxPtr, {callArgList}, successFP, errorFP)";
        }

        // Nest `withUnsafePointer(to: aN) { aNPtr in … }` blocks for each String arg.
        // Outermost first, innermost deepest. The deepest line is the typedStart(…) call.
        string innerBlock = callLine;
        if (stringNests.Count > 0)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < stringNests.Count; i++)
            {
                var openIndent = innerIndent + new string(' ', 4 * i);
                sb.AppendLine($"{openIndent}Swift.withUnsafePointer(to: {stringNests[i].ParamName}) {{ ({stringNests[i].ParamName}Ptr: Swift.UnsafePointer<{stringNests[i].SwiftSignatureType}>) in");
            }
            var deepestIndent = innerIndent + new string(' ', 4 * stringNests.Count);
            sb.AppendLine(args.Count == 0
                ? $"{deepestIndent}typedStart({handoffVar}.contextPtr, boxPtr, successFP, errorFP)"
                : $"{deepestIndent}typedStart({handoffVar}.contextPtr, boxPtr, {callArgList}, successFP, errorFP)");
            for (int i = stringNests.Count - 1; i >= 0; i--)
            {
                var closeIndent = innerIndent + new string(' ', 4 * i);
                sb.AppendLine($"{closeIndent}}}");
            }
            innerBlock = sb.ToString().TrimEnd('\r', '\n');
        }

        // Data and Swift.String returns use a (boxPtr, bytesPtr, length) success ABI
        // (UTF-8 bytes for String, raw bytes for Data). Primitive/class returns use
        // (boxPtr, resultPtr). The typedStart ABI keeps successFP erased as
        // UnsafeMutableRawPointer — only the `as @convention(c) (...)` cast differs.
        var successCastType = (isDataReturn || isStringReturn)
            ? "@convention(c) (Swift.UnsafeMutableRawPointer, Swift.UnsafePointer<Swift.UInt8>, Swift.Int) -> Swift.Void"
            : "@convention(c) (Swift.UnsafeMutableRawPointer, Swift.UnsafeMutableRawPointer) -> Swift.Void";

        if (isThrowing)
        {
            return $$"""
                {{indent}}// Adapter closure for async-throwing closure parameter '{{paramName}}'.
                {{indent}}// Bridges Swift's `{{closureParamList}} async throws -> {{swiftReturnType}}` back into
                {{indent}}// the C# start thunk via a CheckedContinuation owned by the per-T box class.
                {{indent}}let {{adaptedVar}}: @Sendable {{closureParamList}} async throws -> {{swiftReturnType}} = { {{closureParamBindings}}
                {{indent}}    return try await {{SwiftConcurrencyNames.WithCheckedThrowingContinuation}} { (cont: {{SwiftConcurrencyNames.CheckedContinuation}}<{{swiftReturnType}}, Swift.Error>) in
                {{indent}}        let box = {{boxClassName}}(cont)
                {{indent}}        let boxPtr = Swift.Unmanaged.passRetained(box).toOpaque()
                {{indent}}        let successFP = Swift.unsafeBitCast(
                {{indent}}            {{symbolRoot}}_success as
                {{indent}}                {{successCastType}},
                {{indent}}            to: Swift.UnsafeMutableRawPointer.self)
                {{indent}}        let errorFP = Swift.unsafeBitCast(
                {{indent}}            {{symbolRoot}}_error as
                {{indent}}                @convention(c) (Swift.UnsafeMutableRawPointer, Swift.UnsafePointer<Swift.CChar>) -> Swift.Void,
                {{indent}}            to: Swift.UnsafeMutableRawPointer.self)
                {{indent}}        let typedStart = Swift.unsafeBitCast({{handoffVar}}.startFuncPtr,
                {{indent}}            to: (@convention(c) ({{startAbiParams}}) -> Swift.Void).self)
                {{innerBlock}}
                {{indent}}    }
                {{indent}}}
                """;
        }

        // Non-throwing variant: withCheckedContinuation + Never error type. The
        // Start ABI still carries a trailing errorFP slot (uniform typedStart shape) so we pass a sentinel non-null pointer that
        // the C# Start thunk never dereferences.
        return $$"""
            {{indent}}// Adapter closure for non-throwing async closure parameter '{{paramName}}'.
            {{indent}}// Bridges Swift's `{{closureParamList}} async -> {{swiftReturnType}}` back into the C#
            {{indent}}// start thunk via a _Concurrency.CheckedContinuation<_, Swift.Never>. No error channel — the C#
            {{indent}}// helper Environment.FailFasts if the user delegate throws.
            {{indent}}let {{adaptedVar}}: @Sendable {{closureParamList}} async -> {{swiftReturnType}} = { {{closureParamBindings}}
            {{indent}}    return await {{SwiftConcurrencyNames.WithCheckedContinuation}} { (cont: {{SwiftConcurrencyNames.CheckedContinuation}}<{{swiftReturnType}}, Swift.Never>) in
            {{indent}}        let box = {{boxClassName}}(cont)
            {{indent}}        let boxPtr = Swift.Unmanaged.passRetained(box).toOpaque()
            {{indent}}        let successFP = Swift.unsafeBitCast(
            {{indent}}            {{symbolRoot}}_success as
            {{indent}}                @convention(c) (Swift.UnsafeMutableRawPointer, Swift.UnsafeMutableRawPointer) -> Swift.Void,
            {{indent}}            to: Swift.UnsafeMutableRawPointer.self)
            {{indent}}        let errorFP = Swift.UnsafeMutableRawPointer(bitPattern: 1)!
            {{indent}}        let typedStart = Swift.unsafeBitCast({{handoffVar}}.startFuncPtr,
            {{indent}}            to: (@convention(c) ({{startAbiParams}}) -> Swift.Void).self)
            {{innerBlock}}
            {{indent}}    }
            {{indent}}}
            """;
    }

    /// <summary>
    /// Variable name for the adapted Swift closure that substitutes for the
    /// original async-throwing closure arg in the target method call.
    /// </summary>
    public static string GetAdaptedClosureVarName(string paramName) => $"_SBWAdapted_{paramName}";

    private static string GetAsyncClosureHandoffVarName(string paramName) => $"_SBWHandoff_{paramName}";

    private static string GetAsyncClosureBoxClassName(string sanitizedModule, string hash, bool isThrowing, bool isDataReturn, bool isStringReturn)
    {
        if (isDataReturn)
            return $"_SBW_{sanitizedModule}_AsyncBoxData_{hash}";
        if (isStringReturn)
            return $"_SBW_{sanitizedModule}_AsyncBoxString_{hash}";
        return isThrowing
            ? $"_SBW_{sanitizedModule}_AsyncBox_{hash}"
            : $"_SBW_{sanitizedModule}_AsyncBoxNT_{hash}";
    }

    private static string GetAsyncClosureSymbolRoot(string sanitizedModule, string hash, bool isThrowing, bool isDataReturn, bool isStringReturn)
    {
        if (isDataReturn)
            return $"_SBW_{sanitizedModule}_asyncBoxData_{hash}";
        if (isStringReturn)
            return $"_SBW_{sanitizedModule}_asyncBoxString_{hash}";
        return isThrowing
            ? $"_SBW_{sanitizedModule}_asyncBox_{hash}"
            : $"_SBW_{sanitizedModule}_asyncBoxNT_{hash}";
    }

    /// <summary>
    /// Resolves the continuation-box class name and the success/error <c>@_cdecl</c> symbol root for a
    /// given <c>(module, T, isThrowing)</c> triple — the SAME names <see cref="EmitAsyncClosureBoxIfNeeded"/>
    /// emits. Lets a non-closure caller (the S13 Pillar C real-async reverse-dispatch witness, emitted by
    /// <c>EveryProtocolEmitter</c>) reference the shared box symbols its Swift suspend body hands the
    /// continuation to, instead of duplicating the hash/sanitize/shape derivation. The box itself must be
    /// emitted (once) via <see cref="EmitAsyncClosureBoxIfNeeded"/> with the same triple.
    /// </summary>
    public static (string BoxClassName, string SymbolRoot) GetAsyncClosureBoxSymbols(
        string moduleName, string swiftReturnType, bool isThrowing)
    {
        var sanitizedModule = SanitizeModuleName(moduleName);
        var hash = EmitterUtility.DeterministicHash8(swiftReturnType);
        var isDataReturn = IsDataReturnType(swiftReturnType);
        var isStringReturn = IsStringReturnType(swiftReturnType);
        return (
            GetAsyncClosureBoxClassName(sanitizedModule, hash, isThrowing, isDataReturn, isStringReturn),
            GetAsyncClosureSymbolRoot(sanitizedModule, hash, isThrowing, isDataReturn, isStringReturn));
    }

    private static bool IsDataReturnType(string swiftReturnType)
        => swiftReturnType == "Foundation.Data" || swiftReturnType == "Swift.Foundation.Data";

    private static bool IsStringReturnType(string swiftReturnType)
        => swiftReturnType == "Swift.String" || swiftReturnType == "String";

    private static string SanitizeModuleName(string moduleName)
        => moduleName.Replace('.', '_').Replace('-', '_').Replace(' ', '_');
}
