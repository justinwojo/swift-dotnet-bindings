// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.ComponentModel;

#nullable enable

namespace Swift.Runtime;

/// <summary>
/// Names the members of a bound Swift class whose C# overrides Swift reaches when it calls them.
/// Generated bindings apply it; it is not meant for application code.
/// </summary>
/// <remarks>
/// A C# subclass's override of one of these members is called when Swift code calls the member on
/// an instance of the subclass, so the SB1004 analyzer does not warn about it. Overrides of other
/// members of the class still run only for C# callers, and the analyzer still warns about them.
/// The list also names the constructors that build such an instance: an instance built through
/// another constructor dispatches nothing, and the analyzer warns about a subclass that uses one.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class SwiftDispatchedOverridesAttribute : Attribute
{
    /// <summary>Creates the attribute.</summary>
    /// <param name="members">
    /// Each member as the CLR name of the bound class declaring it and its C# name, followed for a
    /// method by the CLR names of its parameter types in parentheses, for example
    /// <c>Lib.Host.Transform(System.Int32)</c>. The declaring class tells apart two members of one
    /// chain that share a C# name and parameters, where a subclass declares its member <c>new</c>.
    /// A constructor of the class itself as <c>.ctor(System.Int32)</c>.
    /// </param>
    public SwiftDispatchedOverridesAttribute(params string[] members) => Members = members;

    /// <summary>The members, as given to the constructor.</summary>
    public string[] Members { get; }
}
