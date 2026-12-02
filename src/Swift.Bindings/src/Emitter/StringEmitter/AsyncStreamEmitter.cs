// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Emits Swift <c>AsyncSequence</c> properties (<c>AsyncStream</c>, <c>AsyncThrowingStream</c> and
/// the other sequences <see cref="AsyncStreamHandler"/> admits) as <c>IAsyncEnumerable&lt;T&gt;</c>
/// that pull one element per <c>MoveNextAsync</c>.
/// </summary>
/// <remarks>
/// <para>The property getter crosses into nothing: it returns a
/// <c>Swift.SwiftPullAsyncStream&lt;T&gt;</c> that holds the calls below. Each enumeration opens a
/// Swift iterator over a fresh read of the property through the per-property open wrapper
/// (<see cref="EmitSwiftWrapper"/>), and each <c>MoveNextAsync</c> runs one step through the
/// module's shared pull wrapper (<see cref="EmitPullInfrastructureIfNeeded"/>). Swift keeps what a
/// slow consumer has not asked for under the sequence's own buffering policy.</para>
///
/// <para>Bindings generated before this design start a Swift producer in the getter that pushes
/// every element into an unbounded managed channel (<c>Swift.SwiftAsyncStream&lt;T&gt;</c>). That
/// runtime type stays for them; nothing generated now uses it.</para>
/// </remarks>
public static class AsyncStreamEmitter
{
    /// <summary>The C# name of the per-type P/Invoke to the module's pull step wrapper.</summary>
    internal const string PullNextPInvokeName = "SBW_StreamPullNext";

    /// <summary>The module's pull step wrapper symbol.</summary>
    public static string GetPullNextSymbolName(string moduleName) => $"SBW_StreamPullNext_{moduleName}";

    /// <summary>
    /// Emits, once per module, the Swift iterator box every stream property's open wrapper returns
    /// and the <c>@_cdecl</c> step wrapper that pulls one element from it.
    /// </summary>
    /// <remarks>
    /// A step is one Swift task, registered under the step's cancel key in the shared cancellation
    /// registry (<see cref="CancellationTaskEmitter"/>, which this requires) so a cancelled
    /// <c>MoveNextAsync</c> cancels the <c>next()</c> it is waiting for. The task runs exactly one of
    /// the three callbacks: the element (borrowed for the call), the end of the sequence, or the
    /// error <c>next()</c> threw. The managed side frees the step's handle in whichever one runs.
    /// The box retains the iterator; the task holds its own reference to the box, so releasing the
    /// managed handle during a step cannot free the iterator under it.
    /// </remarks>
    public static bool EmitPullInfrastructureIfNeeded(SwiftWriter swiftWriter, string moduleName, ModuleEmissionContext emissionContext)
    {
        if (emissionContext.StreamPullInfrastructureEmitted)
            return false;

        var task = SwiftConcurrencyNames.Task;
        swiftWriter.WriteLines($$"""
            // Pull-based enumeration of AsyncSequence properties: one element per managed MoveNextAsync.
            private class _SBWStreamPull: @unchecked Swift.Sendable {
                func next(_ deliver: (Swift.UnsafeRawPointer) -> Swift.Void) async throws -> Swift.Bool {
                    Swift.fatalError("abstract")
                }
            }

            private final class _SBWStreamPullOf<Source: _Concurrency.AsyncSequence>: _SBWStreamPull, @unchecked Swift.Sendable {
                // Read lazily, inside the first step, so the read runs where the property's isolation
                // allows and a stream nobody enumerates is never created.
                private var source: (() async -> Source)?
                private var iterator: Source.AsyncIterator?

                init(_ source: @escaping () async -> Source) {
                    self.source = source
                }

                override func next(_ deliver: (Swift.UnsafeRawPointer) -> Swift.Void) async throws -> Swift.Bool {
                    if let source = self.source {
                        self.source = nil
                        iterator = await source().makeAsyncIterator()
                    }
                    guard iterator != nil else { return false }
                    do {
                        guard let element = try await iterator!.next() else {
                            iterator = nil
                            return false
                        }
                        Swift.withUnsafePointer(to: element) { deliver(Swift.UnsafeRawPointer($0)) }
                        return true
                    } catch {
                        iterator = nil
                        throw error
                    }
                }
            }

            private func _sbwOpenStreamPull<Source: _Concurrency.AsyncSequence>(_ source: @escaping () async -> Source) -> Swift.UnsafeMutableRawPointer {
                Swift.Unmanaged<_SBWStreamPull>.passRetained(_SBWStreamPullOf(source)).toOpaque()
            }

            @_cdecl("{{GetPullNextSymbolName(moduleName)}}")
            public func _sbw_streamPullNext(
                _ box: Swift.UnsafeMutableRawPointer,
                _ elementCallback: @convention(c) (Swift.UnsafeRawPointer, Swift.Int64) -> Swift.Void,
                _ endCallback: @convention(c) (Swift.Int64) -> Swift.Void,
                _ errorCallback: @convention(c) (Swift.Int64, Swift.UnsafePointer<Swift.CChar>) -> Swift.Void,
                _ cancelKey: Swift.Int64,
                _ context: Swift.Int64
            ) {
                let pull = Swift.Unmanaged<_SBWStreamPull>.fromOpaque(box).takeUnretainedValue()
                let _sbwEntry = _SBWTaskEntry()
                _sbwRegisterTask(cancelKey, _sbwEntry)
                let _sbwTask = {{task}} {
                    defer { _sbwUnregisterTask(cancelKey) }
                    do {
                        let delivered = try await pull.next { elementCallback($0, context) }
                        if !delivered { endCallback(context) }
                    } catch {
                        let _sbwErr = "\(error)"
                        _sbwErr.withCString { errorCallback(context, $0) }
                    }
                }
                if _sbwAssignTask(_sbwEntry, _sbwTask) { _sbwTask.cancel() }
            }

            """);
        emissionContext.StreamPullInfrastructureEmitted = true;
        return true;
    }

    /// <summary>
    /// Emits the per-property <c>[UnmanagedCallersOnly]</c> element callback. It completes the step
    /// its context names with a copy of the element Swift lent for the call.
    /// </summary>
    /// <remarks>
    /// Callbacks cannot be generic, so each property carries one bound to its element type; the end
    /// and error callbacks carry no element and are the runtime's own.
    /// <c>SwiftPullAsyncStream&lt;T&gt;.DeliverElement</c> completes the step with any marshalling
    /// failure rather than throwing; the FailFast guard only keeps a defect from unwinding into Swift.
    /// </remarks>
    public static void EmitElementCallback(
        CSharpWriter csWriter,
        PropertyDecl propertyDecl,
        AsyncStreamHandler asyncStreamHandler,
        string callbackName)
    {
        // The stored element type keeps SwiftArray<T> etc. so the element copy can read the Swift
        // payload; the public IAsyncEnumerable<T> reaches the boundary projection by covariance.
        var elementType = asyncStreamHandler.GetCSharpInternalChannelElementType(propertyDecl.SwiftTypeSpec);

        csWriter.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
        csWriter.WriteLine($"private static unsafe void {callbackName}_OnElement(void* elementPtr, long context)");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        UcoGuardEmitter.EmitOpen(csWriter);
        csWriter.WriteLine($"global::Swift.SwiftPullAsyncStream<{elementType}>.DeliverElement(context, new IntPtr(elementPtr));");
        UcoGuardEmitter.EmitClose(csWriter, UcoGuardEmitter.UcoFaultPolicy.FailFast);
        csWriter.Indent--;
        csWriter.WriteLine("}");
    }

    /// <summary>
    /// Emits the P/Invoke to the property's open wrapper (<see cref="EmitSwiftWrapper"/>), which
    /// returns a retained Swift iterator box.
    /// </summary>
    public static void EmitPInvokeDeclaration(
        CSharpWriter csWriter,
        string swiftWrapperName,
        string libraryPath,
        bool isStatic)
    {
        var paramList = isStatic ? "" : "void* self";
        csWriter.WriteLines($$"""
            [global::System.Runtime.InteropServices.LibraryImport("{{libraryPath}}", EntryPoint = "{{swiftWrapperName}}")]
            private static unsafe partial IntPtr PInvoke_{{swiftWrapperName}}({{paramList}});
            """);
    }

    /// <summary>
    /// Emits the per-type P/Invoke to the module's pull step wrapper. The parameter order matches
    /// <c>_sbw_streamPullNext</c> in <see cref="EmitPullInfrastructureIfNeeded"/>.
    /// </summary>
    public static void EmitPullNextPInvokeDeclaration(CSharpWriter csWriter, string moduleName, string libraryPath)
    {
        csWriter.WriteLines($$"""
            [global::System.Runtime.InteropServices.LibraryImport("{{libraryPath}}", EntryPoint = "{{GetPullNextSymbolName(moduleName)}}")]
            private static unsafe partial void {{PullNextPInvokeName}}(IntPtr box, delegate* unmanaged[Cdecl]<void*, long, void> elementCallback, delegate* unmanaged[Cdecl]<long, void> endCallback, delegate* unmanaged[Cdecl]<long, byte*, void> errorCallback, long cancelKey, long context);
            """);
    }

    /// <summary>
    /// Emits the property's <c>@_cdecl</c> open wrapper: it boxes a closure that reads the property,
    /// so the read happens in the first pull step and under the property's isolation.
    /// </summary>
    /// <remarks>
    /// A main-actor property is read in a <c>@MainActor</c> closure and an actor-isolated one with
    /// <c>await</c>; the wrapper itself only builds the box, so it is callable from any thread. The
    /// closure holds the receiver strongly, as the enumeration needs it until the iterator goes.
    /// </remarks>
    public static void EmitSwiftWrapper(
        SwiftWriter swiftWriter,
        PropertyDecl propertyDecl,
        string swiftWrapperName,
        string parentTypeName)
    {
        var isStatic = propertyDecl.IsStatic;
        var selfAccess = isStatic ? parentTypeName : "__self";
        // Two-pass isolation policy, pass 2: MemberEmissionValidator.GetPropertySkipReason (AsyncStream
        // branch) decided the property is emittable; this decides how the read reaches the actor. An
        // actor-isolated read needs `await` (a nonisolated one must not have it: "no async operations"),
        // and a main-actor read runs in a @MainActor closure, whose access also needs `await` because
        // Unmanaged strips isolation from the reference. Update both passes together.
        bool isOnCustomActor = (propertyDecl.ParentDecl as ClassDecl)?.IsActor == true;
        bool needsMainActor = WrapperValidation.NeedsMainActorAnnotation(
            propertyDecl.ParentDecl, propertyDecl.IsMainActorIsolated);
        bool needsActorAwait = (isOnCustomActor && !propertyDecl.IsNonisolated) || needsMainActor;
        var awaitPrefix = needsActorAwait ? "await " : "";
        var closureOpen = needsMainActor ? "{ @MainActor in " : "{ ";
        var propAccess = NameProvider.EscapeSwiftKeyword(propertyDecl.GetSwiftName());

        // @_cdecl wrappers are top-level functions and don't inherit enclosing type availability.
        var availability = WrapperEmitterHelpers.MergeAvailability(propertyDecl.AvailabilityAnnotations, propertyDecl.ParentDecl);
        WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, availability);

        var lines = new List<string>
        {
            $"@_cdecl(\"{swiftWrapperName}\")",
            isStatic
                ? $"public func {swiftWrapperName}() -> Swift.UnsafeMutableRawPointer {{"
                : $"public func {swiftWrapperName}(_ self_: Swift.UnsafeMutableRawPointer) -> Swift.UnsafeMutableRawPointer {{",
        };
        if (!isStatic)
            lines.Add($"    let __self = Swift.Unmanaged<{parentTypeName}>.fromOpaque(self_).takeUnretainedValue()");
        lines.Add($"    return _sbwOpenStreamPull {closureOpen}{awaitPrefix}{selfAccess}.{propAccess} }}");
        lines.Add("}");

        swiftWriter.WriteLines(string.Join("\n", lines));
    }

    /// <summary>
    /// Emits the C# property getter. It allocates the stream object and nothing else; the Swift
    /// calls run when an enumeration starts and steps.
    /// </summary>
    /// <param name="csWriter">The C# writer.</param>
    /// <param name="propertyDecl">The property declaration.</param>
    /// <param name="asyncStreamHandler">The AsyncStream handler.</param>
    /// <param name="swiftWrapperName">The property's open wrapper symbol.</param>
    /// <param name="callbackName">The element callback name prefix.</param>
    /// <param name="containingType">Optional containing type, for collision detection (CS0542).</param>
    /// <param name="propertyRenames">Optional property renames for nested-type collision resolution.</param>
    public static void EmitPropertyGetter(
        CSharpWriter csWriter,
        PropertyDecl propertyDecl,
        AsyncStreamHandler asyncStreamHandler,
        string swiftWrapperName,
        string callbackName,
        TypeDecl? containingType = null,
        Dictionary<string, string>? propertyRenames = null)
    {
        // Public element type: Swift collection containers become the .NET read-only abstractions.
        // The stream stores the Swift container type, which the public IAsyncEnumerable<T> reaches by
        // IAsyncEnumerable<out T> covariance (SwiftArray<T> : IReadOnlyList<T>, and so on).
        var publicElementType = asyncStreamHandler.GetCSharpElementType(propertyDecl.SwiftTypeSpec);
        var channelElementType = asyncStreamHandler.GetCSharpInternalChannelElementType(propertyDecl.SwiftTypeSpec);
        var isStatic = propertyDecl.IsStatic;
        var staticModifier = isStatic ? "static " : "";
        var baseName = NameProvider.GetPropertyName(propertyDecl, containingType);
        var propertyName = NameProvider.GetFinalMemberName(baseName, propertyRenames);
        // An AsyncStream property stays a property on the C# surface, so its settled name belongs
        // in the rename ledger like any other. Stamped here because this is where the name is decided.
        propertyDecl.MarkEmittedCSharpName(propertyName);
        var classParent = propertyDecl.ParentDecl as ClassDecl;
        var selfExpr = classParent != null
            ? (classParent.IsObjCRooted ? LiveHandleExpressions.ObjCSelf() : LiveHandleExpressions.SafeHandle("_handle"))
            : LiveHandleExpressions.SafeHandle("_payload");
        // The open lambda reads the receiver off this wrapper's own handle when an enumeration
        // starts; the wrapper is held until the open call has returned, after which the Swift box
        // holds the receiver itself.
        var openBody = isStatic
            ? $"PInvoke_{swiftWrapperName}()"
            : $"{{ var __box = PInvoke_{swiftWrapperName}((void*){selfExpr}); {LiveHandleExpressions.ArgumentKeepAlive("this")} return __box; }}";
        var openLambda = isStatic ? $"static () => {openBody}" : $"() => {openBody}";

        csWriter.WriteLines($$"""
            public {{staticModifier}}IAsyncEnumerable<{{publicElementType}}> {{propertyName}}
            {
                get
                {
                    unsafe
                    {
                        return new global::Swift.SwiftPullAsyncStream<{{channelElementType}}>(
                            {{openLambda}},
                            static (__box, __cancelKey, __context) => {{PullNextPInvokeName}}(__box, &{{callbackName}}_OnElement, global::Swift.SwiftPullAsyncStream.EndCallback, global::Swift.SwiftPullAsyncStream.ErrorCallback, __cancelKey, __context),
                            static __k => SBW_CancelTask(__k),
                            static __k => SBW_UnregisterTask(__k));
                    }
                }
            }
            """);
    }
}
