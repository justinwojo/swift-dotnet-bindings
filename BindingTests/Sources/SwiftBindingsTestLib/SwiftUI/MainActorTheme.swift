// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// A main-actor theme singleton. The theme bridge's setter and getter wrappers read and write the
// singleton's properties from inside the bridge's main-thread helper; unless that helper runs its
// block on the main actor, swiftc (6.2 and 6.4 alike, even under -strict-concurrency=minimal)
// refuses the property mutation ("main actor-isolated property ... can not be mutated from a
// nonisolated context") and the bridge file does not compile.

// SwiftUI types are not accessible in the Mac Catalyst compiler environment (see SimpleViews.swift).
#if !targetEnvironment(macCatalyst)
import SwiftUI

@MainActor
public final class MainActorBridgeTheme {
    public static let shared = MainActorBridgeTheme()

    public var accent: SwiftUI.Color = SwiftUI.Color(red: 0.1, green: 0.2, blue: 0.3, opacity: 1.0)

    public var headline: SwiftUI.Font = .system(size: 17)

    /// Named after a keyword that the bridge has to escape after a dot (`.init` is the initializer).
    public var `init`: SwiftUI.Color = SwiftUI.Color(red: 0.6, green: 0.5, blue: 0.4, opacity: 1.0)

    /// Not part of the public interface: the bridge cannot reach it, so it binds no accessor.
    @usableFromInline internal var hiddenAccent: SwiftUI.Color = SwiftUI.Color(red: 0.9, green: 0.9, blue: 0.9, opacity: 1.0)

    /// Behind an SPI the bridge does not import: no accessor either.
    @_spi(ThemeInternals) public var spiAccent: SwiftUI.Color = SwiftUI.Color(red: 0.8, green: 0.8, blue: 0.8, opacity: 1.0)

    private init() {}
}

/// A theme whose singleton is not public. The bridge reaches every accessor through the singleton,
/// so the class is not theme-bridgeable at all.
@MainActor
public final class InternalSingletonBridgeTheme {
    @usableFromInline internal static let shared = InternalSingletonBridgeTheme()

    public var accent: SwiftUI.Color = SwiftUI.Color(red: 0.1, green: 0.1, blue: 0.1, opacity: 1.0)

    private init() {}
}
#endif
