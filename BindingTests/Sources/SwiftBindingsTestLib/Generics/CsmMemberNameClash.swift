// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Generic methods whose concrete specializations would land on a name a sibling member already
// declares in C#: a stored property spelled like the method, and a nested type spelled like it.
// Swift keeps a property and a method of one name apart by their call syntax; C# does not (CS0102),
// so a specialization emitted under the method's own name next to such a member breaks the whole
// type. Each specialization has to emit under a name of its own,
// and every member it was named around has to keep its name.
//
// Each call folds the conformer's tag into its result, so a C# call that binds the wrong pairing
// fails.

public protocol CsmNameClashStyle {
    var clashTag: Int32 { get }
}

public struct CsmNameClashPlain: CsmNameClashStyle {
    public var clashTag: Int32 { 1 }
    public init() {}
}

public struct CsmNameClashBold: CsmNameClashStyle {
    public var clashTag: Int32 { 2 }
    public init() {}
}

public final class CsmNameClashBoard {
    public init() {}

    /// A stored property spelled like the method below.
    public var render: Int32 = 7

    /// Returns the style's tag times 10 plus `render`.
    public func render(_ style: some CsmNameClashStyle) -> Int32 {
        style.clashTag * 10 + render
    }

    /// A nested type spelled like the method below.
    public struct Layout {
        public init() {}
        public var columns: Int32 { 3 }
    }

    /// Returns the style's tag times 100 plus `columns`.
    public func layout(_ style: some CsmNameClashStyle, columns: Int32) -> Int32 {
        style.clashTag * 100 + columns
    }
}
