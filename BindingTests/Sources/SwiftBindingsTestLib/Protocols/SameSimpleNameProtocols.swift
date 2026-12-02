// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// MARK: - Two protocols with one simple name
//
// A top-level protocol and a protocol nested in a type share a simple name. The nested one has no
// C# proxy (its proxy would take the top-level one's class name), so members that take or return
// it are refused or downgraded. That decision belongs to the nested protocol alone: the top-level
// protocol keeps its proxy, so a C# implementation reaches Swift and a Swift value reaches C#.

/// The top-level protocol, implementable from C#.
public protocol ScopedTwin {
    func twinValue() -> Int32
}

/// Hosts a nested protocol with the top-level one's simple name.
public enum ScopedTwinHost {
    public protocol ScopedTwin {
        func nestedTwinValue() -> Int32
    }

    public struct NestedBox: ScopedTwinHost.ScopedTwin {
        public init() {}
        public func nestedTwinValue() -> Int32 { 11 }
    }
}

public struct ScopedTwinBox: ScopedTwin {
    public let value: Int32
    public init(value: Int32) { self.value = value }
    public func twinValue() -> Int32 { value }
}

/// Takes the top-level protocol: a C# implementation is called.
public func scopedTwinRead(_ twin: any ScopedTwin) -> Int32 { twin.twinValue() }

/// Returns the top-level protocol: the Swift value is wrapped in its proxy.
public func scopedTwinMake(_ value: Int32) -> any ScopedTwin { ScopedTwinBox(value: value) }

/// Takes the nested protocol.
public func scopedTwinReadNested(_ twin: any ScopedTwinHost.ScopedTwin) -> Int32 { twin.nestedTwinValue() }
