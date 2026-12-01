// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// A method whose opaque `some P` parameter is itself defaulted, to a static factory declared in a
// `where Self == X` extension (`format: some P = .debug()`), with a further defaulted parameter
// after it. The concrete specializations close the opaque parameter over each conformer, so each
// specialization's Swift wrapper takes the conformer as an argument. The C# side must pass it: a
// specialized primary that dropped it as "defaulted" called a wrapper reading one more argument
// than it was given.
//
// Each call records which conformer Swift received and its fields, so a C# call that binds the
// wrong pairing, or passes a garbage format, fails.

import Foundation

public protocol CsmDumpFormat {
    var formatTag: Int32 { get }
    var showsHeader: Bool { get }
}

public struct CsmDebugDumpFormat: CsmDumpFormat {
    public let showsHeader: Bool
    public var formatTag: Int32 { 1 }
    public init(showsHeader: Bool) { self.showsHeader = showsHeader }
}

public struct CsmJsonDumpFormat: CsmDumpFormat {
    public let indent: Int32
    public var formatTag: Int32 { 2 }
    public var showsHeader: Bool { false }
    public init(indent: Int32) { self.indent = indent }
}

extension CsmDumpFormat where Self == CsmDebugDumpFormat {
    /// The default format: debug output, with or without a header line.
    public static func debug(header: Bool = false) -> Self { CsmDebugDumpFormat(showsHeader: header) }
}

public final class CsmDumpSink {
    /// The `formatTag` of the format the last dump received (0 before any dump).
    public private(set) var lastFormatTag: Int32 = 0
    /// The `showsHeader` of the format the last dump received.
    public private(set) var lastShowsHeader: Bool = false
    /// The row limit the last dump received.
    public private(set) var lastLimit: Int32 = -1

    public init() {}

    /// Dumps with `format`, the debug format by default, up to `limit` rows. Returns the format's tag
    /// times 1000 plus the limit, so the caller can check both reached Swift.
    @discardableResult
    public func dumpContent(format: some CsmDumpFormat = .debug(), limit: Int32 = 10) -> Int32 {
        record(format, limit)
        return format.formatTag * 1000 + limit
    }

    private func record(_ format: some CsmDumpFormat, _ limit: Int32) {
        lastFormatTag = format.formatTag
        lastShowsHeader = format.showsHeader
        lastLimit = limit
    }
}

extension CsmDumpSink {
    /// The same shape declared in an extension, with a required leading parameter.
    @discardableResult
    public func dumpRows(_ prefix: Int32, format: some CsmDumpFormat = .debug()) -> Int32 {
        record(format, prefix)
        return format.formatTag * 1000 + prefix
    }
}
