// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation
import SwiftBindingsTestLibDependency

// Completion handlers this module adds to a dependency module's class. They are bound as C#
// extension methods, and each gets the same `…Async(…, CancellationToken)` overload a member of
// the class's own body would: a value completes the Task, an error faults it with the exception a
// throwing member raises for the same Swift error. Every handler is called on a background queue,
// as a real completion handler is. Outcomes: 0 value, 1 error, 2 neither, 3 both.

extension DependencyService {
    /// `(DependencyToken?, (any Error)?) -> Void`.
    public func fetchToken(outcome: Int32, completion: @escaping (DependencyToken?, (any Error)?) -> Void) {
        DispatchQueue.global().async {
            switch outcome {
            case 0: completion(DependencyToken(value: 71), nil)
            case 1: completion(nil, CompletionShapeError.refused(code: 72))
            case 3: completion(DependencyToken(value: 73), CompletionShapeError.refused(code: 74))
            default: completion(nil, nil)
            }
        }
    }

    /// `((any Error)?) -> Void`. Outcomes 1 and 3 report an error.
    public func confirm(outcome: Int32, completion: @escaping ((any Error)?) -> Void) {
        DispatchQueue.global().async {
            completion(outcome == 1 || outcome == 3 ? CompletionShapeError.refused(code: 75) : nil)
        }
    }

    /// `(Int32) -> Void`.
    public func countLater(value: Int32, completion: @escaping (Int32) -> Void) {
        DispatchQueue.global().async { completion(value + 1) }
    }

    /// `() -> Void`.
    public func pingLater(completion: @escaping () -> Void) {
        DispatchQueue.global().async { completion() }
    }

    /// The synchronous twin of the errors above.
    public func refuseSync(code: Int32) throws {
        throw CompletionShapeError.refused(code: code)
    }
}
