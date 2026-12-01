// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Fluent option-setter protocol extension members
//
// A builder-style protocol whose whole public surface lives in an extension: each setter records
// its argument on a shared log and returns the receiver, so calls chain. The arguments cover the
// shapes such a surface is made of — a String, a raw-value enum, a payload enum, a resilient struct,
// an array of strings, and optional callbacks — plus a String-taking `finish` that returns a String,
// a throwing member, array/struct/enum results, and members with Swift default arguments. Every member is bound onto a
// class conformer and a struct conformer, and every value the Swift side observes is read back
// through the log, so a round trip proves the exact argument crossed.
//
// The protocol also declares a requirement whose type the managed side cannot project (a generic
// delegate box). A managed implementation of the protocol therefore leaves that requirement's
// callback slot empty, and Swift must refuse a call through it by name instead of crashing on it.

/// A raw-value enum argument.
public enum PoptFitMode: Int32 {
    case fit = 1
    case fill = 2
    case center = 3
}

/// A payload enum argument.
public enum PoptRetry {
    case never
    case times(Int32)
    case forever
}

/// A resilient struct argument.
public struct PoptInsets {
    public var top: Double
    public var left: Double

    public init(top: Double, left: Double) {
        self.top = top
        self.left = left
    }

    public static var zero: PoptInsets { PoptInsets(top: 0, left: 0) }
}

/// The error a throwing extension member raises.
public enum PoptFinishError: Error {
    case emptySuffix
}

/// What the extension members observed.
public final class PoptOptionLog {
    public var title: String = ""
    public var fitMode: PoptFitMode = .fit
    public var retry: PoptRetry = .never
    public var insets: PoptInsets = .zero
    public var tags: [String] = []
    public var successHandler: ((Int32) -> Void)?
    public var failureHandler: ((String) -> Void)?
    public var lastFinish: String = ""
    public var children: [String] = []
    public var lastPreserving: Bool = true
    public var lastCount: Int32 = -1
    public var lastUppercase: Bool = true

    public init() {}

    public var fitRaw: Int32 { fitMode.rawValue }
    /// `never` → 0, `times(n)` → n, `forever` → -1.
    public var retryCode: Int32 {
        switch retry {
        case .never: return 0
        case .times(let n): return n
        case .forever: return -1
        }
    }
    public var insetsTop: Double { insets.top }
    public var insetsLeft: Double { insets.left }
    public var tagCount: Int32 { Int32(tags.count) }
    public func tag(at index: Int32) -> String { tags[Int(index)] }
    public var hasSuccessHandler: Bool { successHandler != nil }
    public var hasFailureHandler: Bool { failureHandler != nil }
    public func fireSuccess(_ value: Int32) { successHandler?(value) }
    public func fireFailure(_ message: String) { failureHandler?(message) }
}

/// A delegate box whose generic shape the managed side has no projection for.
public final class PoptDelegate<Input, Output> {
    private var block: ((Input) -> Output)?
    public init() {}
    public func delegate(_ block: @escaping (Input) -> Output) { self.block = block }
    public func call(_ input: Input) -> Output? { block?(input) }
}

public protocol PoptOptionSetter {
    var log: PoptOptionLog { get }
    var onProgressDelegate: PoptDelegate<Int32, Void> { get }
}

extension PoptOptionSetter {
    public func title(_ text: String) -> Self {
        log.title = text
        return self
    }

    public func fitMode(_ mode: PoptFitMode) -> Self {
        log.fitMode = mode
        return self
    }

    public func retry(_ retry: PoptRetry) -> Self {
        log.retry = retry
        return self
    }

    public func insets(_ insets: PoptInsets) -> Self {
        log.insets = insets
        return self
    }

    public func tags(_ tags: [String]) -> Self {
        log.tags = tags
        return self
    }

    public func onSuccess(_ action: ((Int32) -> Void)?) -> Self {
        log.successHandler = action
        return self
    }

    public func onFailure(_ action: ((String) -> Void)?) -> Self {
        log.failureHandler = action
        return self
    }

    /// String in, String out.
    public func finish(_ label: String) -> String {
        log.lastFinish = label
        return "\(label):\(log.title)"
    }

    /// A throwing member taking a String and returning an array: every tag with the suffix, or an
    /// error for an empty suffix.
    public func sealTags(_ suffix: String) throws -> [String] {
        if suffix.isEmpty {
            throw PoptFinishError.emptySuffix
        }
        log.lastFinish = suffix
        return log.tags.map { $0 + suffix }
    }

    public func collectedTags() -> [String] {
        return log.tags
    }

    public func currentInsets() -> PoptInsets {
        return log.insets
    }

    public func currentFit() -> PoptFitMode {
        return log.fitMode
    }

    public func currentRetry() -> PoptRetry {
        return log.retry
    }

    /// A trailing defaulted Bool, the hierarchy-style `addChild(_:preservingWorldTransform:)` shape.
    public func addChild(_ name: String, preservingWorldTransform: Bool = false) -> Int32 {
        log.children.append(name)
        log.lastPreserving = preservingWorldTransform
        return Int32(log.children.count)
    }

    /// Two trailing defaults after a required argument.
    public func describe(prefix: String, count: Int32 = 3, uppercase: Bool = false) -> String {
        log.lastCount = count
        log.lastUppercase = uppercase
        let text = "\(prefix)\(count)"
        return uppercase ? text.uppercased() : text
    }

    /// A defaulted struct, whose default has no managed literal.
    public func pad(_ text: String, insets: PoptInsets = .zero) -> String {
        log.insets = insets
        return "\(Int(insets.top))|\(text)|\(Int(insets.left))"
    }
}

public final class PoptImageOptions: PoptOptionSetter {
    public let log = PoptOptionLog()
    public let onProgressDelegate = PoptDelegate<Int32, Void>()
    public init() {}
}

public struct PoptOptionsValue: PoptOptionSetter {
    public let log: PoptOptionLog
    public let onProgressDelegate: PoptDelegate<Int32, Void>
    public init() {
        log = PoptOptionLog()
        onProgressDelegate = PoptDelegate<Int32, Void>()
    }
}

/// Chains extension members on any conformer, a managed implementation included: the chain reads
/// the conformer's `log` requirement through its callback slot.
public func poptApplyTitle(_ setter: any PoptOptionSetter, _ text: String) -> String {
    return setter.title(text).finish("applied")
}
