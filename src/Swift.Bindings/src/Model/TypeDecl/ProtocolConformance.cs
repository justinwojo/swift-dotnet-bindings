// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace BindingsGeneration;


/// <summary>
/// Represents a protocol conformance.
/// </summary>
/// <param name="ConformingType">The type that conforms to the protocol</param>
/// <param name="Protocol">The protocol that the type conforms to</param>
public record TypeConformance(
    SwiftTypeName ConformingType,
    SwiftTypeName Protocol,
    string ProtocolConformanceDescriptor
);

/// <summary>
/// A class's conformance to a protocol declared in Objective-C (<c>NSCopying</c>,
/// <c>UIInteraction</c>). Such a protocol has no Swift conformance descriptor or witness table, so
/// it is not a <see cref="TypeConformance"/>; the binding surfaces it as the platform or companion
/// binding's .NET interface, when one resolves.
/// </summary>
/// <param name="SwiftName">The protocol as Swift spells it, module-qualified when the source names
/// the module (<c>Foundation.NSCopying</c>), else bare.</param>
/// <param name="RawObjCName">The Objective-C protocol name from a Clang USR, when the source had
/// one; null for an entry read from a swiftinterface inheritance clause, which may also name a
/// superclass or a Swift protocol and is filtered when resolved.</param>
public sealed record ObjCProtocolConformance(string SwiftName, string? RawObjCName);

/// <summary>
/// Represents the kind of conformance.
/// </summary>
public enum ConformanceKind
{
    Protocol,
    ConcreteType
}

/// <summary>
/// Represents a generic parameter conformance.
/// </summary>
/// <param name="path">The path to the generic parameter</param>
/// <param name="ConformanceTarget">The type that conforms to the protocol</param>
/// <param name="Kind">The kind of conformance</param>
public record GenericParameterConformance(
    string[] Path,
    SwiftTypeName ConformanceTarget,
    ConformanceKind Kind
);
