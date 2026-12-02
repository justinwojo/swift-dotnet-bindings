// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Static members isolated to a global actor
//
// A static member is isolated to a global actor when its type is (`@SomeActor class T`), or when the
// member carries the attribute itself. Reading such a static property, or calling such a static
// method, from another module takes an `await` exactly as an isolated instance member does: the
// access has to run on the actor's executor. The binding lifts each one to an async method
// (`Get{Name}Async` for a property), whose Swift wrapper awaits the access on the actor, instead of
// a synchronous entry point that would run on the caller's thread and race the actor's own writes.
// Only isolated code can write an isolated static `var`, so its setter has no binding.
//
// Statics stay synchronous where Swift does not isolate them: a `nonisolated` static, a static of an
// `actor` type (an actor isolates its instances, not its type), and a static on a plain type with no
// isolation attribute. A `@MainActor` static stays synchronous, as `@MainActor` instance members do.
//
// `BindingsTestGlobalActor` runs on the main actor's executor, so `runsOnActorExecutor()` reports
// whether a call reached the actor: it is true only on the main thread.

@BindingsTestGlobalActor
public final class GlobalActorStaticRegistry {
    /// A stored static `var`: read on the actor, written only by isolated code.
    public static var registeredCount: Int32 = 0

    /// A stored static `let`: another module still reads it with `await`.
    public static let registryName: String = "static registry"

    /// A computed static property.
    public static var summary: String {
        "\(registryName) holds \(registeredCount)"
    }

    /// A synchronous isolated static method: callers in another module `await` it.
    public static func register(_ count: Int32) -> Int32 {
        registeredCount += count
        return registeredCount
    }

    /// Whether this call runs on the actor's executor (the main thread, for this actor).
    public static func runsOnActorExecutor() -> Bool {
        Thread.isMainThread
    }

    /// Bumps the count `times` times, yielding between each, so a concurrent reader of
    /// `registeredCount` interleaves with the writes on the actor's executor.
    public static func advance(_ times: Int32) async -> Int32 {
        for _ in 0..<times {
            registeredCount += 1
            await Task.yield()
        }
        return registeredCount
    }

    /// Puts the count back to zero, so each test starts from a known value.
    public static func reset() {
        registeredCount = 0
    }

    /// A nonisolated static opts out of the actor and stays synchronous.
    nonisolated public static var kind: String {
        "GlobalActorStaticRegistry"
    }

    nonisolated public static func describeKind(_ suffix: String) -> String {
        "GlobalActorStaticRegistry/\(suffix)"
    }
}

/// A caseless enum isolated to the global actor, the usual home of a shared static namespace.
@BindingsTestGlobalActor
public enum GlobalActorStaticNamespace {
    public static var nextTicket: Int32 = 100

    public static func takeTicket() -> Int32 {
        nextTicket += 1
        return nextTicket
    }

    public static func runsOnActorExecutor() -> Bool {
        Thread.isMainThread
    }
}

/// A type with no isolation of its own, whose statics opt into the global actor one by one. Its
/// unannotated static stays synchronous.
public final class GlobalActorAttributedStatics {
    @BindingsTestGlobalActor public static var tally: Int32 = 0

    @BindingsTestGlobalActor public static func bumpTally() -> Int32 {
        tally += 1
        return tally
    }

    @BindingsTestGlobalActor public static func runsOnActorExecutor() -> Bool {
        Thread.isMainThread
    }

    public static func plainDouble(_ value: Int32) -> Int32 {
        value * 2
    }
}

/// An actor isolates its instances, not its type: these statics are callable synchronously from
/// anywhere, and stay synchronous in C#.
public actor GlobalActorStaticPeer {
    public static let defaultLimit: Int32 = 7

    public static func doubled(_ value: Int32) -> Int32 {
        value * 2
    }

    public init() {}
}

/// `@MainActor` statics on a type with no isolation of its own. Like `@MainActor` instance members
/// they bind synchronously, for a caller already on the main thread.
public final class MainActorAttributedStatics {
    @MainActor public static var mainTally: Int32 = 0

    @MainActor public static func bumpMainTally() -> Int32 {
        mainTally += 1
        return mainTally
    }
}
