// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// The exception a completion handler's Swift error faults its Task with: the same one a
/// synchronous <c>throws</c> member of the module raises for that error.
/// </summary>
/// <remarks>
/// A throwing member hands its error box to the module's error registry
/// (<see cref="ErrorRegistryHelperEmitter"/>, <c>CreateSyncException</c>), which returns
/// <c>SwiftException&lt;TError&gt;</c> carrying the marshalled error when the box holds a registered
/// error type and the untyped <c>SwiftException</c> otherwise; with no registry it is the untyped
/// <c>SwiftMarshal.CreateSwiftError</c>. Either exception owns one retain of the box
/// (<c>SwiftException.ErrorHandle</c>) and releases it when finalized. A completion handler is
/// handed its error borrowed, for the duration of the call, so the per-module helper this emitter
/// writes takes a retain of its own before building the same exception from it. A Task overload
/// that faulted with a message-only <c>SwiftException</c> instead lost the error's type, payload and
/// handle, so <c>catch (SwiftException&lt;MyError&gt;)</c> matched a synchronous call and never the
/// Task.
/// <para>
/// The helper is a namespace-level class emitted once per module, after every member, so its
/// P/Invokes need no per-type declaration (generic types cannot declare one) and it can name the
/// registry, whose presence is known only for the module as a whole.
/// </para>
/// </remarks>
public static class CompletionErrorExceptionEmitter
{
    /// <summary>
    /// The managed type a completion handler hands its Swift error in: the runtime's
    /// <c>AnyError</c> on a member of the module's own types, the <c>NSError</c> it is bridged to on
    /// an extension of another module's class. The helper declares a reader only for the carriers
    /// its module's overloads use, so a module whose overloads never see an <c>AnyError</c> does not
    /// reference one.
    /// </summary>
    [Flags]
    public enum ErrorCarrier
    {
        /// <summary>No carrier.</summary>
        None = 0,
        /// <summary><c>global::Swift.Foundation.AnyError</c>.</summary>
        AnyError = 1,
        /// <summary><c>global::Foundation.NSError</c>.</summary>
        NSError = 2,
    }

    /// <summary>The per-module helper class name.</summary>
    public static string GetHelperClassName(string moduleName) => $"_SbwCompletionError_{moduleName}";

    /// <summary>
    /// The <c>global::</c> reference a Task overload of <paramref name="moduleName"/> builds its fault
    /// through, recording that the module needs the helper's reader for <paramref name="carrier"/>.
    /// Null when there is no emission context to record it on (unit tests that emit one member in
    /// isolation); the caller then keeps the message-only fault. Call it only for an overload whose
    /// handler reports an error.
    /// </summary>
    public static string? UseHelper(string? moduleName, ModuleEmissionContext? ctx, ErrorCarrier carrier)
    {
        if (moduleName == null || ctx == null)
            return null;
        ctx.CompletionErrorHelperModules[moduleName] =
            (ctx.CompletionErrorHelperModules.TryGetValue(moduleName, out var used) ? used : ErrorCarrier.None) | carrier;
        return $"global::{ctx.ResolvedNamespace ?? moduleName}.{GetHelperClassName(moduleName)}";
    }

    /// <summary>
    /// Emits the helper for <paramref name="moduleName"/> when a member asked for it. Must run after
    /// every member is emitted and with the registry computed, so the registry reference is final.
    /// </summary>
    public static bool EmitCSharpIfNeeded(
        CSharpWriter csWriter, string moduleName, string wrapperLibPath, ModuleEmissionContext ctx)
    {
        if (!ctx.CompletionErrorHelperModules.TryGetValue(moduleName, out var carriers)
            || carriers == ErrorCarrier.None
            || !ctx.CompletionErrorHelperEmitted.Add(moduleName))
            return false;

        var descSymbol = ErrorDescriptionEmitter.GetDescriptionSymbolName(moduleName);
        var releaseSymbol = ErrorDescriptionEmitter.GetReleaseSymbolName(moduleName);
        var registryRef = ErrorRegistryHelperEmitter.GetSyncDispatchHelperReference(moduleName, ctx);
        var build = registryRef != null
            ? $"{registryRef}.CreateSyncException(box, SBW_GetErrorDescription(box), SBW_ReleaseError)"
            : "global::Swift.Runtime.InteropServices.SwiftMarshal.CreateSwiftError("
              + "global::Swift.Runtime.InteropServices.SwiftMarshal.ReadErrorDescription(SBW_GetErrorDescription(box)), box, SBW_ReleaseError)";

        var readers = "";
        if (carriers.HasFlag(ErrorCarrier.AnyError))
            readers += """

                /// <summary>From a Swift <c>any Error</c> the callback holds.</summary>
                internal static global::System.Exception FromBorrowed(global::Swift.Foundation.AnyError error)
                {
                    var exception = FromBorrowedBox(error.Payload0);
                    global::System.GC.KeepAlive(error);
                    return exception;
                }
            """;
        if (carriers.HasFlag(ErrorCarrier.NSError))
            readers += """

                /// <summary>From the <c>NSError</c> a Swift <c>any Error</c> was bridged to.</summary>
                internal static global::System.Exception FromBorrowed(global::Foundation.NSError error)
                {
                    var exception = FromBorrowedBox(error.Handle);
                    global::System.GC.KeepAlive(error);
                    return exception;
                }
            """;
        readers += "\n";

        csWriter.WriteLines($$"""
            /// <summary>
            /// Builds the exception a completion handler's Swift error faults its Task with: the one a
            /// throwing member of <c>{{moduleName}}</c> raises for the same error. The handler lends its
            /// error for the call only, so the exception takes a retain of its own, which it releases
            /// when finalized.
            /// </summary>
            internal static partial class {{GetHelperClassName(moduleName)}}
            {
                [global::System.Runtime.InteropServices.LibraryImport("{{wrapperLibPath}}", EntryPoint = "{{descSymbol}}")]
                private static partial IntPtr SBW_GetErrorDescription(IntPtr error);

                [global::System.Runtime.InteropServices.LibraryImport("{{wrapperLibPath}}", EntryPoint = "{{releaseSymbol}}")]
                private static partial void SBW_ReleaseError(IntPtr error);
            {{readers}}
                private static global::System.Exception FromBorrowedBox(IntPtr borrowedBox)
                {
                    if (borrowedBox == IntPtr.Zero)
                        return new global::Swift.Runtime.SwiftException("Unknown Swift error");
                    var box = global::Swift.Runtime.Arc.UnknownObjectRetain(borrowedBox);
                    return {{build}};
                }
            }

            """);
        return true;
    }
}
