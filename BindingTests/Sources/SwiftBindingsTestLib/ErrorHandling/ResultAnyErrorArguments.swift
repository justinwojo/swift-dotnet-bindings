// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - `any Error` as a type argument
//
// `Result<T, any Error>` returned, and `[any Error]` both ways. The failure a C# caller
// reads out of a Result is its own reference to the Swift error: it stays valid after the Result
// it came from is disposed, and releasing it is what lets the error go. A class-backed error counts
// its live instances so a test can tell a kept error from a released one without reading freed
// memory.

/// A class-backed error that counts its live instances.
public final class CountedResultFailure: Error {
    /// How many instances are alive.
    public nonisolated(unsafe) static var liveCount: Int = 0

    public let code: Int

    public init(code: Int) {
        self.code = code
        CountedResultFailure.liveCount += 1
    }

    deinit {
        CountedResultFailure.liveCount -= 1
    }
}

/// A value-backed error.
public enum ResultArgumentRejection: Error {
    case empty
}

public final class ResultArgumentCourier {
    public init() {}

    /// Doubles a non-negative value, and fails with a counted error carrying a negative one.
    public func deliver(_ value: Int) -> Result<Int, any Error> {
        value >= 0 ? .success(value * 2) : .failure(CountedResultFailure(code: value))
    }

    /// Greets a non-empty name, and fails with a value-backed error for an empty one.
    public func greet(_ name: String) -> Result<String, any Error> {
        name.isEmpty ? .failure(ResultArgumentRejection.empty) : .success("hello \(name)")
    }

    /// Makes one counted error per code.
    public func failures(_ codes: [Int]) -> [any Error] {
        codes.map { CountedResultFailure(code: $0) }
    }

    /// Sums the codes of the counted errors passed in.
    public func sumCodes(_ errors: [any Error]) -> Int {
        errors.reduce(0) { sum, error in sum + ((error as? CountedResultFailure)?.code ?? 0) }
    }

    /// The code of a counted error, or zero for any other error.
    public func code(of error: any Error) -> Int {
        (error as? CountedResultFailure)?.code ?? 0
    }
}
