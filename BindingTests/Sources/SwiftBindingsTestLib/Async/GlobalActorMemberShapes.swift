// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Isolation on the member shapes beyond plain methods and properties
//
// Each shape below follows the rule the isolated statics follow (GlobalActorStaticMembers.swift): a
// member Swift isolates to a global actor takes an `await` from another module, so it binds as an
// async member that runs on the actor; a member Swift does not isolate stays synchronous; a
// `@MainActor` member stays synchronous with the Debug main-thread guard.
//
// `BindingsTestGlobalActor` runs on the main actor's executor, so a member that reports whether it
// ran on the main thread proves the call reached the actor.

// MARK: Subscripts
//
// An isolated subscript is read with `await`, which a C# indexer cannot express: it is withheld and
// reported. A `nonisolated` subscript of the same type binds as an indexer, and a `@MainActor`
// subscript binds as one carrying the Debug guard.

@BindingsTestGlobalActor
public final class GlobalActorSubscriptBox {
    nonisolated public init() {}

    public subscript(index: Int32) -> Int32 {
        Thread.isMainThread ? index * 2 : -1
    }

    nonisolated public subscript(label: String) -> String {
        "label:" + label
    }
}

@MainActor
public final class MainActorSubscriptBox {
    nonisolated public init() {}

    public subscript(index: Int32) -> Int32 {
        index * 3
    }
}

// MARK: Overloads told apart only by `inout` or by a type's qualification
//
// Isolation is recorded per overload, keyed by its parameter types. Two overloads whose parameters
// differ only by `inout`, or by the enclosing type of a same-named type, keep their own isolation.

@BindingsTestGlobalActor
public final class GlobalActorInoutOverloads {
    nonisolated public init() {}

    public func scale(_ value: Int32) -> Bool {
        Thread.isMainThread
    }

    nonisolated public func scale(_ value: inout Int32) {
        value *= 3
    }
}

@BindingsTestGlobalActor public func globalActorFreeScale(_ value: Int32) -> Bool {
    Thread.isMainThread
}

nonisolated public func globalActorFreeScale(_ value: inout Int32) {
    value *= 3
}

public enum IsolationShapeOuter {
    public enum Kind: Int32 {
        case low = 1
        case high = 2
    }
}

public enum IsolationShapeOther {
    public enum Kind: Int32 {
        case low = 1
        case high = 2
    }
}

public final class GlobalActorQualifiedOverloads {
    public init() {}

    @BindingsTestGlobalActor public func pick(_ kind: IsolationShapeOuter.Kind) -> Bool {
        Thread.isMainThread
    }

    public func pick(_ kind: IsolationShapeOther.Kind) -> Int32 {
        kind.rawValue * 10
    }
}

// MARK: Statics of generic structs
//
// A static of a generic struct takes the struct's generic metadata and has no receiver; an isolated
// or declared-async one binds as an async static, as a generic class's statics do.

@BindingsTestGlobalActor
public struct GlobalActorGenericValue<Value> {
    nonisolated public init() {}

    public static var capacity: Int32 {
        Thread.isMainThread ? 8 : -1
    }

    public static func doubled(_ value: Int32) -> Int32 {
        Thread.isMainThread ? value * 2 : -1
    }
}

public struct GenericAsyncValueStatics<Element> {
    public init() {}

    public static func echo(_ value: Int32) async -> Int32 {
        await Task.yield()
        return value
    }
}

// MARK: Async instance members of an enum with cases
//
// The enum binds as a C# enum, so its instance members are extension members taking the value. An
// async one (declared async, or isolated to a global actor) binds as a Task-returning extension
// member: the value crosses as the enum's raw value and is turned back into the case before the
// member is awaited.

public struct AsyncCasedTierError: Error {
    public init() {}
}

public enum AsyncCasedTier: Int32 {
    case bronze = 1
    case gold = 3

    public func scaled(_ factor: Int32) async -> Int32 {
        await Task.yield()
        return rawValue * factor
    }

    @BindingsTestGlobalActor public func runsOnActorExecutor() -> Bool {
        Thread.isMainThread
    }

    public var label: String {
        get async {
            await Task.yield()
            return self == .gold ? "gold" : "bronze"
        }
    }

    public func validatedLevel() async throws -> Int32 {
        await Task.yield()
        if self == .bronze { throw AsyncCasedTierError() }
        return rawValue
    }
}

// MARK: Async members named by a keyword
//
// A member named by a C# keyword keeps the repo's keyword spelling (`_checked`), with the async
// suffix; its wrapper calls the member by its Swift name.

public final class AsyncKeywordMembers {
    public init() {}

    public func checked(_ value: Int32) async -> Int32 {
        await Task.yield()
        return value + 1
    }

    public func `is`(_ value: Int32) async -> Bool {
        await Task.yield()
        return value > 0
    }
}

// MARK: An async getter beside a property spelling its method's name
//
// The async getter of `count` binds as a method; a sibling property `getCountAsync` already takes
// that method's name, so the method yields it, as a method does to a property it collides with.

public final class AsyncGetterNameCollision {
    public init() {}

    public var count: Int32 {
        get async {
            await Task.yield()
            return 3
        }
    }

    public var getCountAsync: Int32 { 4 }
}

@BindingsTestGlobalActor
public enum GlobalActorCollidingCasedEnum: Int32 {
    case only = 1

    public static var count: Int32 { Thread.isMainThread ? 3 : -1 }

    nonisolated public static var getCountAsync: Int32 { 4 }
}
