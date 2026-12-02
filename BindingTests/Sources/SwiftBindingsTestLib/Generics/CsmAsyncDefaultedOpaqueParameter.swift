// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// An async method whose opaque `some P` parameter is defaulted, to a static factory declared in a
// `where Self == X` extension (`format: some P = .plain()`), on a type rather than an extension.
// Each concrete specialization closes the opaque parameter over one conformer and takes that
// conformer as an argument, so the specializations differ only in that parameter's type. A dedup
// key that leaves the parameter out as "defaulted" makes every specialization after the first look
// like a duplicate, and they are dropped.
//
// Each call returns the conformer's tag times 1000 plus the prefix, so a C# call that binds the
// wrong pairing, or reaches Swift with the default instead of the format it passed, fails.

public protocol CsmAsyncDumpStyle {
    var styleTag: Int32 { get }
}

public struct CsmAsyncPlainStyle: CsmAsyncDumpStyle {
    public var styleTag: Int32 { 1 }
    public init() {}
}

public struct CsmAsyncTaggedStyle: CsmAsyncDumpStyle {
    public let tag: Int32
    public var styleTag: Int32 { tag }
    public init(tag: Int32) { self.tag = tag }
}

extension CsmAsyncDumpStyle where Self == CsmAsyncPlainStyle {
    /// The default style.
    public static func plain() -> Self { CsmAsyncPlainStyle() }
}

public final class CsmAsyncDumpSink {
    public init() {}

    /// Dumps `prefix` rows in `style`, the plain style by default. Returns the style's tag times 1000
    /// plus the prefix.
    public func dump(_ prefix: Int32, style: some CsmAsyncDumpStyle = .plain()) async -> Int32 {
        await Task.yield()
        return style.styleTag * 1000 + prefix
    }
}
