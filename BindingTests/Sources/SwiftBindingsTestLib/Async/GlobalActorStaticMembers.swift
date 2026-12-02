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

// MARK: - Isolation of a member told apart from its namesakes
//
// Whether a member is isolated is a fact about one declaration. A static and an instance member may
// share a name, and overloads share a name and their labels; only the member's static-ness and its
// parameter types tell their declarations apart, so the isolation of one must not reach the other.

/// An isolated instance property beside a plain static one of the same name, and an isolated static
/// method beside a plain instance method of the same name. Only the isolated one of each pair awaits.
public final class GlobalActorStaticNamesakes {
    @BindingsTestGlobalActor public var level: Int32 = 3
    public static var level: Int32 = 9

    public init() {}

    @BindingsTestGlobalActor public static func origin() -> Bool {
        Thread.isMainThread
    }

    public func origin() -> String {
        "instance"
    }
}

/// Overloads that share their labels and differ in their isolation: the class's actor isolates the
/// `Bool` overload, and the `Int32` one opts out of it.
@BindingsTestGlobalActor
public final class GlobalActorOverloadIsolation {
    public static func probe(_ marker: Bool) -> Bool {
        Thread.isMainThread == marker
    }

    nonisolated public static func probe(_ value: Int32) -> Int32 {
        value * 3
    }
}

/// Instance overloads on a type with no isolation of its own: only the attributed one is isolated.
public final class GlobalActorInstanceOverloads {
    public init() {}

    @BindingsTestGlobalActor public func probe(_ marker: Bool) -> Bool {
        Thread.isMainThread == marker
    }

    public func probe(_ value: Int32) -> Int32 {
        value * 3
    }
}

// MARK: - Isolated statics of a generic class
//
// A generic class's static member takes the class's generic metadata in Swift's implicit registers,
// which the generic-parent async bridge passes as ordinary arguments. Its statics are bound through
// that bridge like its instance members: an isolated static awaits the actor, and a declared-async
// static of a generic class with no isolation binds the same way.

@BindingsTestGlobalActor
public final class GlobalActorGenericBox<Value> {
    public let value: Value

    nonisolated public init(_ value: Value) {
        self.value = value
    }

    /// A computed static property: a generic type has no stored statics.
    public static var capacity: Int32 {
        Thread.isMainThread ? 4 : -1
    }

    public static func runsOnActorExecutor() -> Bool {
        Thread.isMainThread
    }

    public static func doubled(_ value: Int32) -> Int32 {
        value * 2
    }

    /// Reads the instantiation's own generic metadata.
    public static func valueTypeName() -> String {
        String(describing: Value.self)
    }

    public static func validated(_ value: Int32) throws -> Int32 {
        if value < 0 { throw AsyncGenericSourceError.requested }
        return value
    }
}

/// A generic class with no isolation whose statics are declared `async`.
public final class GenericAsyncStatics<Element> {
    public static func echo(_ value: Int32) async -> Int32 {
        await Task.yield()
        return value
    }

    public static func elementTypeName() async -> String {
        await Task.yield()
        return String(describing: Element.self)
    }
}

// MARK: - Module-level functions isolated to a global actor
//
// A free function isolated to a global actor takes an `await` from another module like an isolated
// member does, so it binds as an async function that runs on the actor; an overload Swift does not
// isolate stays synchronous.

@BindingsTestGlobalActor public func globalActorFreeRunsOnExecutor() -> Bool {
    Thread.isMainThread
}

@BindingsTestGlobalActor public func globalActorFreeProbe(_ marker: Bool) -> Bool {
    Thread.isMainThread == marker
}

public func globalActorFreeProbe(_ value: Int32) -> Int32 {
    value * 3
}

// MARK: - Isolated statics of an enum with cases
//
// An enum with cases binds as a C# enum, whose statics live on its extensions class. An isolated
// static there awaits the actor as it does on any other type; a `nonisolated` one stays synchronous.

@BindingsTestGlobalActor
public enum GlobalActorCasedEnum: Int32 {
    case first = 1
    case second = 2

    /// A computed static property, read on the actor.
    public static var preferred: GlobalActorCasedEnum {
        Thread.isMainThread ? .second : .first
    }

    public static var callCount: Int32 = 0

    public static func runsOnActorExecutor() -> Bool {
        callCount += 1
        return Thread.isMainThread
    }

    public static func pick(_ raw: Int32) -> GlobalActorCasedEnum {
        raw == 2 ? .second : .first
    }

    nonisolated public static func tripled(_ value: Int32) -> Int32 {
        value * 3
    }
}

// MARK: - `nonisolated(unsafe)` variables of isolated types
//
// `nonisolated(unsafe)` opts a stored variable out of its type's isolation: Swift lets any caller read
// and write it synchronously. It binds as a synchronous property on a global actor's type and on an
// actor, and carries no main-thread guard on a `@MainActor` type.

@MainActor
public final class MainActorUnsafeCounter {
    nonisolated(unsafe) public static var hits: Int32 = 0
}

@BindingsTestGlobalActor
public final class GlobalActorUnsafeCounter {
    nonisolated(unsafe) public static var hits: Int32 = 0
    nonisolated(unsafe) public var count: Int32 = 0

    nonisolated public init() {}
}

public actor UnsafeTallyActor {
    nonisolated(unsafe) public var tally: Int32 = 0

    public init() {}
}
