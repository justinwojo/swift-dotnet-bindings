// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Custom Global Actor Pattern
//
// A class annotated with a custom @globalActor (e.g., @<Library>Actor) inherits the
// global actor's isolation on every member — including its inits. Swift 6 rejects a
// synchronous @_cdecl wrapper that calls such an init: there is no compiler-supported
// way to enter @<Actor> global-actor isolation from a nonisolated context. The
// `<Actor>.shared.assumeIsolated { _ in init() }` form propagates *instance*-actor
// isolation, which Swift treats as a different domain from the @<Actor> *global-actor*
// isolation the init requires, so the wrapper would fail to compile. A direct
// CallConvSwift call from C# to the Swift-native `cfC` allocating init also crashes
// on NativeAOT — the metatype lands in x20 but the actor isolation contract isn't
// established across the foreign-runtime boundary.
//
// Instead, the binding generator emits the constructor as a static async factory:
// `public static Task<T> CreateAsync(...)`. The Swift wrapper becomes
// `Task { let result = try await Type.init(...) }` — the implicit actor hop at the
// `await` lands the init on the actor's executor. The synchronous `new T(...)`
// projection remains skipped under SWIFTBIND022; the async factory is additive.
//
// The C# side never crosses the actor boundary directly — it only invokes a `@_cdecl`
// wrapper symbol and receives a Cdecl callback when the Task completes. That keeps
// the design NativeAOT-safe (prior approaches that used CallConvSwift directly to the
// actor-isolated init compiled and passed on Mono/sim but crashed on device).

/// A custom global actor declared with the @globalActor attribute. The serial executor
/// delegates to MainActor so the Swift-native init lands on the actor's executor when
/// the C# caller is on the main thread — the only context the runtime test app
/// guarantees.
@globalActor
public actor BindingsTestGlobalActor {
    public static let shared = BindingsTestGlobalActor()

    public nonisolated var unownedExecutor: UnownedSerialExecutor {
        MainActor.sharedUnownedExecutor
    }
}

/// A class isolated to the custom global actor with default-parameter init. The init
/// reaches C# as `static Task<GlobalActorIsolatedClass> CreateAsync(string, int)` —
/// the Swift wrapper schedules a `Task { try await GlobalActorIsolatedClass.init(...) }`
/// and the implicit actor hop at the await lands the init on the actor's executor.
/// `describe()` exercises an actor-isolated method on the same type, which the binding
/// surfaces as an async method as well.
@BindingsTestGlobalActor
public class GlobalActorIsolatedClass {
    public let label: String
    public let count: Int32

    public init(label: String = "default", count: Int32 = 0) {
        self.label = label
        self.count = count
    }

    public func describe() -> String {
        return "\(label):\(count)"
    }
}

/// Throwing init on a custom-global-actor-isolated class. Same async-factory pipeline
/// as `GlobalActorIsolatedClass`: the C# binding surfaces it as
/// `static Task<GlobalActorIsolatedThrowingClass> CreateAsync(int value, bool failIf)`,
/// and a Swift-side throw surfaces in C# as a faulted Task whose exception message
/// carries the Swift `String(describing: error)` text.
@BindingsTestGlobalActor
public class GlobalActorIsolatedThrowingClass {
    public let value: Int32

    public init(value: Int32 = 0, failIf negative: Bool = false) throws {
        if negative && value < 0 {
            throw NSError(domain: "GlobalActorIsolatedThrowingClass", code: -1,
                          userInfo: [NSLocalizedDescriptionKey: "negative value rejected"])
        }
        self.value = value
    }
}

/// Configuration struct used as a non-C#-mappable default. The default expression
/// `GlobalActorConfig()` calls a Swift initializer — C# can't express that as an inline
/// parameter default, so the binding generator has to emit a trimmed `CreateAsync`
/// overload that lets Swift apply the default at the call site. Marked Sendable so it
/// can be passed across the actor isolation boundary in Swift 6.
public struct GlobalActorConfig: Sendable {
    public let depth: Int32
    public init(depth: Int32 = 7) {
        self.depth = depth
    }
}

/// Custom-global-actor-isolated class whose init has a non-C#-mappable default
/// (`config: GlobalActorConfig = GlobalActorConfig()`). Validates that the
/// default-parameter overload pipeline emits trimmed `CreateAsync` overloads for
/// actor-isolated async constructors when the trailing defaults can't fold into inline
/// C# parameter defaults. The class stores `config.depth` as a primitive so the test
/// can read back which default was applied without round-tripping the struct through
/// the boundary.
@BindingsTestGlobalActor
public class GlobalActorIsolatedDefaultArgClass {
    public let label: String
    public let depth: Int32

    public init(label: String, config: GlobalActorConfig = GlobalActorConfig()) {
        self.label = label
        self.depth = config.depth
    }
}

// MARK: - `nonisolated public init` on a custom-global-actor class
//
// `nonisolated` opts a member out of the parent's actor isolation domain. A
// `nonisolated public init` is callable from any thread without an actor hop,
// because Swift's type checker has already statically verified the body is
// non-isolation-dependent. The generator must therefore emit a synchronous
// @_cdecl wrapper for it (gate 6b in WrapperValidation honors `IsNonisolated`)
// rather than routing it through the async-factory pipeline.
//
// Consumer impact: custom-global-actor classes with `nonisolated public init`
// constructors are unreachable from C# without honoring the opt-out — the binding
// generator emits zero synchronous constructors and construction fails at the
// call site. These fixtures lock the gate-6b bypass in permanently.

/// Minimal `nonisolated public init` on a custom-global-actor class. The init
/// reaches C# as a regular synchronous `new NonisolatedInitOnCustomActor(...)`
/// constructor, NOT as `static Task<T> CreateAsync(...)`, because the explicit
/// `nonisolated` modifier opts the init out of the @BindingsTestGlobalActor
/// isolation domain. The stored `let label` is `nonisolated` so it can be read
/// from any thread (BitwiseCopyable + immutable = trivially Sendable-safe).
@BindingsTestGlobalActor
public final class NonisolatedInitOnCustomActor: Sendable {
    public nonisolated let label: String

    public nonisolated init(label: String) {
        self.label = label
    }

    public nonisolated init() {
        self.label = "default"
    }
}

/// Sendable class-bound delegate protocol for the harder fixture below —
/// a class-bound protocol the host type accepts as `(any Delegate)?` in its
/// init. Uses the same `describe()` name as `Describable` so the EveryProtocol
/// "conforms to all" fixture lands the witness body in only one of the two
/// sibling extensions and the other must inherit it via Swift cross-extension
/// lookup. Pinning this pattern in the fixture keeps the strip-time
/// cross-extension preservation honest.
public protocol NonisolatedInitDelegate: AnyObject, Sendable {
    func describe() -> String
}

/// Configuration struct with a non-C#-mappable default expression
/// (`NonisolatedInitConfig()` — a Swift initializer call). A regression in
/// default-arg trimming or struct-marshalling on a `nonisolated` init surfaces
/// here.
public struct NonisolatedInitConfig: Sendable {
    public let depth: Int32
    public init(depth: Int32 = 11) {
        self.depth = depth
    }
}

/// `nonisolated` init on a custom-global-actor class taking a non-trivial
/// configuration struct (with a Swift-side default) AND an optional existential
/// delegate (with default `nil`). This is the exact pattern that motivated the
/// gate-6b nonisolated bypass; pinning it in the BindingTests suite keeps that
/// regression covered without depending on a third-party validation library.
///
/// Stored properties intentionally project primitives (`depth: Int32`,
/// `delegateDescription: String`) instead of holding the delegate reference, so
/// the runtime test can assert state without round-tripping a protocol proxy
/// across the actor boundary.
@BindingsTestGlobalActor
public final class PipelineLikeNonisolatedInit: Sendable {
    public nonisolated let depth: Int32
    public nonisolated let delegateDescription: String

    public nonisolated init(
        configuration: NonisolatedInitConfig = NonisolatedInitConfig(),
        delegate: (any NonisolatedInitDelegate)? = nil
    ) {
        self.depth = configuration.depth
        self.delegateDescription = delegate?.describe() ?? "none"
    }
}

// MARK: - Stored properties on a globally-isolated parent

// Swift makes a stored `let` of a Sendable type implicitly nonisolated only inside the module
// that declares it. From any other module, the generated wrapper included, reading ANY stored
// property here — `let` included — takes an `await`, at every strict-concurrency level and in
// both language modes. Immutability, and the Sendability of the property's type, do not move
// that line.
//
// So every getter below binds as an async method that reads on the actor's executor, never as a
// direct synchronous call to Swift's own accessor, which would race the actor's writes. Only
// isolated code can write `mutableCount`, so its setter has no binding and is reported.
// `stableTag` and `stableDepth` cover the immutable half; `mutableCount`, `doubledCount` and
// `privatelySet` cover the mutable, computed and getter-only-from-outside halves — the last being
// the shape that reads identically to a `let` from another module.
@BindingsTestGlobalActor
public class GlobalActorStorageBoundary {
    public let stableTag: String
    public let stableDepth: Int32

    public var mutableCount: Int32 = 0
    public var doubledCount: Int32 { mutableCount * 2 }
    public private(set) var privatelySet: Int32 = 41

    public init(stableTag: String = "boundary", stableDepth: Int32 = 3) {
        self.stableTag = stableTag
        self.stableDepth = stableDepth
    }

    public func bumpPrivatelySet() {
        privatelySet += 1
    }
}

// A protocol whose property requirement is isolated to the global actor, and a class on that actor
// that satisfies it with its own isolated property. The class reads the property only through an
// async getter, so it cannot keep a C# interface that declares the synchronous property: the
// conformance is dropped and reported, and the class still binds with the async getter.
public protocol GlobalActorCountReporting {
    @BindingsTestGlobalActor var isolatedReportCount: Int32 { get }
}

@BindingsTestGlobalActor
public final class GlobalActorCountReporter: GlobalActorCountReporting {
    public var isolatedReportCount: Int32 { 5 }

    public init() {}
}

// The same shape with the protocol nested in a type, which the conformance check finds only by
// its qualified name. The class's `description` is isolated too, so it binds only as an async
// getter, and the class gets no ToString override that reads it synchronously.
public final class GlobalActorReportingHost {
    public protocol DepthReporting {
        @BindingsTestGlobalActor var reportedDepth: Int32 { get }
    }

    public init() {}
}

@BindingsTestGlobalActor
public final class GlobalActorDepthReporter: GlobalActorReportingHost.DepthReporting {
    public var reportedDepth: Int32 { 9 }
    public var description: String { "depth reporter" }

    public init() {}
}
