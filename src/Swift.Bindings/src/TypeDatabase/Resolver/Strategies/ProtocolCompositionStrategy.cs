// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;

namespace BindingsGeneration;

/// <summary>
/// Resolves a protocol composition (<c>any P &amp; Q</c>, a <see cref="ProtocolListTypeSpec"/>) and
/// records its degradation: when the existential projection cannot carry the composition's protocols
/// into C# (<see cref="ExistentialHandler.CompositionLosesItsProtocols"/>) and the member's public type
/// is <c>object</c>, the result carries the same synthetic fallback <see cref="ExistentialStrategy"/>
/// gives a degraded <c>any P</c>, so the member gets <c>[UnsupportedSwiftType]</c> and SWIFTBIND023.
/// A composition that projects as an interface (<c>any P &amp; Sendable</c> → <c>IP</c>,
/// <c>any P &amp; Q</c> → <c>IPAndQ</c>) and one with no protocol to lose (<c>Any</c>,
/// <c>any Sendable</c>, <c>AnyObject</c>) resolve with no fallback.
/// </summary>
internal sealed class ProtocolCompositionStrategy : IResolutionStrategy
{
    public string Name => "ProtocolComposition";

    public bool TryResolve(
        TypeSpec typeSpec,
        ResolutionContext context,
        [NotNullWhen(true)] out TypeResolutionResult? result)
    {
        if (typeSpec is not ProtocolListTypeSpec protocolList)
        {
            result = null;
            return false;
        }

        var fallback = new ExistentialHandler(context.Database).CompositionLosesItsProtocols(protocolList)
            ? new TypeDatabaseExtensions.AnyTypeFallbackInfo(
                TypeDatabaseExtensions.AnyTypeFallbackInfo.ExistentialFallbackReason,
                protocolList.ToString())
            : (TypeDatabaseExtensions.AnyTypeFallbackInfo?)null;

        result = new TypeResolutionResult(
            Record: TypeDatabaseExtensions.AnyType,
            SyntheticFallback: fallback,
            Provenance: new ResolutionProvenance($"strategy:{Name}"));
        return true;
    }
}
