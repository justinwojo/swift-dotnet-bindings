// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Helper class for handling existential types (protocol types and protocol compositions) in Swift bindings.
/// Existential types in Swift are represented using existential containers that hold the value,
/// type metadata, and protocol witness tables.
/// </summary>
public class ExistentialHandler
{
    private readonly ITypeDatabase _typeDatabase;
    private SortedDictionary<string, List<string>>? _compositionCollector;

    /// <summary>
    /// Maximum number of protocol witness tables supported.
    /// This corresponds to ExistentialContainer1 through ExistentialContainer8.
    /// </summary>
    public const int MaxSupportedWitnessTables = 8;

    /// <summary>
    /// The name of the module currently being generated. When set, cross-module
    /// protocol references are qualified with the protocol's module namespace.
    /// </summary>
    public string? CurrentModuleName { get; set; }

    /// <summary>
    /// Optional concrete specialization engine for discovering known conformers
    /// of PAT protocols. When set, existentials for PAT protocols with finite
    /// known conformers use ExistentialUnion (try-cast) instead of falling back to object.
    /// </summary>
    public ConcreteSpecializationEngine? SpecializationEngine { get; set; }

    public ExistentialHandler(ITypeDatabase typeDatabase, SortedDictionary<string, List<string>>? compositionCollector = null)
    {
        _typeDatabase = typeDatabase;
        _compositionCollector = compositionCollector;
    }

    /// <summary>
    /// True when <paramref name="containerType"/> names an opaque existential container that an
    /// owned-return proxy ADOPTS at +1 — <c>ExistentialContainer1</c> (single-protocol <c>any P</c>)
    /// through <c>ExistentialContainer8</c> (composition <c>any A &amp; B &amp; …</c>). The proxy then
    /// releases the container's value-witness retains on Dispose/finalize through the existential's
    /// own metadata, which destroys exactly the one conforming value the container holds regardless
    /// of how many witness-table words precede it (extra protocols add witness tables, not payloads).
    /// <c>ExistentialContainer0</c> (bare <c>Any</c>) is a value type with no proxy ownership and is
    /// excluded; the well-known <c>AnyError</c> reference type carries its own self-owning release and
    /// likewise does not flow through this proxy predicate.
    /// <para>
    /// Gated on the container TYPE, not the declared protocol count: ObjC filtering can drop protocols,
    /// so a protocol-list count diverges from the emitted EC width (see the mixed-composition guard in
    /// constraints), but the container type string is authoritative for which proxy ctor was emitted.
    /// </para>
    /// </summary>
    public static bool IsOwnedExistentialContainerType(string? containerType)
    {
        if (string.IsNullOrEmpty(containerType))
            return false;
        const string marker = "ExistentialContainer";
        var idx = containerType.LastIndexOf(marker, StringComparison.Ordinal);
        if (idx < 0)
            return false;
        var suffix = containerType.Substring(idx + marker.Length);
        // EC1..EC8 own a payload; EC0 (n == 0), non-numeric suffixes (e.g. "Heap"), and any
        // n past MaxSupportedWitnessTables (no runtime metadata case, no emitted proxy ctor)
        // are excluded — keep the shared ownership gate fail-closed.
        return int.TryParse(suffix, out var n) && n >= 1 && n <= MaxSupportedWitnessTables;
    }

    /// <summary>
    /// The owned-transfer constructor argument (<c>, ownsContainer: true</c>) for a well-known
    /// existential wrapper that adopts a Swift-returned value at +1, or empty. <c>Swift.Error</c>
    /// projects to <see cref="Swift.Foundation.AnyError"/>, a self-owning reference type that
    /// releases the adopted boxed error on Dispose/finalize. Emitted at every Swift→C# owned
    /// transfer (method/property returns and enum-payload extractions); borrowed closure
    /// parameters omit it so they release nothing. Empty for any other well-known type, which has
    /// no ownership-aware constructor.
    /// </summary>
    public static string WellKnownOwnedTransferArg(string? wellKnownType) =>
        wellKnownType == "Swift.Foundation.AnyError" ? ", ownsContainer: true" : string.Empty;

    /// <summary>
    /// The C#→Swift counterpart of <see cref="WellKnownOwnedTransferArg"/>: the expression that hands
    /// Swift a well-known existential at +1 (a closure result, a reverse-dispatch return), or null for
    /// a type with no owned hand-off. <c>Swift.Foundation.AnyError</c> only lends its boxed error, so
    /// the runtime retains the box for Swift.
    /// </summary>
    public static string? WellKnownOwnedHandOff(string? wellKnownType, string valueExpression) =>
        wellKnownType == "Swift.Foundation.AnyError"
            ? $"Swift.Runtime.ExistentialContainerFactory.CreateOwnedErrorExistential({valueExpression})"
            : null;

    /// <summary>The public type a PAT existential with known conformers takes in a read position.</summary>
    public const string ExistentialUnionType = "Swift.Runtime.ExistentialUnion";

    /// <summary>
    /// Whether <paramref name="publicType"/> is a carrier with no proxy class (<c>object</c>, or the
    /// read-only <see cref="ExistentialUnionType"/>), for which <see cref="NoProxyExistentialRead"/>
    /// builds the read.
    /// </summary>
    public static bool IsNoProxyExistentialCarrier(string publicType) =>
        publicType == "object" || publicType == ExistentialUnionType;

    /// <summary>
    /// The C# expression that hands an existential with no proxy class to C# as
    /// <paramref name="publicType"/> (<c>object</c> or <see cref="ExistentialUnionType"/>).
    /// </summary>
    /// <remarks>
    /// A read used to box the raw container into <c>object</c>, or wrap it in a union that never
    /// released it: an owned (+1) return leaked the value on every read, and a borrowed read
    /// (an argument, an element read in place) handed out a container that dangled once its owner
    /// released it. Both carriers now own exactly one <c>+1</c>: an owned read is adopted, a borrowed
    /// one is copied with its own retain. The runtime releases it on Dispose or finalization.
    /// </remarks>
    /// <param name="publicType"><c>object</c> or <see cref="ExistentialUnionType"/>.</param>
    /// <param name="containerType">The opaque container type (<c>Swift.Runtime.ExistentialContainerN</c>).</param>
    /// <param name="containerExpression">The container value (an <c>ExistentialContainerN</c>, or a class-bound carrier).</param>
    /// <param name="classBound">True when the existential is class-bound: its +1 is the class reference.</param>
    /// <param name="owned">True when Swift handed the container over at +1.</param>
    public static string NoProxyExistentialRead(string publicType, string containerType, string containerExpression,
        bool classBound, bool owned)
    {
        var classBoundArg = classBound ? "true" : "false";
        if (publicType == ExistentialUnionType)
            return owned
                ? $"new Swift.Runtime.ExistentialUnion({containerExpression}, ownsContainer: true, classBound: {classBoundArg})"
                : $"Swift.Runtime.ExistentialUnion.FromBorrowed({containerExpression}, classBound: {classBoundArg})";
        // A class-bound carrier widens to the 1-witness container (ClassExistentialContainer1's
        // implicit conversion), whose Payload0 is the class reference the box releases.
        var carrier = classBound ? "Swift.Runtime.ExistentialContainer1" : containerType;
        return owned
            ? $"new Swift.Runtime.SwiftExistential<{carrier}>({containerExpression}, classBound: {classBoundArg})"
            : $"Swift.Runtime.SwiftExistential<{carrier}>.FromBorrowed({containerExpression}, classBound: {classBoundArg})";
    }

    /// <summary>
    /// The C# expression that hands an <c>object</c> existential with no proxy class to Swift at
    /// +1 (a closure result Swift takes ownership of), or null for a container this has no owned
    /// mint for (<c>ExistentialContainer0</c>).
    /// </summary>
    /// <remarks>
    /// The value is whatever the C# code holds for the existential: the owning box a read returned
    /// (<c>SwiftExistential</c>, <see cref="ExistentialUnionType"/>), which only lends its container,
    /// or a boxable conformer. An unboxing cast would throw on the box, and handing its borrowed
    /// bytes to Swift as +1 would release the box's own reference. The factory mints an independent
    /// +1 from a borrowed container and donates one a boxable conformer already minted.
    /// </remarks>
    public static string? NoProxyExistentialToOwnedContainer(string containerType, string valueExpression, bool classBound)
    {
        if (containerType.EndsWith("ClassExistentialContainer1", StringComparison.Ordinal))
            return $"Swift.Runtime.ExistentialContainerFactory.CreateOwnedClassCarrier<object>({valueExpression})";
        if (!IsOwnedExistentialContainerType(containerType))
            return null;
        if (containerType.EndsWith("ExistentialContainer1", StringComparison.Ordinal))
            return $"Swift.Runtime.ExistentialContainerFactory.CreateOwnedExistential1<object>({valueExpression}, classBoundCarrier: {(classBound ? "true" : "false")})";
        return $"Swift.Runtime.ExistentialContainerFactory.CreateOwnedCompositionExistential<object, {containerType}>({valueExpression})";
    }

    /// <summary>
    /// True for <c>AnyObject</c>, alone or with marker protocols (<c>AnyObject &amp; Sendable</c>):
    /// an existential whose value is one class reference and no witness table.
    /// </summary>
    /// <remarks>
    /// It crosses a <c>@_cdecl</c> wrapper the way every existential does, through a pointer to a
    /// cell holding the value: Swift copies an argument out with <c>load(as:)</c> and writes a result
    /// into the caller's buffer with <c>initializeMemory(as:)</c>. Only the cell differs, one word
    /// rather than the opaque container, so the C# side builds and reads that word itself
    /// (<see cref="AnyObjectArgumentFactory"/>, <see cref="AnyObjectCellRead"/>,
    /// <see cref="AnyObjectOwnedHandOff"/>) and keeps the public type <c>object</c>, carrying the
    /// reference in the class-bound form of <c>SwiftExistential&lt;ExistentialContainer1&gt;</c>.
    /// Treating it as a one-witness opaque container handed Swift the address of a five-word
    /// container where it read an object, and read five words out of a one-word result.
    /// </remarks>
    public static bool IsAnyObjectExistential(ProtocolListTypeSpec protocolList, ITypeDatabase? typeDatabase)
    {
        var nonMarker = GetNonMarkerProtocols(protocolList, typeDatabase);
        return nonMarker.Count == 1 && IsAnyObjectName(nonMarker[0].Name);
    }

    private static bool IsAnyObjectName(string name) => name is "AnyObject" or "Swift.AnyObject";

    /// <summary>
    /// The runtime factory an <c>AnyObject</c> argument is built with. Its call shape matches
    /// <c>GetOrCreate&lt;object&gt;(value, out owns, out keepAlive)</c>: it borrows the reference
    /// (owns is always false) and roots <c>value</c> as the keep-alive across the call.
    /// </summary>
    public const string AnyObjectArgumentFactory = "Swift.Runtime.ExistentialContainerFactory.GetOrCreateObjectReference";

    /// <summary>
    /// Reads the one-word <c>AnyObject</c> cell at <paramref name="cellExpression"/> into the
    /// container the class-bound <c>SwiftExistential</c> carries. The read takes no retain.
    /// </summary>
    public static string AnyObjectCellRead(string cellExpression) =>
        $"Swift.Runtime.ExistentialContainerFactory.ReadObjectReference({cellExpression})";

    /// <summary>
    /// The <c>object</c> an <c>AnyObject</c> result cell is read into: the class-bound
    /// <c>SwiftExistential</c>, adopting the +1 Swift wrote into the caller's buffer.
    /// </summary>
    public static string AnyObjectResultToObject(string cellExpression) =>
        NoProxyExistentialRead("object", "Swift.Runtime.ExistentialContainer1", AnyObjectCellRead(cellExpression),
            classBound: true, owned: true);

    /// <summary>
    /// The container that hands <paramref name="valueExpression"/> to Swift as an owned
    /// <c>AnyObject</c> (a reverse-dispatch result Swift takes over): one retained reference in
    /// <c>Payload0</c>, which Swift moves out of the first word.
    /// </summary>
    public static string AnyObjectOwnedHandOff(string valueExpression) =>
        $"Swift.Runtime.ExistentialContainerFactory.CreateOwnedObjectReference({valueExpression})";

    /// <summary>
    /// Sets the composition collector on this handler for late injection.
    /// </summary>
    /// <remarks>
    /// IHandler.Marshal() creates environments (and their ExistentialHandler) before TypeHandlerContext
    /// is available, so the collector is null at construction. IHandler.Emit() receives the context and
    /// injects the collector here. We mutate the existing handler rather than recreating the environment
    /// because downstream code (SignatureHandler, WrapperEmitter) already holds references to this instance.
    /// </remarks>
    public void SetCompositionCollector(SortedDictionary<string, List<string>> collector)
    {
        _compositionCollector = collector;
    }

    /// <summary>
    /// The composition collector this handler registers composition interfaces into, if any.
    /// </summary>
    internal SortedDictionary<string, List<string>>? CompositionCollector => _compositionCollector;

    /// <summary>
    /// True when <paramref name="protocol"/> is one of the standard library's own marker protocols
    /// (<c>Swift.Sendable</c>, <c>Swift.Copyable</c>, <c>Swift.Escapable</c>,
    /// <c>Swift.SendableMetatype</c>, <c>Swift.BitwiseCopyable</c>): no witness table, no C#
    /// representation. Decided by identity, not by name: a library's own protocol that shares a
    /// marker's name (<c>MyLib.Sendable</c>) is a real protocol with a witness table, so it is not a
    /// marker. A bare name is the standard library's, the only spelling the ABI dump gives one without
    /// its module.
    /// </summary>
    /// <remarks>
    /// This form knows only the standard library's markers. A library can declare markers of its own
    /// (<c>@_marker protocol Tag {}</c>), which the ABI descriptor flags and only the type database
    /// records; every caller that counts witness tables or names a container's protocols uses
    /// <see cref="IsMarkerProtocol(NamedTypeSpec, ITypeDatabase?)"/>.
    /// </remarks>
    public static bool IsMarkerProtocol(NamedTypeSpec protocol)
        => TypeDatabaseExtensions.IsStdlibMarkerProtocol(
            protocol.HasModule() ? protocol.Name : $"Swift.{protocol.Name}");

    /// <summary>
    /// True when <paramref name="protocol"/> is a marker protocol: one of the standard library's
    /// (<see cref="IsMarkerProtocol(NamedTypeSpec)"/>), or a protocol whose declaration the ABI
    /// descriptor marks as a marker (<see cref="TypeRecordFlags.MarkerProtocol"/>, from
    /// <c>@_marker</c>), in this module or a dependency whose database records it. A marker has no
    /// witness table, so it does not count toward an existential's container arity.
    /// </summary>
    public static bool IsMarkerProtocol(NamedTypeSpec protocol, ITypeDatabase? typeDatabase)
    {
        if (IsMarkerProtocol(protocol))
            return true;
        // The standard library's markers are a closed set, all known by name above. Not probing
        // its other protocols also keeps a classification free of the resolver's side effects
        // (resolving Swift.Error records the Apple supplement's AnyError).
        if (typeDatabase is null || !protocol.HasModule()
            || protocol.Name.StartsWith("Swift.", StringComparison.Ordinal))
            return false;
        try
        {
            return typeDatabase.TryGetTypeRecord(SwiftTypeName.FromTypeSpec(protocol), out var record)
                && record.Kind == TypeRecordKind.Protocol
                && (record.Flags & TypeRecordFlags.MarkerProtocol) != 0;
        }
        catch (ArgumentException)
        {
            // A name the type database cannot parse has no record to mark it.
            return false;
        }
    }

    /// <summary>
    /// Returns the non-marker protocols in a composition — excluding only marker protocols.
    /// Used for ABI-sensitive logic (EC container type, container size) where ObjC protocols
    /// DO contribute witness tables. Only markers are excluded (they have no witness tables).
    /// <paramref name="typeDatabase"/> identifies a library's own markers; without one only the
    /// standard library's are recognised.
    /// </summary>
    public static IReadOnlyList<NamedTypeSpec> GetNonMarkerProtocols(ProtocolListTypeSpec protocolList, ITypeDatabase? typeDatabase)
    {
        return protocolList.Protocols.Keys
            .Where(p => !IsMarkerProtocol(p, typeDatabase))
            .ToList();
    }

    /// <summary>
    /// Returns the effective protocols in a composition — excluding both marker protocols and ObjC module types.
    /// Used for public API naming (proxy classes, interface names) where ObjC module types have no
    /// emitted interfaces and markers have no C# representation. NOT for ABI/container size computation.
    /// </summary>
    public static IReadOnlyList<NamedTypeSpec> GetEffectiveProtocols(ProtocolListTypeSpec protocolList, ITypeDatabase? typeDatabase)
    {
        return protocolList.Protocols.Keys
            .Where(p => !IsMarkerProtocol(p, typeDatabase) && !TypeDatabaseExtensions.IsObjCExistentialBridgedProtocol(p))
            .ToList();
    }

    /// <summary>The non-marker protocols of a composition, by this handler's type database.</summary>
    private IReadOnlyList<NamedTypeSpec> NonMarkerProtocols(ProtocolListTypeSpec protocolList)
        => GetNonMarkerProtocols(protocolList, _typeDatabase);

    /// <summary>The effective protocols of a composition, by this handler's type database.</summary>
    private IReadOnlyList<NamedTypeSpec> EffectiveProtocols(ProtocolListTypeSpec protocolList)
        => GetEffectiveProtocols(protocolList, _typeDatabase);

    /// <summary>
    /// Returns true when the composition includes at least one non-protocol participant
    /// (e.g., a class, struct, or enum). Swift permits class-constrained existentials like
    /// <c>ClassA &amp; ProtoP</c>, but C# has no <c>I{ClassA}</c> interface and the ABI
    /// container is a class-bounded existential with a different layout than a regular
    /// composition. We flag these so that <see cref="GetPublicExistentialType"/> collapses
    /// them to <c>object</c> instead of synthesising a broken <c>I...And...</c> interface.
    /// Iterates the RAW protocol list (not <see cref="GetEffectiveProtocols"/>) because
    /// that helper strips ObjC-module participants up front, which would hide exactly
    /// the class-bounded shape (e.g., <c>Foundation.NSObject &amp; SomeProtocol</c>) we
    /// are trying to catch here.
    /// </summary>
    public bool CompositionHasNonProtocolParticipant(ProtocolListTypeSpec protocolList)
    {
        foreach (var p in protocolList.Protocols.Keys)
        {
            if (IsMarkerProtocol(p, _typeDatabase))
                continue;

            // Swift-side: resolved TypeRecord with a non-protocol kind.
            try
            {
                var swiftTypeName = SwiftTypeName.FromTypeSpec(p);
                if (_typeDatabase.TryGetTypeRecord(swiftTypeName, out var typeRecord))
                {
                    if (typeRecord.Kind == TypeRecordKind.Class ||
                        typeRecord.Kind == TypeRecordKind.Struct ||
                        typeRecord.Kind == TypeRecordKind.Enum)
                    {
                        return true;
                    }
                    // A protocol TypeRecord is unambiguously a protocol participant.
                    if (typeRecord.Kind == TypeRecordKind.Protocol)
                        continue;
                }
            }
            catch
            {
                // FromTypeSpec may throw for malformed names — fall through to the
                // ObjC root-class heuristic below before giving up.
            }

            // Auto-bridged ObjC root classes: NSObject/NSProxy are the only canonical
            // ObjC class roots we can identify purely from the type name. Anything
            // else in Foundation/ObjectiveC could be either a class or a protocol
            // (NSCoding, NSCopying, etc.), so we do NOT treat generic "ObjC module
            // type" as class-bounded — only the narrow root-class set.
            if (p.HasModule() &&
                (p.Module == "Foundation" || p.Module == "ObjectiveC") &&
                AppleFrameworkRegistry.IsKnownObjCRootClass(p.NameWithoutModule))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True when a library's own marker participant gives the existential a layout no carrier here
    /// mirrors, though it adds no witness table. A class-bound marker (<c>@_marker protocol Tag:
    /// AnyObject</c>) makes it a class existential: <c>any Tag</c> is one class reference and
    /// <c>any P &amp; Tag</c> a reference beside P's table. Beside <c>Error</c> alone, a marker takes
    /// the composition off the boxed-error representation, which is <c>any Error</c>'s only: <c>any
    /// Error &amp; Tag</c> is an opaque one-table container, and no proxy carries Error's table.
    /// </summary>
    public bool MarkerChangesTheLayout(ProtocolListTypeSpec protocolList)
    {
        var customMarkers = protocolList.Protocols.Keys
            .Where(p => !IsMarkerProtocol(p) && IsMarkerProtocol(p, _typeDatabase))
            .ToList();
        if (customMarkers.Count == 0)
            return false;
        if (customMarkers.Any(p => IsClassBoundMarker(p, _typeDatabase)))
            return true;
        var nonMarker = NonMarkerProtocols(protocolList);
        return nonMarker.Count == 1 && nonMarker[0].Name == "Swift.Error";
    }

    /// <summary>
    /// True when <paramref name="typeSpec"/> is, or holds as a tuple element, generic argument or
    /// closure argument or result, an existential for which <see cref="MarkerChangesTheLayout"/>
    /// holds. For positions no member validation covers (an enum case's payload), where an
    /// <c>Optional</c> or <c>Array</c> of such an existential would otherwise mint its container.
    /// </summary>
    public bool ContainsLayoutChangingMarker(TypeSpec typeSpec)
    {
        switch (typeSpec)
        {
            case TupleTypeSpec tuple:
                return tuple.Elements.Any(ContainsLayoutChangingMarker);
            case ClosureTypeSpec closure:
                return ContainsLayoutChangingMarker(closure.Arguments) || ContainsLayoutChangingMarker(closure.ReturnType);
            case NamedTypeSpec named when named.GenericParameters.Any(ContainsLayoutChangingMarker):
                return true;
        }
        if (!IsExistential(typeSpec))
            return false;
        var protocolList = ToProtocolListTypeSpec(typeSpec);
        return protocolList != null && MarkerChangesTheLayout(protocolList);
    }

    /// <summary>Whether a marker participant is class-bound, by its type record (the standard library's markers are not).</summary>
    private static bool IsClassBoundMarker(NamedTypeSpec marker, ITypeDatabase? typeDatabase)
    {
        if (typeDatabase == null || !marker.HasModule() || marker.Name.StartsWith("Swift.", StringComparison.Ordinal))
            return false;
        try
        {
            return typeDatabase.TryGetTypeRecord(SwiftTypeName.FromTypeSpec(marker), out var record)
                && record.Kind == TypeRecordKind.Protocol
                && (record.Flags & TypeRecordFlags.MarkerProtocol) != 0
                && (record.Flags & TypeRecordFlags.ClassBound) != 0;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Determines whether the specified argument declaration represents an existential type
    /// (a protocol type or protocol composition).
    /// </summary>
    /// <param name="argumentDecl">The argument declaration.</param>
    /// <returns><c>true</c> if the argument's Swift type is an existential; otherwise, <c>false</c>.</returns>
    public bool IsExistential(ArgumentDecl argumentDecl) =>
        argumentDecl.SwiftTypeSpec is ProtocolListTypeSpec;

    /// <summary>
    /// Determines whether the specified property declaration represents an existential type.
    /// </summary>
    /// <param name="propertyDecl">The property declaration.</param>
    /// <returns><c>true</c> if the property's Swift type is an existential; otherwise, <c>false</c>.</returns>
    public bool IsExistential(PropertyDecl propertyDecl) =>
        propertyDecl.SwiftTypeSpec is ProtocolListTypeSpec;

    /// <summary>
    /// Determines whether the specified type spec represents an existential type.
    /// This includes both protocol compositions (ProtocolListTypeSpec) and single-protocol
    /// existentials (NamedTypeSpec with IsAny = true). An existential metatype (<c>any P.Type</c>)
    /// also parses with IsAny but is not an existential value: swiftc passes and returns it as the
    /// dynamic type's metadata and witness tables, not a boxed container, so it is a metatype here.
    /// </summary>
    /// <param name="typeSpec">The type specification.</param>
    /// <returns><c>true</c> if the type spec is an existential; otherwise, <c>false</c>.</returns>
    public bool IsExistential(TypeSpec typeSpec) =>
        typeSpec is ProtocolListTypeSpec ||
        (typeSpec is NamedTypeSpec namedTypeSpec && IsExistentialValue(namedTypeSpec));

    /// <summary>
    /// A single-protocol existential value: <c>any P</c>, not the existential metatype <c>any P.Type</c>.
    /// </summary>
    internal static bool IsExistentialValue(NamedTypeSpec namedTypeSpec) =>
        namedTypeSpec.IsAny && !WrapperValidation.IsMetatypeType(namedTypeSpec);

    /// <summary>
    /// Gets the ProtocolListTypeSpec from an argument declaration.
    /// </summary>
    /// <param name="argumentDecl">The argument declaration.</param>
    /// <returns>The ProtocolListTypeSpec if the argument is an existential; otherwise, null.</returns>
    public ProtocolListTypeSpec? GetProtocolListTypeSpec(ArgumentDecl argumentDecl) =>
        argumentDecl.SwiftTypeSpec as ProtocolListTypeSpec;

    /// <summary>
    /// Gets the ProtocolListTypeSpec from a property declaration.
    /// </summary>
    /// <param name="propertyDecl">The property declaration.</param>
    /// <returns>The ProtocolListTypeSpec if the property is an existential; otherwise, null.</returns>
    public ProtocolListTypeSpec? GetProtocolListTypeSpec(PropertyDecl propertyDecl) =>
        propertyDecl.SwiftTypeSpec as ProtocolListTypeSpec;

    /// <summary>
    /// Converts a type spec to a ProtocolListTypeSpec if it represents an existential.
    /// For ProtocolListTypeSpec, returns as-is.
    /// For NamedTypeSpec with IsAny=true (single protocol existential), creates a ProtocolListTypeSpec with one protocol.
    /// </summary>
    /// <param name="typeSpec">The type specification.</param>
    /// <returns>A ProtocolListTypeSpec representing the existential, or null if not an existential.</returns>
    public ProtocolListTypeSpec? ToProtocolListTypeSpec(TypeSpec typeSpec)
    {
        if (typeSpec is ProtocolListTypeSpec protocolList)
            return protocolList;

        if (typeSpec is NamedTypeSpec namedTypeSpec && IsExistentialValue(namedTypeSpec))
        {
            // Single protocol existential: "any SomeProtocol" → ProtocolListTypeSpec with one protocol
            return new ProtocolListTypeSpec(new[] { namedTypeSpec });
        }

        return null;
    }

    /// <summary>
    /// Gets the number of protocols in an existential type.
    /// </summary>
    /// <param name="protocolList">The protocol list type specification.</param>
    /// <returns>The number of protocols.</returns>
    public int GetProtocolCount(ProtocolListTypeSpec protocolList) =>
        protocolList.Protocols.Count;

    /// <summary>
    /// Determines whether the existential type is the special "Any" type (zero protocols).
    /// </summary>
    /// <param name="protocolList">The protocol list type specification.</param>
    /// <returns><c>true</c> if this is the "Any" type; otherwise, <c>false</c>.</returns>
    public bool IsAnyType(ProtocolListTypeSpec protocolList) =>
        protocolList.Protocols.Count == 0;

    /// <summary>
    /// Returns true if the protocol list represents bare 'Any' (0 protocols in the original list).
    /// Only matches literal Swift 'Any' — NOT pure-marker compositions like 'any Sendable'
    /// (which also have 0 effective protocols after marker filtering, but are semantically distinct).
    /// Bare Any is intentionally supported for container elements (e.g., Dictionary&lt;String, Any&gt;).
    /// </summary>
    /// <param name="protocolList">The protocol list type specification.</param>
    /// <returns><c>true</c> if this is bare Any; otherwise, <c>false</c>.</returns>
    public bool IsBareAny(ProtocolListTypeSpec protocolList) =>
        protocolList.Protocols.Count == 0;

    /// <summary>
    /// Returns true when the existential's ABI container is the zero-witness-table
    /// <see cref="Swift.Runtime.ExistentialContainer0"/> — i.e. bare <c>Any</c> (no protocols) OR a
    /// marker-only composition (<c>any Sendable</c>, <c>any Sendable &amp; Copyable</c>) whose protocols
    /// all filter out as markers. Both lower to the SAME ABI: a 5-word opaque existential carrying zero
    /// witness tables, marshalled via <c>ExistentialContainer0.Box</c>/<c>Unbox</c>. This is the
    /// container/projection-relevant notion of "bare Any" — broader than <see cref="IsBareAny"/>, which
    /// matches ONLY the literal zero-protocol <c>Any</c> (the two are distinct in Swift source but
    /// indistinguishable at the existential-container ABI). Mirrors the <see cref="GetCSharpExistentialType"/>
    /// container-arity computation (<c>GetNonMarkerProtocols(...).Count</c> == 0 ⟺ Container0). An
    /// ObjC-only existential is deliberately NOT included: an ObjC protocol contributes a witness table
    /// (Container1), so it is not zero-witness and has no Box/Unbox path. Nor is a composition with a
    /// library's class-bound marker (<c>@_marker protocol Tag: AnyObject</c>): <c>any Tag</c> is one
    /// class reference, not the opaque container, so it takes the refused path
    /// (<see cref="MarkerChangesTheLayout"/>).
    /// </summary>
    public static bool IsZeroWitnessExistential(ProtocolListTypeSpec protocolList, ITypeDatabase? typeDatabase) =>
        GetNonMarkerProtocols(protocolList, typeDatabase).Count == 0
        && !protocolList.Protocols.Keys.Any(p => IsClassBoundMarker(p, typeDatabase));

    /// <summary>
    /// Determines whether the existential type is a supported type.
    /// Currently supports:
    /// - Protocol compositions with 0-8 protocols (Any through 8-protocol compositions)
    /// - Only protocols without associated types (PATs are not fully supported)
    /// - Pure protocol compositions (no class-bounded participants — see
    ///   <see cref="CompositionHasNonProtocolParticipant"/>). Class-bounded compositions
    ///   use a different ABI container layout and would need their own marshalling
    ///   path; they are skipped entirely so callers can't try to box a concrete class
    ///   through the regular ExistentialContainerN route.
    /// </summary>
    /// <param name="protocolList">The protocol list type specification.</param>
    /// <returns><c>true</c> if the existential is supported; otherwise, <c>false</c>.</returns>
    public bool IsSupportedExistential(ProtocolListTypeSpec protocolList)
    {
        // Check witness table count limit
        if (protocolList.Protocols.Count > MaxSupportedWitnessTables)
            return false;

        // Class-bounded compositions (e.g. `any ClassA & ProtoP`, `any NSObject & SomeProtocol`)
        // box through a class-bounded existential container with a different layout than
        // the regular ExistentialContainerN shape. We have no marshalling path for them,
        // and degrading the public parameter to `object` still leaves the emitted body
        // casting to `ISwiftExistentialConvertible<ExistentialContainer2>` — which the
        // concrete class does not implement and which throws at the first real call.
        // Reject the whole member instead.
        if (CompositionHasNonProtocolParticipant(protocolList) || MarkerChangesTheLayout(protocolList))
            return false;

        // All protocols in the composition must be known
        foreach (var protocol in protocolList.Protocols.Keys)
        {
            // For now, we allow any protocol since we can't easily determine
            // if it has associated types from the type spec alone.
            // The runtime will handle the actual conformance checking.
        }

        return true;
    }

    /// <summary>
    /// Gets the appropriate C# existential container type for the given protocol list.
    /// </summary>
    /// <param name="protocolList">The protocol list type specification.</param>
    /// <returns>The C# existential container type name.</returns>
    public string GetCSharpExistentialType(ProtocolListTypeSpec protocolList)
    {
        var count = NonMarkerProtocols(protocolList).Count;
        return $"Swift.Runtime.ExistentialContainer{count}";
    }

    /// <summary>
    /// Returns true when the composition is a single class-bound (superclass- or
    /// <c>AnyObject</c>-constrained) protocol. Such existentials use the 2-word
    /// <c>[classRef][witnessTable]</c> class-existential ABI (16-byte stride),
    /// not the 5-word <see cref="OpaqueExistentialContainer"/> opaque layout.
    /// Marshalling them through <c>ExistentialContainer1</c> (40-byte stride) over-reads
    /// array elements and crashes; <c>ClassExistentialContainer1</c> carries the correct
    /// stride. Only arity 1 is handled — multi-protocol class-bound compositions are
    /// rejected upstream by <see cref="CompositionHasNonProtocolParticipant"/>.
    /// </summary>
    /// <param name="protocolList">The protocol list type specification.</param>
    /// <returns><c>true</c> for a single class-bound protocol existential.</returns>
    public bool IsClassBoundArity1Existential(ProtocolListTypeSpec protocolList)
    {
        var nonMarker = NonMarkerProtocols(protocolList);
        if (nonMarker.Count != 1)
            return false;

        try
        {
            var swiftTypeName = SwiftTypeName.FromTypeSpec(nonMarker[0]);
            if (_typeDatabase.TryGetTypeRecord(swiftTypeName, out var typeRecord) &&
                typeRecord.Kind == TypeRecordKind.Protocol)
            {
                // An @objc protocol's existential is a single 8-byte ObjC object pointer with
                // no Swift witness-table word and no `…Mp` descriptor (even when also ClassBound
                // via AnyObject/NSObjectProtocol). The 16-byte ClassExistentialContainer1 carrier
                // would over-size it AND its metadata registration needs the missing descriptor,
                // so route @objc existentials through the descriptor-free opaque container path.
                if ((typeRecord.Flags & TypeRecordFlags.ObjCProtocol) != 0)
                    return false;
                return (typeRecord.Flags & TypeRecordFlags.ClassBound) != 0;
            }
        }
        catch
        {
            // Unresolvable type name — treat as non-class-bound and fall through to
            // the regular opaque container path.
        }

        return false;
    }

    /// <summary>
    /// True when every non-marker protocol of the composition is a known Swift protocol that is
    /// neither class-bound nor <c>@objc</c>, so the existential has the opaque container layout
    /// (three inline words, type metadata, one witness table per protocol) its
    /// <c>ExistentialContainer{N}</c> carrier mirrors. An unresolvable protocol is not known to have
    /// that layout and answers false.
    /// </summary>
    public bool HasOpaqueContainerLayout(ProtocolListTypeSpec protocolList)
    {
        var nonMarker = NonMarkerProtocols(protocolList);
        if (nonMarker.Count == 0)
            return false;
        foreach (var protocol in nonMarker)
        {
            try
            {
                if (!_typeDatabase.TryGetTypeRecord(SwiftTypeName.FromTypeSpec(protocol), out var record) ||
                    record.Kind != TypeRecordKind.Protocol ||
                    (record.Flags & (TypeRecordFlags.ClassBound | TypeRecordFlags.ObjCProtocol)) != 0)
                    return false;
            }
            catch
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Returns true when the existential is a single <c>@objc</c> protocol's existential
    /// (<c>any P</c> where <c>P</c> is declared <c>@objc</c>). Such an existential's ABI is a
    /// single 8-byte Objective-C object pointer — no Swift witness-table word and no <c>…Mp</c>
    /// protocol descriptor, even when class-bound via <c>AnyObject</c>/<c>NSObjectProtocol</c>.
    /// It must marshal as a bare object pointer (<c>IntPtr</c>, nil = <c>IntPtr.Zero</c>,
    /// unknown-object ARC), NOT through any <c>ExistentialContainerN</c> or the 16-byte
    /// <c>ClassExistentialContainer1</c> carrier. Keyed entirely on
    /// <see cref="TypeRecordFlags.ObjCProtocol"/> so the pure-Swift existential corpus is byte-identical.
    /// </summary>
    /// <param name="protocolList">The protocol list type specification.</param>
    /// <returns><c>true</c> for a single <c>@objc</c> protocol existential.</returns>
    public bool IsObjCProtocolExistential(ProtocolListTypeSpec protocolList)
    {
        var nonMarker = NonMarkerProtocols(protocolList);
        return nonMarker.Count == 1 && IsObjCProtocolNamed(nonMarker[0], _typeDatabase);
    }

    /// <summary>
    /// Spec-level form of <see cref="IsObjCProtocolExistential(ProtocolListTypeSpec)"/> for emitter
    /// sites that operate on raw <see cref="TypeSpec"/>s (cdecl param/return mappers, indirect-result
    /// classification, large-optional routing, P/Invoke type selection). Unwraps a single
    /// <c>Optional&lt;…&gt;</c> layer and reports whether the inner shape was optional via
    /// <paramref name="isOptional"/>. Recognises both the <see cref="ProtocolListTypeSpec"/> form
    /// (<c>any P</c> / <c>any P &amp; Sendable</c>) and the single <c>any</c> <see cref="NamedTypeSpec"/> form.
    /// </summary>
    public static bool IsObjCProtocolExistentialSpec(TypeSpec typeSpec, ITypeDatabase typeDatabase, out bool isOptional)
    {
        isOptional = false;
        var spec = typeSpec;
        if (spec is NamedTypeSpec optSpec && optSpec.Name == "Swift.Optional" && optSpec.GenericParameters.Count == 1)
        {
            isOptional = true;
            spec = optSpec.GenericParameters[0];
        }

        if (spec is ProtocolListTypeSpec protocolList)
        {
            var nonMarker = GetNonMarkerProtocols(protocolList, typeDatabase);
            return nonMarker.Count == 1 && IsObjCProtocolNamed(nonMarker[0], typeDatabase);
        }
        if (spec is NamedTypeSpec named && IsExistentialValue(named))
            return IsObjCProtocolNamed(named, typeDatabase);
        return false;
    }

    /// <summary>
    /// Spec-level form that ignores any <c>Optional&lt;…&gt;</c> wrapping.
    /// </summary>
    public static bool IsObjCProtocolExistentialSpec(TypeSpec typeSpec, ITypeDatabase typeDatabase)
        => IsObjCProtocolExistentialSpec(typeSpec, typeDatabase, out _);

    /// <summary>
    /// Recursively reports whether an <c>@objc</c>-protocol existential
    /// (<see cref="IsObjCProtocolExistentialSpec(TypeSpec, ITypeDatabase)"/>) appears ANYWHERE in
    /// <paramref name="typeSpec"/> — at the top level, or nested inside an Optional, a container
    /// (Array/Dictionary/Set or any other bound generic), a tuple, or a closure parameter/return.
    /// </summary>
    public static bool ContainsObjCProtocolExistential(TypeSpec? typeSpec, ITypeDatabase typeDatabase)
    {
        if (typeSpec == null)
            return false;

        // A bare `any P` / single `Optional<any P>` here is an @objc existential occurrence.
        if (IsObjCProtocolExistentialSpec(typeSpec, typeDatabase))
            return true;

        switch (typeSpec)
        {
            case NamedTypeSpec named:
                foreach (var genericArg in named.GenericParameters)
                    if (ContainsObjCProtocolExistential(genericArg, typeDatabase))
                        return true;
                return false;
            case ProtocolListTypeSpec protoList:
                // A multi-protocol composition (`any P & Q`) is not a single @objc existential —
                // the top-level check already returned false. Inspect each protocol key defensively.
                foreach (var proto in protoList.Protocols.Keys)
                    if (ContainsObjCProtocolExistential(proto, typeDatabase))
                        return true;
                return false;
            case TupleTypeSpec tuple:
                foreach (var element in tuple.Elements)
                    if (ContainsObjCProtocolExistential(element, typeDatabase))
                        return true;
                return false;
            case ClosureTypeSpec closure:
                if (ContainsObjCProtocolExistential(closure.ReturnType, typeDatabase))
                    return true;
                if (closure.Arguments is TupleTypeSpec argTuple)
                {
                    foreach (var element in argTuple.Elements)
                        if (ContainsObjCProtocolExistential(element, typeDatabase))
                            return true;
                }
                else if (ContainsObjCProtocolExistential(closure.Arguments, typeDatabase))
                {
                    return true;
                }
                return false;
            default:
                return false;
        }
    }

    /// <summary>
    /// Returns true when an <c>@objc</c>-protocol existential appears in a position the
    /// single-object-pointer path does NOT support: nested inside an Optional-of-container, a
    /// container element, a tuple, a closure, or any bound generic. The ONLY supported positions are
    /// a bare <c>any P</c> or a single <c>Optional&lt;any P&gt;</c> at the top of a (sync, non-closure)
    /// parameter/return/property. Everywhere else the carrier path would route the existential through
    /// the 16-byte <c>ClassExistentialContainer1</c>, whose descriptor registration silently fails (an
    /// <c>@objc</c> protocol exports no <c>…Mp</c> descriptor) — so the member must be dropped
    /// (fail-closed).
    /// </summary>
    /// <remarks>
    /// A top-level existential of a protocol declared in Objective-C is unsupported too when that
    /// protocol has no C# interface (<see cref="TryGetObjCNativeProtocolInterface"/>): there is no
    /// proxy to fall back on, and degrading the value to <c>object</c> would marshal a five-word
    /// Swift container where Swift reads one object pointer.
    /// </remarks>
    public static bool HasUnsupportedObjCProtocolExistentialPosition(TypeSpec? typeSpec, ITypeDatabase typeDatabase)
        => typeSpec != null
           && ContainsObjCProtocolExistential(typeSpec, typeDatabase)
           && (!IsObjCProtocolExistentialSpec(typeSpec, typeDatabase)
               || IsUnprojectableObjCDeclaredExistential(typeSpec, typeDatabase));

    /// <summary>
    /// True for a top-level existential of a protocol declared in Objective-C whose C# interface
    /// cannot be resolved.
    /// </summary>
    internal static bool IsUnprojectableObjCDeclaredExistential(TypeSpec typeSpec, ITypeDatabase typeDatabase)
        => GetObjCDeclaredProtocol(typeSpec, typeDatabase) is { } proto
           && !TryGetObjCNativeProtocolInterface(proto, typeDatabase, out _);

    private static bool IsObjCProtocolNamed(NamedTypeSpec protoSpec, ITypeDatabase typeDatabase)
    {
        // A protocol declared in Objective-C carries a Clang USR. Its existential is one object
        // pointer whatever the type database knows about it, so the USR alone decides.
        if (IsImportedObjCProtocolUsr(protoSpec.Usr))
            return true;
        try
        {
            var swiftTypeName = SwiftTypeName.FromTypeSpec(protoSpec);
            if (typeDatabase.TryGetTypeRecord(swiftTypeName, out var typeRecord) &&
                typeRecord.Kind == TypeRecordKind.Protocol)
            {
                return (typeRecord.Flags & TypeRecordFlags.ObjCProtocol) != 0;
            }
        }
        catch
        {
            // Unresolvable type name — not an @objc existential.
        }
        return false;
    }

    /// <summary>
    /// True for the Clang USR of a protocol declared in Objective-C and imported into Swift
    /// (<c>c:objc(pl)NSCopying</c>). A Swift-declared <c>@objc</c> protocol's USR is
    /// <c>c:@M@Module@objc(pl)Name</c> and is not matched: that protocol has a Swift declaration,
    /// a type record and a generated interface with a proxy.
    /// </summary>
    internal static bool IsImportedObjCProtocolUsr(string? usr)
        => usr is not null && usr.StartsWith(ImportedObjCProtocolUsrPrefix, StringComparison.Ordinal)
           && usr.Length > ImportedObjCProtocolUsrPrefix.Length;

    private const string ImportedObjCProtocolUsrPrefix = "c:objc(pl)";

    /// <summary>The Objective-C name a <see cref="IsImportedObjCProtocolUsr"/> USR spells, or null.</summary>
    internal static string? ImportedObjCProtocolRawName(string? usr)
        => IsImportedObjCProtocolUsr(usr) ? usr!.Substring(ImportedObjCProtocolUsrPrefix.Length) : null;

    /// <summary>
    /// Resolves the C# interface that projects a protocol declared in Objective-C: the platform
    /// binding's <c>I{Name}</c> (<c>Foundation.INSCopying</c>, <c>UIKit.IUIInteraction</c>) for a
    /// protocol imported from an Apple framework, or the companion binding's <c>I{Name}</c> for a
    /// protocol declared in the Objective-C half of a mixed framework (a record carrying
    /// <see cref="TypeRecordFlags.ObjCNativeProtocol"/>). Such an interface extends
    /// <c>INativeObject</c>, so a value crosses as its <c>Handle</c> and returns through the
    /// Objective-C runtime's peer lookup, with no proxy. Returns false for a Swift-declared
    /// <c>@objc</c> protocol (it projects through its generated interface and proxy) and for an
    /// Objective-C protocol with no C# interface, which no member may expose.
    /// </summary>
    /// <param name="protoSpec">The protocol, carrying its USR where the parser threaded one.</param>
    /// <param name="typeDatabase">The type database.</param>
    /// <param name="interfaceName">The <c>global::</c>-qualified C# interface name.</param>
    internal static bool TryGetObjCNativeProtocolInterface(
        NamedTypeSpec protoSpec, ITypeDatabase? typeDatabase, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? interfaceName)
    {
        interfaceName = null;
        var rawName = ImportedObjCProtocolRawName(protoSpec.Usr);
        TypeRecord? record = null;
        try
        {
            if (typeDatabase != null &&
                typeDatabase.TryGetTypeRecord(SwiftTypeName.FromTypeSpec(protoSpec), out var found) &&
                found.Kind == TypeRecordKind.Protocol)
            {
                record = found;
            }
            // A mixed framework's companion keeps an ObjC protocol's raw spelling, which Swift sees
            // under its NS_SWIFT_NAME. The bridge record is keyed by that raw spelling, or by
            // `{raw}Protocol` when an ObjC class shares it (the header parse cannot read the
            // explicit Swift name, so the record carries the name Swift would give it without one).
            else if (typeDatabase != null && rawName != null && protoSpec.HasModule() &&
                     rawName != protoSpec.NameWithoutModule)
            {
                foreach (var key in new[] { rawName, rawName + "Protocol" })
                {
                    if (key != protoSpec.NameWithoutModule &&
                        typeDatabase.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName($"{protoSpec.Module}.{key}"), out var rawFound) &&
                        rawFound.Kind == TypeRecordKind.Protocol)
                    {
                        record = rawFound;
                        break;
                    }
                }
            }
        }
        catch
        {
            // Malformed name: no record.
        }

        if (record != null && (record.Flags & TypeRecordFlags.ObjCNativeProtocol) != 0)
        {
            var recordName = record.CSharpTypeName?.FullyQualifiedName;
            if (string.IsNullOrEmpty(recordName))
                return false;
            interfaceName = GlobalQualified(recordName);
            return true;
        }

        if (rawName == null)
            return false;

        var surface = AppleTypeSurfaceIndex.Default;
        if (surface == null)
            return false;

        // The platform binding names a protocol after its Swift spelling in most frameworks and
        // after its Objective-C spelling in the rest (the Swift `NSObjectProtocol` is the
        // Objective-C `NSObject`), so try both, in the owning framework's namespace first.
        // The binding also applies its acronym convention to NS-prefixed names
        // (NSURLSessionDelegate → INSUrlSessionDelegate).
        var swiftName = protoSpec.NameWithoutModule;
        var candidates = new List<string>(5);
        foreach (var spelling in new[]
                 {
                     swiftName, rawName, ObjC.ObjCTypeMapper.MapProtocolName(rawName),
                     $"{rawName}Protocol", $"{ObjC.ObjCTypeMapper.MapProtocolName(rawName)}Protocol",
                 })
        {
            if (!candidates.Contains($"I{spelling}"))
                candidates.Add($"I{spelling}");
        }

        if (protoSpec.HasModule())
        {
            var ns = AppleFrameworkRegistry.MapModuleToNetNamespace(protoSpec.Module);
            foreach (var candidate in candidates)
            {
                if (surface.TryResolveQualified(ns, candidate, out var entry) &&
                    entry.Kind == AppleTypeSurfaceKind.Protocol)
                {
                    interfaceName = GlobalQualified($"{entry.Namespace}.{entry.Name}");
                    return true;
                }
            }
        }

        foreach (var candidate in candidates)
        {
            if (surface.TryResolveBare(candidate, out var entry) &&
                entry.Kind == AppleTypeSurfaceKind.Protocol)
            {
                interfaceName = GlobalQualified($"{entry.Namespace}.{entry.Name}");
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Resolves a class's conformance to a protocol declared in Objective-C to the .NET interface
    /// the platform or companion binding declares for it (<c>Foundation.NSCopying</c> →
    /// <c>global::Foundation.INSCopying</c>), or returns false when none resolves.
    /// <para>
    /// A conformance with a Clang USR is known to be an Objective-C protocol and resolves exactly as
    /// an existential of it does. One read from a swiftinterface inheritance clause has no USR and
    /// may name a Swift protocol, so it resolves only through the companion's Objective-C protocol
    /// record, or through the platform surface in the namespace of the module it names, and a Swift
    /// protocol record of that name rules it out.
    /// </para>
    /// <para>
    /// <c>NSObjectProtocol</c> never resolves: every Objective-C-rooted class inherits it from
    /// <c>NSObject</c>, which already implements the interface.
    /// </para>
    /// </summary>
    internal static bool TryGetObjCProtocolConformanceInterface(
        ObjCProtocolConformance conformance, string currentModule, ITypeDatabase? typeDatabase,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? interfaceName)
    {
        interfaceName = null;
        var swiftName = conformance.SwiftName;
        var qualified = swiftName.Contains('.') ? swiftName : $"{currentModule}.{swiftName}";
        var tail = qualified[(qualified.LastIndexOf('.') + 1)..];
        if (tail == "NSObjectProtocol" || conformance.RawObjCName == "NSObject")
            return false;

        if (conformance.RawObjCName != null)
        {
            var spec = new NamedTypeSpec(qualified) { Usr = $"{ImportedObjCProtocolUsrPrefix}{conformance.RawObjCName}" };
            if (TryGetObjCNativeProtocolInterface(spec, typeDatabase, out interfaceName))
                return true;
            // A digester conformance prints the bare name; the module guess above is the
            // conforming class's own, so retry without it for the platform surface.
            if (!swiftName.Contains('.'))
                return TryGetObjCNativeProtocolInterface(
                    new NamedTypeSpec(swiftName) { Usr = spec.Usr }, typeDatabase, out interfaceName);
            return false;
        }

        try
        {
            if (typeDatabase != null &&
                typeDatabase.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName(qualified), out var record) &&
                record.Kind == TypeRecordKind.Protocol)
            {
                if ((record.Flags & TypeRecordFlags.ObjCNativeProtocol) == 0)
                    return false; // A Swift protocol (its conformance is a TypeConformance).
                var recordName = record.CSharpTypeName?.FullyQualifiedName;
                if (string.IsNullOrEmpty(recordName))
                    return false;
                interfaceName = GlobalQualified(recordName);
                return true;
            }
        }
        catch
        {
            return false;
        }

        var surface = AppleTypeSurfaceIndex.Default;
        if (surface == null || !swiftName.Contains('.'))
            return false;
        var module = qualified[..qualified.IndexOf('.')];
        var ns = AppleFrameworkRegistry.MapModuleToNetNamespace(module);
        foreach (var spelling in new[] { tail, ObjC.ObjCTypeMapper.MapProtocolName(tail) })
        {
            if (surface.TryResolveQualified(ns, $"I{spelling}", out var entry) &&
                entry.Kind == AppleTypeSurfaceKind.Protocol)
            {
                interfaceName = GlobalQualified($"{entry.Namespace}.{entry.Name}");
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The .NET interfaces of a class's Objective-C protocol conformances that resolve, in
    /// declaration order and without duplicates.
    /// </summary>
    internal static List<string> GetObjCProtocolConformanceInterfaces(ClassDecl classDecl, string currentModule, ITypeDatabase? typeDatabase)
    {
        var result = new List<string>();
        foreach (var conformance in classDecl.ObjCProtocolConformances)
        {
            if (TryGetObjCProtocolConformanceInterface(conformance, currentModule, typeDatabase, out var iface) &&
                !result.Contains(iface))
                result.Add(iface);
        }
        return result;
    }

    // `global::`-anchored so the name binds to the platform or companion namespace from inside any
    // generated namespace (a binding namespace may itself contain a `Foundation` segment).
    private static string GlobalQualified(string name)
        => name.StartsWith("global::", StringComparison.Ordinal) ? name : "global::" + name;

    /// <summary>
    /// The single protocol of an Objective-C-declared existential (<c>any NSCopying</c>, an
    /// optional of it, or a composition whose only other members are markers), or null for any
    /// other shape — including a Swift-declared <c>@objc</c> protocol.
    /// </summary>
    internal static NamedTypeSpec? GetObjCDeclaredProtocol(TypeSpec typeSpec, ITypeDatabase typeDatabase)
    {
        if (!IsObjCProtocolExistentialSpec(typeSpec, typeDatabase))
            return null;
        var spec = typeSpec;
        if (spec is NamedTypeSpec optSpec && optSpec.Name == "Swift.Optional" && optSpec.GenericParameters.Count == 1)
            spec = optSpec.GenericParameters[0];
        NamedTypeSpec? proto = spec switch
        {
            ProtocolListTypeSpec list => GetNonMarkerProtocols(list, typeDatabase).FirstOrDefault(),
            NamedTypeSpec named => named,
            _ => null,
        };
        if (proto == null)
            return null;
        if (IsImportedObjCProtocolUsr(proto.Usr))
            return proto;
        try
        {
            if (typeDatabase.TryGetTypeRecord(SwiftTypeName.FromTypeSpec(proto), out var record) &&
                record.Kind == TypeRecordKind.Protocol &&
                (record.Flags & TypeRecordFlags.ObjCNativeProtocol) != 0)
                return proto;
        }
        catch
        {
            // Malformed name: not a record-backed Objective-C protocol.
        }
        return null;
    }

    /// <summary>
    /// The C# interface of a top-level Objective-C-declared existential (see
    /// <see cref="GetObjCDeclaredProtocol"/>), or null when <paramref name="typeSpec"/> is not one or
    /// its protocol has no C# interface.
    /// </summary>
    internal static string? GetObjCNativeInterfaceForSpec(TypeSpec typeSpec, ITypeDatabase typeDatabase)
        => GetObjCDeclaredProtocol(typeSpec, typeDatabase) is { } proto &&
           TryGetObjCNativeProtocolInterface(proto, typeDatabase, out var iface)
            ? iface
            : null;

    /// <summary>
    /// The C# value for an <c>@objc</c> protocol existential Swift hands over as one object pointer.
    /// The object's existing managed peer comes first, so a delegate sees the very object that called
    /// it (<c>sender is MyView</c>, reference equality); a wrapper is built only for an object C# has
    /// not seen. A protocol declared in Objective-C goes through the Objective-C runtime's lookup,
    /// which also builds the platform's protocol wrapper; a Swift-declared one falls back to its
    /// generated proxy.
    /// </summary>
    /// <param name="publicType">The C# interface the member exposes.</param>
    /// <param name="proxyClassName">The generated proxy, for a Swift-declared protocol.</param>
    /// <param name="nativeInterface">The C# interface, for a protocol declared in Objective-C.</param>
    /// <param name="pointerExpression">The object pointer, never zero here.</param>
    /// <param name="owned">
    /// True when the pointer carries a +1 the result takes over (an owned return): a reused peer
    /// already holds its own reference, so that +1 is released; a new wrapper adopts it. False for a
    /// borrowed +0 argument: a reused peer is returned as is, and a new wrapper takes its own +1,
    /// because C# may keep a callback argument after Swift has released the object.
    /// </param>
    internal static string ObjCExistentialFromPointer(
        string publicType, string? proxyClassName, string? nativeInterface, string pointerExpression, bool owned)
    {
        if (nativeInterface != null)
            return $"global::Swift.Runtime.InteropServices.SwiftMarshal.ObjCNativeFromPayload<{nativeInterface}>({pointerExpression}, {(owned ? "true" : "false")})!";
        if (owned)
            return $"global::Swift.Runtime.InteropServices.SwiftMarshal.ObjCPeerFromPayload<{publicType}>({pointerExpression}, " +
                   $"static __p => new {proxyClassName}(new global::Swift.Runtime.ExistentialContainer1 {{ Payload0 = __p }}, ownsContainer: true))";
        return $"global::Swift.Runtime.InteropServices.SwiftMarshal.ObjCPeerFromBorrowedPayload<{publicType}>({pointerExpression}, " +
               $"static __p => new {proxyClassName}(new global::Swift.Runtime.ExistentialContainer1 {{ Payload0 = global::Swift.Runtime.Arc.UnknownObjectRetain(__p) }}, ownsContainer: true))";
    }

    /// <summary>
    /// The object pointer of a C# value passed where Swift takes an existential of a protocol declared
    /// in Objective-C: the value's live <c>Handle</c>, borrowed for the call (the caller keeps the
    /// value alive across it). A null or disposed value throws before Swift sees it.
    /// </summary>
    internal static string ObjCNativeArgumentHandle(string valueExpression, string parameterName)
        => $"global::Swift.Runtime.SwiftHandleGuard.GetLiveObjCArgumentHandle({valueExpression}, \"{parameterName}\")";

    /// <summary>
    /// A +1 reference to the object of a C# value handed to Swift as an existential of a protocol
    /// declared in Objective-C (a callback's result, which Swift consumes). The value is held until
    /// the retain has been taken: a fresh wrapper nothing else references would otherwise be
    /// unreachable once its handle is read, and a finalizer could release the object first.
    /// </summary>
    internal static string ObjCNativeOwnedHandOff(string valueExpression, string parameterName)
        => "((global::System.Func<ObjCRuntime.INativeObject, global::System.IntPtr>)(static __object => { " +
           $"var __handle = global::Swift.Runtime.Arc.UnknownObjectRetain({ObjCNativeArgumentHandle("__object", parameterName)}); " +
           "global::System.GC.KeepAlive(__object); return __handle; }))(" + valueExpression + ")";

    /// <summary>
    /// Owned (+1) hand-off of a value of a Swift-declared <c>@objc</c> protocol, whose wire form is one
    /// object pointer. A Swift object (one Swift vended, or one C# built from a bound Swift class) is
    /// its own existential, so Swift gets a +1 on its pointer; boxing it as a Swift existential would
    /// look up a witness table that an <c>@objc</c> conformance does not have. Any other value (a
    /// managed implementation, or a proxy over a Swift-vended existential) goes through the owned
    /// class carrier, which wraps a managed implementation in <paramref name="proxyClassName"/> when
    /// one is emitted.
    /// </summary>
    internal static string ObjCSwiftOwnedHandOff(string valueExpression, string publicType, string? proxyClassName)
    {
        var carrier = proxyClassName == null
            ? $"global::Swift.Runtime.ExistentialContainerFactory.CreateOwnedClassCarrier<{publicType}>(__value).ClassRef"
            : $"global::Swift.Runtime.ExistentialContainerFactory.CreateOwnedClassCarrier<{publicType}>(__value, static __v => new {proxyClassName}(__v)).ClassRef";
        return $"((global::System.Func<{publicType}, global::System.IntPtr>)(static __value => {{ " +
               "if (__value is global::Swift.Runtime.ISwiftObject __swift) { " +
               "var __handle = global::Swift.Runtime.Arc.UnknownObjectRetain(global::Swift.Runtime.SwiftHandleGuard.GetLiveHandle(__swift)); " +
               "global::System.GC.KeepAlive(__swift); return __handle; } " +
               $"return {carrier}; }}))({valueExpression})";
    }

    /// <summary>Optional form of <see cref="ObjCNativeArgumentHandle"/>: zero (Swift <c>nil</c>) for null.</summary>
    internal static string ObjCNativeOptionalArgumentHandle(string valueExpression)
        => $"global::Swift.Runtime.SwiftHandleGuard.GetLiveObjCHandleOrZero({valueExpression})";

    /// <summary>
    /// Single-protocol composition form of <see cref="GetObjCNativeInterfaceForSpec"/>.
    /// </summary>
    internal string? GetObjCNativeInterface(ProtocolListTypeSpec protocolList)
        => GetObjCNativeInterfaceForSpec(protocolList, _typeDatabase);

    /// <summary>
    /// Gets the P/Invoke type for an existential container.
    /// Uses the appropriate ExistentialContainer struct.
    /// </summary>
    /// <param name="protocolList">The protocol list type specification.</param>
    /// <returns>The P/Invoke type name.</returns>
    public string GetPInvokeExistentialType(ProtocolListTypeSpec protocolList)
    {
        // For P/Invoke, we use the same ExistentialContainer type
        return GetCSharpExistentialType(protocolList);
    }

    /// <summary>
    /// The carrier a Swift-convention import declares for an <c>any P</c> it takes or returns by
    /// value, which is what Swift's own lowering puts in the registers: the boxed <c>any Error</c>
    /// is one reference, a single class-bound protocol is the <c>[classRef][witnessTable]</c> pair,
    /// and every other existential is the opaque container, passed and returned by address.
    /// </summary>
    /// <remarks>
    /// Declaring the opaque container for the first two hands the callee the address of a managed
    /// copy where it reads the value, and takes a result through the indirect-result register the
    /// callee never writes. A <c>@_cdecl</c> wrapper is unaffected: it moves every existential
    /// through a buffer by construction.
    /// </remarks>
    public string GetSwiftConventionExistentialCarrier(ProtocolListTypeSpec protocolList)
    {
        if (IsBoxedErrorExistential(protocolList))
            return BoxedErrorCarrier;
        return IsClassBoundArity1Existential(protocolList)
            ? "Swift.Runtime.ClassExistentialContainer1"
            : GetPInvokeExistentialType(protocolList);
    }

    /// <summary>The carrier of a boxed <c>any Error</c> on a Swift-convention import: the box itself.</summary>
    public const string BoxedErrorCarrier = "IntPtr";

    /// <summary>
    /// True for <c>any Error</c> alone, which Swift boxes: the existential is one reference to the
    /// box, not a container. The same composition <see cref="TryGetWellKnownProtocolType"/> maps
    /// onto <c>Swift.Foundation.AnyError</c>.
    /// </summary>
    public static bool IsBoxedErrorExistential(ProtocolListTypeSpec protocolList)
        => protocolList.Protocols.Count == 1 && protocolList.Protocols.Keys.First().Name == "Swift.Error";

    /// <summary>
    /// Gets the size of the existential container in machine words (8 bytes each on 64-bit).
    /// Layout: 3 payload words + 1 metadata word + N witness table words
    /// </summary>
    /// <param name="protocolList">The protocol list type specification.</param>
    /// <returns>The size in machine words.</returns>
    public int GetExistentialContainerSizeInWords(ProtocolListTypeSpec protocolList)
    {
        // 3 words for payload + 1 word for metadata + N words for witness tables
        // Marker protocols have no witness tables; ObjC protocols DO have witness tables.
        return 4 + NonMarkerProtocols(protocolList).Count;
    }

    /// <summary>
    /// Gets the size of the existential container in bytes (64-bit platform).
    /// </summary>
    /// <param name="protocolList">The protocol list type specification.</param>
    /// <returns>The size in bytes.</returns>
    public int GetExistentialContainerSizeInBytes(ProtocolListTypeSpec protocolList)
    {
        return GetExistentialContainerSizeInWords(protocolList) * 8;
    }

    /// <summary>
    /// Gets a human-readable description of the existential type for diagnostics.
    /// </summary>
    /// <param name="protocolList">The protocol list type specification.</param>
    /// <returns>A description like "any SomeProtocol" or "any P1 & P2".</returns>
    public string GetExistentialDescription(ProtocolListTypeSpec protocolList)
    {
        if (protocolList.Protocols.Count == 0)
            return "Any";

        var protocolNames = protocolList.Protocols.Keys.Select(p => p.NameWithoutModule);
        return $"any {string.Join(" & ", protocolNames)}";
    }

    /// <summary>
    /// Gets the list of protocol names from an existential type (used for interface generation).
    /// </summary>
    /// <param name="protocolList">The protocol list type specification.</param>
    /// <returns>A list of protocol names.</returns>
    public IReadOnlyList<string> GetProtocolNames(ProtocolListTypeSpec protocolList)
    {
        return protocolList.Protocols.Keys.Select(p => p.Name).ToList();
    }

    /// <summary>
    /// Gets the list of protocol type specs from an existential type.
    /// </summary>
    /// <param name="protocolList">The protocol list type specification.</param>
    /// <returns>A list of protocol type specifications.</returns>
    public IReadOnlyList<NamedTypeSpec> GetProtocols(ProtocolListTypeSpec protocolList)
    {
        return protocolList.Protocols.Keys.ToList();
    }

    /// <summary>
    /// Determines whether the specified type spec represents an Optional-wrapped existential type.
    /// This is for types like (any DataCaching)? which are Swift.Optional with an existential generic parameter.
    /// </summary>
    /// <param name="typeSpec">The type specification.</param>
    /// <returns><c>true</c> if the type spec is an Optional containing an existential; otherwise, <c>false</c>.</returns>
    public bool IsOptionalExistential(TypeSpec typeSpec)
    {
        if (typeSpec is not NamedTypeSpec namedTypeSpec)
            return false;

        // Check if it's Swift.Optional with exactly one generic parameter
        if (namedTypeSpec.Name != "Swift.Optional" || namedTypeSpec.GenericParameters.Count != 1)
            return false;

        // Check if the generic parameter is an existential
        var innerType = namedTypeSpec.GenericParameters[0];
        return IsExistential(innerType);
    }

    /// <summary>
    /// Determines whether a type spec is specifically <c>Optional&lt;any Swift.Error&gt;</c> —
    /// the only existential whose Swift ABI is a single 8-byte boxed reference rather
    /// than a 40-byte 5-word existential container.
    ///
    /// <para>
    /// <c>any Error</c> is class-bound and stored as a single retained pointer to a Swift
    /// error box (<c>swift_allocError</c>). <c>MemoryLayout&lt;(any Error)?&gt;.size == 8</c>
    /// (verified via swiftc), and the function returns the boxed pointer in <c>x0</c> with
    /// <c>nil</c> encoded as <c>0</c> — no <c>@out</c>/sret involved. Every other
    /// <c>any P</c> existential is a 5-word container returned via sret.
    /// </para>
    /// <para>
    /// Used by <see cref="MarshallingHelpers"/> to keep <c>Optional&lt;any Error&gt;</c> on
    /// the direct-IntPtr return path (matching Swift's actual ABI) while leaving
    /// <c>Optional&lt;any P&gt;</c> for arbitrary <c>P</c> on the sret path.
    /// </para>
    /// </summary>
    public bool IsOptionalAnyError(TypeSpec typeSpec)
        => IsOptionalAnyErrorSpec(typeSpec);

    /// <summary>
    /// Static form of <see cref="IsOptionalAnyError(TypeSpec)"/> for shared ABI classifiers that
    /// do not otherwise need an <see cref="ExistentialHandler"/> instance.
    /// </summary>
    internal static bool IsOptionalAnyErrorSpec(TypeSpec typeSpec)
    {
        if (typeSpec is not NamedTypeSpec optional ||
            optional.Name != "Swift.Optional" ||
            optional.GenericParameters.Count != 1)
        {
            return false;
        }

        // TypeSpecParser represents `any Swift.Error` as a named type with IsAny set. Do not
        // accept bare/unqualified Error or AnyError spellings here: those can be ordinary
        // user-defined payload types and do not have the compact error-box ABI.
        if (optional.GenericParameters[0] is NamedTypeSpec named)
            return named.IsAny && named.Name == "Swift.Error";

        return optional.GenericParameters[0] is ProtocolListTypeSpec inner &&
            inner.Protocols.Count == 1 &&
            inner.Protocols.Keys.First().Name == "Swift.Error";
    }

    /// <summary>
    /// Extracts the inner existential type from an Optional-wrapped existential.
    /// </summary>
    /// <param name="typeSpec">The type specification (must be an Optional-wrapped existential).</param>
    /// <returns>The inner existential type as a ProtocolListTypeSpec, or null if not an Optional-wrapped existential.</returns>
    public ProtocolListTypeSpec? UnwrapOptionalExistential(TypeSpec typeSpec)
    {
        if (!IsOptionalExistential(typeSpec))
            return null;

        var namedTypeSpec = (NamedTypeSpec)typeSpec;
        var innerType = namedTypeSpec.GenericParameters[0];
        return ToProtocolListTypeSpec(innerType);
    }

    /// <summary>
    /// Gets the appropriate C# type for an Optional-wrapped existential.
    /// Returns a nullable existential container type (e.g., "Swift.Runtime.ExistentialContainer1?").
    /// </summary>
    /// <param name="protocolList">The protocol list type specification from the inner existential.</param>
    /// <returns>The C# nullable existential container type name.</returns>
    public string GetCSharpOptionalExistentialType(ProtocolListTypeSpec protocolList)
    {
        return $"{GetCSharpExistentialType(protocolList)}?";
    }

    /// <summary>
    /// Checks whether a protocol composition maps to a well-known runtime type
    /// (e.g., 'any Swift.Error' → Swift.Foundation.AnyError). Extensible for future stdlib protocols.
    /// </summary>
    /// <param name="protocolList">The protocol list type specification.</param>
    /// <param name="csharpType">The fully-qualified C# type name if this is a well-known protocol.</param>
    /// <returns><c>true</c> if this is a well-known protocol with a direct runtime type mapping.</returns>
    public bool TryGetWellKnownProtocolType(ProtocolListTypeSpec protocolList, out string csharpType)
    {
        csharpType = "";
        if (protocolList.Protocols.Count != 1)
            return false;

        var protocol = protocolList.Protocols.Keys.First();
        var swiftName = protocol.Name; // e.g., "Swift.Error"

        if (swiftName == "Swift.Error")
        {
            // AnyError is hand-rolled in SwiftBindings.Apple; record the reference so the
            // consumer csproj adds the supplement PackageReference.
            AppleSupplementReferences.Record("Foundation.AnyError", "ExistentialHandler:AnyError");
            csharpType = "Swift.Foundation.AnyError";
            return true;
        }

        return false;
    }

    /// <summary>
    /// Side-effect-free mirror of the projection factory's <c>proxyClassName != null</c> gate
    /// (<see cref="TypeProjectionFactory"/>): true when a single-protocol existential would project to a
    /// real, emittable proxy interface (<c>I{Name}</c> / <c>IP&lt;X&gt;</c>), false when it degrades to
    /// <c>object</c>. The <c>object</c>-degrade for a single protocol is a protocol-with-associated-types /
    /// Self-requirement (PAT) surface: <c>any P</c> collapses to <c>object</c>, so it carries NO
    /// <c>static __v =&gt; new {Proxy}(__v)</c> wrap fallback for a CONSUME arm to drop — reporting one
    /// would be a false degrade row. A reporting-only walk therefore ANDs this in alongside the suppression
    /// predicate to match <see cref="ExistentialProjection.SuppressedProxyName"/> (whose factory sets
    /// <c>proxyClassName</c> null for the same PAT surface, keeping the projection path silent).
    ///
    /// <para>Stays side-effect-free — it records NOTHING to <c>AppleSupplementReferences</c>, the
    /// <c>ReportCollector</c>, or the <c>CompositionCollector</c> — so a reporting walk may call it without
    /// altering emitted output. Two calls it must AVOID both record the <c>Foundation.AnyError</c> supplement
    /// for <c>Swift.Error</c>: <see cref="GetPublicExistentialType"/> (directly, and via the supplement-
    /// recording <c>TryGetTypeRecord</c> it uses to resolve constrained generic args) and — less obviously —
    /// <see cref="ITypeDatabase.TryGetTypeRecordWithoutSupplement"/> itself, whose resolver cascade includes
    /// <c>SwiftErrorStrategy</c> and thus records <c>Foundation.AnyError</c> when handed <c>Swift.Error</c>.
    /// So the well-known short-circuit below is by NAME (mirroring the factory's
    /// <c>!TryGetWellKnownProtocolType</c> half) and runs BEFORE the TypeRecord probe — never resolving
    /// <c>Swift.Error</c>. A constrained <c>any P&lt;Concrete&gt;</c> (generic args present) binds its
    /// associated types at the use site and projects to <c>IP&lt;X&gt;</c>, so it is treated as a real proxy,
    /// matching the factory's constrained-existential arm; the arg-resolvability sub-check the factory then
    /// runs is deliberately NOT replicated (it would require the supplement-recording resolver), leaving a
    /// constrained-but-unresolvable PAT as the one accepted, side-effect-free-mandated approximation.</para>
    /// </summary>
    public bool ProjectsToProxyInterface(ProtocolListTypeSpec protocolList)
    {
        // Dispatch exactly like GetPublicExistentialType: markers + ObjC filtered, then on count.
        var effective = EffectiveProtocols(protocolList);
        if (effective.Count != 1)
            return false; // 0 → object/bareAny; 2+ → composition (marshals via EC2+, no single-proxy fallback)
        var protocol = effective[0];

        // Well-known (Swift.Error → Foundation.AnyError): no proxy. Matched by NAME — the factory's
        // !TryGetWellKnownProtocolType gate — BEFORE any TypeRecord resolve, because resolving Swift.Error
        // (even via TryGetTypeRecordWithoutSupplement's SwiftErrorStrategy cascade arm) records the
        // Foundation.AnyError supplement, which a diagnostic-only walk must never do.
        if (protocol.Name == "Swift.Error")
            return false;

        SwiftTypeName swiftTypeName;
        try
        {
            swiftTypeName = SwiftTypeName.FromTypeSpec(protocol);
        }
        catch
        {
            return false; // malformed name → GetPublicExistentialType degrades to object
        }

        if (!_typeDatabase.TryGetTypeRecordWithoutSupplement(swiftTypeName, out var typeRecord) ||
            typeRecord.Kind != TypeRecordKind.Protocol)
            return false; // no TypeRecord / non-protocol (misclassified metatype) → object

        // PAT / Self-requirement → object, UNLESS constrained `any P<Concrete>` (binds ATs at the use site).
        if ((typeRecord.Flags.HasFlag(TypeRecordFlags.HasSelfRequirement) ||
             typeRecord.Flags.HasFlag(TypeRecordFlags.HasAssociatedTypes)) &&
            protocol.GenericParameters.Count == 0)
            return false;

        return true;
    }

    /// <summary>
    /// Returns the protocol interface name for public API (e.g., "IDescribable").
    /// For multi-protocol compositions, returns a combined interface name.
    /// Well-known stdlib protocols (e.g., Swift.Error) return their direct runtime types.
    /// </summary>
    /// <param name="protocolList">The protocol list type specification.</param>
    /// <param name="allowUnionProjection">
    /// When true, a protocol-with-associated-type / Self-requirement existential that has known
    /// conformers projects to <c>Swift.Runtime.ExistentialUnion</c> (the read-only forward try-cast
    /// wrapper). When false (the default) it degrades to <c>object</c>. This MUST stay false for any
    /// position where C# *sends* the existential to Swift — method/ctor parameters, property setters,
    /// and the input-marshalling path — because <c>ExistentialUnion</c> has no input marshalling: it
    /// is a Swift→C# read-only projection. Only pure-read positions (method/function return values,
    /// get-only property getters, async return wrapping) may pass true. Direction, not engine
    /// presence, gates the union projection — so the engine can be wired onto the env handler
    /// unconditionally without flipping parameters/setters to an unmarshallable type.
    /// </param>
    /// <returns>The public-facing interface type name.</returns>
    public string GetPublicExistentialType(ProtocolListTypeSpec protocolList, bool allowUnionProjection = false)
        => ProjectPublicExistentialType(protocolList, allowUnionProjection, recordReferences: true);

    /// <summary>
    /// True when the composition names a protocol (a non-marker participant other than
    /// <c>AnyObject</c>) that <see cref="GetPublicExistentialType"/> cannot carry into C#: the
    /// projection in a position C# sends to Swift is <c>object</c> or <see cref="TypeDatabaseExtensions.AnyType"/>.
    /// <c>Any</c>, a pure-marker existential (<c>any Sendable</c>) and <c>AnyObject</c> lose nothing,
    /// since <c>object</c> is their honest type. Asks the projection itself rather than restating its
    /// rules, and records no package reference, so the resolver can classify a composition without
    /// side effects. A read-only position that projects to <c>ExistentialUnion</c> is the emitter's to
    /// exempt, as it is for a degraded single-protocol <c>any P</c>.
    /// </summary>
    public bool CompositionLosesItsProtocols(ProtocolListTypeSpec protocolList)
    {
        if (NonMarkerProtocols(protocolList).Count == 0 || IsAnyObjectExistential(protocolList, _typeDatabase))
            return false;
        var projected = ProjectPublicExistentialType(protocolList, allowUnionProjection: false, recordReferences: false);
        return projected == "object"
            || projected == TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName;
    }

    /// <summary>
    /// Whether the existential is exactly <c>any Encodable</c> or <c>any Decodable</c> (markers aside),
    /// whose values the runtime's own carriers hold (<see cref="TryGetRuntimeCodingCarrier"/>).
    /// </summary>
    public bool IsStdlibCodingExistential(ProtocolListTypeSpec protocolList)
    {
        if (CompositionHasNonProtocolParticipant(protocolList) || MarkerChangesTheLayout(protocolList))
            return false;
        // Objective-C protocols count too: `any Encodable & NSCopying` is class-bound, a different
        // container from the carrier's opaque one-witness-table layout.
        var participants = NonMarkerProtocols(protocolList);
        return participants.Count == 1
            && participants[0].GenericParameters.Count == 0
            && TypeDatabaseExtensions.IsStdlibCodingProtocol(participants[0].Name);
    }

    /// <summary>
    /// The runtime class that carries an <c>any Encodable</c> or <c>any Decodable</c> value, used
    /// wherever a protocol's generated proxy class would be: no binding emits a proxy for the
    /// standard library's coding protocols, whose requirements take encoder and decoder existentials
    /// a C# type cannot implement. The carrier holds Swift-vended values and refuses a C#
    /// implementation before any call.
    /// </summary>
    public bool TryGetRuntimeCodingCarrier(ProtocolListTypeSpec protocolList, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? carrierClassName)
    {
        carrierClassName = null;
        if (!IsStdlibCodingExistential(protocolList))
            return false;
        carrierClassName = NonMarkerProtocols(protocolList)[0].Name == "Swift.Encodable"
            ? EncodableCarrierClassName
            : DecodableCarrierClassName;
        return true;
    }

    internal const string EncodableCarrierClassName = "global::Swift.Runtime.SwiftEncodableExistential";
    internal const string DecodableCarrierClassName = "global::Swift.Runtime.SwiftDecodableExistential";

    private string ProjectPublicExistentialType(ProtocolListTypeSpec protocolList, bool allowUnionProjection, bool recordReferences)
    {
        // A protocol declared in Objective-C projects as its C# interface over INativeObject
        // (`any NSCopying` → Foundation.INSCopying). Checked first: the Objective-C filtering and
        // record lookups below would otherwise collapse it to `object`.
        if (GetObjCNativeInterface(protocolList) is { } nativeInterface)
            return nativeInterface;

        // Class-constrained compositions (e.g. `any ClassA & ProtoP`) have no C# API
        // representation — the ABI container is a class-bounded existential with a
        // different layout than a regular composition, and there is no I{ClassName}
        // interface for the class side. Collapse to object so callers skip the member
        // or fall back to the raw container instead of synthesising a broken interface.
        if (CompositionHasNonProtocolParticipant(protocolList) || MarkerChangesTheLayout(protocolList))
            return "object";

        // Filter markers and ObjC before dispatching on count.
        // Marker protocols (Sendable, Escapable, etc.) have no C# representation;
        // ObjC module types have no emitted interfaces.
        var effective = EffectiveProtocols(protocolList);

        if (effective.Count == 0)
            return "object"; // 'Any', pure-marker (e.g., 'any Sendable'), or pure-ObjC → object

        if (effective.Count == 1)
        {
            var firstProtocol = effective[0];

            // Well-known stdlib protocols → direct runtime type (no proxy needed)
            if (firstProtocol.Name == "Swift.Error")
            {
                if (recordReferences)
                    AppleSupplementReferences.Record("Foundation.AnyError", "ExistentialHandler:CompositionAnyError");
                return "Swift.Foundation.AnyError";
            }

            // Validate that the protocol has a TypeRecord in the database with Kind=Protocol.
            // This handles multiple cases:
            //   - Metatype expressions (e.g., "Any.Type") misclassified as protocols → no TypeRecord → object
            //   - Real protocols with emitted interfaces → TypeRecord with Kind=Protocol → I{Name}
            //   - PAT / Self-requirement protocols → emitted as generic interface I{Name}<TSelf>,
            //     which can't be referenced without type arguments. Fall back to object so call
            //     sites don't emit CS0305 references like `IReadOnlyList<ITip>` or `ITip? Foo_Get()`.
            try
            {
                var swiftTypeName = SwiftTypeName.FromTypeSpec(firstProtocol);
                if (!_typeDatabase.TryGetTypeRecord(swiftTypeName, out var typeRecord) ||
                    typeRecord.Kind != TypeRecordKind.Protocol)
                {
                    return "object";
                }
                if (typeRecord.Flags.HasFlag(TypeRecordFlags.HasSelfRequirement) ||
                    typeRecord.Flags.HasFlag(TypeRecordFlags.HasAssociatedTypes))
                {
                    // Constrained existential — `any P<Concrete>` — binds the associated
                    // types at the use site, so the PAT degradation does NOT apply: the
                    // surface is fully closed-form. Project as `IP<X, Y>` if every
                    // argument resolves through the type database. (Cases 1 and 2 in
                    // Constrained existential: binds associated types at the use site.)
                    if (firstProtocol.GenericParameters.Count > 0 &&
                        TryResolveExistentialGenericArgs(firstProtocol, out var constrainedArgs))
                    {
                        return BuildGenericInterfaceName(firstProtocol, constrainedArgs);
                    }

                    // PAT protocol with known conformers → ExistentialUnion (try-cast pattern)
                    // instead of falling back to object which makes the member unusable. Only in a
                    // pure-read (return) position: ExistentialUnion is a Swift→C# read-only wrapper
                    // with no input marshalling, so parameters/setters (allowUnionProjection == false)
                    // must keep degrading to object.
                    if (allowUnionProjection && SpecializationEngine != null)
                    {
                        var conformers = SpecializationEngine.GetConformers(swiftTypeName);
                        if (conformers.Count > 0)
                            return "Swift.Runtime.ExistentialUnion";
                    }
                    return "object";
                }
            }
            catch
            {
                // FromTypeSpec/FromModuleQualifiedName may throw for malformed names
                return "object";
            }

            // Generic protocol existentials (e.g., "any EventStream<UIEvent>",
            // "any AsyncSequence<SampleBuffer>"). When every generic argument is concrete
            // (no τ_n_m placeholders) we can preserve the strongly-typed surface as
            // IProtocol<X, Y>. When any argument is an unresolved generic parameter or
            // an associated-type reference, fall back to AnyType — that preserves the
            // API surface without synthesising broken closed-form C# (the previous
            // 0.10.0 behaviour collapsed every generic existential to AnyType, see
            // Constrained existential Cases 1 and 2: concrete-arg `any P<X>` and plain `any P`).
            if (firstProtocol.GenericParameters.Count > 0)
            {
                if (TryResolveExistentialGenericArgs(firstProtocol, out var resolvedArgs))
                    return BuildGenericInterfaceName(firstProtocol, resolvedArgs);
                return TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName;
            }

            var firstProtocolTypeName = SwiftTypeName.FromTypeSpec(firstProtocol);

            var emissionModule = ProtocolConformanceHelper.ResolveProtocolEmissionModule(firstProtocolTypeName, _typeDatabase);
            var interfaceName = NameProvider.GetInterfaceName(firstProtocol.NameWithoutModule, moduleName: emissionModule);

            // Cross-module protocol reference: qualify with the resolved emission namespace
            // (umbrella fallback aware) so umbrella-qualified ABI shapes that resolve to a
            // dep module emit `<DepModule>.IProtocol` instead of bare `IProtocol`.
            if (!string.IsNullOrEmpty(CurrentModuleName) &&
                !string.IsNullOrEmpty(emissionModule) &&
                emissionModule != CurrentModuleName &&
                emissionModule != "Swift")
            {
                interfaceName = $"{emissionModule}.{interfaceName}";
            }

            return interfaceName;
        }

        // Multi-protocol: require every effective protocol to have an emitted C# interface.
        // Marker / underscore-prefixed protocols sometimes lack a TypeRecord (the ABI digester
        // omits them, or the emitter suppresses them), so a bare composition like
        // `I_FooMarkerAnd_BarMarker` would reference interfaces that don't exist. Collapse to
        // `object` rather than emitting unresolvable CS0246 references — matches the single-
        // protocol path's TypeRecord gate above.
        //
        // Mirror GetCompositionInterfaceName's `GetEffectiveProtocols` set so a mixed
        // `ObjCProtocol & SwiftProtocol` composition (where the ObjC participant is filtered
        // and only the Swift one is emitted) is not over-broadly collapsed to `object` just
        // because the ObjC participant has no TypeRecord. We do this inline rather than
        // changing AllProtocolsHaveTypeRecords semantics: that predicate is also used by
        // many marshalling-decision callsites that depend on the non-marker semantics.
        if (!EffectiveProtocolsHaveTypeRecords(protocolList))
            return "object";

        // Mirror the single-protocol branch's Self/associated-type degrade (lines 824-825) for
        // compositions. A constituent protocol with a Self requirement or associated types emits
        // its C# interface GENERICALLY — `I{Name}<TSelf>` / `I{Name}<T{Assoc}, …>`
        // (ProtocolHandler.GetInterfaceNameWithGenerics) — or, for a stdlib/database-only protocol
        // like Swift.Encodable (no ProtocolDecl), emits NO interface at all. GetCompositionInterfaceName
        // builds a BARE, non-generic `I{Name}` base for every constituent, so such a participant yields
        // an interface base-list (`IEncodableAndSomeProtocol : IEncodable, …`) referencing an interface
        // that is never emitted under that name — a dangling CS0246 the *Proxy-only
        // ProxyReferenceIntegrityGate cannot see (it reconciles proxy-class identifiers, not interface
        // bases). Collapse the whole composition to `object`. This can only make an already-broken
        // Self/AT composition compilable — an ordinary composition (all constituents flag-free) is
        // untouched, since neither flag is set on a plain protocol's TypeRecord.
        if (EffectiveCompositionHasSelfOrAssociatedType(protocolList))
            return "object";

        return GetCompositionInterfaceName(protocolList);
    }

    /// <summary>
    /// True when any protocol in <paramref name="protocolList"/>'s effective (marker/ObjC-filtered)
    /// set carries <see cref="TypeRecordFlags.HasSelfRequirement"/> or
    /// <see cref="TypeRecordFlags.HasAssociatedTypes"/>. Such a protocol has no bare non-generic
    /// <c>I{Name}</c> interface — it emits generic (<c>I{Name}&lt;…&gt;</c>) or, for a stdlib/database-only
    /// protocol, nothing — so a composition base-list built from bare names would dangle. The
    /// composition-branch counterpart to the single-protocol Self/associated-type gate in
    /// <see cref="GetPublicExistentialType"/>. Reads <see cref="TypeRecord.Flags"/> directly so it
    /// works for stdlib/database-only protocols (e.g. <c>Swift.Encodable</c>) that never get a
    /// <c>ProtocolDecl</c>. Only reached after <see cref="EffectiveProtocolsHaveTypeRecords"/> has
    /// confirmed every effective protocol has a <see cref="TypeRecordKind.Protocol"/> record.
    /// </summary>
    private bool EffectiveCompositionHasSelfOrAssociatedType(ProtocolListTypeSpec protocolList)
    {
        foreach (var protocol in EffectiveProtocols(protocolList))
        {
            try
            {
                var swiftTypeName = SwiftTypeName.FromTypeSpec(protocol);
                // A stdlib coding participant collapses too, as it did while it carried the
                // associated-type flag: projecting a composition that includes a coding marker is
                // outside this change.
                if (_typeDatabase.TryGetTypeRecord(swiftTypeName, out var typeRecord) &&
                    TypeDatabaseExtensions.ReachesWitnessTableOnlyThroughDescriptor(typeRecord))
                    return true;
            }
            catch
            {
                // Malformed name — EffectiveProtocolsHaveTypeRecords already collapsed such a
                // composition to object before this method is called.
            }
        }
        return false;
    }

    /// <summary>
    /// Builds the closed-form interface reference (e.g.
    /// <c>SwiftBindingsTestLib.ILabelledContainer&lt;string&gt;</c>) for a constrained
    /// existential whose generic arguments have already been resolved by
    /// <see cref="TryResolveExistentialGenericArgs"/>. Cross-module references are
    /// qualified with the protocol's emission module so that Apple-supplement
    /// shapes resolve correctly.
    /// </summary>
    private string BuildGenericInterfaceName(NamedTypeSpec protocolSpec, List<string> resolvedArgs)
    {
        var protoTypeName = SwiftTypeName.FromTypeSpec(protocolSpec);
        var protoEmissionModule = ProtocolConformanceHelper.ResolveProtocolEmissionModule(protoTypeName, _typeDatabase);
        var protoInterfaceName = NameProvider.GetInterfaceName(protocolSpec.NameWithoutModule, moduleName: protoEmissionModule);
        if (!string.IsNullOrEmpty(CurrentModuleName) &&
            !string.IsNullOrEmpty(protoEmissionModule) &&
            protoEmissionModule != CurrentModuleName &&
            protoEmissionModule != "Swift")
        {
            protoInterfaceName = $"{protoEmissionModule}.{protoInterfaceName}";
        }
        return $"{protoInterfaceName}<{string.Join(", ", resolvedArgs)}>";
    }

    /// <summary>
    /// Attempts to lower every generic argument of a protocol existential to its closed-form
    /// C# type name. Returns false if any argument is a generic-parameter placeholder
    /// (<c>τ_n_m</c>), an associated-type reference, or otherwise unresolvable through
    /// the type database — in which case the caller falls back to <c>Swift.AnyType</c>.
    /// Mirrors the gating used by <see cref="IsConstrainedExistential"/>: the protocol's
    /// generic args must be concrete <see cref="NamedTypeSpec"/>s with TypeRecords.
    /// </summary>
    private bool TryResolveExistentialGenericArgs(NamedTypeSpec protocolSpec, out List<string> resolvedArgs)
    {
        resolvedArgs = new List<string>(protocolSpec.GenericParameters.Count);

        // Primary-associated-type sugar: Swift lets `protocol P<Frame, Event>` declare
        // only some of its associated types as primary, so a use site `any P<X, Y>`
        // can supply fewer generic args than the protocol's interface arity (the
        // ProtocolHandler emits one C# type parameter per associated type, including
        // non-primary ones — see GetInterfaceNameWithGenerics). Without this gate, a
        // 3-AT protocol referenced as `any P<X, Y>` would compile to `IP<X, Y>` and
        // fail with CS0305 "requires 3 type arguments".
        //
        // We require an exact arity match against the protocol's persisted
        // AssociatedTypeCount. Null (legacy module databases that predate the
        // attribute) is treated as "unverifiable" and falls through to the prior
        // permissive behavior — that path was already correct for protocols whose
        // primary == total associated types, which is the dominant shape.
        try
        {
            var protoSwiftName = SwiftTypeName.FromTypeSpec(protocolSpec);
            if (_typeDatabase.TryGetTypeRecord(protoSwiftName, out var protoRecord) &&
                protoRecord.AssociatedTypeCount.HasValue &&
                protoRecord.AssociatedTypeCount.Value != protocolSpec.GenericParameters.Count)
            {
                return false;
            }
        }
        catch
        {
            // Fall through — the per-arg loop below will still bail on unresolvable
            // arguments, so we never emit a half-resolved arity-mismatched reference.
        }

        foreach (var gp in protocolSpec.GenericParameters)
        {
            if (gp is not NamedTypeSpec named || TypeSpecHelpers.IsGenericTypeParameter(named.Name))
                return false;

            // Nested generics (e.g. any Foo<Array<Int>>) require the same resolution path
            // for each layer; without recursive lowering we'd emit `Array` instead of
            // `SwiftArray<Swift.SwiftInt>`. Out of scope for the conservative fix —
            // bail to AnyType so the consumer stays opaque rather than miscompiles.
            if (named.GenericParameters.Count > 0)
                return false;

            string? csName = null;
            try
            {
                var argSwiftName = SwiftTypeName.FromTypeSpec(named);
                if (_typeDatabase.TryGetTypeRecord(argSwiftName, out var argRecord) &&
                    argRecord.CSharpTypeName != null)
                {
                    csName = argRecord.CSharpTypeName.FullyQualifiedName;
                }
            }
            catch
            {
                csName = null;
            }

            if (string.IsNullOrEmpty(csName))
                return false;
            resolvedArgs.Add(csName!);
        }
        return resolvedArgs.Count > 0;
    }

    /// <summary>
    /// Returns nullable protocol interface (e.g., "IDescribable?").
    /// </summary>
    /// <param name="protocolList">The protocol list type specification from the inner existential.</param>
    /// <returns>The nullable public-facing interface type name.</returns>
    public string GetPublicOptionalExistentialType(ProtocolListTypeSpec protocolList)
    {
        return $"{GetPublicExistentialType(protocolList)}?";
    }

    /// <summary>
    /// Gets the proxy class name for an existential type (used for container→interface wrapping).
    /// For single protocols: "DescribableProxy". For compositions: "DescribableAndIdentifiableProxy".
    /// </summary>
    /// <param name="protocolList">The protocol list type specification.</param>
    /// <returns>The proxy class name.</returns>
    public string GetProxyClassName(ProtocolListTypeSpec protocolList)
    {
        if (TryGetRuntimeCodingCarrier(protocolList, out var codingCarrier))
            return codingCarrier;
        // Marker protocols name no proxy: the collector registers a composition under its
        // effective protocols (`any P & Q & Sendable` emits `PAndQProxy`), so a reference has to
        // drop them the same way or it names a class the module never writes. A marker-only list
        // has no proxy at all; keep its raw spelling for the callers that still ask.
        var participants = NonMarkerProtocols(protocolList);
        if (participants.Count == 0)
            participants = protocolList.Protocols.Keys.ToList();
        if (participants.Count == 1)
        {
            // Use the LEAF protocol name only — for a nested protocol like
            // `NestedProtoOuter.Listener`, NameWithoutModule returns the dotted path
            // `NestedProtoOuter.Listener` which would produce `NestedProtoOuter.ListenerProxy`.
            // The proxy class itself is emitted at module level as `ListenerProxy`
            // (see ProtocolProxyEmitter.GetProxyClassName which uses ProtocolDecl.Name —
            // the leaf), so the call-site reference must match. The cross-module
            // qualification still happens later via QualifyProxyClassName.
            // The proxy class is emitted at module level using the leaf name; the call-site reference must match.
            var protocolName = LeafName(participants[0].NameWithoutModule);
            return $"{protocolName}Proxy";
        }

        // Multi-protocol: combined proxy name (leaf names so nested protocols compose
        // with the same shape as top-level protocols).
        var names = participants
            .Select(p => LeafName(p.NameWithoutModule))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
        return string.Join("And", names) + "Proxy";
    }

    private static string LeafName(string nameWithoutModule)
    {
        var lastDot = nameWithoutModule.LastIndexOf('.');
        return lastDot >= 0 ? nameWithoutModule.Substring(lastDot + 1) : nameWithoutModule;
    }

    /// <summary>
    /// Gets the proxy class name qualified for cross-module use. When CurrentModuleName is set
    /// and the protocol's emission namespace differs from the current module, returns
    /// "OtherNamespace.SwiftInterop.ProxyName". Proxy classes live in the
    /// {Namespace}.SwiftInterop namespace (where {Namespace} is the C# namespace from the
    /// generator's namespace pattern, which can diverge from the Swift module name), so
    /// cross-assembly references require the full namespace qualification.
    /// </summary>
    public string GetQualifiedProxyClassName(ProtocolListTypeSpec protocolList)
    {
        return QualifyProxyClassName(GetProxyClassName(protocolList), protocolList);
    }

    /// <summary>
    /// Applies cross-module qualification to a proxy class name.
    /// Returns "Namespace.SwiftInterop.ProxyName" when the protocol's emission namespace differs
    /// from the current module. Used by both GetQualifiedProxyClassName and
    /// TryGetFilteredProxyClassName callers that need cross-module qualification on an
    /// already-computed (ObjC-filtered) name.
    /// </summary>
    public string QualifyProxyClassName(string proxyClassName, ProtocolListTypeSpec protocolList)
    {
        if (string.IsNullOrEmpty(CurrentModuleName))
            return proxyClassName;

        // Mirror GetEffectiveProtocols's predicate shape: drop marker protocols and
        // ObjC-bridged protocols before picking a module. Otherwise an ordering like
        // `Swift.Sendable & OtherModule.Protocol` would pick "Swift" first, return
        // unqualified, and defeat the cross-module qualification path.
        // Resolve via umbrella-aware mapping so Apple's `@_implementationOnly` re-exports
        // (e.g., printedName "any RealityKit.HasAnchoring" for a protocol that actually
        // lives in RealityFoundation) collapse to the source module's namespace where the
        // proxy class is emitted. Mirrors GetPublicExistentialType's resolution path.
        var protocolModule = protocolList.Protocols.Keys
            .Where(p => !IsMarkerProtocol(p, _typeDatabase) && !TypeDatabaseExtensions.IsObjCExistentialBridgedProtocol(p))
            .Select(p => ProtocolConformanceHelper.ResolveProtocolEmissionModule(SwiftTypeName.FromTypeSpec(p), _typeDatabase))
            .FirstOrDefault(m => !string.IsNullOrEmpty(m));

        if (protocolModule == null || protocolModule == CurrentModuleName || protocolModule == "Swift")
            return proxyClassName;

        return $"{protocolModule}.SwiftInterop.{proxyClassName}";
    }

    // ==================== Proxy-suppression oracle ====================
    // The single emit-time decision that replaces the retired regex post-pass over
    // emitted C#: would a reference to this existential's proxy class name a proxy that was NOT
    // emitted because its EveryProtocol conformance was suppressed? Two call-site behaviors share
    // one predicate — CONSUME references drop their wrap fallback (member stays), PRODUCE
    // constructions throw so the member-emit boundary can stub/skip the whole member.

    /// <summary>
    /// Core suppression predicate. Preserves the local-vs-cross-module matching split: an
    /// <em>unqualified</em> reference (current module) matches only the simple suppressed-name set
    /// on <paramref name="ctx"/>, while a <c>{Namespace}.SwiftInterop.{Proxy}</c> reference (a
    /// dependency) matches only the cross-module <c>(namespace, name)</c> pairs persisted by that
    /// dependency's earlier generator run. The two sets are never cross-checked, so a current-module
    /// proxy and a same-named dependency proxy never false-positive on each other. Read-only
    /// (Swift-vended-only) proxies are absent from both sets — <see cref="ProtocolHandler"/> excludes
    /// <c>IsReadOnlyProxy</c> when recording — so the exemption holds for free.
    /// </summary>
    public bool IsProxyNameSuppressed(string bareName, string qualifiedName, ModuleEmissionContext? ctx)
    {
        // QualifyProxyClassName returns the bare name unchanged for a current-module reference
        // (also when the protocol module is "Swift" or CurrentModuleName is unset). Match those
        // against the current-module simple set only.
        if (string.Equals(qualifiedName, bareName, StringComparison.Ordinal))
            return ctx != null && ctx.SuppressedProxyClassNames.Contains(bareName);

        // A qualified reference can only point at a dependency: match the cross-module pairs,
        // never the current-module set (else a same-named local proxy false-positives).
        foreach (var (ns, proxyName) in _typeDatabase.GetCrossModuleSuppressedProxyClassNames())
        {
            if (string.Equals(qualifiedName, $"{ns}.SwiftInterop.{proxyName}", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// True when a reference to the proxy class for <paramref name="protocolList"/> would name a
    /// proxy recorded in a suppressed-name set. The NAME half of the availability oracle
    /// <see cref="IsProxyReferenceUnavailable"/>, which ORs this with the structural Self/AT half
    /// (<see cref="IsProxyStructurallyNeverEmitted"/>) that the name sets never record.
    /// </summary>
    public bool IsProxyReferenceSuppressed(ProtocolListTypeSpec protocolList, ModuleEmissionContext? ctx)
    {
        var bareName = GetProxyClassName(protocolList);
        return IsProxyNameSuppressed(bareName, QualifyProxyClassName(bareName, protocolList), ctx);
    }

    /// <summary>
    /// True when a marshalling site that reaches its proxy branch through
    /// <see cref="AllProtocolsHaveTypeRecords"/> must NOT construct a <c>new {P}Proxy(…)</c> for
    /// <paramref name="protocolList"/>, because that proxy class is not present in the emitted output.
    /// Broader than <see cref="IsProxyReferenceSuppressed"/> by one structural reason the suppressed-name
    /// set never records: a protocol with a Self requirement or associated types, for which
    /// <c>ProtocolProxyEmitter.EmitProxyClass</c> unconditionally early-returns without writing any class.
    /// Such a protocol still carries a Kind=Protocol TypeRecord — so <see cref="AllProtocolsHaveTypeRecords"/>
    /// is true and the proxy branch would otherwise fire — yet it is never in the suppressed-name set (a
    /// Swift stdlib protocol like <c>Encodable</c> that the consuming module never declares, so the
    /// precompute pass never visits it). Degrading here keeps the marshalling body consistent with the
    /// signature <see cref="GetPublicExistentialType"/> already emits for the same existential — <c>object</c>,
    /// not <c>I{P}</c> — and is always sound: the class provably does not exist, so this can only remove a
    /// dangling reference, never suppress a proxy that would otherwise be emitted. Mirrors the identical
    /// Self/AT withdrawal in <c>ProtocolProxyEmissionPolicy.Decide</c>.
    /// </summary>
    public bool IsProxyReferenceUnavailable(ProtocolListTypeSpec protocolList, ModuleEmissionContext? ctx)
    {
        return IsProxyReferenceSuppressed(protocolList, ctx) || IsProxyStructurallyNeverEmitted(protocolList);
    }

    /// <summary>
    /// True when a C#-authored conformer of <paramref name="protocolList"/> cannot reach Swift: there is
    /// no reverse carrier (EveryProtocol conformance) to wrap it in. That holds when no proxy class
    /// exists at all (<see cref="IsProxyReferenceUnavailable"/>), and ALSO when the proxy is forward-only
    /// (<see cref="IsForwardOnlyProxyReference"/>): such a proxy reads Swift-vended values through their
    /// own witness table, but its C#-implementation constructor throws. The CONSUME-degrade record and its
    /// SB0008 marker key on this predicate, never on proxy-class existence — a consume site keeps a
    /// forward-only proxy's wrap fallback (it fails fast with a clear message) yet still degrades.
    /// </summary>
    public bool IsReverseCarrierUnavailable(ProtocolListTypeSpec protocolList, ModuleEmissionContext? ctx)
    {
        return IsProxyReferenceUnavailable(protocolList, ctx) || IsForwardOnlyProxyReference(protocolList, ctx);
    }

    /// <summary>
    /// True when <paramref name="protocolList"/> names this module's forward-only (read-only) proxy —
    /// one <c>ModuleHandler</c> marked through <see cref="ModuleEmissionContext.MarkReadOnlyProxy"/>
    /// because its reverse conformance cannot be synthesized for a forward-safe reason. The read-only
    /// set covers the current module only and is keyed on the protocol's module-qualified name, so a
    /// nested protocol never reads a top-level namesake's mark. A reference that qualifies to another
    /// module reads that module's state instead (<see cref="IsDependencyForwardOnlyProtocol"/>).
    /// </summary>
    public bool IsForwardOnlyProxyReference(ProtocolListTypeSpec protocolList, ModuleEmissionContext? ctx)
    {
        if (ctx == null)
            return false;
        var bareName = GetProxyClassName(protocolList);
        if (!string.Equals(QualifyProxyClassName(bareName, protocolList), bareName, StringComparison.Ordinal))
            return NonMarkerProtocols(protocolList).Any(p => IsDependencyForwardOnlyProtocol(ProtocolKey(p)));
        return NonMarkerProtocols(protocolList).Any(p => ctx.IsReadOnlyProxy(ProtocolKey(p)));
    }

    private Dictionary<string, bool>? _dependencyForwardOnly;

    /// <summary>
    /// Whether another module's protocol has a forward-only proxy: its module database records it,
    /// or its parsed declaration (a <c>--framework-dependency</c>) shows one of the two reasons its
    /// module admits a forward-only proxy for (<see cref="EveryProtocolEmitter.IsForwardReadableWithoutReverseCarrier"/>).
    /// The declaration is read too because a dependency bound from its xcframework alone has no
    /// database, and the two readings agree: the module never gives either kind of protocol a reverse
    /// carrier, whether it then emits the proxy forward-only or suppresses it.
    /// </summary>
    private bool IsDependencyForwardOnlyProtocol(string protocolKey)
    {
        _dependencyForwardOnly ??= new(StringComparer.Ordinal);
        if (_dependencyForwardOnly.TryGetValue(protocolKey, out var known))
            return known;

        bool forwardOnly = _typeDatabase.IsCrossModuleForwardOnlyProtocol(protocolKey);
        if (!forwardOnly)
        {
            var pool = DependencyProtocolPool();
            var match = pool.FirstOrDefault(p =>
                string.Equals(p.SwiftTypeName?.ModuleQualifiedName ?? p.Name, protocolKey, StringComparison.Ordinal));
            if (match != null)
                forwardOnly = EveryProtocolEmitter.IsForwardReadableWithoutReverseCarrier(match, _typeDatabase, pool);
        }
        _dependencyForwardOnly[protocolKey] = forwardOnly;
        return forwardOnly;
    }

    private List<ProtocolDecl>? _dependencyProtocolPool;

    /// <summary>
    /// Every protocol the parsed dependencies declare, nested ones included, across all of them: a
    /// dependency's protocol can be nested in a type and can refine another dependency's, and its
    /// own module saw both when it decided.
    /// </summary>
    private List<ProtocolDecl> DependencyProtocolPool()
    {
        if (_dependencyProtocolPool != null)
            return _dependencyProtocolPool;
        var pool = new List<ProtocolDecl>();
        foreach (var module in _typeDatabase.GetDependencyModuleDecls())
        {
            pool.AddRange(module.Protocols);
            foreach (var type in module.Types)
                pool.AddRange(SuppressedProxyPrecomputer.EnumerateNestedProtocols(type));
        }
        return _dependencyProtocolPool = pool;
    }

    // The module-qualified name the emission context keys per-protocol state on
    // (ModuleEmissionContext.ProtocolKey); a name without a module keys as written.
    private static string ProtocolKey(NamedTypeSpec protocol)
    {
        try
        {
            return SwiftTypeName.FromTypeSpec(protocol).ModuleQualifiedName;
        }
        catch
        {
            return protocol.Name;
        }
    }

    /// <summary>
    /// The structural (flags) half of <see cref="IsProxyReferenceUnavailable"/>, exposed separately so
    /// CONSUME sites that key their name-half on an already-computed ObjC-filtered proxy name (via
    /// <see cref="IsProxyNameSuppressed"/>) can AND it in without changing how the name is derived.
    /// True when no <c>{P}Proxy</c> class is ever emitted for <paramref name="protocolList"/> for a
    /// reason the suppressed-name set never records: a protocol with a Self requirement or associated
    /// types, for which <c>ProtocolProxyEmitter.EmitProxyClass</c> unconditionally early-returns. The
    /// live residual is the CONSTRAINED existential (<c>any P&lt;X&gt;</c>) on a TypeRecord-only
    /// (foreign/dependency) protocol: its public type stays the generic interface rather than demoting
    /// to <c>object</c> — so the <c>publicType != "object"</c> gates pass — yet the precompute pass
    /// (which only visits ProtocolDecls) never records the proxy as suppressed. Always sound to degrade
    /// on: the class provably does not exist, so this can only remove a dangling reference.
    /// <para>
    /// The second structural reason is a nested protocol sharing its simple name with a top-level
    /// protocol of its module (<c>Host.Twin</c> beside <c>Twin</c>). Proxy classes are named by the
    /// simple name, so the nested protocol never gets one (<c>ModuleHandler.CollectEveryProtocolCandidates</c>
    /// keeps it out of the carrier) while the top-level protocol's <c>TwinProxy</c> does exist. The
    /// suppressed-name set cannot say which of the two a <c>TwinProxy</c> reference means, so it keeps
    /// the name for the top-level protocol and this rule withdraws it from the nested one. Two nested
    /// namesakes with no top-level one both stay suppressed by name.
    /// </para>
    /// </summary>
    public bool IsProxyStructurallyNeverEmitted(ProtocolListTypeSpec protocolList)
    {
        // Over the same non-marker set AllProtocolsHaveTypeRecords already verified has TypeRecords,
        // mirror EmitProxyClass's Self/AT early-return: any such protocol yields no `{P}Proxy` class.
        foreach (var protocol in NonMarkerProtocols(protocolList))
        {
            try
            {
                var swiftTypeName = SwiftTypeName.FromTypeSpec(protocol);
                if (_typeDatabase.TryGetTypeRecord(swiftTypeName, out var typeRecord) &&
                    (typeRecord.Flags.HasFlag(TypeRecordFlags.HasSelfRequirement) ||
                     typeRecord.Flags.HasFlag(TypeRecordFlags.HasAssociatedTypes)))
                    return true;
                // No binding emits a proxy for Encodable or Decodable: their requirements take the
                // encoder and decoder existentials, which C# cannot implement. `any Encodable` and
                // `any Decodable` alone have the runtime's carriers; a composition naming either one
                // has no class.
                if (TypeDatabaseExtensions.IsStdlibCodingProtocol(swiftTypeName.ModuleQualifiedName)
                    && !IsStdlibCodingExistential(protocolList))
                    return true;
                if (IsNestedProtocolShadowedByTopLevelNamesake(swiftTypeName))
                    return true;
            }
            catch
            {
                // FromTypeSpec throws only on a malformed name, which resolves to no proxy anyway; the
                // AllProtocolsHaveTypeRecords gate every caller passes first already excluded that case.
            }
        }
        return false;
    }

    // A nested protocol (`Module.Host.Twin`) whose simple name is also a top-level protocol of its
    // module (`Module.Twin`): the proxy class name belongs to the top-level protocol.
    private bool IsNestedProtocolShadowedByTopLevelNamesake(SwiftTypeName protocolName)
    {
        var qualified = protocolName.ModuleQualifiedName;
        var leafStart = qualified.LastIndexOf('.') + 1;
        var moduleEnd = qualified.IndexOf('.');
        if (moduleEnd < 0 || leafStart - 1 == moduleEnd)
            return false;
        return SwiftTypeName.TryFromModuleQualifiedName($"{qualified[..moduleEnd]}.{qualified[leafStart..]}", out var topLevelName)
            && _typeDatabase.TryGetTypeRecord(topLevelName, out var topLevelRecord)
            && topLevelRecord.Kind == TypeRecordKind.Protocol;
    }

    /// <summary>
    /// CONSUME path. Returns the cross-module-qualified proxy class name to use in a
    /// <c>GetOrCreate&lt;T&gt;(value, static __v =&gt; new {Proxy}(__v))</c> wrap fallback, or
    /// <c>null</c> when the proxy is unavailable — name-suppressed OR a Self/AT protocol whose
    /// proxy class is never emitted (see <see cref="IsProxyReferenceUnavailable"/>) — in which
    /// case the call site emits the no-fallback overload and the member stays. Mirrors the
    /// nullable contract of <see cref="ClosureHandler.GetQualifiedProxyClassName"/>.
    /// </summary>
    public string? TryGetConsumableProxyClassName(ProtocolListTypeSpec protocolList, ModuleEmissionContext? ctx)
    {
        return IsProxyReferenceUnavailable(protocolList, ctx)
            ? null
            : QualifyProxyClassName(GetProxyClassName(protocolList), protocolList);
    }

    /// <summary>
    /// PRODUCE path. Returns the cross-module-qualified proxy class name for a standalone
    /// <c>new {Proxy}(…)</c> construction, or throws <see cref="SuppressedProxyReferenceException"/>
    /// when the proxy is unavailable — name-suppressed OR a Self/AT protocol whose proxy class is
    /// never emitted (see <see cref="IsProxyReferenceUnavailable"/>) — so the member-emit boundary
    /// can roll back and stub/skip the whole member (it cannot produce the value without the proxy).
    /// The Self/AT half matters for constrained existentials (<c>any P&lt;X&gt;</c>): their public
    /// type stays the generic interface rather than demoting to <c>object</c>, so no earlier
    /// object-fallback shields the construction site.
    /// </summary>
    public string GetRequiredProxyClassName(ProtocolListTypeSpec protocolList, ModuleEmissionContext? ctx)
    {
        var qualifiedName = QualifyProxyClassName(GetProxyClassName(protocolList), protocolList);
        if (IsProxyReferenceUnavailable(protocolList, ctx))
            throw new SuppressedProxyReferenceException(qualifiedName);
        return qualifiedName;
    }

    /// <summary>
    /// Returns true if the TypeSpec represents a constrained existential — a protocol type with
    /// concrete generic arguments (e.g., any CameraFrameAnalyzer&lt;CameraFrame, UIEvent&gt;).
    /// Handles both ProtocolListTypeSpec (from protocol composition) and NamedTypeSpec (from ABI JSON
    /// where constrained existentials are parsed as NamedTypeSpec with generic params via printedName).
    /// Does NOT gate on ClassBound — see ConstrainedExistentialBridge for safety constraints.
    /// </summary>
    public static bool IsConstrainedExistential(TypeSpec? typeSpec, ITypeDatabase typeDatabase)
    {
        NamedTypeSpec? protocolSpec = null;

        if (typeSpec is ProtocolListTypeSpec protocolList && protocolList.Protocols.Count == 1)
        {
            protocolSpec = protocolList.Protocols.Keys[0];
        }
        else if (typeSpec is NamedTypeSpec named && named.GenericParameters.Count > 0)
        {
            protocolSpec = named;
        }

        if (protocolSpec == null || protocolSpec.GenericParameters.Count == 0)
            return false;

        // All generic args must be concrete (not τ_0_0 style generic params)
        if (!protocolSpec.GenericParameters.All(gp =>
            gp is NamedTypeSpec n && !TypeSpecHelpers.IsGenericTypeParameter(n.Name)))
            return false;

        // Must be a protocol type
        try
        {
            var swiftTypeName = SwiftTypeName.FromTypeSpec(protocolSpec);
            if (!typeDatabase.TryGetTypeRecord(swiftTypeName, out var typeRecord) ||
                typeRecord.Kind != TypeRecordKind.Protocol)
                return false;
        }
        catch
        {
            return false;
        }
        return true;
    }

    /// <summary>
    /// Checks whether ALL protocols in a composition have TypeRecords with Kind == Protocol.
    /// Returns false if any protocol is unknown/unregistered or not a Protocol kind.
    /// </summary>
    /// <summary>
    /// Like <see cref="AllProtocolsHaveTypeRecords"/> but operates on the same
    /// <see cref="GetEffectiveProtocols"/> set that <see cref="GetCompositionInterfaceName"/> uses —
    /// ObjC-bridged protocols are dropped before the TypeRecord check. Used by
    /// <see cref="GetPublicExistentialType"/> so a mixed `ObjCProtocol &amp; SwiftProtocol`
    /// composition is not over-broadly collapsed to `object`.
    /// </summary>
    public bool EffectiveProtocolsHaveTypeRecords(ProtocolListTypeSpec protocolList)
    {
        if (protocolList.Protocols.Count == 0)
            return false;

        var effective = EffectiveProtocols(protocolList);
        if (effective.Count == 0)
            return true; // Pure-marker / pure-ObjC composition — handled downstream

        foreach (var protocol in effective)
        {
            try
            {
                var swiftTypeName = SwiftTypeName.FromTypeSpec(protocol);
                if (!_typeDatabase.TryGetTypeRecord(swiftTypeName, out var typeRecord) ||
                    typeRecord.Kind != TypeRecordKind.Protocol)
                    return false;
            }
            catch
            {
                return false;
            }
        }
        return true;
    }

    public bool AllProtocolsHaveTypeRecords(ProtocolListTypeSpec protocolList)
    {
        if (protocolList.Protocols.Count == 0)
            return false; // 'Any' (no protocols) → false

        var nonMarker = NonMarkerProtocols(protocolList);
        if (nonMarker.Count == 0)
            return true; // Pure-marker (e.g., 'any Sendable') → vacuously true

        foreach (var protocol in nonMarker)
        {
            try
            {
                var swiftTypeName = SwiftTypeName.FromTypeSpec(protocol);
                if (!_typeDatabase.TryGetTypeRecord(swiftTypeName, out var typeRecord) ||
                    typeRecord.Kind != TypeRecordKind.Protocol)
                    return false;
            }
            catch
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Tries to get the proxy class name using the same ObjC-filtered protocol set
    /// as GetCompositionInterfaceName. Returns false if no non-ObjC protocols remain
    /// (e.g., `any NSObjectProtocol` — the proxy class doesn't exist).
    /// </summary>
    public bool TryGetFilteredProxyClassName(ProtocolListTypeSpec protocolList, out string proxyClassName)
    {
        proxyClassName = "";
        if (TryGetRuntimeCodingCarrier(protocolList, out var codingCarrier))
        {
            proxyClassName = codingCarrier;
            return true;
        }
        var protocols = EffectiveProtocols(protocolList)
            .OrderBy(p => p.NameWithoutModule, StringComparer.Ordinal)
            .ToList();
        if (protocols.Count == 0) return false;
        // Leaf names so a nested protocol like `Outer.Foo` produces `FooProxy`
        // matching the proxy-class emission shape. See GetProxyClassName above.
        if (protocols.Count == 1) { proxyClassName = $"{LeafName(protocols[0].NameWithoutModule)}Proxy"; return true; }
        proxyClassName = string.Join("And", protocols.Select(p => LeafName(p.NameWithoutModule))) + "Proxy";
        return true;
    }

    /// <summary>
    /// Gets the combined interface name for a multi-protocol composition.
    /// Protocol names are sorted alphabetically for determinism.
    /// </summary>
    /// <param name="protocolList">The protocol list type specification.</param>
    /// <returns>The combined interface name (e.g., "IDescribableAndTestIdentifiable").</returns>
    public string GetCompositionInterfaceName(ProtocolListTypeSpec protocolList)
    {
        // Filter out ObjC module types (no emitted interfaces) and marker protocols (no C# representation).
        var protocols = EffectiveProtocols(protocolList)
            .OrderBy(p => p.NameWithoutModule, StringComparer.Ordinal)
            .ToList();

        // If filtering leaves only 1 protocol, return its interface name directly
        if (protocols.Count == 1)
        {
            var firstProtocolTypeName = SwiftTypeName.FromTypeSpec(protocols[0]);
            var emissionModule = ProtocolConformanceHelper.ResolveProtocolEmissionModule(firstProtocolTypeName, _typeDatabase);
            var interfaceName = NameProvider.GetInterfaceName(protocols[0].NameWithoutModule, moduleName: emissionModule);

            // Cross-module protocol reference: qualify with the resolved emission namespace.
            // Same logic as GetPublicExistentialType single-protocol path.
            if (!string.IsNullOrEmpty(CurrentModuleName) &&
                !string.IsNullOrEmpty(emissionModule) &&
                emissionModule != CurrentModuleName &&
                emissionModule != "Swift")
            {
                interfaceName = $"{emissionModule}.{interfaceName}";
            }

            return interfaceName;
        }

        // If all protocols were filtered out, return object
        if (protocols.Count == 0)
        {
            return "object";
        }

        var names = protocols.Select(p => p.NameWithoutModule).ToList();
        var compositionName = "I" + string.Join("And", names);

        // Collect for later emission via the per-conductor scoped collector. Use the
        // resolved emission namespace so umbrella-qualified parents pick up the
        // cross-module qualification (matches the single-protocol path above).
        var parentInterfaces = protocols.Select(p =>
        {
            var pTypeName = SwiftTypeName.FromTypeSpec(p);
            var emissionModule = ProtocolConformanceHelper.ResolveProtocolEmissionModule(pTypeName, _typeDatabase);
            var raw = NameProvider.GetInterfaceName(p.NameWithoutModule, moduleName: emissionModule);
            if (!string.IsNullOrEmpty(CurrentModuleName) &&
                !string.IsNullOrEmpty(emissionModule) &&
                emissionModule != CurrentModuleName &&
                emissionModule != "Swift")
            {
                raw = $"{emissionModule}.{raw}";
            }
            return raw;
        }).ToList();
        _compositionCollector?.TryAdd(compositionName, parentInterfaces);

        return compositionName;
    }
}
