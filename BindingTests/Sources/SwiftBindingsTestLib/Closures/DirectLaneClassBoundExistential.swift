// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

/// A class-bound protocol. Its existential is two words, the instance and one witness table, which
/// Swift passes to a closure and takes back from one in two registers.
public protocol DirectLaneBadge: AnyObject {
    func code() -> Int32
}

public final class DirectLaneSwiftBadge: DirectLaneBadge {
    private let value: Int32
    public init(code: Int32) { value = code }
    public func code() -> Int32 { value }
}

/// Closures that take or return a class-bound existential.
///
/// The `@convention(c)` adapter carries the plain argument (the first closure initializer and the
/// method), handing the pair over behind a pointer of its own. The Optional argument and the
/// existential result reach the direct Swift-convention callback instead, which has no carrier for
/// the pair: it declares the five-word opaque container, which it receives and returns by address.
/// Those two initializers are refused.
public class DirectLaneBadgeHost {
    public let deliveredCode: Int32

    public init() { deliveredCode = 0 }

    public init(badgeCode: Int32, completion: @escaping (any DirectLaneBadge, [Double]) -> Void) {
        deliveredCode = badgeCode
        completion(DirectLaneSwiftBadge(code: badgeCode), [1.5])
    }

    public init(optionalBadgeCode: Int32, completion: @escaping ((any DirectLaneBadge)?, [Double]) -> Void) {
        deliveredCode = optionalBadgeCode
        completion(optionalBadgeCode == 0 ? nil : DirectLaneSwiftBadge(code: optionalBadgeCode), [1.5])
    }

    public init(makeBadge: @escaping ([Double]) -> any DirectLaneBadge) {
        deliveredCode = makeBadge([1.5]).code()
    }

    /// The adapter lane: the same class-bound argument handed to a method's closure.
    public func deliver(badgeCode: Int32, to completion: @escaping (any DirectLaneBadge) -> Void) {
        completion(DirectLaneSwiftBadge(code: badgeCode))
    }
}

/// A failable initializer on a resilient struct with the same class-bound closure argument. The
/// constructor wrapper carries an initializer of this shape when it takes a closure, so the callback
/// is the `@convention(c)` adapter's and the member is bound.
public struct DirectLaneBadgeSlip {
    public let code: Int32

    public init?(badgeCode: Int32, completion: @escaping (any DirectLaneBadge) -> Void) {
        if badgeCode < 0 { return nil }
        code = badgeCode
        completion(DirectLaneSwiftBadge(code: badgeCode))
    }
}
