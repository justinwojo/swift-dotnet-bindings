// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Swift.Runtime;

namespace BindingsGeneration;

/// <summary>
/// A Swift value type's inline layout: the byte <paramref name="Size"/> the type occupies when
/// stored inline in an aggregate, and the byte <paramref name="Alignment"/> its start offset is
/// rounded up to. Size is the Swift <c>MemoryLayout.size</c> (NOT stride) — the trailing pad to
/// stride is reproduced by the next field's alignment round-up, so carrying stride here would
/// double-count it.
/// </summary>
/// <param name="Size">Inline byte size (Swift <c>MemoryLayout.size</c>).</param>
/// <param name="Alignment">Byte alignment of the type's start offset; always a power of two.</param>
public readonly record struct DeclaredValueLayout(int Size, int Alignment);

/// <summary>
/// Represents type's flags.
/// </summary>
[Flags]
public enum TypeRecordFlags
{
    None = 0,
    // This flag is used in tooling to determine whether the type should be enregistered.
    // A type marked as "frozen" on the Swift side doesn't change its layout.
    // However, if it contains a non-frozen struct as a property, it is considered an opaque at compile-time;
    // otherwise, the layout is considered as known at compile-time and enregistration if possible.
    Frozen = 1 << 0,
    // This flag is used in tooling to determine whether a type requires memory management,
    // ensuring that the finalizer can handle memory if needed.
    // The 'RequiresMemoryManagement' flag indicates that the type is allocated on the heap (as in the case of classes)
    // or that it contains a heap-allocated property (for example, a struct with a reference property).
    RequiresMemoryManagement = 1 << 1,
    // This flag indicates the type is an Objective-C bridged class (e.g., UIImage, NSImage, URLResponse).
    // These types should be remapped to their .NET iOS binding equivalents (e.g., UIKit.UIImage)
    // rather than custom Swift.* wrapper types.
    ObjCBridged = 1 << 2,
    // This flag indicates a protocol has associated types.
    // Such protocols generate generic C# interfaces (e.g., ISwiftContainer<TElement>) and
    // cannot be used directly as generic constraints without type arguments.
    HasAssociatedTypes = 1 << 3,
    // This flag indicates the enum is simple (no associated values, frozen, non-generic,
    // integral or no raw value) and should be emitted as a C# enum value type.
    SimpleEnum = 1 << 4,
    // This flag indicates a protocol has a Self requirement (Self appears in method signatures).
    // Such protocols generate generic C# interfaces (e.g., IFoo<TSelf>) and cannot be used
    // as non-generic constraints or in conformance dictionaries.
    HasSelfRequirement = 1 << 5,
    // This flag indicates a protocol has no own instance members but inherits from
    // protocols with requirements. ProtocolProxyEmitter skips proxy emission for these
    // (would produce CS0535 — missing inherited interface members).
    InheritedRequirementsOnly = 1 << 6,
    // This flag indicates a protocol is class-bound (inherits AnyObject).
    // Only class-bound protocols can be bridged via Unmanaged<AnyObject> cast
    // in @_silgen_name wrappers for constrained existential parameters.
    ClassBound = 1 << 7,
    // This flag indicates a class is rooted in an ObjC type hierarchy (e.g., inherits from NSObject).
    // Such classes are projected as C# classes inheriting from the MAUI ObjC binding type
    // (e.g., CoreAnimation.CALayer) instead of using SwiftSafeHandle-based payload management.
    ObjCRooted = 1 << 8,
    // This flag indicates a protocol's methods use Self (τ_0_0) in parameter/return types
    // but the protocol is NOT flagged with HasSelfRequirement. The interface emits AnyType
    // for Self positions, making the constraint unsatisfiable by concrete types (CS0738).
    // Used to skip the constraint in generic where clauses and bound generic validation.
    HasMethodSelfTypeParams = 1 << 9,
    // This flag indicates a struct is non-copyable (~Copyable). Non-copyable types explicitly
    // list Swift.Escapable in their conformances (normal types have both Copyable and Escapable
    // implicitly, unlisted). Used to skip @_cdecl constructor wrappers for cross-module params.
    NonCopyable = 1 << 10,
    // This flag indicates a protocol inherits from Codable (Decodable/Encodable), either
    // directly or transitively through inherited protocols. EveryProtocol can't synthesize
    // Codable conformance, so these protocols must be skipped during conformance emission.
    InheritsCodable = 1 << 11,
    // This flag indicates a frozen struct contains float/double fields (directly or transitively
    // through non-system nested structs). Such structs are ABI-unsafe for CallConvSwift on ARM64:
    // NativeAOT places float fields in GPR instead of FPR (params), and Mono crashes on float
    // struct returns. System structs (CGRect, etc.) are NOT flagged — they have special runtime handling.
    HasFloatFields = 1 << 12,
    // This flag indicates a frozen struct contains Bool fields (directly or transitively).
    // Bool is non-blittable in .NET CallConvSwift — the runtime rejects structs containing Bool
    // with "Passing non-blittable types to a P/Invoke with the Swift calling convention is unsupported".
    HasBoolFields = 1 << 13,
    // This flag indicates a Swift value type that freely bridges to an ObjC class via
    // _ObjectiveCBridgeable (e.g., Foundation.URL ↔ NSURL). At the @_cdecl boundary,
    // these types cross as ObjC object pointers (UnsafeMutableRawPointer) instead of
    // attempting to pass the Swift struct directly. Distinct from ObjCBridged (which marks
    // ObjC class wrappers) and nativeType (which controls public API remapping).
    ObjCBridgeable = 1 << 14,
    // This flag indicates a type the emitter will skip entirely (e.g., single-case
    // no-payload enums, which have TypeMetadata.Size == 0). Member-level validators
    // treat references to such types as unsupported so that they don't emit dangling
    // symbol references to a type that will never be generated.
    Unemittable = 1 << 15,
    // This flag indicates a protocol is declared @objc. Its existential (and Optional
    // thereof) is a single 8-byte Objective-C object pointer with no Swift witness-table
    // word (dispatch is via the ObjC selector table), identical to AnyObject — even when
    // the protocol is also ClassBound (AnyObject/NSObjectProtocol-rooted). @objc protocols
    // export no Swift `…Mp` descriptor, so they must NOT use the 16-byte
    // ClassExistentialContainer1 carrier (whose metadata registration needs that descriptor);
    // they marshal through the descriptor-free opaque existential container instead.
    ObjCProtocol = 1 << 16,
    // This flag indicates a SimpleEnum whose init(rawValue:) is NON-failable — i.e. a Swift
    // OptionSet (the shape an ObjC NS_OPTIONS bitmask imports as). A plain RawRepresentable enum
    // synthesizes a failable init?(rawValue:), so its @_cdecl reconstruction guards the result
    // (`guard let x = T(rawValue:)`); an OptionSet's init(rawValue:) always succeeds and returns a
    // non-optional, so the same guard/force-unwrap would not compile. Set alongside SimpleEnum to
    // steer the raw-value reconstruction (see CdeclParamMapper) to the direct, non-failable form.
    OptionSet = 1 << 17,
    // This flag marks a synthesized Apple-framework record whose reference cannot be projected:
    // the type's real Microsoft.iOS shape is a value type / static-constants type, or the type
    // isn't in the binding at all, so the fabricated Handle-bearing class would dangle. Carried on
    // the synthesized record (which still looks like an ObjCBridged class) so member-level
    // validation skips any member that references it, with a precise absent-framework-type reason.
    AbsentAppleProjection = 1 << 18,
    // This flag marks a raw-value SimpleEnum record synthesized from the Microsoft.iOS surface whose
    // Swift init(rawValue:) failability is UNKNOWN. Swift imports an ObjC NS_ENUM as a failable
    // enum (init?(rawValue:)) but an NS_OPTIONS as a non-failable OptionSet (init(rawValue:)); the
    // managed [Flags] attribute the surface index reads is supposed to distinguish them but is not
    // applied consistently (some NS_OPTIONS bind without [Flags]). When set (and OptionSet is NOT),
    // the @_cdecl reconstruction must use the failability-agnostic form — coerce the result to an
    // Optional (`T(rawValue:) as T?`) so the guard compiles whichever init the Swift type actually
    // synthesizes. See CdeclParamMapper. Native (in-module) enums never carry this flag, so their
    // reconstruction is unchanged.
    ExternalAppleEnum = 1 << 19,
    // This flag marks an ObjCBridgeable record whose Swift side is an NSString-backed
    // NS_STRING_ENUM/NS_TYPED_ENUM newtype but whose .NET projection is a C# enum, not an NSObject.
    // The value still crosses the boundary as an NSString pointer (hence ObjCBridgeable), but the
    // managed side cannot hand over a Handle directly: it converts through the platform binding's
    // sibling `{Enum}Extensions.GetConstant`/`GetValue`. Set alongside ObjCBridgeable to steer the
    // projection to that converter instead of `.Handle`/`GetNSObject<T>`.
    AppleTypedEnum = 1 << 20,
    // This flag indicates a protocol is declared @_marker. A marker protocol has no witness table,
    // so a class-bound marker existential is one reference, like AnyObject. Published so a
    // consumer of another module's binding sizes that existential without its declaration.
    MarkerProtocol = 1 << 21,
    // This flag marks a protocol declared in Objective-C (the ObjC half of a mixed framework), set
    // alongside ObjCProtocol. Its existential is one object pointer like any @objc protocol's, but
    // its C# projection is the companion binding's `I{Name}` interface over INativeObject (the
    // record's CSharpTypeName), not a generated Swift-protocol interface with a proxy: there is no
    // Swift declaration to emit a proxy or EveryProtocol conformance from. A value crosses as the
    // object's Handle and comes back through the ObjC runtime's peer lookup.
    ObjCNativeProtocol = 1 << 22,
}

/// <summary>
/// Represents a type kind.
/// </summary>
public enum TypeRecordKind
{
    Struct,
    Enum,
    Class,
    Protocol,
    /// <summary>
    /// Existential containers (any Protocol) - fixed-size structs that can be marshalled.
    /// Distinct from Protocol which represents abstract C# interfaces.
    /// </summary>
    Existential,
}

/// <summary>
/// Represents a type within a module, including metadata for interfacing with Swift.
/// </summary>
public record TypeRecord
{
    /// <summary>
    /// The C# type information.
    /// </summary>
    /// <remarks>
    /// Finding 47: init-only. The one emission-time path that refines this — NameProvider's
    /// nested-type collision rename — runs as a pre-pass inside emission (post-freeze for the
    /// main module) and now routes through <see cref="ITypeDatabase.ApplyEmissionResult"/> (via
    /// <see cref="TypeEmissionResult.CSharpTypeName"/>) like the other emission-discovered facts,
    /// rather than mutating the stored record in place. Keeping this init-only is what makes the
    /// registry freeze a real boundary: there is no setter through which a post-freeze write can
    /// bypass the sanctioned emission-mutation API.
    /// </remarks>
    public required CSharpTypeName CSharpTypeName { get; init; }

    /// <summary>
    /// The Swift type identifier.
    /// </summary>
    public required SwiftTypeName SwiftTypeName { get; init; }

    /// <summary>
    /// The Swift metadata accessor.
    /// </summary>
    public required string MetadataAccessor { get; init; }

    /// <summary>
    /// The Swift runtime type information.
    /// </summary>
    public SwiftTypeInfo? SwiftTypeInfo { get; init; }

    /// <summary>
    /// Type flags.
    /// </summary>
    public required TypeRecordFlags Flags { get; set; }

    /// <summary>
    /// The kind of type.
    /// </summary>
    public required TypeRecordKind Kind { get; init; }

    /// <summary>
    /// The Objective-C runtime name of a mixed-framework ObjC type whose C# projection was renamed to
    /// the name Swift imports it under. Null when the two coincide (the common case) and on every
    /// non-ObjC record.
    /// </summary>
    /// <remarks>
    /// The C# projection used to BE the raw ObjC name, so consumers that need the ObjC identity — the
    /// superclass resolution in <c>MarshallingHelpers</c>, which cross-checks a bridge record against
    /// the raw name in a Clang USR — read it off <see cref="CSharpTypeName"/>. Once the projection
    /// follows the Swift-import rename that identity is gone from the record, and those consumers
    /// silently stop matching. This carries it explicitly instead of leaving it implied by a name.
    /// </remarks>
    public string? ObjCRuntimeName { get; init; }

    /// <summary>
    /// Optional native type name to use in public method signatures.
    /// When set, the public API exposes this type (e.g., Foundation.NSUrl) instead of the
    /// internal Swift wrapper type (e.g., Swift.Foundation.Data). Conversion happens at the marshalling layer.
    /// </summary>
    public CSharpTypeName? NativeTypeName { get; init; }

    /// <summary>
    /// The raw value type name for RawRepresentable enums (e.g., "Int", "Int32", "String").
    /// Null if the type is not an enum or does not conform to RawRepresentable.
    /// Normalized to the unqualified stdlib spelling on assignment (XML re-read, cross-module
    /// pre-registration, and hand-written test records all flow through here) so the bare-only
    /// classification switches that consume it stay correct — see
    /// <see cref="TypeSpecHelpers.NormalizeRawValueTypeName"/>.
    /// </summary>
    public string? RawValueTypeName
    {
        get => _rawValueTypeName;
        init => _rawValueTypeName = TypeSpecHelpers.NormalizeRawValueTypeName(value);
    }
    private readonly string? _rawValueTypeName;

    /// <summary>
    /// For an NS_ENUM/NS_OPTIONS record bridged from an ObjC companion: the
    /// <c>raw ObjC case name → emitted C# member name</c> map, so a Swift-side reference to one of
    /// its cases can name the member the companion actually declared instead of re-deriving a name
    /// from the Swift spelling. Null for every other kind, and for an ObjC enum loaded from a module
    /// database written before the attribute existed — reference sites fall back to their own
    /// PascalCase transform, which is the pre-existing behaviour.
    /// See <see cref="ObjCEnumCaseNames"/> for the resolution and encoding rules.
    /// </summary>
    public IReadOnlyDictionary<string, string>? ObjCEnumCaseNames { get; init; }

    /// <summary>
    /// The number of members emitted in the C# interface for this protocol.
    /// Only meaningful for Protocol kind records. Null means unknown (e.g., loaded from
    /// an older module database that predates this field). 0 means empty/marker interface.
    /// Used by cross-module conformance emission to avoid CS0535 errors: a type declaring
    /// conformance to a cross-module protocol with members would fail compilation since the
    /// generator cannot produce stubs for cross-module protocol requirements.
    /// </summary>
    public int? EmittedMemberCount { get; init; }

    /// <summary>
    /// The Swift type name of this class's direct superclass, or null for root classes
    /// and non-class types. Used for cross-module inheritance resolution.
    /// </summary>
    public SwiftTypeName? SuperclassTypeName { get; init; }

    /// <summary>
    /// Direct protocol conformances declared by this type. For struct/class/enum kinds
    /// these are the protocols listed on the type's <c>Conformances</c> in ABI JSON.
    /// For Protocol kind, these are the protocol's <c>InheritedProtocols</c> — refining
    /// edges in the protocol graph. The transitive closure is computed at filter time
    /// by walking each entry's own <see cref="ProtocolConformances"/>; we deliberately
    /// store DIRECT edges only to keep the persisted size bounded and the data model
    /// uniform across kinds.
    ///
    /// Used by <see cref="BindingsGeneration.ConcreteProtocolSpecializationEmitter.DoesPairingSatisfyAssociatedTypeConstraints"/>
    /// to verify <c>S.Element : SomeProtocol</c> bounds when the conformer's recorded
    /// Element doesn't exact-match the constraint target. Null means the data wasn't
    /// populated (typically loaded from an older module database that predates this
    /// field) — the filter treats null as "unverifiable" and fails closed for
    /// protocol-conformance bounds whose target is a true protocol.
    /// </summary>
    public IReadOnlyList<SwiftTypeName>? ProtocolConformances { get; init; }

    /// <summary>
    /// Every protocol this platform type conforms to anywhere in the platform SDKs, as
    /// module-qualified names: what its own module declares, what any other SDK module adds
    /// retroactively, every protocol those refine, and the implicit <c>Copyable</c> and
    /// <c>Escapable</c>. The set is closed: a protocol outside it is one no SDK module makes the
    /// type conform to, so only a module outside the SDK could add the conformance, and every such
    /// module the generator loads records its additions in <see cref="ProtocolConformances"/>.
    /// Read from a bundled database's <c>closedConformances</c> attribute, which
    /// <c>ClosedConformanceSdkAuditTests</c> holds to the installed SDKs; null (the default) makes
    /// no claim. Call pinning reads it to prove a foreign value type cannot bind a protocol-
    /// constrained parameter, which a record's own <see cref="ProtocolConformances"/> cannot show:
    /// that list says what one module declares, not what every importer adds.
    /// </summary>
    public IReadOnlySet<string>? ClosedConformances { get; init; }

    /// <summary>
    /// True when <see cref="ProtocolConformances"/> holds edges a module other than the type's own
    /// recorded: an importer's <c>extension T: P</c> merged into the record, or a record such a
    /// module wrote for a type it does not declare and the database filed under the type's module.
    /// The list then still proves the conformances it names, but no longer shows which ones the
    /// declaring module lacks. Set by <see cref="TypeDatabase"/> when it routes or merges such
    /// records; never persisted, since every load re-derives it.
    /// </summary>
    public bool HasConformancesFromOtherModules { get; init; }

    /// <summary>
    /// The inline byte size of this type when embedded as a field in a frozen struct Buffer.
    /// For XML-loaded types, this comes from the <c>inlineSize</c> attribute.
    /// For module types, this is computed from <see cref="SwiftTypeInfo"/> at parse time.
    /// Used by FrozenStructHandler to emit correctly-sized backing fields (e.g., Swift.String
    /// is 16 bytes but would otherwise default to IntPtr = 8 bytes).
    /// Null means unknown — falls back to IntPtr.Size for RequiresMemoryManagement types.
    /// </summary>
    public int? InlineSize { get; init; }

    /// <summary>
    /// The Swift inline (size, alignment) of this value type DERIVED at parse time by walking its
    /// own declared stored fields, for the one role <see cref="InlineSize"/> cannot fill
    /// cross-compile: sizing this type when it is embedded as a stored field of another frozen
    /// struct's blitted Buffer.
    ///
    /// <para>
    /// Deliberately a separate lane from <see cref="InlineSize"/>. That property is read by the
    /// register-classification, wrapper-validation and native-thunk gates, which all treat "absent"
    /// as "decline and route to the indirect path"; back-filling a derived size into it would flip
    /// those ABI decisions for every cross-compiled module type at once. This value is consulted
    /// ONLY by the Buffer-field sizing walk, where a missing answer means a silently under-sized
    /// blit rather than a conservative fallback.
    /// </para>
    ///
    /// <para>
    /// Null means the layout was never derived for this record (XML-loaded types, Apple-supplement
    /// synthesizations, foreign records) — the Buffer walk keeps its historical single-pointer
    /// assumption. A record whose layout was ATTEMPTED and could not be derived instead sets
    /// <see cref="DeclaredLayoutIndeterminate"/>, which makes the Buffer walk fail closed.
    /// </para>
    /// </summary>
    public DeclaredValueLayout? DeclaredLayout { get; init; }

    /// <summary>
    /// True when a parse-time derivation of this type's inline layout was attempted and could not
    /// produce a sound answer (a payload-carrying enum whose spare-bit tag packing is not derivable,
    /// a field whose own layout is itself indeterminate). Distinct from a null
    /// <see cref="DeclaredLayout"/> with this flag clear, which means the derivation was never
    /// attempted. Embedding such a type as a stored field of a frozen struct's Buffer fails closed —
    /// the containing struct is skipped rather than blitted at a guessed width.
    /// </summary>
    public bool DeclaredLayoutIndeterminate { get; init; }

    /// <summary>
    /// True when this type's inline ALIGNMENT is raised above what its fields require by an
    /// <c>@_alignment(N)</c> attribute whose N the ABI descriptor never records, or when it stores a
    /// field of such a type. Tracked apart from <see cref="DeclaredLayoutIndeterminate"/> because it
    /// invalidates a size that IS known: a Buffer mirrors its fields as whole pointer words, so an
    /// over-aligned field's offset inside the container — and therefore the container's total width —
    /// cannot be reproduced even when <see cref="InlineSize"/> or live value-witness metadata reports
    /// the type's exact size. Embedding such a type in a frozen struct's Buffer fails closed.
    /// </summary>
    public bool HasUnknownCustomAlignment { get; init; }

    /// <summary>
    /// Compact ABI field layout string describing per-field register classification for ARM64 thunks.
    /// Each character represents one field: 'i' = integer (8B), 'f' = float (8B),
    /// 'b' = bool (1B padded to 8B), 'p' = pointer (8B). Fields are comma-separated.
    /// Example: "i,f,i,f" for a struct { Int, Double, Int, Double }.
    /// Computed during parsing from TypeDecl.Properties and persisted in module database XML.
    /// Null means layout is unknown (non-frozen, cross-module without persisted layout, etc.).
    /// When null, functions returning this type cannot use native thunks and must fall back to @_cdecl.
    /// </summary>
    public string? AbiFieldLayout { get; init; }

    /// <summary>
    /// For <see cref="TypeRecordKind.Protocol"/> records: the total number of associated
    /// types declared by the protocol — including non-primary ones (e.g.
    /// <c>protocol P&lt;Frame, Event&gt; { associatedtype Result; associatedtype Frame;
    /// associatedtype Event }</c> has 3). Null for non-protocol kinds and for legacy
    /// module databases that predate this field.
    ///
    /// Used by <see cref="BindingsGeneration.ExistentialHandler"/> to decide whether a
    /// constrained existential <c>any P&lt;X, Y&gt;</c> can project to the strongly-typed
    /// interface <c>IP&lt;X, Y&gt;</c>: the C# interface declares one type parameter per
    /// associated type (<see cref="ProtocolHandler.GetInterfaceNameWithGenerics"/>), so
    /// when the existential's argument count is less than the total associated type
    /// count (Swift's primary-associated-type sugar exposes only some), the projection
    /// must fall back to <c>AnyType</c> to avoid emitting an arity-mismatched
    /// <c>IP&lt;X, Y&gt;</c> reference.
    /// </summary>
    public int? AssociatedTypeCount { get; init; }

    /// <summary>
    /// For Protocol kind: the mangled symbol of the protocol descriptor (e.g.
    /// <c>$s{len}{Module}{len}{Protocol}Mp</c>). Null for non-protocol kinds.
    /// Used by the type-metadata-accessor emitter to construct dynamic
    /// witness-table lookups for Self-requirement / associated-type protocols
    /// that cannot be expressed as a static C# interface — when the constraint
    /// can't be projected we still need to pass a runtime witness table to the
    /// Swift metadata accessor, so we look up the descriptor by symbol and call
    /// <c>swift_conformsToProtocol</c> at runtime.
    /// </summary>
    public string? ProtocolDescriptorSymbol { get; init; }

    /// <summary>
    /// Swift-side canonical identity for this type. Synonym of <see cref="SwiftTypeName"/> — they
    /// always refer to the same instance; no independent storage is intended. Introduced by the
    /// Apple-supplement work so the three conceptual aspects of a type — Swift identity,
    /// managed projection, and ABI carrier — are all addressable as first-class properties on
    /// the record.
    /// </summary>
    public SwiftTypeName SwiftIdentity => SwiftTypeName;

    /// <summary>
    /// Optional override for the managed (consumer-facing) C# projection of this type.
    /// When <c>null</c>, <see cref="EffectiveManagedProjection"/> falls back to
    /// <see cref="CSharpTypeName"/>. Populating this lets the Apple supplement pin the
    /// consumer-visible surface to a type outside the declaring module (for example,
    /// <c>global::Foundation.NSLocale</c> for a Swift <c>Foundation.Locale</c>) without
    /// losing the carrier/identity distinction carried on the same record.
    /// </summary>
    public CSharpTypeName? ManagedProjectionTypeName { get; init; }

    /// <summary>
    /// Optional override for the C# type used as the ABI carrier across the Swift→C
    /// boundary (copy/destroy/pass). When <c>null</c>, <see cref="EffectiveAbiCarrier"/>
    /// falls back to <see cref="CSharpTypeName"/>. Populating this separates "the type
    /// the consumer sees" from "the type actually marshalled" — required for
    /// VWT-backed opaque supplement types whose projection is a surface struct but whose
    /// carrier is a <c>SwiftHandle</c>/opaque payload.
    /// </summary>
    public CSharpTypeName? AbiCarrierTypeName { get; init; }

    /// <summary>
    /// The managed (consumer-facing) C# projection for this type. Returns
    /// <see cref="ManagedProjectionTypeName"/> if set, otherwise <see cref="CSharpTypeName"/>.
    /// </summary>
    public CSharpTypeName EffectiveManagedProjection => ManagedProjectionTypeName ?? CSharpTypeName;

    /// <summary>
    /// The C# type used as the ABI carrier for this type. Returns
    /// <see cref="AbiCarrierTypeName"/> if set, otherwise <see cref="CSharpTypeName"/>.
    /// </summary>
    public CSharpTypeName EffectiveAbiCarrier => AbiCarrierTypeName ?? CSharpTypeName;

    /// <summary>
    /// For <see cref="TypeRecordKind.Class"/> records: signatures of the class instance
    /// methods the emitter actually wrote to C# output (<c>WasEmitted == true</c>).
    /// Populated as a post-emission step on the producing module so a downstream module's
    /// cross-module override path can verify the derived class's <c>override</c> modifier
    /// has a matching parent method before writing C# <c>override</c> (otherwise CS0115).
    /// Null on non-class records or on legacy module databases that predate this field —
    /// callers fall back to trusting Swift's <c>IsOverride</c> bit, which is the prior
    /// v0.8.x behavior.
    /// </summary>
    public IReadOnlyList<EmittedClassMethod>? EmittedClassMethods { get; init; }

    /// <summary>
    /// Property renames the producing module applied to this type — the ledger that closes the
    /// naming schemes' persistence gap. Type-side renames already persist as the record's own
    /// <c>managedTypeName</c> and class instance methods as <see cref="EmittedClassMethods"/>;
    /// property renames had no persisted form at all, and are not re-derivable on load because
    /// the decision needs the whole sibling set (which members are emittable, which nested types
    /// exist, which siblings were themselves renamed) rather than the declaration alone.
    ///
    /// <para>Empty list means "this type was processed and renamed no property"; null means a
    /// legacy database that predates the element and carries no information either way. Consumers
    /// must keep those distinct — treating null as empty would assert an absence the database
    /// never recorded.</para>
    /// </summary>
    public IReadOnlyList<RenamedMember>? RenamedMembers { get; init; }

    /// <summary>
    /// For <see cref="TypeRecordKind.Class"/> records: whether the producing module's
    /// emitter wrote an instance-level <c>PInvoke_getMetadata</c> on this class's body.
    /// False when the metadata accessor was hosted by a generic helper class instead.
    /// Consumed by a downstream module's derived class to decide whether the C#
    /// <c>new</c> modifier on its own <c>PInvoke_getMetadata</c> shadows an inherited
    /// member (avoids CS0109 when the parent never emitted one).
    /// </summary>
    public bool? EmittedMetadataPInvoke { get; init; }

    /// <summary>
    /// Ancestor-merged availability annotations parsed from the producing module's
    /// swiftinterface (<c>@available(iOS 16.0, ...)</c>, <c>@available(macOS, unavailable)</c>,
    /// etc.). Includes the type's own annotations plus every nesting ancestor's, so a nested
    /// type like <c>Outer.Inner</c> carries <c>Outer</c>'s OS floor here even when
    /// <c>Inner</c> declares no annotations of its own. Persisted across the cross-module
    /// XML round-trip so a downstream module referencing this type as a same-type-constraint
    /// concrete (e.g. <c>Wrapper&lt;OtherModule.AvailableLaterType&gt;</c>) can inherit the
    /// dependency's full <c>@available</c> floor on the emitted wrapper without re-walking the
    /// foreign module's TypeDecl tree. Merge happens at write time in
    /// <c>ModuleProcessor</c> via <c>AvailabilityHelpers.MergeAvailabilityFromAncestors</c>.
    /// Null on legacy databases that predate this field — consumers must fall back to
    /// parent-only availability merging in that case (the cross-module type behaves as if
    /// always-available, which preserves the pre-extension behavior).
    /// </summary>
    public IReadOnlyList<AvailabilityAnnotation>? AvailabilityAnnotations { get; init; }

    /// <summary>
    /// True for a simple enum with a case floored above the enum, whose values pass through a
    /// generated <c>Require</c> on their way to Swift that refuses a case the running OS lacks
    /// (<see cref="SimpleEnumCaseFloors"/>). False on module databases that predate the field (their
    /// values reach Swift unchecked). Persisted across the cross-module XML round-trip so a downstream
    /// binding refuses the same values.
    /// </summary>
    public bool HasCaseFloorGuard { get; init; }

    /// <summary>
    /// True for a simple enum with an integral raw value whose values cross the native boundary as
    /// the case tag (its in-memory representation, and the C# constant) rather than as Swift's
    /// <c>.rawValue</c>: every non-<c>@objc</c> Swift enum, whose raw values no generation input
    /// carries (<see cref="EnumDecl.CrossesAsCaseTag"/>). False for an <c>@objc</c> enum, an ObjC
    /// NS_ENUM and an Apple enum synthesized from the managed surface, whose raw values are known
    /// and are their in-memory representation. Persisted across the cross-module XML round-trip; a
    /// database that predates the field reads false, which is how its bindings marshalled.
    /// </summary>
    public bool RawValueCrossesAsCaseTag { get; init; }

    /// <summary>
    /// How Swift stores a simple enum's value in memory: as its case tag (every non-<c>@objc</c> Swift
    /// enum) or as its raw value (an <c>@objc</c> enum, an ObjC NS_ENUM / NS_OPTIONS, an Apple enum
    /// synthesized from the managed surface). A site that reads the enum out of Swift memory, a payload
    /// slot for one, reads it at that width. Persisted for every simple enum across the cross-module
    /// XML round-trip; <see cref="SimpleEnumStorage.Unknown"/> on a database that predates the field,
    /// which cannot tell an <c>@objc</c> enum from a plain <c>enum E: Int</c>.
    /// </summary>
    public SimpleEnumStorage SimpleEnumStorage { get; init; }

    /// <summary>
    /// The number of case tags of a simple enum with <see cref="RawValueCrossesAsCaseTag"/> (its case
    /// count), which a site that turns an incoming tag back into a case checks it against; 0 otherwise.
    /// Persisted with <see cref="RawValueCrossesAsCaseTag"/>.
    /// </summary>
    public int CaseTagCount { get; init; }

    /// <summary>
    /// The cases of a simple enum that crosses by case identity rather than as its raw value
    /// (<see cref="SimpleEnumCrossing.GetCaseMap(TypeRecord)"/>): each nameable case with its C#
    /// constant and the availability clause it needs. Persisted across the cross-module XML round-trip
    /// so a downstream wrapper maps the same constants to the same cases; null on a database that
    /// predates the list, whose values cross as the in-memory tag as they did then.
    /// </summary>
    public IReadOnlyList<SimpleEnumCrossingCase>? CrossingCases { get; init; }

    /// <summary>
    /// The number of C# constant slots of a simple enum with <see cref="CrossingCases"/>: one per
    /// declared case, @_spi ones included. The unnamed values of cases the binding does not know are
    /// kept above it. Persisted with <see cref="CrossingCases"/>.
    /// </summary>
    public int CrossingSlotCount { get; init; }

    /// <summary>
    /// Whether the <see cref="CrossingCases"/> constants are keyed by case name
    /// (<see cref="EnumDecl.HasNameKeyedCaseValues"/>) rather than declaration indices below
    /// <see cref="CrossingSlotCount"/>. Persisted with <see cref="CrossingCases"/>; false on a database
    /// that predates it, whose constants are indices.
    /// </summary>
    public bool CrossingNameKeyed { get; init; }

    /// <summary>
    /// The method a simple enum's values pass through on their way to Swift, or null. For an enum
    /// with <see cref="HasCaseFloorGuard"/>, its fully qualified <c>Require</c>, named from the
    /// record's current C# name so it follows a rename of an enclosing type. For any other enum
    /// crossing by case identity with a case codec, the runtime's
    /// <see cref="SimpleEnumCaseFloors.CaseIdentityGuard"/>, which refuses a value that names no case
    /// (a floored enum's <c>Require</c> ends in it too).
    /// </summary>
    public string? CaseFloorGuard =>
        (Flags & TypeRecordFlags.SimpleEnum) == 0
            ? null
            : HasCaseFloorGuard
                ? SimpleEnumCaseFloors.GuardName(CSharpTypeName)
                : SimpleEnumCrossing.HasCaseCodec(SimpleEnumCrossing.GetCaseMap(this))
                    ? SimpleEnumCaseFloors.CaseIdentityGuard
                    : null;
}

/// <summary>
/// Compact signature of a class instance method that survived emission. Stored on the
/// declaring class's <see cref="TypeRecord.EmittedClassMethods"/> for cross-module
/// override verification. <see cref="SwiftName"/> + <see cref="ParameterSwiftTypes"/>
/// identify the Swift overload (entries produced via <c>SwiftTypeSpec.ToString()</c>
/// at emission time so the verifier can match by exact spec string without re-parsing).
/// <see cref="CSharpName"/> records the public C# method name post all NameProvider
/// renaming (property collisions, self-returning builders, "Get" prefix, "Async"
/// suffix, etc.) so a downstream module can verify that the parent binding actually
/// emits a method with the same C# name as the derived class — Swift name + parameter
/// types alone aren't sufficient because two classes can produce different C# names
/// for the same Swift method depending on their property/nested-type sets. Empty when
/// loaded from a legacy database that predates this attribute; the verifier treats
/// empty as "skip the C# name check" to preserve compatibility with already-published
/// parent NuGets.
/// <see cref="HasVirtualSlot"/> is false when the parent emitted the method without an overridable
/// slot (no <c>virtual</c>, or a <c>sealed override</c>): Swift closes a <c>public</c> member to
/// other modules, and a C# <c>override</c> of it would not compile. True for a legacy database, which
/// emitted every non-final member virtual.
/// </summary>
public sealed record EmittedClassMethod(string SwiftName, string CSharpName, IReadOnlyList<string> ParameterSwiftTypes, bool HasVirtualSlot = true);

/// <summary>
/// Finding 47: the emission-discovered facts about a type, carried as a delta from emission
/// back into the (frozen) registry. These are the only fields whose true value isn't known
/// until the type's body has been emitted — the direct interface member count, the surviving
/// class instance methods, and whether the class body emitted its own metadata P/Invoke. They
/// are applied onto an already-registered <see cref="TypeRecord"/> through
/// <see cref="ITypeDatabase.ApplyEmissionResult"/>, the sole sanctioned post-freeze mutation,
/// so structural facts (identity, layout, conformances) stay immutable after the freeze point
/// while these emission outputs can still be stamped on.
/// </summary>
/// <remarks>
/// Each field is "unset" (null) by default and applied only when set: an emission site populates
/// just the facts it discovered (a protocol emitter sets <see cref="EmittedMemberCount"/>; the
/// class emitter sets <see cref="EmittedClassMethods"/> + <see cref="EmittedMetadataPInvoke"/>;
/// NameProvider's collision rename sets <see cref="CSharpTypeName"/>), and <see cref="ApplyTo"/>
/// leaves the rest of the record untouched. None of the emission sites ever write a meaningful
/// null, so null-means-unchanged is unambiguous here.
/// </remarks>
public readonly record struct TypeEmissionResult
{
    /// <summary>Direct C# interface member count discovered during protocol emission.</summary>
    public int? EmittedMemberCount { get; init; }

    /// <summary>Class instance methods that survived emission (for cross-module override verification).</summary>
    public IReadOnlyList<EmittedClassMethod>? EmittedClassMethods { get; init; }

    /// <summary>Whether the class body emitted its own instance-level <c>PInvoke_getMetadata</c>.</summary>
    public bool? EmittedMetadataPInvoke { get; init; }

    /// <summary>
    /// Property renames discovered during emission (see <see cref="TypeRecord.RenamedMembers"/>).
    /// An empty list is a meaningful value here — "processed, renamed nothing" — and unset (null)
    /// still means unchanged, so a type the collector never visits keeps whatever the record had.
    /// </summary>
    public IReadOnlyList<RenamedMember>? RenamedMembers { get; init; }

    /// <summary>
    /// The refined C# type name when NameProvider's emission pre-pass renames a nested type to
    /// dodge a member/sibling collision. Unset for the other emission facts. This is the one
    /// emission-time mutation of an otherwise-structural field, kept in the sanctioned channel so
    /// the registry freeze has no in-place-setter bypass.
    /// </summary>
    public CSharpTypeName? CSharpTypeName { get; init; }

    /// <summary>
    /// Returns <paramref name="existing"/> with each set fact applied; unset facts are preserved
    /// from the existing record.
    /// </summary>
    public TypeRecord ApplyTo(TypeRecord existing) => existing with
    {
        EmittedMemberCount = EmittedMemberCount ?? existing.EmittedMemberCount,
        EmittedClassMethods = EmittedClassMethods ?? existing.EmittedClassMethods,
        EmittedMetadataPInvoke = EmittedMetadataPInvoke ?? existing.EmittedMetadataPInvoke,
        CSharpTypeName = CSharpTypeName ?? existing.CSharpTypeName,
        RenamedMembers = RenamedMembers ?? existing.RenamedMembers,
    };
}

/// <summary>How Swift stores a simple enum's value in memory (<see cref="TypeRecord.SimpleEnumStorage"/>).</summary>
public enum SimpleEnumStorage
{
    /// <summary>Not recorded: the record came from a module database written before the field.</summary>
    Unknown = 0,

    /// <summary>Stored as its case tag, in the fewest bytes that hold the case count.</summary>
    CaseTag,

    /// <summary>Stored as its raw value, at the raw type's width (a C enum).</summary>
    RawValue,
}
