// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Indirect case payloads (TryGet reads through the case's heap box)
//
// An `indirect` case (or every payload case of an `indirect enum`) does not store its payload in
// the enum's own memory: the enum holds one reference to a heap box and the payload lives in the
// box. A generated `TryGet<Case>` has to load that reference, project the box and copy the payload
// out of it; reading the enum's memory as the payload hands back the box pointer. Each enum mixes
// indirect cases with an inline payload case and an empty case, so the readers of the cases that
// are not boxed keep reading the enum's own memory. The `tracked` cases carry a counted reference
// (`TrackedRef`), so a box reference the reader takes and never releases keeps the payload alive.

/// Resilient enum: each indirect case marked one by one.
public enum IndirectCasePayload {
    indirect case number(Int)
    indirect case text(String)
    indirect case list([Int])
    indirect case nested(IndirectCasePayload)
    indirect case pair(Int, String)
    indirect case tracked(TrackedRef)
    case inline(Int)
    case empty
}

/// The same shapes in a `@frozen` enum, whose layout clients see: one box reference per indirect case.
@frozen public enum FrozenIndirectCasePayload {
    indirect case number(Int)
    indirect case text(String)
    indirect case list([Int])
    indirect case nested(FrozenIndirectCasePayload)
    indirect case pair(Int, String)
    indirect case tracked(TrackedRef)
    case inline(Int)
    case empty
}

/// A whole-enum `indirect`: every payload case is boxed without a per-case marker.
public indirect enum IndirectExpression {
    case literal(Int)
    case label(String)
    case add(IndirectExpression, IndirectExpression)
    case tracked(TrackedRef)
    case none
}

public func makeIndirectCaseNumber(_ value: Int) -> IndirectCasePayload { .number(value) }
public func makeIndirectCaseText(_ value: String) -> IndirectCasePayload { .text(value) }
public func makeIndirectCaseList(_ count: Int) -> IndirectCasePayload { .list((0..<count).map { $0 * 7 + 1 }) }
public func makeIndirectCaseNested(_ value: Int) -> IndirectCasePayload { .nested(.number(value)) }
public func makeIndirectCasePair(_ value: Int, _ text: String) -> IndirectCasePayload { .pair(value, text) }
public func makeIndirectCaseTracked(_ tag: Int32) -> IndirectCasePayload { .tracked(TrackedRef(tag: tag, category: "IndirectCasePayload")) }
public func makeIndirectCaseInline(_ value: Int) -> IndirectCasePayload { .inline(value) }

/// What Swift sees in the value, so a C#-built case can be checked from the Swift side.
public func describeIndirectCase(_ value: IndirectCasePayload) -> String {
    switch value {
    case .number(let n): return "number \(n)"
    case .text(let s): return "text \(s)"
    case .list(let l): return "list \(l.count)"
    case .nested(let inner): return "nested(\(describeIndirectCase(inner)))"
    case .pair(let n, let s): return "pair \(n) \(s)"
    case .tracked(let r): return "tracked \(r.tag)"
    case .inline(let n): return "inline \(n)"
    case .empty: return "empty"
    }
}

public func makeFrozenIndirectCaseNumber(_ value: Int) -> FrozenIndirectCasePayload { .number(value) }
public func makeFrozenIndirectCaseText(_ value: String) -> FrozenIndirectCasePayload { .text(value) }
public func makeFrozenIndirectCaseList(_ count: Int) -> FrozenIndirectCasePayload { .list((0..<count).map { $0 * 7 + 1 }) }
public func makeFrozenIndirectCaseNested(_ value: Int) -> FrozenIndirectCasePayload { .nested(.number(value)) }
public func makeFrozenIndirectCasePair(_ value: Int, _ text: String) -> FrozenIndirectCasePayload { .pair(value, text) }
public func makeFrozenIndirectCaseTracked(_ tag: Int32) -> FrozenIndirectCasePayload { .tracked(TrackedRef(tag: tag, category: "FrozenIndirectCasePayload")) }
public func makeFrozenIndirectCaseInline(_ value: Int) -> FrozenIndirectCasePayload { .inline(value) }

public func describeFrozenIndirectCase(_ value: FrozenIndirectCasePayload) -> String {
    switch value {
    case .number(let n): return "number \(n)"
    case .text(let s): return "text \(s)"
    case .list(let l): return "list \(l.count)"
    case .nested(let inner): return "nested(\(describeFrozenIndirectCase(inner)))"
    case .pair(let n, let s): return "pair \(n) \(s)"
    case .tracked(let r): return "tracked \(r.tag)"
    case .inline(let n): return "inline \(n)"
    case .empty: return "empty"
    }
}

public func makeIndirectExpressionLiteral(_ value: Int) -> IndirectExpression { .literal(value) }
public func makeIndirectExpressionLabel(_ value: String) -> IndirectExpression { .label(value) }
public func makeIndirectExpressionSum(_ lhs: Int, _ rhs: Int) -> IndirectExpression { .add(.literal(lhs), .literal(rhs)) }
public func makeIndirectExpressionTracked(_ tag: Int32) -> IndirectExpression { .tracked(TrackedRef(tag: tag, category: "IndirectExpression")) }

public func evaluateIndirectExpression(_ value: IndirectExpression) -> Int {
    switch value {
    case .literal(let n): return n
    case .label(let s): return s.count
    case .add(let l, let r): return evaluateIndirectExpression(l) + evaluateIndirectExpression(r)
    case .tracked(let r): return Int(r.tag)
    case .none: return 0
    }
}

// MARK: - Indirect payloads whose type the generator does not spell
//
// The reader copies a boxed payload with the value witnesses of the exact type Swift boxed, which it
// reads from the enum's own reflection records: an error existential (one reference, not an opaque
// container), an Objective-C class, an optional of one, and a generic parameter's instantiation.

public struct IndirectPayloadFailure: Error {
    public let code: Int
    public init(code: Int) { self.code = code }
}

public enum IndirectReferencePayload {
    indirect case failure(any Error)
    indirect case object(NSObject)
    indirect case optionalObject(NSObject?)
    case inline(Int)
}

public func makeIndirectReferenceFailure(_ code: Int) -> IndirectReferencePayload { .failure(IndirectPayloadFailure(code: code)) }
public func makeIndirectReferenceObject(_ name: String) -> IndirectReferencePayload { .object(NSString(string: name)) }
public func makeIndirectReferenceOptionalObject(_ name: String?) -> IndirectReferencePayload { .optionalObject(name.map { NSString(string: $0) }) }
public func indirectPayloadFailureCode(_ error: any Error) -> Int { (error as? IndirectPayloadFailure)?.code ?? -1 }

public enum IndirectGenericBox<Element> {
    indirect case boxed(Element)
    indirect case pair(Element, Element)
    case empty
}

public func makeIndirectGenericBoxedText(_ value: String) -> IndirectGenericBox<String> { .boxed(value) }
public func makeIndirectGenericPairNumbers(_ first: Int, _ second: Int) -> IndirectGenericBox<Int> { .pair(first, second) }
