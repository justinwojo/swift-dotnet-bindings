// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation
import SwiftBindingsTestLibDependency

// MARK: - Consuming another module's forward-only protocol
//
// `DependencyForwardOnly` (declared by the dependency fixture) has a static requirement, so its
// proxy only reads values Swift hands out. A C# conformer passed here cannot reach Swift, so the
// parameter carries the consumer marker (SB0008) as it would for a protocol of this module; a
// Swift-vended value still passes back.

public func makeCrossModuleForwardOnly(_ value: Int32) -> any DependencyForwardOnly {
    DependencyForwardOnlyValue(dependencyValue: value)
}

public func readCrossModuleForwardOnly(_ value: any DependencyForwardOnly) -> Int32 {
    value.dependencyValue * 2
}

public func makeCrossModuleNestedForwardOnly() -> any DependencyForwardOnlyHolder.Nested {
    DependencyNestedForwardOnlyValue()
}

public func readCrossModuleNestedForwardOnly(_ value: any DependencyForwardOnlyHolder.Nested) -> Int32 {
    value.nestedValue * 3
}
