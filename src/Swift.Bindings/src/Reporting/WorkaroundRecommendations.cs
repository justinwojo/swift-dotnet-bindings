// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Maps skip reasons to actionable workaround recommendations for the binding report.
/// </summary>
public static class WorkaroundRecommendations
{
    /// <summary>
    /// Returns a human-readable workaround recommendation for the given skip reason,
    /// or null if no specific recommendation is available.
    /// </summary>
    public static string? GetRecommendation(SkipReason reason) => reason switch
    {
        SkipReason.UnsupportedExistential =>
            "Write a Swift wrapper that accepts concrete types or use a simplified constructor.",
        SkipReason.AnyTypeFallback =>
            "Use concrete bound generic types instead of Any where possible.",
        SkipReason.UnsupportedSignature =>
            "Write a Swift wrapper with a simplified signature.",
        SkipReason.AsyncProperty =>
            "Expose the async property as an async method via a Swift wrapper.",
        SkipReason.SwiftUIConstraint =>
            "SwiftUI types are excluded. Use Swift wrappers to bridge SwiftUI functionality.",
        SkipReason.SwiftUIView =>
            "SwiftUI View type detected. Auto-generated bridge files are available in the output directory.",
        SkipReason.CombineFramework =>
            "Combine types are excluded. Use Swift wrappers that convert to async/callback APIs.",
        SkipReason.GenericProtocolConstraint =>
            "Use a Swift wrapper that hides the constrained generic parameter behind a concrete or type-erased type.",
        SkipReason.UnsatisfiedGenericConstraint =>
            "Use a Swift wrapper that constructs the generic type internally.",
        SkipReason.UnsupportedClosure =>
            "Write a Swift wrapper that converts to a supported closure shape.",
        SkipReason.UnsupportedAsyncStream =>
            "Write a Swift wrapper that converts stream elements to a supported type.",
        SkipReason.UnsupportedThrowingAsyncStream =>
            "AsyncThrowingStream is now bound directly (it rethrows through await foreach); no workaround is needed. This reason is retired and should not appear in new reports.",
        SkipReason.DuplicateSignature =>
            "Rename one member via a Swift extension to disambiguate.",
        SkipReason.GenericTypeCallback =>
            "Write a Swift wrapper that avoids closures or async in generic type members.",
        SkipReason.ActorIsolatedAsyncStream =>
            "Custom actor AsyncStream properties cannot be wrapped (requires async dispatch through actor executor). Use a Swift wrapper that accesses the property through actor method dispatch.",
        SkipReason.StaticProtocolMember =>
            "Static protocol members cannot be dispatched through witness tables. Use a Swift wrapper.",
        SkipReason.SynthesizedCodable =>
            "Synthesized Codable members are pruned. Use NSCoding or manual serialization from C#.",
        SkipReason.UnderscorePrefixInternal =>
            "Underscore-prefixed type treated as internal. If this type is needed, write a Swift wrapper that exposes the functionality through a public non-underscored type.",
        SkipReason.MissingHandler =>
            "No handler exists for this declaration kind.",
        SkipReason.UnsupportedType =>
            "Ensure the type is exported in the module's public ABI.",
        SkipReason.AncestorSkipped =>
            "Parent type was skipped; nested declarations are unreachable until the parent is supported.",
        SkipReason.ParentTypeSuppressed =>
            "The type declaring this member is suppressed as a whole, so the member was never reached by a member gate. Act on the declaring type's own skip row — this entry exists so the member is accounted for rather than silently missing from the report.",
        SkipReason.ActorIsolatedConstructor =>
            "Constructor is on a custom global-actor-isolated type. The synchronous @_cdecl wrapper cannot call into the actor's executor. Construct the type from a Swift wrapper that hops to the actor, or expose a nonisolated factory.",
        SkipReason.MissingWrapperSymbol =>
            "A C# P/Invoke was planned against a Swift @_cdecl wrapper symbol that does not exist in the compiled wrapper, so it was suppressed to avoid a runtime DllNotFoundException/EntryPointNotFoundException. Two causes: (1) the symbol was stripped during wrapper compilation (inspect the wrapper post-processor / strip reconciler output); or (2) a wrapper-emit path bailed after the symbol was claimed and the in-band contract gate rolled the member back (a defense-in-depth backstop — the planning-time gates should now catch these before the claim). Inspect the recorded Details for which cause fired.",
        SkipReason.ConstrainedExtensionWrapper =>
            "A method on a generic type could not be exposed through an unconditional conformance wrapper: either an unconstrained extension method collides with a same-name overload on the parent, or the method carries generic constraints narrower than its parent declares (e.g. `extension Mapper where N: ImmutableMappable`). Conditional-conformance wrapper extensions are not yet supported. Call the method on a concrete generic instantiation from a Swift wrapper, or move it onto the parent type without the extra constraint.",
        SkipReason.GenericEnumCaseConstructor =>
            "A generic enum's payload-carrying case constructor needs a per-instantiation @_cdecl wrapper that the generator does not emit for open-generic enum cases. Construct the case from a Swift wrapper on a concrete instantiation, or expose a factory returning the concrete enum.",
        SkipReason.SuppressedProxyMethodBody =>
            "The method body referenced a proxy class whose EveryProtocol conformance was not emitted. Once the proxy can be emitted (add support for the missing requirements), the method body is restored.",
        SkipReason.Pattern2InternalTypeReach =>
            "Member signature exposes a @usableFromInline internal type. Refactor the Swift API to use a public type, or expose the functionality through a public Swift wrapper.",
        SkipReason.ParentModuleInternalNoFallback =>
            "Public async/closure-bearing method or frozen-struct operator on a @usableFromInline internal parent type. Its wrapper must name the internal parent and no direct CallConvSwift fallback exists, so the member is dropped. Move the member onto a public type, or expose it through a public Swift wrapper.",
        SkipReason.IndeterminateStructLayout =>
            "The frozen struct has a stored field that is a generic value-type instantiation (e.g. ClosedRange<Int>, Result<T,E>) whose inline size depends on its type arguments and cannot be derived cross-compile. Write a Swift wrapper that exposes the data through a supported, concretely-sized type.",
        SkipReason.NonCopyableThroughGenericSlot =>
            "The signature wraps a ~Copyable value in a generic slot — an Optional, or another generic type. Optional<T> is itself ~Copyable when T is, so the value would be marshalled through the wrapper's value witness and copied, which for a non-copyable type traps at runtime. Name the ~Copyable type directly instead: a plain borrowing/consuming parameter and a plain return are both supported. If the value genuinely needs to be absent sometimes, expose a Swift wrapper that keeps the optionality on the Swift side — a separate has-value query alongside a non-optional accessor, or a throwing accessor — rather than putting the Optional in the signature. Do not reach for a ~Copyable enum here: an enum has no move-only C# projection at all, so it is refused as a type in its own right.",
        SkipReason.NonCopyableThroughCopyingLane =>
            "The signature routes a ~Copyable value into a lane that can only copy it — a closure argument or result, a tuple element, or a parameter of an async member. A directly named ~Copyable parameter or return is supported because the wrapper borrows or moves it in place; these lanes materialise the value with its copy witness instead, which for a non-copyable type traps at runtime. Take the value out of the closure or tuple and name it directly in the member's own signature, or expose a Swift wrapper whose closure passes a copyable summary (an identifier, a snapshot struct) instead of the resource itself. For the async case, split the member: hand the ~Copyable value to a synchronous entry point and keep the async work on data that outlives it.",
        SkipReason.ProtocolExtensionUncarried =>
            "This member is declared in an extension of a protocol, and the C# type this row names does not carry it: extension members are bound only onto conforming classes and non-frozen structs of this module, from extensions and member shapes the extension path reads, and the protocol's C# interface carries only the requirements. Call it from Swift on a concrete conforming type and expose that call through a Swift wrapper, or move the behaviour into a requirement or a concrete type's own member.",
        SkipReason.NonCopyableWithoutMoveCapableRoute =>
            "The member consumes a ~Copyable value, but its signature also carries a shape that declines the @_cdecl wrapper, leaving the call on Swift's own symbol. The consuming hand-over is carried by a Swift-side move paired with a C#-side consumed mark, and neither exists on that route, so the value's deinit would run in the callee and its value witness would destroy the same storage again on return. Remove whatever else in the signature declines the wrapper (most often a nested frozen struct parameter beside the ~Copyable one — hoist it to a top-level type), or make the parameter borrowing and expose a separate Swift entry point that consumes the value on its own.",
        SkipReason.SkippedTypeReference =>
            "The signature names a type from this module (or one of its dependencies) that the binding does not emit. Nothing about this member is unsupported — find the referenced type's own skip row, which names the real cause, and unblock that; this member returns on its own once the type binds. If the type cannot be bound, expose the same functionality through a Swift wrapper whose signature uses a supported type instead.",
        SkipReason.NonCopyableValueProjection =>
            "The type is ~Copyable and the projection it would get cannot express single ownership. A frozen struct with no reference-bearing stored field becomes a plain by-value C# struct: assignment copies a value Swift permits one owner of, and disposal does not run the Swift deinit. An enum has no move-only projection at all — a payload-free one becomes a plain copyable C# enum, and an associated-value one is constructed and inspected through value-witness copies, which for a non-copyable value trap at runtime. Expose the functionality through a Swift class, or through a ~Copyable struct that carries a reference-bearing stored field — that flavor projects as a payload-backed C# class and its consumed lifetimes are enforced.",
        SkipReason.NetUnavailableType =>
            "The Swift type is auto-bridged but not yet present in the .NET Foundation assembly. Write a Swift wrapper that exposes the data through a supported type (e.g. a plain String).",
        SkipReason.AbsentFrameworkType =>
            "The member references a framework type that no .NET binding visible to the generator declares. Two authorities were consulted, and both are scoped: the loaded type databases (this module's dependencies and the Apple supplement), and the platform reference assembly for the target platform (Microsoft.iOS/macOS/tvOS/MacCatalyst), which is consulted only for namespaces it binds at least one type in — a namespace it binds nothing in is left to name synthesis rather than called absent. Neither authority sees sibling binding packages the consuming project references, so if the type IS declared by a binding package you already reference, this is a generator-side false absence worth reporting. Otherwise: add a binding for the framework that declares the type, or write a Swift wrapper that exposes the data through a supported type.",
        SkipReason.AmbiguousEnumCaseSymbol =>
            "Swift gives cases that share a base name and payload types one symbol in a non-frozen enum, so no client outside the library can build or tell apart the cases. In the library, give the cases distinct base names or payload types that differ, mark the enum @frozen, or add distinctly named static factories and accessors for each case; a wrapper outside the library hits the same shared symbol.",
        SkipReason.AmbiguousSwiftOverloadCall =>
            "The call the wrapper writes would reach a different same-named declaration: either the wrapper must leave some defaulted arguments out, or the member is isolated to an actor, so the binding awaits it, and from that async body Swift prefers a same-named async declaration that accepts the call. Call an overload that passes the distinguishing argument explicitly, or add a Swift wrapper with a unique name that calls this declaration with every argument spelled out.",
        SkipReason.SuppressedProxyMemberDegraded =>
            "This member reverse-dispatches through a protocol whose {Protocol}Proxy conformance could not be synthesized, so a C#-authored conformer cannot be marshalled (a produce getter throws, a consume setter/parameter accepts only Swift-vended values, or a receiver fail-fasts). Consume a Swift-vended conformer, or expose the functionality through a Swift wrapper that avoids requiring C#-side conformance to this protocol.",
        SkipReason.ObjCUnresolvableType =>
            "The ObjC member references a type absent from the ObjC type registry. Register the Apple/ObjC type in objc-type-mappings.json (or bind the framework that declares it) so the member resolves.",
        SkipReason.ObjCUnavailableApi =>
            "The ObjC API is marked unavailable on this platform (NS_UNAVAILABLE / deprecated-unavailable); no binding is emitted by design.",
        SkipReason.ObjCUnsupportedConstruct =>
            "The ObjC construct is not yet supported by the generator. Expose the functionality through a supported ObjC declaration shape.",
        SkipReason.ObjCAccessibilityConflict =>
            "The ObjC member was dropped to resolve a name/accessibility conflict. Rename the conflicting member in the source framework to disambiguate.",
        SkipReason.ObjCDuplicateSignature =>
            "The ObjC member's projected C# signature collides with another member. Rename one selector in the source framework to disambiguate the projected signature.",
        SkipReason.ObjCVariadicFunction =>
            "ObjC variadic functions/methods are not representable as a P/Invoke. Expose a non-variadic wrapper that takes an explicit array or count.",
        SkipReason.ObjCEmptyCategory =>
            "The ObjC category contributed no bindable members, so nothing was emitted; no action needed.",
        SkipReason.ObjCMissingNativeSymbol =>
            "The ObjC declaration has no matching exported native symbol in any linked binary (header-only / static-inline / unexported global); binding it would fail to link.",
        SkipReason.ClangImporterSynthesizedType =>
            "The Swift compiler builds this type inside each client from a C declaration, so the framework has no symbol for it to bind. Use the C declaration it was built from (named in Details) through the module's Objective-C binding; for an Apple framework that is the platform binding.",
        SkipReason.ObjCDuplicateSelector =>
            "Duplicate selectors across the ObjC type hierarchy are flattened to a single member by design; no action needed.",
        SkipReason.ConformanceNotFullyImplementable =>
            "The type still emits, but without this conformance: at least one protocol requirement has no representable C# member on it, so the `: I{Protocol}` entry was dropped rather than emitted with a hole. Details names the first unmet requirement — make that one requirement bindable (a supported signature, a satisfiable constraint, or an unconstrained extension default the validator can see) and regenerate to reveal the next blocker, or expose the protocol-typed usage through a Swift wrapper that takes the concrete type.",
        SkipReason.ConformanceProtocolNotInTypeDatabase =>
            "The type still emits, but without this conformance: the protocol is not in the type database this run loaded, so the generator has nothing to project the `: I{Protocol}` entry from. Details names the declaring module — generate again passing that module's database (`--module-database`, or a `<SwiftFrameworkDependency>` on the binding project) and the conformance comes back. If the protocol genuinely is not bound anywhere, the conformance cannot be surfaced and the type has to be passed as its concrete self.",
        SkipReason.ConformanceProtocolHasAssociatedTypes =>
            "The type still emits and can still be boxed through IExistentialBoxable, but the typed `: I{Protocol}<…>` entry is absent, so it cannot be passed where the closed interface is expected. A protocol with associated types projects to a generic interface, and the base-list entry needs every associated type bound to a concrete type — bind them concretely on the conforming type (`typealias Element = String` rather than leaving it tied to the conformer's own generic parameter), or expose a concrete, non-generic Swift wrapper type for the call site that needs the typed conformance.",
        SkipReason.ProtocolWitnessNotDispatchable =>
            "The member IS declared and still callable on a concrete instance — only calls through a protocol-typed value throw (SB0003). The requirement's shape has no witness-table lowering: a non-blittable parameter or return, a closure parameter, a subscript, or a requirement set that mixes generic and non-generic members. Call it on the concrete type, or add a Swift wrapper requirement whose signature is blittable so the protocol-typed path becomes dispatchable.",
        SkipReason.ProtocolExtensionDefaultUnreachable =>
            "The member IS declared and works for every C# implementation that implements it. Only an implementation that leaves it to the interface loses Swift's protocol-extension default: a void callback then does nothing, and a value-returning member makes the proxy refuse the implementation (NotSupportedException) when it is handed to Swift. Details names the shape that kept the default out of reach — implement the member in C# (reproducing the Swift default where needed), or reshape the protocol so the forwarding type can be built (no subscripts, operators, static or generic requirements, associated types or @objc). The one exception is a member whose Details say its witness never reaches C#: Swift cannot call that member on any C# implementation, implemented or not, so implementing it only gets the implementation past the proxy, and the remedy is to replace the closure in its signature with a protocol-typed delegate object.",
        SkipReason.ObjCOptionalRequirementNotDispatched =>
            "The member IS declared on the interface, as a default member that does nothing, so a C# implementation may omit it — but Swift never calls a C# implementation of an @objc optional requirement, and a call through the interface on a Swift-vended value runs that default rather than Swift's member. Where the callback matters, add a non-optional Swift requirement (or a Swift class that forwards the optional callback to one) and implement that in C#.",
        SkipReason.ActorIsolatedSetter =>
            "Swift lets only code isolated to the actor write this property, so the binding cannot write it. Where the getter binds, it is the async method Get{Name}Async, which awaits the read on the actor. Add an isolated Swift method that sets the property, which binds as an async method.",
        SkipReason.AsyncRequirementCalledSynchronously =>
            "The member IS declared and a C# implementation of it is called, but synchronously: Swift blocks the calling thread until the implementation's Task completes, so an implementation that needs that thread (the main actor, for one) deadlocks, and an exception or cancellation from it ends the process. Details names the shape that keeps the requirement off the asynchronous witness — drop the typed error clause, return the value instead of mutating an inout parameter, or take a copyable parameter, and the requirement suspends and resumes from the task's outcome like every other async requirement.",
        SkipReason.ProtocolProxyVtableEmpty =>
            "The interface still emits, but implementing it in C# has no effect: not one requirement is reverse-dispatchable, so no callback table is registered with Swift (SB0010). This is a statement about the reverse direction only — whether a Swift-vended value can be consumed through the interface is governed by each member's own markers, independently of this row. Details lists each requirement and why its slot could not be filled — make at least one of them dispatchable (most often by replacing a closure parameter with a protocol-typed delegate object, or a method-level generic with a concrete signature) and the interface becomes implementable for that member. Where the Swift API cannot change, take the callback through a concrete Swift class instead of a protocol conformance.",
        SkipReason.PropertyWrapperDeclinedDirectPInvoke =>
            "The property IS emitted, but an accessor that remains on the direct Swift calling convention is listed separately under `DegradedMembers` with `DiagnosticId = DirectSwiftSelfExposure` when its final lowered signature carries untyped SwiftSelf. Read that row's public/accessor/native-call identity and reason before using the member on Mono full-AOT; exposure is allocator/workload dependent and is not by itself an observed crash. A Swift wrapper exposing the operation through a C-callable signature is the consumer workaround.",
        SkipReason.Unknown =>
            "Investigate the specific member in the generator output.",
        _ => null,
    };

    /// <summary>
    /// Returns a short human-readable description of the given skip reason
    /// for console output, or null if no description is available.
    /// </summary>
    public static string? GetDescription(SkipReason reason) => reason switch
    {
        SkipReason.UnsupportedExistential =>
            "protocol-typed parameter/return not yet projected",
        SkipReason.AnyTypeFallback =>
            "type could not be resolved to a concrete projection",
        SkipReason.UnsupportedSignature =>
            "parameter or return type not yet supported",
        SkipReason.AsyncProperty =>
            "async properties require wrapper conversion",
        SkipReason.SwiftUIConstraint =>
            "generic constraint on SwiftUI View type",
        SkipReason.SwiftUIView =>
            "SwiftUI View type (bridge file generated instead)",
        SkipReason.CombineFramework =>
            "Combine framework type excluded",
        SkipReason.GenericProtocolConstraint =>
            "generic or protocol constraint the binding cannot express",
        SkipReason.UnsatisfiedGenericConstraint =>
            "generic constraint could not be satisfied",
        SkipReason.UnsupportedClosure =>
            "closure signature not yet supported",
        SkipReason.UnsupportedAsyncStream =>
            "async stream element type not supported",
        SkipReason.UnsupportedThrowingAsyncStream =>
            "AsyncThrowingStream now bound directly (retired reason)",
        SkipReason.DuplicateSignature =>
            "C# signature collides with another member",
        SkipReason.GenericTypeCallback =>
            "closure or async in generic type member",
        SkipReason.ActorIsolatedAsyncStream =>
            "custom actor AsyncStream property (requires async dispatch)",
        SkipReason.StaticProtocolMember =>
            "static protocol member cannot be dispatched",
        SkipReason.SynthesizedCodable =>
            "synthesized Codable member pruned by design",
        SkipReason.UnderscorePrefixInternal =>
            "underscore-prefixed type treated as internal",
        SkipReason.MissingHandler =>
            "no handler for this declaration kind",
        SkipReason.UnsupportedType =>
            "type not exported in the module's public ABI",
        SkipReason.NonCopyableValueProjection =>
            "~Copyable type has no move-only C# projection (every candidate projection copies the value)",
        SkipReason.SkippedTypeReference =>
            "signature names a type this binding does not emit",
        SkipReason.NonCopyableThroughGenericSlot =>
            "~Copyable value reached through a generic slot (Optional<T> is ~Copyable when T is)",
        SkipReason.NonCopyableWithoutMoveCapableRoute =>
            "consumed ~Copyable value on a call route with no move (the value would be destroyed twice)",
        SkipReason.ProtocolExtensionUncarried =>
            "protocol-extension member with no C# carrier (no conformer here, or a shape the extension path does not inject)",
        SkipReason.NonCopyableThroughCopyingLane =>
            "~Copyable value reached through a closure, tuple element, or async parameter staging buffer (every route there copies)",
        SkipReason.AncestorSkipped =>
            "nested type whose parent was skipped",
        SkipReason.ParentTypeSuppressed =>
            "member of a type that was suppressed as a whole (never reached by a member gate)",
        SkipReason.ActorIsolatedConstructor =>
            "constructor on a custom global-actor-isolated type (synchronous wrapper unsafe)",
        SkipReason.MissingWrapperSymbol =>
            "P/Invoke removed because the Swift wrapper symbol was stripped during wrapper compilation",
        SkipReason.SuppressedProxyMethodBody =>
            "method body removed because it constructed a proxy class whose conformance was suppressed",
        SkipReason.Pattern2InternalTypeReach =>
            "member signature reaches an @usableFromInline internal (or otherwise-suppressed) type",
        SkipReason.ParentModuleInternalNoFallback =>
            "public async/closure/operator member on a @usableFromInline internal parent type with no direct CallConvSwift fallback",
        SkipReason.IndeterminateStructLayout =>
            "frozen struct stored field has an indeterminate cross-compile Buffer layout (generic value-type instantiation)",
        SkipReason.NetUnavailableType =>
            "Foundation type not yet available in .NET",
        SkipReason.AbsentFrameworkType =>
            "framework type has no .NET binding available",
        SkipReason.AmbiguousEnumCaseSymbol =>
            "enum cases differ only by labels, which Swift does not mangle",
        SkipReason.AmbiguousSwiftOverloadCall =>
            "call would resolve to a same-named Swift overload",
        SkipReason.SuppressedProxyMemberDegraded =>
            "reverse-dispatch member degraded (proxy conformance not synthesized): produce-throw / consume-only / fail-fast receiver",
        SkipReason.ObjCUnresolvableType =>
            "ObjC type not in the ObjC type registry",
        SkipReason.ObjCUnavailableApi =>
            "ObjC API unavailable on this platform (by design)",
        SkipReason.ObjCUnsupportedConstruct =>
            "ObjC construct not yet supported",
        SkipReason.ObjCAccessibilityConflict =>
            "ObjC member dropped to resolve a name/accessibility conflict",
        SkipReason.ObjCDuplicateSignature =>
            "ObjC member's projected C# signature collides with another member",
        SkipReason.ObjCVariadicFunction =>
            "ObjC variadic function/method not representable",
        SkipReason.ObjCEmptyCategory =>
            "ObjC category contributed no bindable members",
        SkipReason.ObjCMissingNativeSymbol =>
            "ObjC declaration has no exported native symbol",
        SkipReason.ClangImporterSynthesizedType =>
            "type the Swift compiler synthesizes in each client from a C declaration (nothing exported to bind)",
        SkipReason.ObjCDuplicateSelector =>
            "ObjC duplicate selector flattened by design",
        SkipReason.ConformanceNotFullyImplementable =>
            "conformance dropped — a protocol requirement has no representable C# member on the conforming type",
        SkipReason.ConformanceProtocolNotInTypeDatabase =>
            "conformance dropped — no C# interface for the protocol in the type databases this run loaded (each item says whether another module's database brings it back)",
        SkipReason.ConformanceProtocolHasAssociatedTypes =>
            "conformance dropped — the protocol's associated types are not all bound to concrete types",
        SkipReason.ProtocolWitnessNotDispatchable =>
            "member declared but not dispatchable through a protocol-typed value (witness stub throws)",
        SkipReason.ProtocolExtensionDefaultUnreachable =>
            "Swift's protocol-extension default cannot run for a C# implementation that omits the member — void: no-op, value: refused when wrapped",
        SkipReason.ObjCOptionalRequirementNotDispatched =>
            "@objc optional requirement — Swift never calls a C# implementation of it",
        SkipReason.ActorIsolatedSetter =>
            "setter of an actor-isolated property — only code isolated to the actor can write it",
        SkipReason.AsyncRequirementCalledSynchronously =>
            "async requirement — Swift calls a C# implementation of it synchronously, blocking its thread",
        SkipReason.ProtocolProxyVtableEmpty =>
            "no protocol requirement is reverse-dispatchable — implementing the interface in C# has no effect",
        SkipReason.PropertyWrapperDeclinedDirectPInvoke =>
            "property emitted, but its accessors bind a direct CallConvSwift P/Invoke because the @_cdecl wrapper was declined",
        SkipReason.Unknown =>
            "unclassified skip reason",
        _ => null,
    };
}
