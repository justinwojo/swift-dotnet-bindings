// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Plain-throws → typed-exception bridge — Layer 3 (cascade helper).
///
/// Emits the per-module Swift cascade helper and C# typed-exception dispatcher
/// that consume the registry built by <see cref="ErrorEnumRegistryEmitter"/>:
/// <list type="bullet">
///   <item>Swift <c>_SBW_dispatchSwiftError_{Module}(error:_sbwTask:errorCallback:)</c> —
///         module-level helper that performs the alphabetical-id-ordered <c>as?</c>
///         cascade against every registered error type, packages the matched
///         payload according to its shape (allocated value buffer for value
///         types, retained class-pointer for class-shaped errors), and invokes
///         the 6-param C error callback with the matched id. Falls through with
///         id <c>0</c> when no registered type matches.</item>
///   <item>C# <c>_SbwModuleErrorRegistry_{Module}.CreateException(errorTypeId, errorPtr, errorSize, errorMessage)</c> —
///         namespace-level static helper that consumes the wire id, marshals the
///         typed payload via <see cref="Swift.Runtime.SwiftMarshal"/>
///         (or callers' equivalent), and constructs the matching
///         <c>SwiftException&lt;TError&gt;</c>. id <c>0</c> falls back to untyped
///         <c>SwiftException</c>.</item>
/// </list>
/// Emission is deduped per module via <see cref="ModuleEmissionContext"/>:
/// <see cref="ModuleEmissionContext.ErrorRegistryHelperEmittedSwift"/> and
/// <see cref="ModuleEmissionContext.ErrorRegistryHelperEmittedCSharp"/>.
/// </summary>
/// <remarks>
/// Ownership model: the dispatcher selects one of four shapes
/// per registered error type, mirroring the typed-throws ownership rules in
/// <see cref="WrapperEmitter"/>:
/// <list type="bullet">
///   <item><b>Value-copy</b> (simple enums, plain frozen structs) — Swift
///         allocates a fresh buffer and copies the matched value into it; C#
///         marshals by value and frees the buffer in the per-case
///         <c>finally</c>. <c>MarshalFromSwift</c> does not retain the buffer.</item>
///   <item><b>Buffer-owned-by-SafeHandle</b> (complex enums, non-frozen
///         structs) — Swift allocates a fresh buffer and copies the matched
///         value into it; C# wraps the wire pointer directly into a
///         <c>SwiftSafeHandle</c>. The buffer is freed only in the per-case
///         <c>catch</c> (marshal failure); on success the SafeHandle's
///         finalizer releases it.</item>
///   <item><b>Buffer-copied-needs-VWT-destroy</b> (frozen-with-memory
///         structs, i.e. <c>IsFrozenStructProjectedAsClass</c>) — Swift
///         allocates a fresh buffer and copies the matched value into it; C#'s
///         frozen-struct <c>NewFromPayload</c> does an
///         <c>InitializeWithCopy</c> into a separate <c>NativeMemory.Alloc</c>
///         buffer owned by the SafeHandle, leaving the wire carrier with +1
///         retains on heap fields. The per-case <c>finally</c> calls
///         <c>SwiftMarshal.DestroyWireBufferRetains&lt;T&gt;</c> (releases the
///         retains via VWT <c>Destroy</c>) followed by <c>SBW_Free</c>.</item>
///   <item><b>Class-pointer-direct</b> (Swift classes conforming to Error) —
///         Swift hands a +1 retained class pointer via
///         <c>Unmanaged.passRetained(_:).toOpaque()</c> (no carrier buffer);
///         C# passes that pointer to <c>MarshalFromSwift&lt;T&gt;</c>, whose
///         <c>NewFromPayload</c> takes ownership of the +1 retain. There is
///         nothing to <c>SBW_Free</c> in this shape.</item>
/// </list>
/// The Swift cascade emits per-type code paths so the wire shape matches the
/// C# helper's per-case dispatch — both sides must agree on whether the
/// callback's <c>errorPtr</c> is a buffer-of-bytes or a retained-class-pointer.
/// </remarks>
public static class ErrorRegistryHelperEmitter
{
    /// <summary>
    /// Emits the Swift cascade helper for the current module if not already
    /// emitted. No-op when the module has no registered error types
    /// (<c>ctx.ErrorTypeOrder.Count == 0</c>).
    /// </summary>
    /// <param name="typeDatabase">Drives per-type Swift cascade shape selection
    /// (value-copy buffer vs class-pointer-direct). May be null for legacy / unit-test
    /// callers; the null path defaults every entry to value-copy buffer emit, which is
    /// safe for the simple-enum fixtures unit tests use and never wired without a
    /// real database in production.</param>
    public static bool EmitSwiftCascadeIfNeeded(
        SwiftWriter swiftWriter,
        string moduleName,
        ModuleEmissionContext ctx,
        ITypeDatabase? typeDatabase = null)
    {
        ArgumentNullException.ThrowIfNull(swiftWriter);
        ArgumentNullException.ThrowIfNull(ctx);

        if (ctx.ErrorRegistryHelperEmittedSwift)
            return false;
        if (ctx.ErrorTypeOrder.Count == 0)
            return false;

        ctx.ErrorRegistryHelperEmittedSwift = true;

        var dispatchSymbol = GetSwiftDispatchSymbolName(moduleName);
        var cascadeBody = BuildSwiftCascadeBody(ctx, typeDatabase, indent: "    ", syncTail: false);

        // Per-cast availability lives inside the cascade body via `if #available`
        // (see BuildSwiftCascadeBody). The dispatcher function itself stays
        // unannotated so that callers wrapping APIs with looser availability than
        // the strictest registered error type can still call it — the gated `as?`
        // block is simply skipped at runtime when the OS doesn't meet that type's
        // floor, falling through to the untyped tail.

        // The helper is a regular Swift function (not @_cdecl) because its first
        // parameter is `any Error` — an existential the C ABI cannot represent.
        // It's called directly from generated `} catch { ... }` blocks in the same
        // wrapper file, so module-private visibility is sufficient.
        //
        // The function-pointer parameter `errorCallback` matches the wire format
        // emitted by the C# side: 6 params, all C-representable, Cdecl-callable.
        // Param order mirrors the existing typed-throws shape (errorPtr, errorSize,
        // messagePtr, isCancellation, _sbwTask) with `errorTypeId` appended as the
        // discriminator (id 0 = untyped fallback, > 0 = registry id). _sbwTask is
        // Int64 for parity with the rest of the async wrapper surface, which encodes
        // the GCHandle as Int64 across the @convention(c) boundary. Optional pointers
        // (errorPtr / msgPtr) so cancellation / fallthrough branches can pass nil.
        swiftWriter.WriteLines($$"""
            // Plain-throws → typed-exception cascade dispatcher for {{moduleName}}.
            // Emitted once per module; called from every plain-throws async wrapper's
            // catch block. Performs an alphabetical-by-id cascade of `as?` casts
            // against registered Error-conforming types and invokes the C# callback
            // with a buffer + matched typeId (or a retained class pointer for class
            // -shaped errors), or falls through with id 0 (untyped).
            internal func {{dispatchSymbol}}(
                _ error: any Swift.Error,
                _ _sbwTask: Swift.Int64,
                _ errorCallback: @convention(c) (Swift.UnsafeRawPointer?, Swift.Int, Swift.UnsafePointer<Swift.CChar>?, Swift.Int32, Swift.Int64, Swift.Int32) -> Swift.Void
            ) {
                let _isCancelled: Swift.Int32 = (error is _Concurrency.CancellationError) ? 1 : 0
                let errorMessage = Swift.String(describing: error)
                if _isCancelled != 0 {
                    errorMessage.withCString { _msgPtr in
                        errorCallback(nil, 0, _msgPtr, _isCancelled, _sbwTask, 0)
                    }
                    return
                }
            {{cascadeBody}}
                // Fallthrough: no registered error type matched — untyped fallback.
                errorMessage.withCString { _msgPtr in
                    errorCallback(nil, 0, _msgPtr, 0, _sbwTask, 0)
                }
            }

            """);

        // Synchronous twin of the dispatcher above. A sync throwing member has no
        // continuation to call back into: it hands C# a raw, still-retained error box and
        // returns. This entry point takes that box, reconstitutes the `any Error` from it and
        // runs the SAME registry cascade, but with a synchronous tail — the matched payload is
        // written through an out-pointer and the matched registry id is the return value, so
        // the caller can build the typed exception on its own stack. Returns 0 (leaving the
        // out-pointer nil) when the box holds no registered type, which is the caller's signal
        // to keep the untyped exception.
        var classifySymbol = GetSwiftClassifierSymbolName(moduleName);
        var syncCascadeBody = BuildSwiftCascadeBody(ctx, typeDatabase, indent: "    ", syncTail: true);

        swiftWriter.WriteLines($$"""
            // Plain-throws → typed-exception classifier for {{moduleName}} (synchronous path).
            // Recovers the thrown error from the raw error box, runs the registry cascade, writes
            // the matched payload through `outPayload` and returns its registry id. The box itself
            // is only READ here (takeUnretainedValue) — its reference is still owned by the caller.
            @_cdecl("{{classifySymbol}}")
            public func {{classifySymbol}}(
                _ errorBox: Swift.UnsafeRawPointer,
                _ outPayload: Swift.UnsafeMutablePointer<Swift.UnsafeMutableRawPointer?>
            ) -> Swift.Int32 {
                outPayload.pointee = nil
                guard let error = Swift.Unmanaged<Swift.AnyObject>.fromOpaque(errorBox).takeUnretainedValue() as? Swift.Error else {
                    return 0
                }
            {{syncCascadeBody}}
                // Fallthrough: no registered error type matched — untyped fallback.
                return 0
            }

            """);

        return true;
    }

    /// <summary>
    /// Emits the C# typed-exception dispatcher class for the current module if
    /// not already emitted. Writes a namespace-level <c>internal static class</c>
    /// with a <c>CreateException</c> method that switches on the wire <c>errorTypeId</c>,
    /// marshals the typed payload, and returns the constructed exception. id 0
    /// falls back to untyped <see cref="Swift.Runtime.SwiftException"/>.
    /// </summary>
    /// <param name="typeDatabase">Drives per-id buffer ownership selection. When
    /// available, the dispatch body picks each type's <see cref="ErrorPayloadShape"/>,
    /// the same per-shape contract the sync and async typed-throws paths use.
    /// May be null for legacy callers (tests); when null, all entries default to
    /// value-copy ownership semantics — safe for the simple-enum fixtures unit
    /// tests use, and never wired without a real database in production.</param>
    public static bool EmitCSharpRegistryIfNeeded(
        CSharpWriter csWriter,
        string moduleName,
        string wrapperLibPath,
        ModuleEmissionContext ctx,
        ITypeDatabase? typeDatabase = null)
    {
        ArgumentNullException.ThrowIfNull(csWriter);
        ArgumentNullException.ThrowIfNull(ctx);

        if (ctx.ErrorRegistryHelperEmittedCSharp)
            return false;
        if (ctx.ErrorTypeOrder.Count == 0)
            return false;

        ctx.ErrorRegistryHelperEmittedCSharp = true;

        var helperClassName = GetCSharpHelperClassName(moduleName);
        var freeSymbol = Utf8SliceEmitter.GetFreeSymbolName(moduleName);
        var resolvedNamespace = ctx.ResolvedNamespace ?? moduleName;
        var dispatchBody = BuildCSharpDispatchBody(ctx, typeDatabase, moduleName, resolvedNamespace, indent: "                ", syncTail: false);
        var syncDispatchBody = BuildCSharpDispatchBody(ctx, typeDatabase, moduleName, resolvedNamespace, indent: "                ", syncTail: true);
        var classifySymbol = GetSwiftClassifierSymbolName(moduleName);

        // Per-id ownership: value-copy cases free in their per-case `finally`;
        // buffer-owned-by-SafeHandle cases free only in their per-case `catch` (marshal
        // failure) so a successful marshal hands the buffer to the constructed
        // SafeHandle. Class-pointer-direct cases never free — the wire `errorPtr`
        // IS the class pointer, owned by the resulting SwiftObject. The default
        // branch frees defensively for any unknown id with a non-null buffer (the
        // Swift cascade should never produce that pair, but belt-and-suspenders
        // against future drift). Marshal exceptions surface as bare SwiftException
        // so the consumer still sees the original Swift message.
        csWriter.WriteLines($$"""
            /// <summary>
            /// Plain-throws → typed-exception bridge — module-scoped C# dispatcher
            /// for <c>{{moduleName}}</c>. Wire-format consumer: switches on
            /// <c>errorTypeId</c> to reconstruct the matching <c>SwiftException&lt;TError&gt;</c>
            /// from the Swift-allocated error buffer (or class pointer for class-shaped
            /// errors). id 0 is the untyped fallback.
            /// </summary>
            internal static partial class {{helperClassName}}
            {
                [global::System.Runtime.InteropServices.LibraryImport("{{wrapperLibPath}}", EntryPoint = "{{freeSymbol}}")]
                private static partial void SBW_Free(IntPtr ptr);

                internal static global::System.Exception CreateException(
                    int errorTypeId,
                    IntPtr errorPtr,
                    nint errorSize,
                    string errorMessage)
                {
                    // Untyped fallback path: Swift dispatcher passes id 0 with nil pointer.
                    if (errorTypeId == 0)
                        return new global::Swift.Runtime.SwiftException(errorMessage);

                    global::System.Exception result;
                    try
                    {
                        switch (errorTypeId)
                        {
            {{dispatchBody}}
                            default:
                                // Unknown id with a real buffer: free defensively, fall back to untyped.
                                if (errorPtr != IntPtr.Zero)
                                    SBW_Free(errorPtr);
                                result = new global::Swift.Runtime.SwiftException(errorMessage);
                                break;
                        }
                    }
                    catch (global::System.Exception marshalEx)
                    {
                        // Per-case catch / finally already freed (or transferred) the buffer.
                        // Surface the marshal failure as bare SwiftException so the consumer
                        // still sees the Swift error message; the typed payload is unrecoverable.
                        result = new global::Swift.Runtime.SwiftException(
                            $"{errorMessage} (typed marshal failed for id {errorTypeId}: {marshalEx.Message})");
                    }
                    return result;
                }

                [global::System.Runtime.InteropServices.LibraryImport("{{wrapperLibPath}}", EntryPoint = "{{classifySymbol}}")]
                private static partial int SBW_ClassifySwiftError(IntPtr errorBox, out IntPtr payloadPtr);

                /// <summary>
                /// Synchronous counterpart of <c>CreateException</c>. A sync throwing member hands over
                /// the live (still-retained) Swift error box; this classifies it against the same
                /// registry and returns either <c>SwiftException&lt;TError&gt;</c> with the marshalled
                /// payload or the untyped <c>SwiftException</c>. Either way the returned exception owns
                /// the box and releases it exactly once, on finalization — the classification P/Invoke
                /// runs strictly before the exception exists, so the caller's <c>throw</c> is still
                /// P/Invoke-free.
                /// </summary>
                internal static global::System.Exception CreateSyncException(
                    IntPtr errorBox,
                    IntPtr descPtr,
                    global::System.Action<IntPtr> releaseError)
                {
                    var errorMessage = global::Swift.Runtime.InteropServices.SwiftMarshal.ReadErrorDescription(descPtr);
                    var errorTypeId = SBW_ClassifySwiftError(errorBox, out var errorPtr);
                    if (errorTypeId == 0)
                        return global::Swift.Runtime.InteropServices.SwiftMarshal.CreateSwiftError(errorMessage, errorBox, releaseError);

                    global::System.Exception result;
                    try
                    {
                        switch (errorTypeId)
                        {
            {{syncDispatchBody}}
                            default:
                                // Unknown id with a real buffer: free defensively, fall back to untyped.
                                if (errorPtr != IntPtr.Zero)
                                    SBW_Free(errorPtr);
                                result = global::Swift.Runtime.InteropServices.SwiftMarshal.CreateSwiftError(errorMessage, errorBox, releaseError);
                                break;
                        }
                    }
                    catch (global::System.Exception marshalEx)
                    {
                        // Per-case catch / finally already freed (or transferred) the payload buffer.
                        // Surface the marshal failure as an untyped exception that still carries the
                        // Swift message and the live box.
                        result = global::Swift.Runtime.InteropServices.SwiftMarshal.CreateSwiftError(
                            $"{errorMessage} (typed marshal failed for id {errorTypeId}: {marshalEx.Message})",
                            errorBox,
                            releaseError);
                    }
                    return result;
                }
            }

            """);

        return true;
    }

    /// <summary>Per-module Swift cascade-dispatch symbol name.</summary>
    public static string GetSwiftDispatchSymbolName(string moduleName) =>
        $"_SBW_dispatchSwiftError_{moduleName}";

    /// <summary>
    /// Per-module Swift symbol for the synchronous classifier — the <c>@_cdecl</c> entry point a
    /// sync throwing member's generated error check calls to learn which registered error type the
    /// raw error box holds.
    /// </summary>
    public static string GetSwiftClassifierSymbolName(string moduleName) =>
        $"SBW_ClassifySwiftError_{moduleName}";

    /// <summary>
    /// The <c>global::</c> reference a sync throwing member should dispatch its error through, or
    /// null when there is nothing to dispatch to and the member must keep the untyped path. Null is
    /// returned when the module registered no error types, when no registry was computed, and when
    /// the member belongs to a different module than the one whose helper class is being emitted.
    /// </summary>
    public static string? GetSyncDispatchHelperReference(string? memberModuleName, ModuleEmissionContext? ctx)
    {
        if (memberModuleName == null || ctx == null)
            return null;
        if (ctx.ErrorTypeOrder.Count == 0)
            return null;
        if (!string.Equals(ctx.ErrorRegistryModuleName, memberModuleName, StringComparison.Ordinal))
            return null;
        return GetFullyQualifiedHelperReference(memberModuleName, ctx.ResolvedNamespace);
    }

    /// <summary>Per-module C# helper class name (namespace-level static).</summary>
    public static string GetCSharpHelperClassName(string moduleName) =>
        $"_SbwModuleErrorRegistry_{moduleName}";

    /// <summary>
    /// Fully-qualified <c>global::</c> reference to the per-module error-registry helper
    /// class for use in cross-references emitted from async cascade error callbacks. The
    /// helper class symbol always derives from the Swift module name (so it stays distinct
    /// per Swift module across NamespacePattern remaps), but its containing C# namespace
    /// is the resolved namespace — null <paramref name="resolvedNamespace"/> falls back to
    /// the identity case where the Swift module name is also the C# namespace.
    /// </summary>
    public static string GetFullyQualifiedHelperReference(string moduleName, string? resolvedNamespace)
    {
        var ns = resolvedNamespace ?? moduleName;
        return $"global::{ns}.{GetCSharpHelperClassName(moduleName)}";
    }

    /// <summary>
    /// Per-type cascade payload shape. Distinguishes:
    /// <list type="bullet">
    ///   <item><see cref="ValueCopy"/> — simple enum / plain frozen struct;
    ///         marshal copies bytes by value, free in <c>finally</c>.</item>
    ///   <item><see cref="BufferOwnedBySafeHandle"/> — complex enum or
    ///         non-frozen struct; <c>NewFromPayload</c> wraps the wire buffer
    ///         directly into a <c>SwiftSafeHandle</c>, which owns the carrier
    ///         after a successful marshal (free only on marshal failure).</item>
    ///   <item><see cref="BufferCopiedNeedsVwtDestroy"/> — frozen-with-memory
    ///         struct (<c>IsFrozenStructProjectedAsClass</c>);
    ///         <c>NewFromPayload</c> copies the payload into a fresh
    ///         <c>NativeMemory.Alloc</c> buffer via <c>InitializeWithCopy</c>,
    ///         leaving the source carrier with <c>+1</c> retains on its heap
    ///         fields. The original carrier needs both VWT <c>Destroy</c> (to
    ///         release those retains) and <c>SBW_Free</c> (to free the carrier
    ///         allocation) on every successful marshal.</item>
    ///   <item><see cref="ClassPointerDirect"/> — Swift class conforming to
    ///         <c>Error</c>; wire is a +1 retained class pointer (no carrier
    ///         buffer); <c>NewFromPayload</c> takes ownership of the retain.</item>
    ///   <item><see cref="ObjCObjectDirect"/> — a platform Objective-C class (<c>NSError</c>);
    ///         the wire is the +1 retained object, which the platform binding's peer adopts.</item>
    /// </list>
    /// </summary>
    internal enum ErrorPayloadShape
    {
        ValueCopy,
        BufferOwnedBySafeHandle,
        BufferCopiedNeedsVwtDestroy,
        ClassPointerDirect,
        ObjCObjectDirect,
    }

    /// <summary>
    /// Builds the Swift `if #available(...)` predicate matching this type's own
    /// availability annotations, or returns null when the type carries no
    /// annotations (always-available — no gate needed). The predicate covers each
    /// platform the type explicitly opts into; platforms not listed are unrestricted
    /// per Swift's <c>*</c> wildcard. Per-cast gating (vs. function-level) lets the
    /// dispatcher remain callable from looser-availability wrappers in the same
    /// module — the runtime simply skips a stricter type's `as?` block when the OS
    /// floor isn't met, falling through to the untyped tail.
    /// </summary>
    private static string? BuildSwiftAvailableCondition(IReadOnlyList<AvailabilityAnnotation>? annotations)
    {
        var keys = WrapperEmitterHelpers.CollectStrictestAvailabilityKeys(annotations);
        if (keys.Count == 0)
            return null;

        var parts = new List<string>(keys.Count + 1);
        foreach (var key in keys)
            parts.Add(key);
        parts.Add("*");
        return $"#available({string.Join(", ", parts)})";
    }

    /// <summary>
    /// Builds the Swift `#if` compile-time condition that excludes platforms the
    /// type is annotated as unavailable on (e.g. <c>@available(macOS, unavailable)</c>).
    /// Returns null when the type carries no platform-specific unavailable annotations.
    /// Unlike <c>if #available(...)</c> (a runtime check), `#if !os(...)` is required
    /// here because Swift's per-platform `unavailable` makes the type itself
    /// unreferenceable on that target — the cascade body would fail to compile if
    /// the cast block were left in. Unconditional <c>@available(*, unavailable)</c>
    /// is suppressed at parse time (see <c>SwiftABIParser.IsTypeUnavailableFromSwiftInterface</c>),
    /// so it never reaches the registry.
    /// </summary>
    private static string? BuildSwiftUnavailablePlatformGuard(IReadOnlyList<AvailabilityAnnotation>? annotations)
    {
        if (annotations == null || annotations.Count == 0)
            return null;

        var conditions = new List<string>();
        foreach (var ann in annotations)
        {
            if (!ann.IsUnconditionallyUnavailable) continue;
            // Platform == null + IsUnconditionallyUnavailable is the global form
            // (`@available(*, unavailable)`), which the parser already suppresses
            // upstream of registration. Skip defensively.
            if (ann.Platform == null) continue;
            var swiftCondition = MapPlatformToSwiftOsCondition(ann.Platform);
            if (swiftCondition == null) continue;
            var negated = $"!{swiftCondition}";
            if (!conditions.Contains(negated))
                conditions.Add(negated);
        }
        if (conditions.Count == 0)
            return null;
        return string.Join(" && ", conditions);
    }

    /// <summary>
    /// Maps a swiftinterface @available platform name to the Swift compile-time
    /// condition that identifies that target. Unknown platforms return null and
    /// fall through to no compile-time guard — the runtime <c>if #available</c>
    /// path then handles them correctly for known-version-floor cases.
    /// </summary>
    private static string? MapPlatformToSwiftOsCondition(string platform)
    {
        return platform switch
        {
            "iOS" => "os(iOS)",
            "macOS" => "os(macOS)",
            "tvOS" => "os(tvOS)",
            "watchOS" => "os(watchOS)",
            "visionOS" => "os(visionOS)",
            "macCatalyst" => "targetEnvironment(macCatalyst)",
            _ => null,
        };
    }

    /// <summary>
    /// Builds the shared registry cascade. <paramref name="syncTail"/> selects what a matched arm
    /// does with the payload: the async tail invokes the 6-param error callback and returns, the
    /// sync tail writes the payload through the out-pointer and returns the matched id. Everything
    /// upstream of the tail — cast order, shape classification, availability gating, unavailable
    /// platform guards — is shared so the two paths cannot drift.
    /// </summary>
    private static string BuildSwiftCascadeBody(ModuleEmissionContext ctx, ITypeDatabase? typeDatabase, string indent, bool syncTail)
    {
        var sb = new System.Text.StringBuilder();
        var idx = 0;
        foreach (var swiftTypeName in ctx.ErrorTypeOrder)
        {
            idx++;
            var shape = ClassifyShape(swiftTypeName, typeDatabase);
            var availability = ctx.GetErrorTypeAvailability(swiftTypeName);
            var availabilityCondition = BuildSwiftAvailableCondition(availability);
            var unavailableGuard = BuildSwiftUnavailablePlatformGuard(availability);

            // Per-platform `@available(<plat>, unavailable)` requires a compile-time
            // exclusion: the Swift type itself is unreferenceable on that target, so
            // the cast block must be `#if`-guarded out — `if #available` is a runtime
            // check and won't help. Stack `#if`/`#endif` around the per-cast block
            // when one or more platform-specific unavailable annotations are present.
            if (unavailableGuard != null)
                sb.AppendLine($"{indent}#if {unavailableGuard}");

            // When the type carries `@available`, gate its cast block with
            // `if #available(...)` so the dispatcher function itself stays
            // unannotated and callable from looser-availability wrappers.
            // Without an annotation we still need the `if let` test, so we emit
            // a single combined `if #available(...), let _typed = error as? T`
            // when both apply, and just `if let _typed = error as? T` otherwise.
            string conditionLine;
            if (availabilityCondition != null)
                conditionLine = $"if {availabilityCondition}, let _typed = error as? {swiftTypeName} {{";
            else
                conditionLine = $"if let _typed = error as? {swiftTypeName} {{";

            sb.AppendLine($"{indent}{conditionLine}");
            if (PayloadIsObject(shape))
            {
                // Class-shaped error: hand a +1 retained class pointer directly.
                // No carrier buffer is allocated; the wire `errorPtr` IS the class
                // pointer. C# `MarshalFromSwift<T>` then routes through `NewFromPayload`,
                // which constructs the SwiftObject taking ownership of the +1 retain.
                // Wire `errorSize` is unused in this shape — pass 0.
                sb.AppendLine($"{indent}    let _ptr = Swift.Unmanaged.passRetained(_typed as Swift.AnyObject).toOpaque()");
                if (syncTail)
                {
                    sb.AppendLine($"{indent}    outPayload.pointee = _ptr");
                    sb.AppendLine($"{indent}    return {idx}");
                }
                else
                {
                    sb.AppendLine($"{indent}    errorMessage.withCString {{ _msgPtr in");
                    sb.AppendLine($"{indent}        errorCallback(Swift.UnsafeRawPointer(_ptr), 0, _msgPtr, 0, _sbwTask, {idx})");
                    sb.AppendLine($"{indent}    }}");
                    sb.AppendLine($"{indent}    return");
                }
            }
            else
            {
                // Value-types and SafeHandle-owned types: allocate a fresh buffer and
                // value-witness-table-aware copy the matched value into it. C# marshals
                // by value (free in finally) or wraps into a SafeHandle (free only on
                // exception) per the per-case dispatch shape on the C# side.
                sb.AppendLine($"{indent}    let _size = Swift.MemoryLayout<{swiftTypeName}>.size");
                sb.AppendLine($"{indent}    let _align = Swift.MemoryLayout<{swiftTypeName}>.alignment");
                sb.AppendLine($"{indent}    let _buf = Swift.UnsafeMutableRawPointer.allocate(byteCount: Swift.max(_size, 1), alignment: _align)");
                sb.AppendLine($"{indent}    _buf.initializeMemory(as: {swiftTypeName}.self, repeating: _typed, count: 1)");
                if (syncTail)
                {
                    sb.AppendLine($"{indent}    outPayload.pointee = _buf");
                    sb.AppendLine($"{indent}    return {idx}");
                }
                else
                {
                    sb.AppendLine($"{indent}    errorMessage.withCString {{ _msgPtr in");
                    sb.AppendLine($"{indent}        errorCallback(Swift.UnsafeRawPointer(_buf), Swift.Int(Swift.Int64(_size)), _msgPtr, 0, _sbwTask, {idx})");
                    sb.AppendLine($"{indent}    }}");
                    sb.AppendLine($"{indent}    return");
                }
            }
            sb.AppendLine($"{indent}}}");
            if (unavailableGuard != null)
                sb.AppendLine($"{indent}#endif");
        }
        return sb.ToString().TrimEnd();
    }

    private static string BuildCSharpDispatchBody(ModuleEmissionContext ctx, ITypeDatabase? typeDatabase, string moduleName, string resolvedNamespace, string indent, bool syncTail)
    {
        // Map each Swift module-qualified name to its C# fully-qualified name, remapping
        // the leading Swift module prefix to the resolved C# namespace. Under the default
        // {Module} pattern these match (e.g. WeatherKit.WeatherError → global::WeatherKit.WeatherError);
        // when a project sets <NamespacePattern> to something else (StoreKit2's csproj maps
        // module StoreKit → namespace StoreKit2), the prefix substitution preserves the
        // resolved namespace (StoreKit.SKError → global::StoreKit2.SKError). Nested error
        // types in a class/struct may need further adjustment in a follow-up (the C# nested-type
        // path can diverge from the Swift module-qualified form).
        var sb = new System.Text.StringBuilder();
        var idx = 0;
        foreach (var swiftTypeName in ctx.ErrorTypeOrder)
        {
            idx++;
            var csharpQualifiedName = ToCSharpFullyQualifiedName(swiftTypeName, moduleName, resolvedNamespace);
            var shape = ClassifyShape(swiftTypeName, typeDatabase);
            // A type with an OS floor (or an unavailable platform) carries the matching platform
            // attributes in C#, so naming it here draws CA1416. The Swift cascade produces this id
            // only inside its `#available` / `#if` gate, so the case runs only where the type exists.
            var availability = ctx.GetErrorTypeAvailability(swiftTypeName);
            var gated = BuildSwiftAvailableCondition(availability) != null
                || BuildSwiftUnavailablePlatformGuard(availability) != null;

            if (gated)
                sb.AppendLine("#pragma warning disable CA1416 // reached only where the Swift cascade's availability gate passed");
            sb.AppendLine($"{indent}case {idx}:");
            sb.AppendLine($"{indent}{{");
            // Per-case ownership pattern mirrors WrapperEmitter.Async.cs's typed-throws emit.
            // - ValueCopy: free in `finally` (marshal copies bytes; buffer is owned by us).
            // - BufferOwnedBySafeHandle: free only in `catch` (successful marshal hands
            //   buffer ownership to the constructed SafeHandle).
            // - BufferCopiedNeedsVwtDestroy: VWT-destroy + free in `finally`. The frozen
            //   `NewFromPayload` does an InitializeWithCopy into a fresh NativeMemory buffer
            //   and wraps the COPY in the SafeHandle, so the original wire carrier still
            //   holds +1 retains on heap fields. Without the destroy those retains leak;
            //   without the free the carrier allocation leaks. (The free symbol matches the
            //   Swift wrapper's `UnsafeMutableRawPointer.allocate` because SBW_Free is
            //   `ptr?.deallocate()` on the same allocator.)
            // - ClassPointerDirect: never `SBW_Free` — wire `errorPtr` is the +1 retained
            //   class pointer (no carrier buffer). On successful marshal, `MarshalFromSwift`'s
            //   `NewFromPayload` constructs a `SwiftClassHandle` that takes ownership of the
            //   +1; the SafeHandle's release path balances the retain. On marshal failure we
            //   must release the +1 ourselves — otherwise the retain leaks via the outer
            //   fallback `catch`.
            sb.AppendLine($"{indent}    {csharpQualifiedName} _typed;");
            sb.AppendLine($"{indent}    try");
            sb.AppendLine($"{indent}    {{");
            sb.AppendLine($"{indent}        _typed = {PayloadMarshalExpression(shape, csharpQualifiedName, "errorPtr")};");
            sb.AppendLine($"{indent}    }}");
            sb.AppendLine($"{indent}    {PayloadCleanupClause(shape, csharpQualifiedName, "errorPtr", "SBW_Free")}");
            // The sync arm also hands the live error box to the exception, so a typed sync throw has
            // the same ErrorHandle parity — and the same release-exactly-once-on-finalization
            // ownership — as the untyped one. The async arm has no box to hand over: its wire
            // callback already ran past the Swift `catch` that owned it.
            if (syncTail)
                sb.AppendLine($"{indent}    result = global::Swift.Runtime.InteropServices.SwiftMarshal.CreateSwiftError<{csharpQualifiedName}>(_typed, errorMessage, errorBox, releaseError);");
            else
                sb.AppendLine($"{indent}    result = new global::Swift.Runtime.SwiftException<{csharpQualifiedName}>(_typed, errorMessage);");
            sb.AppendLine($"{indent}    break;");
            sb.AppendLine($"{indent}}}");
            if (gated)
                sb.AppendLine("#pragma warning restore CA1416");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Layer 5 per-id buffer ownership selector, shared with the sync and async
    /// typed-throws paths so the cascade dispatcher stays in lockstep with them:
    /// <list type="bullet">
    ///   <item>Class types → <see cref="ErrorPayloadShape.ClassPointerDirect"/>:
    ///         Swift's <c>NewFromPayload(handle)</c> for a generated class wrapper
    ///         expects the raw class pointer, not a buffer holding it. Class-shaped
    ///         errors hand a +1 retained class pointer over the wire instead of an
    ///         allocated value buffer.</item>
    ///   <item>Platform Objective-C classes → <see cref="ErrorPayloadShape.ObjCObjectDirect"/>:
    ///         the same +1 retained object, adopted by the platform binding's peer and
    ///         released as an Objective-C object if marshalling fails.</item>
    ///   <item>Complex enums, non-frozen structs →
    ///         <see cref="ErrorPayloadShape.BufferOwnedBySafeHandle"/>: the
    ///         generated <c>NewFromPayloadCore</c> wraps the supplied IntPtr in a
    ///         <c>SwiftSafeHandle</c>, so on successful marshal the SafeHandle owns
    ///         the wire buffer; freeing here would double-free with its finalizer.</item>
    ///   <item>Frozen-with-memory structs (<c>IsFrozenStructProjectedAsClass</c>) →
    ///         <see cref="ErrorPayloadShape.BufferCopiedNeedsVwtDestroy"/>: the
    ///         frozen-struct <c>NewFromPayload</c> does an
    ///         <c>InitializeWithCopy</c> into a fresh <c>NativeMemory.Alloc</c>
    ///         buffer (owned by the constructed SafeHandle), leaving the original
    ///         wire carrier with +1 retains on heap fields. Free both the retains
    ///         (VWT <c>Destroy</c>) and the carrier (<c>SBW_Free</c>) in
    ///         <c>finally</c>.</item>
    ///   <item>Everything else (simple enums, plain frozen structs) →
    ///         <see cref="ErrorPayloadShape.ValueCopy"/>: <c>MarshalFromSwift</c>
    ///         reads bytes by value; the buffer is owned by us and freed in
    ///         <c>finally</c>.</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// When <paramref name="typeDatabase"/> is null (legacy / unit-test callers
    /// that don't have a TypeDatabase), the answer defaults to
    /// <see cref="ErrorPayloadShape.ValueCopy"/>. Production callers always
    /// pass a non-null database; the null path is only reached by simple-enum
    /// unit fixtures whose marshal is genuinely value-copy.
    /// </remarks>
    private static ErrorPayloadShape ClassifyShape(string moduleQualifiedName, ITypeDatabase? typeDatabase)
    {
        if (typeDatabase is null)
            return ErrorPayloadShape.ValueCopy;
        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName(moduleQualifiedName);
        if (!typeDatabase.TryGetTypeRecord(swiftTypeName, out var record))
            return ErrorPayloadShape.ValueCopy;
        return ClassifyPayloadShape(record);
    }

    /// <summary>
    /// The wire shape of an error payload of this type, shared by the cascade dispatcher and the
    /// synchronous typed-throws extractor so the Swift side that fills the wire and the C# side
    /// that releases it agree.
    /// </summary>
    internal static ErrorPayloadShape ClassifyPayloadShape(TypeRecord record)
    {
        if (record.Kind == TypeRecordKind.Class)
            return MarshallingHelpers.IsObjCBridged(record)
                ? ErrorPayloadShape.ObjCObjectDirect
                : ErrorPayloadShape.ClassPointerDirect;
        bool isFrozenStructAsClass = record.Kind == TypeRecordKind.Struct &&
            MarshallingHelpers.IsFrozenStructProjectedAsClass(record);
        if (isFrozenStructAsClass)
            return ErrorPayloadShape.BufferCopiedNeedsVwtDestroy;
        bool isComplexEnum = record.Kind == TypeRecordKind.Enum &&
            !record.Flags.HasFlag(TypeRecordFlags.SimpleEnum);
        bool isNonFrozenStruct = record.Kind == TypeRecordKind.Struct &&
            !MarshallingHelpers.IsTypeFrozen(record);
        if (isComplexEnum || isNonFrozenStruct)
            return ErrorPayloadShape.BufferOwnedBySafeHandle;
        return ErrorPayloadShape.ValueCopy;
    }

    /// <summary>
    /// The <c>catch</c> / <c>finally</c> clause that follows <c>MarshalFromSwift</c> of an error
    /// payload, releasing exactly what the payload's shape left on the wire: a by-value buffer
    /// always; an adopted buffer only when the marshal fails; a copied-from buffer's retains and
    /// allocation always; a retained Swift object only when the marshal fails; a retained
    /// Objective-C object always, since the platform peer takes its own reference. Both object
    /// shapes release through <c>swift_unknownObjectRelease</c>, which is right for a native Swift
    /// object and for an <c>NSObject</c>-rooted one alike.
    /// </summary>
    internal static string PayloadCleanupClause(ErrorPayloadShape shape, string csharpType, string pointer, string freeFunction)
        => shape switch
        {
            ErrorPayloadShape.ValueCopy =>
                $"finally {{ if ({pointer} != IntPtr.Zero) {freeFunction}({pointer}); }}",
            ErrorPayloadShape.BufferOwnedBySafeHandle =>
                $"catch {{ if ({pointer} != IntPtr.Zero) {freeFunction}({pointer}); throw; }}",
            ErrorPayloadShape.BufferCopiedNeedsVwtDestroy =>
                $"finally {{ if ({pointer} != IntPtr.Zero) {{ global::Swift.Runtime.InteropServices.SwiftMarshal.DestroyWireBufferRetains<{csharpType}>({pointer}); {freeFunction}({pointer}); }} }}",
            ErrorPayloadShape.ObjCObjectDirect =>
                $"finally {{ if ({pointer} != IntPtr.Zero) global::Swift.Runtime.Arc.UnknownObjectRelease({pointer}); }}",
            _ => // ClassPointerDirect
                $"catch {{ if ({pointer} != IntPtr.Zero) global::Swift.Runtime.Arc.UnknownObjectRelease({pointer}); throw; }}",
        };

    /// <summary>
    /// The expression that turns an error payload of this shape into its C# value. A platform
    /// Objective-C object becomes the platform binding's own peer, which takes its own reference
    /// (the wire's retain is released after, whether the lookup succeeds or throws); every other
    /// shape goes through <c>MarshalFromSwift</c>.
    /// </summary>
    internal static string PayloadMarshalExpression(ErrorPayloadShape shape, string csharpType, string pointer)
        => shape == ErrorPayloadShape.ObjCObjectDirect
            ? $"global::Swift.Runtime.InteropServices.SwiftMarshal.ObjCNativeFromPayload<{csharpType}>({pointer}, owns: false)!"
            : $"({csharpType})global::Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwift<{csharpType}>({pointer})";

    /// <summary>True when the payload is a retained object rather than a buffer: nothing to free.</summary>
    internal static bool PayloadIsObject(ErrorPayloadShape shape)
        => shape is ErrorPayloadShape.ClassPointerDirect or ErrorPayloadShape.ObjCObjectDirect;

    /// <summary>
    /// Maps a Swift module-qualified name (e.g. <c>StoreKit.SKError</c>) to its C#
    /// fully-qualified form, substituting the leading Swift module prefix with the
    /// resolved C# namespace. When the names match (identity pattern), this is a
    /// straight <c>global::</c> prefix. When they differ (<c>NamespacePattern</c>
    /// remap), only the module-prefix segment is rewritten so nested-type paths
    /// are preserved verbatim.
    /// </summary>
    internal static string ToCSharpFullyQualifiedName(string swiftModuleQualifiedName, string moduleName, string resolvedNamespace)
    {
        if (string.Equals(moduleName, resolvedNamespace, StringComparison.Ordinal))
            return $"global::{swiftModuleQualifiedName}";

        var prefix = moduleName + ".";
        if (swiftModuleQualifiedName.StartsWith(prefix, StringComparison.Ordinal))
            return $"global::{resolvedNamespace}.{swiftModuleQualifiedName.AsSpan(prefix.Length).ToString()}";

        // Types from foreign modules (cross-module error registration) keep their
        // own module prefix — this path is reserved for a follow-up. Today the
        // registry is scoped to the current module per ErrorEnumRegistryEmitter.Precompute.
        return $"global::{swiftModuleQualifiedName}";
    }
}
