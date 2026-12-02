// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

[assembly: InternalsVisibleTo("Swift.Bindings.Unit.Tests")]

namespace BindingsGeneration
{
    /// <summary>
    /// Bundles all parameters needed by any bridge adapter in the dispatch table.
    /// </summary>
    internal record BridgeEmitterContext(
        CSharpWriter CsWriter,
        SwiftWriter SwiftWriter,
        MethodEnvironment MethodEnv,
        ILogger Logger,
        ModuleEmissionContext? EmissionContext,
        bool HasExistentialArg = false,
        string? FirstExistentialType = null)
    {
        public TypeDecl? ParentDecl => MethodEnv.ParentDecl as TypeDecl;
    }

    /// <summary>
    /// Result of a bridge adapter's TryEmit call.
    /// Non-null means the method was handled (emitted or explicitly skipped).
    /// Null means the method is not eligible for this bridge.
    /// </summary>
    internal record BridgeEmitResult(string BridgeName, string Description, bool WasEmitted = true)
    {
        /// <summary>
        /// The method was handled (skipped/failed bypass) but NOT emitted.
        /// Adapter already called RecordMemberSkipped internally.
        /// </summary>
        public static BridgeEmitResult CreateSkipped() => new("_Skipped", "", WasEmitted: false);
    }

    /// <summary>
    /// Interface for bridge adapters in the method dispatch table.
    /// Each adapter wraps one bridge emitter and guards eligibility.
    /// </summary>
    internal interface IMethodBridgeEmitter
    {
        /// <summary>
        /// Attempts to emit a bridged version of the method.
        /// Returns non-null if the method was handled (emitted or explicitly skipped);
        /// null if the method is not eligible for this bridge.
        /// </summary>
        BridgeEmitResult? TryEmit(BridgeEmitterContext context);
    }

    /// <summary>
    /// Bridge adapter for existential bypass — handles methods with existential type arguments.
    /// Must be first in the dispatch table: existential-blocked methods must be handled/skipped
    /// before any other bridge sees them.
    /// </summary>
    internal sealed class ExistentialBypassBridgeAdapter : IMethodBridgeEmitter
    {
        public BridgeEmitResult? TryEmit(BridgeEmitterContext context)
        {
            if (!context.HasExistentialArg)
                return null;

            var methodDecl = context.MethodEnv.MethodDecl;
            if (BypassReducedSignature.Collides(context, "Existential bypass", out var reducedMethodKey))
            {
                // A sibling holds the reduced form, but a shorter trim may still reach this
                // declaration alone.
                BypassReducedSignature.TryRecoverTrimmedForms(context);
                return BridgeEmitResult.CreateSkipped();
            }

            if (ExistentialBypassEmitter.TryEmitMethodBypass(
                context.CsWriter, context.SwiftWriter, context.MethodEnv, context.Logger))
            {
                BypassReducedSignature.Reserve(context, reducedMethodKey);
                return new BridgeEmitResult("ExistentialBypass",
                    "Existential parameter(s) omitted; Swift defaults used.");
            }

            // A reduced call that would reach a same-named sibling is refused by the bridge loop.
            if (context.MethodEnv.AmbiguousSwiftCallWinner != null)
                return null;

            // The full member is unbindable. Recorded under the declaration's own identity, so a
            // same-named overload keeps a row of its own and a recovery below joins this row only.
            context.Logger.LogWarning(
                $"Skipping method {methodDecl.Name}: bound generic contains unsupported existential type argument '{context.FirstExistentialType}'.");
            ReportCollector.RecordMemberSkipped(
                methodDecl,
                SkipReason.UnsupportedExistential,
                $"Bound generic contains existential type argument '{context.FirstExistentialType}'.");
            BypassReducedSignature.TryRecoverTrimmedForms(context);
            return BridgeEmitResult.CreateSkipped();
        }
    }

    /// <summary>
    /// Bridge adapter for <c>[any Protocol.Type]</c> metatype-array parameters.
    /// Fires before ArraySliceBridgeAdapter so the metatype-array rewrite runs first
    /// on methods that would otherwise look like plain arrays.
    /// </summary>
    internal sealed class MetatypeArrayBridgeAdapter : IMethodBridgeEmitter
    {
        public BridgeEmitResult? TryEmit(BridgeEmitterContext context)
        {
            if (MetatypeArrayBridgeEmitter.TryEmit(
                context.CsWriter, context.SwiftWriter, context.MethodEnv,
                context.Logger, context.EmissionContext))
            {
                return new BridgeEmitResult("MetatypeArrayBridge",
                    "Existential-metatype-array parameter bridged via @_cdecl pointer+count wrapper.");
            }
            return null;
        }
    }

    /// <summary>
    /// Bridge adapter for ArraySlice normalization.
    /// </summary>
    internal sealed class ArraySliceBridgeAdapter : IMethodBridgeEmitter
    {
        public BridgeEmitResult? TryEmit(BridgeEmitterContext context)
        {
            if (ArraySliceNormalizationEmitter.TryEmitNormalizedMethod(
                context.CsWriter, context.SwiftWriter, context.MethodEnv,
                context.Logger, context.EmissionContext))
            {
                return new BridgeEmitResult("ArraySliceNormalization",
                    "ArraySlice parameters normalized to Array via Swift wrapper.");
            }
            return null;
        }
    }

    /// <summary>
    /// Bridge adapter for generic closure bridge — monomorphized Swift wrapper + C# for methods
    /// with generic closure parameters.
    /// </summary>
    internal sealed class GenericClosureBridgeAdapter : IMethodBridgeEmitter
    {
        public BridgeEmitResult? TryEmit(BridgeEmitterContext context)
        {
            if (GenericClosureBridgeEmitter.TryEmit(
                context.CsWriter, context.SwiftWriter, context.MethodEnv,
                context.ParentDecl, ctx: context.EmissionContext))
            {
                return new BridgeEmitResult("GenericClosureBridge",
                    "Generic closure parameter bridged via monomorphized Swift wrapper.");
            }
            return null;
        }
    }

    /// <summary>
    /// Bridge adapter for protocol extension closure bridge.
    /// Must be before MethodClosureBridgeAdapter (invariant #2).
    /// </summary>
    internal sealed class ProtocolExtensionClosureBridgeAdapter : IMethodBridgeEmitter
    {
        public BridgeEmitResult? TryEmit(BridgeEmitterContext context)
        {
            if (ProtocolExtensionClosureBridge.TryEmit(
                context.CsWriter, context.SwiftWriter, context.MethodEnv,
                context.ParentDecl))
            {
                return new BridgeEmitResult("ProtocolExtensionClosureBridge",
                    "Protocol extension closure parameter bridged via @_silgen_name wrapper.");
            }
            return null;
        }
    }

    /// <summary>
    /// Bridge adapter for method closure bridge — handles regular methods with closure parameters
    /// containing bound generic types.
    /// </summary>
    internal sealed class MethodClosureBridgeAdapter : IMethodBridgeEmitter
    {
        public BridgeEmitResult? TryEmit(BridgeEmitterContext context)
        {
            if (MethodClosureBridge.TryEmit(
                context.CsWriter, context.SwiftWriter, context.MethodEnv,
                context.ParentDecl, context.EmissionContext))
            {
                // A member this bridge emits skips the post-processor table, which is where the
                // ordinary path gets its Task overload. An `any Error` callback argument can route a
                // completion handler here (`(Error?)`, `(SomeClass?, Error?)`, `(Result<T, Error>)`),
                // so without this call those handlers had none. The shape is null when the callback
                // hands over a value that does not outlive it, which a Task cannot carry.
                if (MethodClosureBridge.CompletionPrimaryShapeFor(context.MethodEnv) is { } primaryShape)
                    MethodHandler.TryEmitCompletionHandlerOverload(context.CsWriter, context.MethodEnv, primaryShape);
                return new BridgeEmitResult("MethodClosureBridge",
                    "Closure parameter with bound generic args bridged via @_silgen_name wrapper.");
            }
            return null;
        }
    }

    /// <summary>
    /// Bridge adapter for nested closure bridge — two-level trampoline for closure-in-closure params.
    /// </summary>
    internal sealed class NestedClosureBridgeAdapter : IMethodBridgeEmitter
    {
        public BridgeEmitResult? TryEmit(BridgeEmitterContext context)
        {
            if (NestedClosureBridge.TryEmit(
                context.CsWriter, context.SwiftWriter, context.MethodEnv,
                context.ParentDecl, context.EmissionContext))
            {
                return new BridgeEmitResult("NestedClosureBridge",
                    "Nested closure parameter bridged via two-level trampoline.");
            }
            return null;
        }
    }

    /// <summary>
    /// Bridge adapter for method-level generic parameters — uses Swift 5.7+ implicit existential
    /// opening to bridge methods with single protocol-constrained generic type parameters.
    /// </summary>
    internal sealed class MethodGenericBridgeAdapter : IMethodBridgeEmitter
    {
        public BridgeEmitResult? TryEmit(BridgeEmitterContext context)
        {
            if (MethodGenericBridgeEmitter.TryEmit(
                context.CsWriter, context.SwiftWriter, context.MethodEnv,
                context.ParentDecl, ctx: context.EmissionContext))
            {
                return new BridgeEmitResult("MethodGenericBridge",
                    "Method-level generic parameter bridged via existential opening.");
            }
            return null;
        }
    }

    /// <summary>
    /// Async/throws counterpart to <see cref="MethodGenericBridgeAdapter"/>. Must run BEFORE
    /// the sync adapter — both match the same eligibility shape (single class-bound protocol
    /// generic), but the sync emitter is gated by <c>!IsAsync &amp;&amp; !Throws</c> while this
    /// one requires the opposite.
    /// </summary>
    internal sealed class AsyncMethodGenericBridgeAdapter : IMethodBridgeEmitter
    {
        public BridgeEmitResult? TryEmit(BridgeEmitterContext context)
        {
            if (AsyncMethodGenericBridgeEmitter.TryEmit(
                context.CsWriter, context.SwiftWriter, context.MethodEnv,
                context.ParentDecl, ctx: context.EmissionContext))
            {
                return new BridgeEmitResult("AsyncMethodGenericBridge",
                    "Async method-level generic parameter bridged via existential opening.");
            }
            return null;
        }
    }

    /// <summary>
    /// Bridge adapter for Optional&lt;Closure&gt;+default bypass — omits unsupported optional closure
    /// params, letting Swift fill nil. Must be last in the dispatch table (narrowest scope).
    /// </summary>
    internal sealed class OptionalClosureBypassAdapter : IMethodBridgeEmitter
    {
        public BridgeEmitResult? TryEmit(BridgeEmitterContext context)
        {
            if (!ExistentialBypassEmitter.HasOptionalClosureWithDefault(
                context.MethodEnv.MethodDecl, context.MethodEnv.TypeDatabase))
            {
                return null;
            }

            if (BypassReducedSignature.Collides(context, "Optional closure bypass", out var reducedMethodKey))
            {
                BypassReducedSignature.TryRecoverTrimmedForms(context);
                return BridgeEmitResult.CreateSkipped();
            }

            if (ExistentialBypassEmitter.TryEmitMethodBypass(
                context.CsWriter, context.SwiftWriter, context.MethodEnv, context.Logger))
            {
                BypassReducedSignature.Reserve(context, reducedMethodKey);
                return new BridgeEmitResult("OptionalClosureBypass",
                    "Optional closure parameter(s) with defaults omitted; Swift fills nil.");
            }

            // A reduced call that would reach a same-named sibling is refused by the bridge loop.
            if (context.MethodEnv.AmbiguousSwiftCallWinner != null)
                return null;

            // The bypass declined the shape (async, static, a frozen value receiver, a return it does
            // not write). The full member is skipped as itself; a trimmed form that leaves the closure
            // to Swift is recovered through the ordinary pipeline where one binds.
            context.Logger.LogWarning(
                $"Skipping method {context.MethodEnv.MethodDecl.Name}: optional closure params with defaults but bypass not applicable.");
            ReportCollector.RecordMemberSkipped(
                context.MethodEnv.MethodDecl,
                SkipReason.UnsupportedClosure,
                "Optional closure parameter(s) with defaults, but the full member cannot be bound.");
            BypassReducedSignature.TryRecoverTrimmedForms(context);
            return BridgeEmitResult.CreateSkipped();
        }
    }

    /// <summary>
    /// What the two bypass adapters share: the reduced C# signature a bypass would occupy, and the
    /// trimmed-overload recovery of a member the bypass cannot write.
    /// </summary>
    internal static class BypassReducedSignature
    {
        /// <summary>
        /// Whether the bypass's reduced C# signature (the member without the parameters it leaves to
        /// Swift) is already held by an emitted member. A hit records a duplicate-signature skip for
        /// the declaration. <paramref name="reducedMethodKey"/> is the key to reserve once the bypass
        /// emits, or null when there is nothing to reserve.
        /// </summary>
        public static bool Collides(BridgeEmitterContext context, string bypassName, out string? reducedMethodKey)
        {
            reducedMethodKey = null;
            var env = context.MethodEnv;
            var reducedMethodDecl = ExistentialBypassEmitter.BuildReducedMethodDecl(env.MethodDecl, env.TypeDatabase);
            if (reducedMethodDecl == null || env.EmittedProjectedSignatures == null)
                return false;

            // Key under the primary's disambiguated base name so a disambiguated method checks the
            // key it will actually occupy, not the bare one.
            reducedMethodKey = BaseHandler.GetProjectedCSharpMethodKey(
                reducedMethodDecl, env.TypeDatabase, context.Logger, env.SiblingPropertyNames,
                nameOverride: env.DisambiguatedNameInput);
            if (!env.EmittedProjectedSignatures.Contains(reducedMethodKey))
                return false;

            context.Logger.LogDebug(
                $"Skipping method {env.MethodDecl.Name}: {bypassName.ToLowerInvariant()} reduced signature collides: {reducedMethodKey}");
            ReportCollector.RecordMemberSkipped(
                env.MethodDecl,
                SkipReason.DuplicateSignature,
                $"{bypassName} reduced C# signature collides: {reducedMethodKey}");
            return true;
        }

        /// <summary>Reserves the reduced key of a bypass that emitted.</summary>
        public static void Reserve(BridgeEmitterContext context, string? reducedMethodKey)
        {
            if (reducedMethodKey != null)
                context.MethodEnv.EmittedProjectedSignatures?.Add(reducedMethodKey);
        }

        /// <summary>
        /// Emits the trimmed overloads of a member whose full form was refused: each leaves the
        /// defaulted parameters it drops to Swift and goes through the ordinary wrapper, P/Invoke and
        /// result marshalling, so any return, a throwing member and a static one bind as they would
        /// without the dropped parameters. The overload emitter refuses a trim that still carries an
        /// unbindable parameter, plans each shortened Swift call against same-named siblings, and marks
        /// the refused member's row recovered when a trim emits.
        /// </summary>
        public static bool TryRecoverTrimmedForms(BridgeEmitterContext context)
            => DefaultParameterOverloadEmitter.TryEmitRecoveryOverloads(
                context.CsWriter, context.SwiftWriter, context.MethodEnv, context.Logger,
                context.EmissionContext ?? context.MethodEnv.EmissionContext);
    }
}
