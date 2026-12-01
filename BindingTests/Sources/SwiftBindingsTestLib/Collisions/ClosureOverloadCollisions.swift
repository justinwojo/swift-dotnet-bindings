// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Collection-overload projection
// Pattern: Swift overloads whose Swift parameter types differ but which a naive projection
// would erase to one C# signature. Distinct projections keep them as ordinary C# overloads
// with no disambiguation at all; where a projection genuinely collides, the overload group is
// renamed from each member's own labels/types (see Collisions/OverloadDeclarationOrderBareName.swift).

/// Class with Array/Set overloads. Both are `process`, but `[String]` projects to
/// `IEnumerable<string>` and `Set<String>` to `IReadOnlySet<string>`, so the projected parameter
/// signatures differ and both keep the natural `Process` name as plain C# overloads.
public class CollectionProcessor {
    public init() {}

    /// Process an array of items. Projects to IEnumerable<string> in C#.
    public func process(items: [String]) -> String {
        return "array:\(items.joined(separator: ","))"
    }

    /// Process a set of items. Projects to IReadOnlySet<string> — a DIFFERENT C# parameter
    /// signature, so no disambiguation is needed and this stays `Process`.
    public func process(unique items: Set<String>) -> String {
        return "set:\(items.sorted().joined(separator: ","))"
    }
}

/// Free functions with the same collision pattern (tests ModuleHandler path).
public func transformCollection(items: [String]) -> String {
    return "array:\(items.joined(separator: ","))"
}

public func transformCollection(unique items: Set<String>) -> String {
    return "set:\(items.sorted().joined(separator: ","))"
}

// MARK: - Closure overloads told apart by their delegate type
// Pattern: two overloads with the same labels whose completion closures take different payloads.
// They project to `Present(nint, Action<bool>)` and `Present(nint, Action<nint>)`, ordinary C#
// overloads, but the dedup that runs ahead of the C# projection keyed both closure positions alike
// and dropped the second as a duplicate signature.

/// Two `present(from:completion:)` overloads, one reporting a cancellation flag, one a count.
public final class ClosureOverloadPresenter {
    public init() {}

    public func present(from origin: Int, completion: @escaping (Bool) -> Void) {
        completion(origin > 0)
    }

    public func present(from origin: Int, completion: @escaping (Int) -> Void) {
        completion(origin * 2)
    }
}
