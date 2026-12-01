// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Existentials of protocols declared in an Objective-C framework
//
// A protocol declared in Objective-C and imported into Swift (its USR is `c:objc(pl)Name`)
// has the same existential representation as a Swift-declared `@objc` protocol: one object
// pointer, no witness table, no Swift protocol descriptor. The platform binding already
// projects every such protocol as an `I{Name}` interface over `INativeObject`, so a Swift
// member that takes or returns `any NSCopying` must surface as `Foundation.INSCopying` and
// cross the boundary as the object's handle.
//
// The generator used to recognise only protocols declared in Swift with `@objc`: an imported
// protocol fell through to the opaque Swift existential path, the member surfaced as `object`,
// and every call built a five-word Swift container from the managed value, which threw
// InvalidCastException because a platform object is not a Swift existential conformer.

/// Reads the text of the value when it is an `NSString`, through a non-optional existential.
public func importedCopyingText(_ value: any NSCopying) -> String {
    if let text = value as? NSString {
        return text as String
    }
    if let thing = value as? ImportedCopyingThing {
        return thing.label
    }
    return "<other>"
}

/// Reads the text of the value through an optional existential (`<nil>` when absent).
public func importedOptionalCopyingText(_ value: (any NSCopying)?) -> String {
    guard let value else { return "<nil>" }
    return importedCopyingText(value)
}

/// Returns a Swift-created `NSString` as the imported protocol's existential.
public func makeImportedCopying(_ text: String) -> any NSCopying {
    return NSString(string: text)
}

/// Returns an optional imported-protocol existential (nil when `text` is nil).
public func makeOptionalImportedCopying(_ text: String?) -> (any NSCopying)? {
    guard let text else { return nil }
    return NSString(string: text)
}

/// Hands the argument straight back, so the caller can check object identity survives.
public func echoImportedCopying(_ value: any NSCopying) -> any NSCopying {
    return value
}

/// `NSObjectProtocol` is the Swift name of the Objective-C `NSObject` protocol; the platform
/// binding names it `INSObjectProtocol`. Returns the object's `description`.
public func importedObjectProtocolDescription(_ value: any NSObjectProtocol) -> String {
    return value.description
}

/// Stored and computed imported-protocol existential properties.
public final class ImportedCopyingSlot {
    public var item: (any NSCopying)?

    public init() {}

    public var itemText: String {
        return importedOptionalCopyingText(item)
    }
}

// MARK: - A Swift class conforming to an imported protocol
//
// The class below conforms to `NSCopying`, which is declared in Objective-C. Its conformance
// record carries no Swift mangled name, so the parser used to invent a `Swift.NSCopying`
// identity for it and the C# class lost the conformance: a managed caller could not pass it
// where the platform binding expects an `INSCopying`.

/// An `NSObject` subclass that implements `NSCopying` in Swift.
@objc public class ImportedCopyingThing: NSObject, NSCopying {
    public let label: String

    @objc public init(label: String) {
        self.label = label
        super.init()
    }

    public func copy(with zone: NSZone? = nil) -> Any {
        return ImportedCopyingThing(label: label + "-copy")
    }
}

// MARK: - Protocol requirements carrying an imported-protocol existential
//
// A pure-Swift protocol whose requirements take and return `any NSCopying`, implemented both
// in C# (Swift calls in through reverse dispatch) and in Swift (C# calls through the witness
// table). Each position is still one object pointer: an optional argument is a nullable
// pointer, not a pointer followed by a tag byte, and a returned value is one owned pointer.

/// Reverse-dispatch receiver for imported-protocol existentials.
public protocol ImportedCopyingReceiver: AnyObject {
    /// Swift → C#: a borrowed non-optional argument.
    func receive(_ value: any NSCopying) -> String
    /// Swift → C#: a borrowed optional argument (nil when absent).
    func receiveOptional(_ value: (any NSCopying)?) -> String
    /// C# → Swift: an owned value read back out of the implementation.
    var currentCopying: any NSCopying { get }
}

/// Calls `receiver.receive` with `value`.
public func deliverImportedCopying(_ receiver: any ImportedCopyingReceiver, _ value: any NSCopying) -> String {
    return receiver.receive(value)
}

/// Calls `receiver.receiveOptional` with `value`, which may be nil.
public func deliverOptionalImportedCopying(_ receiver: any ImportedCopyingReceiver, _ value: (any NSCopying)?) -> String {
    return receiver.receiveOptional(value)
}

/// Reads `receiver.currentCopying` and returns its text.
public func readImportedCopyingCurrent(_ receiver: any ImportedCopyingReceiver) -> String {
    return importedCopyingText(receiver.currentCopying)
}

/// A Swift conformer, so C# calls the requirements through the witness table.
public final class SwiftImportedCopyingReceiver: ImportedCopyingReceiver {
    private let text: String

    public init(text: String) {
        self.text = text
    }

    public func receive(_ value: any NSCopying) -> String {
        return "swift:" + importedCopyingText(value)
    }

    public func receiveOptional(_ value: (any NSCopying)?) -> String {
        return "swift:" + importedOptionalCopyingText(value)
    }

    public var currentCopying: any NSCopying {
        return NSString(string: text)
    }
}

/// Vends the Swift conformer as the protocol existential.
public func makeSwiftImportedCopyingReceiver(_ text: String) -> any ImportedCopyingReceiver {
    return SwiftImportedCopyingReceiver(text: text)
}
