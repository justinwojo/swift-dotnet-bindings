// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - A protocol C# cannot implement, consumed by another module
//
// The static requirement leaves this module's binding with a forward-only proxy: it reads values
// Swift hands out, but a C# conformer has no reverse carrier to reach Swift through. The main test
// library takes `any DependencyForwardOnly` (SwiftBindingsTestLib/CrossModule/CrossModuleForwardOnly.swift),
// so its binding must mark that parameter as one a C# conformer cannot fill, exactly as it would for
// a protocol of its own.

public protocol DependencyForwardOnly {
    static func makeDefault() -> Self
    var dependencyValue: Int32 { get }
}

public struct DependencyForwardOnlyValue: DependencyForwardOnly {
    public let dependencyValue: Int32

    public init(dependencyValue: Int32) { self.dependencyValue = dependencyValue }

    public static func makeDefault() -> DependencyForwardOnlyValue { DependencyForwardOnlyValue(dependencyValue: 5) }
}

/// The same kind of protocol nested in a type: the dependent module must find it there too.
public enum DependencyForwardOnlyHolder {
    public protocol Nested {
        init()
        var nestedValue: Int32 { get }
    }
}

public struct DependencyNestedForwardOnlyValue: DependencyForwardOnlyHolder.Nested {
    public let nestedValue: Int32

    public init() { nestedValue = 6 }
}
