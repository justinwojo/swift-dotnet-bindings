// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// Enum cases a library has retired or withholds on one platform. Swift refuses to name an
// unavailable case anywhere outside an unavailable context, so a wrapper that names one in a
// switch or a construction does not compile, and that refused the whole wrapper. The binding
// leaves such a case out of every table it names cases in and keeps the rest bound.

/// A frozen payload-free enum with one case retired by `@available(*, unavailable, renamed:)`
/// and one withheld on iOS (and so on Mac Catalyst, which inherits iOS availability).
@frozen
public enum RetiredCaseSignal {
    case green
    @available(*, unavailable, renamed: "green")
    case go
    @available(iOS, unavailable)
    case desktopOnly
    case red
}

public func retiredCaseSignalName(_ value: RetiredCaseSignal) -> String {
    switch value {
    case .green: return "green"
    case .red: return "red"
    default: return "other"
    }
}

public func retiredCaseSignalRed() -> RetiredCaseSignal { .red }
public func retiredCaseSignalEcho(_ value: RetiredCaseSignal) -> RetiredCaseSignal { value }
public func retiredCaseSignalOptional(_ present: Bool) -> RetiredCaseSignal? { present ? .green : nil }
public func retiredCaseSignalNames(_ values: [RetiredCaseSignal]) -> String {
    values.map(retiredCaseSignalName).joined(separator: ",")
}
public func retiredCaseSignalPair() -> [RetiredCaseSignal] { [.red, .green] }

/// The same retirement on an enum whose cases carry payloads: the retired cases lose their
/// factory and reader, the others keep theirs.
public enum RetiredPayloadEvent {
    case started(Int)
    @available(*, unavailable, renamed: "started")
    case begun(Int)
    @available(iOS, unavailable)
    case desktopOpened(String)
    case named(String)
    case idle
}

public func retiredPayloadEventName(_ event: RetiredPayloadEvent) -> String {
    switch event {
    case .started(let n): return "started:\(n)"
    case .named(let s): return "named:\(s)"
    case .idle: return "idle"
    default: return "other"
    }
}

public func retiredPayloadEventStarted(_ n: Int) -> RetiredPayloadEvent { .started(n) }
