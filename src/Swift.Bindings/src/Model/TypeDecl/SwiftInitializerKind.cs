// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// How a Swift initializer initializes its type: the ABI descriptor's <c>init_kind</c>.
/// </summary>
public enum SwiftInitializerKind
{
    /// <summary>The member is not an initializer.</summary>
    NotAnInitializer,

    /// <summary>A designated initializer: it initializes every stored property itself.</summary>
    Designated,

    /// <summary>A <c>convenience</c> initializer: it delegates to another initializer of its type.</summary>
    Convenience,
}

/// <summary>
/// Whether and how a Swift initializer can fail.
/// </summary>
public enum SwiftInitializerFailability
{
    /// <summary><c>init</c>: always produces a value (or throws).</summary>
    NonFailable,

    /// <summary><c>init?</c>: produces an optional the caller unwraps.</summary>
    Failable,

    /// <summary><c>init!</c>: produces an implicitly unwrapped optional, which traps when Swift code
    /// reads it as non-optional after the initializer failed.</summary>
    ImplicitlyUnwrapped,
}
