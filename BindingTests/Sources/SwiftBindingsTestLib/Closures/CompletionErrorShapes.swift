// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Completion handlers that report an error get a Task overload
//
// A Swift method that reports through a trailing `@escaping` completion handler carrying an
// optional error — `(Error?) -> Void`, `(T?, Error?) -> Void` — or a `Result<T, Error>` gets a C#
// `…Async(…, CancellationToken)` overload: a value completes the Task, an error faults it with the
// `SwiftException` Swift's error describes. Each method below calls back with the outcome its
// `outcome` argument selects, so one method drives every branch of its overload:
//
//   0 — success: a value (or no error for the error-only shape)
//   1 — failure: `CompletionShapeError.refused(code:)`
//   2 — neither: nil value and nil error
//   3 — both: a value AND an error (the error wins)
//
// Setting `parkNext` makes the next call park its completion handler instead of calling it, so a
// test fixes the order "token fired, then Swift called back" with `deliverParked()` rather than a
// timer. Callbacks otherwise run on a background queue, as a real completion handler does.

/// The error every failing outcome reports. Its description is the message the C# exception
/// carries, so a test can prove the fault came from this Swift error.
public enum CompletionShapeError: Error, CustomStringConvertible {
    case refused(code: Int32)

    public var description: String {
        switch self {
        case .refused(let code): return "completion refused: \(code)"
        }
    }
}

public final class CompletionErrorShapes {
    private let lock = NSLock()
    private var _parkNext = false
    private var parked: (() -> Void)?
    private var _calls: Int32 = 0
    private var _callbacks: Int32 = 0

    public init() {}

    /// Park the next call's completion handler until `deliverParked()`.
    public var parkNext: Bool {
        get { locked { _parkNext } }
        set { locked { _parkNext = newValue } }
    }

    /// Swift methods that were called.
    public var calls: Int32 { locked { _calls } }

    /// Completion handlers that were called.
    public var callbacks: Int32 { locked { _callbacks } }

    /// Whether a completion handler is parked.
    public var hasParked: Bool { locked { parked != nil } }

    /// Calls the parked completion handler (on the caller's thread) and forgets it.
    public func deliverParked() {
        let handler: (() -> Void)? = locked { let h = parked; parked = nil; return h }
        handler?()
    }

    // MARK: Shapes

    /// `(Error?) -> Void`. Outcomes 0 and 2 report no error; 1 and 3 report one.
    public func save(outcome: Int32, completion: @escaping (Error?) -> Void) {
        dispatch { completion(outcome == 1 || outcome == 3 ? CompletionShapeError.refused(code: 11) : nil) }
    }

    /// `(Swift.Error?) -> Void`: the module-qualified spelling of the same shape.
    public func commit(outcome: Int32, completion: @escaping (Swift.Error?) -> Void) {
        dispatch { completion(outcome == 1 || outcome == 3 ? CompletionShapeError.refused(code: 12) : nil) }
    }

    /// `(Int?, Error?) -> Void`.
    public func loadCount(outcome: Int32, completion: @escaping (Int?, Error?) -> Void) {
        dispatch {
            switch outcome {
            case 0: completion(41, nil)
            case 1: completion(nil, CompletionShapeError.refused(code: 21))
            case 3: completion(41, CompletionShapeError.refused(code: 23))
            default: completion(nil, nil)
            }
        }
    }

    /// `(String?, (any Error)?) -> Void`: the `any` spelling.
    public func loadName(outcome: Int32, completion: @escaping (String?, (any Error)?) -> Void) {
        dispatch {
            switch outcome {
            case 0: completion("swift-name", nil)
            case 1: completion(nil, CompletionShapeError.refused(code: 31))
            case 3: completion("swift-name", CompletionShapeError.refused(code: 33))
            default: completion(nil, nil)
            }
        }
    }

    /// `(TrackedRef?, Error?) -> Void`: a class result, counted by the allocation tracker, so a
    /// result the Task drops (an error that wins, a value delivered twice) shows as a leak.
    public func loadTracked(outcome: Int32, tag: Int32, completion: @escaping (TrackedRef?, Error?) -> Void) {
        dispatch {
            switch outcome {
            case 0: completion(TrackedRef(tag: tag, category: "CompletionErrorShapes"), nil)
            case 1: completion(nil, CompletionShapeError.refused(code: 41))
            case 3: completion(TrackedRef(tag: tag, category: "CompletionErrorShapes"), CompletionShapeError.refused(code: 43))
            default: completion(nil, nil)
            }
        }
    }

    /// `(Result<Int, Error>) -> Void`. Outcome 0 succeeds; anything else fails.
    public func loadResult(outcome: Int32, completion: @escaping (Result<Int, Error>) -> Void) {
        dispatch {
            completion(outcome == 0 ? .success(51) : .failure(CompletionShapeError.refused(code: 52)))
        }
    }

    /// `(Result<Int?, Error>) -> Void`: an optional success. Outcome 0 succeeds with a value, 2
    /// succeeds with nil, anything else fails.
    public func loadOptionalResult(outcome: Int32, completion: @escaping (Result<Int?, Error>) -> Void) {
        dispatch {
            switch outcome {
            case 0: completion(.success(53))
            case 2: completion(.success(nil))
            default: completion(.failure(CompletionShapeError.refused(code: 54)))
            }
        }
    }

    /// `(Result<String?, Error>) -> Void`: an optional reference-typed success.
    public func loadOptionalNameResult(outcome: Int32, completion: @escaping (Result<String?, Error>) -> Void) {
        dispatch {
            switch outcome {
            case 0: completion(.success("optional-name"))
            case 2: completion(.success(nil))
            default: completion(.failure(CompletionShapeError.refused(code: 55)))
            }
        }
    }

    /// `(Result<TrackedRef?, Error>) -> Void`: an optional class success, counted by the allocation
    /// tracker, so a success value the Task drops or releases twice shows.
    public func loadOptionalTrackedResult(outcome: Int32, tag: Int32, completion: @escaping (Result<TrackedRef?, Error>) -> Void) {
        dispatch {
            switch outcome {
            case 0: completion(.success(TrackedRef(tag: tag, category: "CompletionErrorShapes")))
            case 2: completion(.success(nil))
            default: completion(.failure(CompletionShapeError.refused(code: 56)))
            }
        }
    }

    /// The synchronous twin of every failing outcome above: throws the same Swift error, so a test
    /// can compare what a completion handler's fault carries with what a `throws` member's does.
    public func failSync(code: Int32) throws {
        throw CompletionShapeError.refused(code: code)
    }

    /// `(NSObject?, Error?) -> Void` that hands the caller's own object back. With an error beside
    /// it the Task faults, and the object must still be the caller's, alive and usable: the
    /// overload may not release a value it was handed but never created.
    public func echo(_ object: NSObject, outcome: Int32, completion: @escaping (NSObject?, Error?) -> Void) {
        dispatch { completion(object, outcome == 1 || outcome == 3 ? CompletionShapeError.refused(code: 81) : nil) }
    }

    // MARK: Helpers

    private func dispatch(_ body: @escaping () -> Void) {
        let counted = { [self] in
            locked { _callbacks += 1 }
            body()
        }
        let park: Bool = locked {
            _calls += 1
            if _parkNext {
                _parkNext = false
                parked = counted
                return true
            }
            return false
        }
        if !park {
            DispatchQueue.global().async(execute: counted)
        }
    }

    private func locked<T>(_ body: () -> T) -> T {
        lock.lock(); defer { lock.unlock() }
        return body()
    }
}

// MARK: - Completion handlers the closure bridge does not carry
//
// The closure bridge declines a member whose other parameters it cannot pass (an optional
// scalar) or that throws, and such a member is emitted by the ordinary path. Its Task overload
// must settle exactly as the bridge's does: an error read while Swift still holds it, never a
// borrowed error handed out past the callback.

/// Completion handlers that reach the ordinary emission path.
public final class CompletionOrdinaryShapes {
    public init() {}

    /// `(Error) -> Void` beside an optional parameter: the error is the handler's only value.
    /// Refused: its callback takes the direct Swift lane, which has no carrier for the one-word
    /// boxed error (the method closure bridge carries it, but declines this member).
    public func report(code: Int32?, completion: @escaping (Error) -> Void) {
        DispatchQueue.global().async { completion(CompletionShapeError.refused(code: code ?? 91)) }
    }

    /// `(Error) -> Void` on a throwing member. Refused for the same reason as `report`.
    public func reportThrowing(code: Int32, completion: @escaping (Error) -> Void) throws {
        DispatchQueue.global().async { completion(CompletionShapeError.refused(code: code)) }
    }

    /// `(Error?) -> Void` beside an optional parameter. A nil code reports no error.
    public func save(code: Int32?, completion: @escaping (Error?) -> Void) {
        DispatchQueue.global().async { completion(code.map { CompletionShapeError.refused(code: $0) }) }
    }

    /// `(Int?, Error?) -> Void` beside an optional parameter. A nil code delivers 93.
    public func load(code: Int32?, completion: @escaping (Int?, Error?) -> Void) {
        DispatchQueue.global().async {
            if let code { completion(nil, CompletionShapeError.refused(code: code)) } else { completion(93, nil) }
        }
    }
}
