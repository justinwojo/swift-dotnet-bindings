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
