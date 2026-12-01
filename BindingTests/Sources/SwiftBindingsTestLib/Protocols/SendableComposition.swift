// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// MARK: - Protocol compositions with a marker protocol, and compositions with no interface
//
// `any P & Sendable` keeps one protocol once the marker is dropped, so it is P's interface on
// every position: a property, a parameter and a return, carrying either a Swift conformer or a
// C# implementation. A composition the projection cannot type (a protocol with an associated
// type, a class-bound composition) stays `object`, and the member says so with
// [UnsupportedSwiftType] and SWIFTBIND023 rather than silently.

public protocol SendableGreeter {
    func greet(_ name: String) -> String
}

public struct SwiftSendableGreeter: SendableGreeter, Sendable {
    public let prefix: String

    public init(prefix: String) {
        self.prefix = prefix
    }

    public func greet(_ name: String) -> String {
        "\(prefix), \(name)"
    }
}

public final class SendableGreeterHolder {
    public var greeter: any SendableGreeter & Sendable

    public init(greeter: any SendableGreeter & Sendable) {
        self.greeter = greeter
    }

    public func greet(_ name: String) -> String {
        greeter.greet(name)
    }

    /// Stores `next` and returns the greeter it replaced.
    public func replace(with next: any SendableGreeter & Sendable) -> any SendableGreeter & Sendable {
        let previous = greeter
        greeter = next
        return previous
    }
}

public func greetThroughSendable(_ greeter: any SendableGreeter & Sendable, _ name: String) -> String {
    greeter.greet(name)
}

public func makeSendableGreeter(prefix: String) -> any SendableGreeter & Sendable {
    SwiftSendableGreeter(prefix: prefix)
}

public func echoSendableGreeter(_ greeter: any SendableGreeter & Sendable) -> any SendableGreeter & Sendable {
    greeter
}

// MARK: Compositions with no C# interface

public protocol TaggedComposable {
    associatedtype Tag
    var tag: Tag { get }
}

public protocol LabelledComposable {
    var label: String { get }
}

public final class UntypedCompositionHolder {
    public init() {}

    /// A protocol with an associated type in the composition: no interface names it.
    public func labelOf(_ value: any TaggedComposable & LabelledComposable) -> String {
        value.label
    }

    /// A class-bound composition: a class existential, which no carrier projects as ISendableGreeter.
    public var classBound: any AnyObject & SendableGreeter { ClassSendableGreeter() }
}

public final class ClassSendableGreeter: SendableGreeter {
    public init() {}

    public func greet(_ name: String) -> String {
        "class, \(name)"
    }
}
