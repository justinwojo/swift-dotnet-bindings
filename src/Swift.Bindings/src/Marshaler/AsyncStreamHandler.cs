// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Helper class for handling AsyncStream types in Swift bindings.
/// AsyncStream is Swift's primary type for async sequences and is mapped to IAsyncEnumerable in C#.
/// </summary>
public class AsyncStreamHandler
{
    private readonly ITypeDatabase _typeDatabase;

    /// <summary>
    /// The Swift module and type name for AsyncStream.
    /// </summary>
    public const string AsyncStreamTypeName = "_Concurrency.AsyncStream";

    /// <summary>
    /// The Swift module and type name for AsyncThrowingStream.
    /// </summary>
    public const string AsyncThrowingStreamTypeName = "_Concurrency.AsyncThrowingStream";

    /// <summary>
    /// The Swift module and protocol name for AsyncSequence.
    /// </summary>
    public const string AsyncSequenceProtocolName = "_Concurrency.AsyncSequence";

    public AsyncStreamHandler(ITypeDatabase typeDatabase)
    {
        _typeDatabase = typeDatabase;
    }

    /// <summary>
    /// Determines whether the specified type is a stream the bridge supports — either a non-throwing
    /// <c>AsyncStream</c> or a throwing <c>AsyncThrowingStream</c>.
    /// </summary>
    /// <remarks>
    /// Both variants project to <c>IAsyncEnumerable&lt;T&gt;</c> (element type <c>T</c> is generic
    /// parameter 0 for both <c>AsyncStream&lt;T&gt;</c> and <c>AsyncThrowingStream&lt;T, Failure&gt;</c>).
    /// The throwing variant additionally surfaces its <c>finish(throwing:)</c> termination through a
    /// separate Swift producer-error callback that faults the channel, so an <c>await foreach</c>
    /// rethrows at the boundary. Use <see cref="IsThrowingStream"/> to detect the throwing variant and
    /// gate that extra error-callback wiring. An opaque <c>some AsyncSequence&lt;Element, Failure&gt;</c>
    /// rides the same bridge (see <see cref="TryGetOpaqueAsyncSequence"/>).
    /// </remarks>
    /// <param name="typeSpec">The type specification.</param>
    /// <returns><c>true</c> if the type is a supported AsyncStream/AsyncThrowingStream; otherwise, <c>false</c>.</returns>
    public bool IsAsyncStream(TypeSpec typeSpec) => IsStreamType(typeSpec);

    /// <summary>
    /// <see cref="IsAsyncStream(TypeSpec)"/> for a caller with no handler at hand: the answer reads
    /// the type alone.
    /// </summary>
    internal static bool IsStreamType(TypeSpec typeSpec)
    {
        if (TryGetOpaqueAsyncSequence(typeSpec) is not null)
            return true;

        // A member type of a stream (`AsyncStream<T>.Continuation`, `.Iterator`) carries the
        // stream's name on its outer segment; only the stream itself has no inner segment.
        if (typeSpec is not NamedTypeSpec { InnerType: null } namedType)
            return false;

        return namedType.Name == AsyncStreamTypeName
            || namedType.Name == AsyncThrowingStreamTypeName;
    }

    /// <summary>
    /// Returns the <c>AsyncSequence&lt;Element, Failure&gt;</c> constraint of an opaque
    /// <c>some [Sendable &amp;] AsyncSequence&lt;Element, Failure&gt;</c>, or null for any other type.
    /// </summary>
    /// <remarks>
    /// The stream bridge never names the stream's type: its Swift wrapper iterates the member
    /// with <c>for [try] await</c>, which an opaque sequence supports exactly as a concrete stream
    /// does, and the caller is promised only the element type and whether iteration throws, which
    /// the constraint's two arguments state. A composition with any protocol other than Swift's
    /// marker protocols promises more than the bridge carries, so it is not a stream; nor is a
    /// sequence whose arguments the interface does not spell.
    /// </remarks>
    private static NamedTypeSpec? TryGetOpaqueAsyncSequence(TypeSpec typeSpec)
    {
        if (typeSpec is not ProtocolListTypeSpec { IsOpaque: true } opaque)
            return null;

        bool namesSequence = false;
        foreach (var participant in opaque.Protocols.Keys)
        {
            if (participant.InnerType is null && participant.Name == AsyncSequenceProtocolName)
                namesSequence = true;
            else if (!ExistentialHandler.IsMarkerProtocol(participant)
                || (participant.HasModule() && participant.Module != "Swift"))
                return null;
        }
        if (!namesSequence)
            return null;

        NamedTypeSpec? constraint = null;
        foreach (var candidate in opaque.OpaqueParameterizedConstraints)
        {
            if (candidate.InnerType is not null || candidate.Name != AsyncSequenceProtocolName)
                continue;
            if (constraint is not null)
                return null;
            constraint = candidate;
        }
        return constraint is { GenericParameters.Count: 2 } ? constraint : null;
    }

    /// <summary>
    /// The element type of an opaque <c>some AsyncSequence&lt;Element, Failure&gt;</c> the stream
    /// bridge binds, or null for any other type. Type walkers that gate a stream on its element
    /// read it here: the opaque type's participants name only the bare protocol.
    /// </summary>
    internal static TypeSpec? GetOpaqueAsyncSequenceElement(TypeSpec typeSpec)
        => TryGetOpaqueAsyncSequence(typeSpec)?.GenericParameters[0];

    /// <summary>
    /// Determines whether the specified property has an AsyncStream type.
    /// </summary>
    /// <param name="propertyDecl">The property declaration.</param>
    /// <returns><c>true</c> if the property type is an AsyncStream; otherwise, <c>false</c>.</returns>
    public bool IsAsyncStream(PropertyDecl propertyDecl)
    {
        return IsAsyncStream(propertyDecl.SwiftTypeSpec);
    }

    /// <summary>
    /// Gets the element type from an AsyncStream type.
    /// AsyncStream&lt;T&gt; -> T
    /// </summary>
    /// <param name="typeSpec">The AsyncStream type specification.</param>
    /// <returns>The element type, or null if not an AsyncStream or has no generic parameter.</returns>
    public TypeSpec? GetElementType(TypeSpec typeSpec)
    {
        if (TryGetOpaqueAsyncSequence(typeSpec) is { } sequence)
            return sequence.GenericParameters[0];

        if (typeSpec is not NamedTypeSpec namedType)
            return null;

        if (!IsAsyncStream(typeSpec))
            return null;

        // AsyncStream<T> has one generic parameter
        if (namedType.GenericParameters.Count == 0)
            return null;

        return namedType.GenericParameters[0];
    }

    /// <summary>
    /// Determines whether the AsyncStream is supported for binding.
    /// The element type must be known in the type database.
    /// </summary>
    /// <param name="typeSpec">The type specification.</param>
    /// <returns><c>true</c> if the AsyncStream is supported; otherwise, <c>false</c>.</returns>
    public bool IsSupportedAsyncStream(TypeSpec typeSpec)
    {
        if (!IsAsyncStream(typeSpec))
            return false;

        var elementType = GetElementType(typeSpec);
        if (elementType == null)
            return false;

        // A concrete stream's element is a generic argument, which the member's own
        // unsupported-reference walk already visits. An opaque sequence's element is spelled only
        // by its constraint, which that walk does not read (a method returning the sequence boxes
        // it and never spells the element), so the stream bridge classifies it here.
        if (TryGetOpaqueAsyncSequence(typeSpec) is not null
            && ValidationRuleSet.ClassifyUnsupportedReference(elementType, _typeDatabase, out _)
                != ValidationRuleSet.UnsupportedReferenceKind.None)
            return false;

        // The element must be known, and so must every type the channel spells inside it: the channel
        // element is translated argument by argument, and an argument it cannot name (a tuple, a type
        // with no record) becomes the Swift.AnyType placeholder. `[(Int32, Int32)]` has an Array record
        // but would stream as IReadOnlyList<Swift.AnyType>, which marshals nothing a consumer can read.
        return _typeDatabase.TryGetTypeRecord(elementType, out _)
            && !s_anyTypePlaceholder.IsMatch(GetCSharpInternalChannelElementType(typeSpec));
    }

    /// <summary>
    /// The placeholder as a whole type name, so a resolved type whose name merely starts with it
    /// (<c>Swift.AnyTypePayload</c> under a <c>Swift</c> namespace pattern) is not taken for it. A
    /// following <c>&lt;</c> still counts: an unresolved generic (a metatype of <c>[Int32]</c>) is
    /// rendered as the placeholder with its arguments appended, <c>Swift.AnyType&lt;int&gt;</c>.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex s_anyTypePlaceholder = new(
        $@"(?<![\w.]){System.Text.RegularExpressions.Regex.Escape(TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName)}(?!\w)",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Gets the C# IAsyncEnumerable type for an AsyncStream.
    /// AsyncStream&lt;T&gt; -> IAsyncEnumerable&lt;CSharpT&gt; where CSharpT is the
    /// public-API element type (e.g., Swift `[X]` projects to `IReadOnlyList&lt;X&gt;`,
    /// not `SwiftArray&lt;X&gt;`). See <see cref="TranslatePublicElementTypeToCSharp"/>.
    /// </summary>
    /// <param name="typeSpec">The AsyncStream type specification.</param>
    /// <returns>The C# type string.</returns>
    public string GetCSharpAsyncEnumerableType(TypeSpec typeSpec)
    {
        var elementType = GetElementType(typeSpec);
        if (elementType == null)
            return "IAsyncEnumerable<object>";

        var csharpElementType = TranslatePublicElementTypeToCSharp(elementType);
        return $"IAsyncEnumerable<{csharpElementType}>";
    }

    /// <summary>
    /// Translates the element type to its C# equivalent for the public API surface,
    /// substituting boundary projections for Swift collection containers so consumers
    /// see standard .NET abstractions instead of the runtime helper types:
    /// <list type="bullet">
    ///   <item><c>Swift.Array&lt;T&gt;</c> → <c>IReadOnlyList&lt;T&gt;</c></item>
    ///   <item><c>Swift.Set&lt;T&gt;</c> → <c>IReadOnlySet&lt;T&gt;</c></item>
    ///   <item><c>Swift.Dictionary&lt;K, V&gt;</c> → <c>IReadOnlyDictionary&lt;K, V&gt;</c></item>
    /// </list>
    /// The runtime stream type (<c>SwiftPullAsyncStream&lt;SwiftArray&lt;X&gt;&gt;</c>) is
    /// returnable as <c>IAsyncEnumerable&lt;IReadOnlyList&lt;X&gt;&gt;</c> via
    /// <c>IAsyncEnumerable&lt;out T&gt;</c> covariance and the inheritance
    /// <c>SwiftArray&lt;T&gt; : IReadOnlyList&lt;T&gt;</c>. See
    /// Swift collection containers are substituted for standard .NET read-only abstractions
    /// at the public API boundary (SwiftArray → IReadOnlyList, etc.).
    /// </summary>
    private string TranslatePublicElementTypeToCSharp(TypeSpec typeSpec)
    {
        if (typeSpec is NamedTypeSpec namedType)
        {
            // Boundary projection substitution: Swift collection containers surface as
            // standard .NET read-only abstractions at the public API. Channel storage
            // still uses SwiftArray/SwiftSet/SwiftDictionary; covariance handles the
            // implicit conversion at the property getter return.
            if (namedType.Name == "Swift.Array" && namedType.GenericParameters.Count == 1)
            {
                var inner = TranslatePublicElementTypeToCSharp(namedType.GenericParameters[0]);
                return $"IReadOnlyList<{inner}>";
            }
            if (namedType.Name == "Swift.Set" && namedType.GenericParameters.Count == 1)
            {
                var inner = TranslatePublicElementTypeToCSharp(namedType.GenericParameters[0]);
                return $"IReadOnlySet<{inner}>";
            }
            if (namedType.Name == "Swift.Dictionary" && namedType.GenericParameters.Count == 2)
            {
                var k = TranslatePublicElementTypeToCSharp(namedType.GenericParameters[0]);
                var v = TranslatePublicElementTypeToCSharp(namedType.GenericParameters[1]);
                return $"IReadOnlyDictionary<{k}, {v}>";
            }
        }
        return TranslateInternalChannelElementTypeToCSharp(typeSpec);
    }

    /// <summary>
    /// Translates the element type to its C# equivalent for the internal
    /// <c>SwiftPullAsyncStream&lt;T&gt;</c> element storage. Preserves the runtime helper
    /// types (<c>SwiftArray&lt;T&gt;</c>, <c>SwiftSet&lt;T&gt;</c>,
    /// <c>SwiftDictionary&lt;K, V&gt;</c>) because the stream's element delivery copies the
    /// borrowed Swift payload through <c>SwiftMarshal</c>, which requires the runtime
    /// container shape to deserialize it.
    /// </summary>
    private string TranslateInternalChannelElementTypeToCSharp(TypeSpec typeSpec)
    {
        if (typeSpec is NamedTypeSpec namedType)
        {
            // Use the TypeSpec overload which handles pointer types, existentials, etc.
            if (_typeDatabase.TryGetTypeRecord(namedType, out var typeRecord))
            {
                var baseName = typeRecord.CSharpTypeName.FullyQualifiedName;

                // Pointer types (UnsafeMutablePointer<T> etc.) map to non-generic IntPtr —
                // don't append generic parameters to a non-generic C# type.
                if (typeRecord == TypeDatabaseExtensions.IntPtrType)
                    return baseName;

                // Preserve generic parameters (e.g., Swift.Array<Element> → SwiftArray<Element>)
                if (namedType.GenericParameters.Count > 0)
                {
                    var translatedParams = namedType.GenericParameters
                        .Select(p => TranslateInternalChannelElementTypeToCSharp(p))
                        .ToList();
                    return $"{baseName}<{string.Join(", ", translatedParams)}>";
                }

                return baseName;
            }
        }

        return TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName;
    }

    /// <summary>
    /// Determines if the AsyncStream is a throwing stream.
    /// AsyncThrowingStream can throw errors during iteration.
    /// </summary>
    /// <param name="typeSpec">The type specification.</param>
    /// <returns><c>true</c> if this is an AsyncThrowingStream; otherwise, <c>false</c>.</returns>
    public bool IsThrowingStream(TypeSpec typeSpec)
    {
        // An opaque sequence throws unless its Failure is Never.
        if (TryGetOpaqueAsyncSequence(typeSpec) is { } sequence)
            return sequence.GenericParameters[1] is not NamedTypeSpec { Name: "Swift.Never", InnerType: null };

        if (typeSpec is not NamedTypeSpec namedType)
            return false;

        return namedType.Name == AsyncThrowingStreamTypeName;
    }

    /// <summary>
    /// Gets the symbol of an AsyncStream property's open wrapper. It doubles as the Swift function
    /// name and the <c>@_cdecl</c> symbol the C# P/Invoke names, so it carries the <c>SBW_</c>
    /// wrapper prefix that <see cref="BindingsGeneration.WrapperSymbolIntegrityGate"/> reconciles.
    /// </summary>
    /// <remarks>
    /// Keyed by the module and the parent's full type path (<see cref="TypeScopedWrapperSymbol"/>),
    /// not the parent's leaf name: two nested types sharing a leaf name, or two modules in one
    /// wrapper library, would otherwise export one symbol for two properties.
    /// </remarks>
    /// <param name="propertyDecl">The property declaration.</param>
    /// <returns>The Swift wrapper function name.</returns>
    public string GetSwiftWrapperFunctionName(PropertyDecl propertyDecl)
    {
        if (propertyDecl.ParentDecl is not TypeDecl typeDecl)
            return $"SBW_StreamOpen_Module_{propertyDecl.Name}";
        return TypeScopedWrapperSymbol.Build(
            "SBW_StreamOpen",
            typeDecl.SwiftTypeName.Module,
            TypeScopedWrapperSymbol.TypePath(typeDecl),
            propertyDecl.Name,
            TypeScopedWrapperSymbol.PropertyDisambiguator(propertyDecl),
            TypeScopedWrapperSymbol.IsSpellingShared(propertyDecl));
    }

    /// <summary>
    /// Gets the C# element type name for the public API surface of an AsyncStream
    /// (i.e., the <c>T</c> in the property's <c>IAsyncEnumerable&lt;T&gt;</c> return).
    /// Substitutes boundary projections for Swift collection containers — see
    /// <see cref="TranslatePublicElementTypeToCSharp"/>.
    /// </summary>
    /// <param name="typeSpec">The AsyncStream type specification.</param>
    /// <returns>The public-API C# element type name.</returns>
    public string GetCSharpElementType(TypeSpec typeSpec)
    {
        var elementType = GetElementType(typeSpec);
        if (elementType == null)
            return "object";

        return TranslatePublicElementTypeToCSharp(elementType);
    }

    /// <summary>
    /// Gets the C# element type name for the internal <c>SwiftPullAsyncStream&lt;T&gt;</c>
    /// element storage. Preserves runtime helper containers
    /// (<c>SwiftArray&lt;T&gt;</c> etc.) because the stream's element callback uses
    /// <c>SwiftMarshal.MarshalFromSwift&lt;TElement&gt;</c>, which needs the runtime
    /// container shape to deserialize the Swift payload. See
    /// <see cref="TranslateInternalChannelElementTypeToCSharp"/>.
    /// </summary>
    public string GetCSharpInternalChannelElementType(TypeSpec typeSpec)
    {
        var elementType = GetElementType(typeSpec);
        if (elementType == null)
            return "object";

        return TranslateInternalChannelElementTypeToCSharp(elementType);
    }
}
