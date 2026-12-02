// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using Swift.Runtime.InteropServices;

#nullable enable

namespace Swift.Runtime;

/// <summary>
/// Lifetime control for C# subclasses of bound <c>open</c> Swift classes whose overrides Swift calls.
/// </summary>
/// <remarks>
/// <para>
/// When a C# class derives from a bound <c>open</c> Swift class and overrides one of its
/// <c>open</c> members, Swift's own calls of that member reach the C# override for as long as the
/// C# object is reachable from the application. The binding does not keep the object alive on
/// Swift's behalf: if the application lets it be garbage-collected while Swift still holds the
/// instance and calls one of its overridden members, the process terminates with a message naming
/// the member, because silently running Swift's implementation instead would hide the error.
/// </para>
/// <para>
/// Calling <c>Dispose</c> ends the overrides deliberately: Swift's later calls run Swift's own
/// implementation of each member.
/// </para>
/// </remarks>
public static class SwiftOverrides
{
    /// <summary>
    /// Keeps <paramref name="instance"/> alive, and its overrides reachable from Swift, until it is
    /// disposed, for code that hands the object to Swift and keeps no reference of its own. Call
    /// <c>Dispose</c> when Swift no longer needs it; until then the object is never collected.
    /// </summary>
    /// <param name="instance">An instance of a C# subclass of a bound <c>open</c> Swift class.</param>
    /// <returns>
    /// True when the object now stays alive until disposed. False when there is nothing to keep
    /// alive: the object overrides no member Swift dispatches to C#, or it was already disposed.
    /// </returns>
    public static bool KeepAliveUntilDisposed(ISwiftObject instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        return SwiftOverrideRegistry.KeepAlive(instance);
    }
}
