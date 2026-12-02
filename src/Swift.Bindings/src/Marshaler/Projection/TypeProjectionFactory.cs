// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Context information needed by the factory to produce a type projection.
/// </summary>
public record ProjectionContext
{
    /// <summary>The type database for type resolution.</summary>
    public required ITypeDatabase TypeDatabase { get; init; }

    /// <summary>Whether this type is being projected as a parameter (true) or return value (false).</summary>
    public bool IsParameter { get; init; }

    /// <summary>Whether the method is async. When true and IsParameter is false, wraps the return projection in AsyncProjection.</summary>
    public bool IsAsync { get; init; }

    /// <summary>Whether the method throws. Used by async projection for error callback generation.</summary>
    public bool Throws { get; init; }

    /// <summary>Unique prefix for callback names. Used by closures and async projections for callback method naming.</summary>
    public string? CallbackNamePrefix { get; init; }

    /// <summary>Optional generic context for resolving τ_0_0 → T0 mappings in bound generic types.</summary>
    public GenericContext? GenericContext { get; init; }

    /// <summary>
    /// Whether the member's raw type spelling, which it falls back to when this factory projects
    /// nothing, is translated without <see cref="GenericContext"/>, as a property's is. A collection
    /// slot holding a user-defined generic bound to a type parameter of the enclosing declaration
    /// (<c>[Box&lt;T&gt;]</c>) then has no spelling but the projection's. A method's raw spelling
    /// carries the context, so its collection keeps the raw shape it binds with.
    /// </summary>
    public bool RawSpellingLacksGenericContext { get; init; }

    /// <summary>Optional composition collector for multi-protocol existential interfaces.
    /// When non-null, ExistentialHandler instances will collect composition interface names during projection.</summary>
    public SortedDictionary<string, List<string>>? CompositionCollector { get; init; }

    /// <summary>Optional parent type declaration. When set, enables resolution of "Self" to the concrete type.</summary>
    public TypeDecl? ParentTypeDecl { get; init; }

    /// <summary>Optional module name of the emitting context. When set, existential types from other modules are namespace-qualified.</summary>
    public string? CurrentModuleName { get; init; }

    /// <summary>Optional specialization engine for resolving protocol conformers, passed through to the
    /// projected <see cref="ExistentialHandler"/>. NOTE: setting it does NOT make this factory path emit
    /// Swift.Runtime.ExistentialUnion — <c>ProjectExistential</c> calls <c>GetPublicExistentialType</c>
    /// WITHOUT <c>allowUnionProjection</c> on purpose, so PAT existentials still degrade to "object" here.
    /// Union projection is an env-path-only return-position surface (see the S12 ruling in ProjectExistential).</summary>
    public ConcreteSpecializationEngine? SpecializationEngine { get; init; }

    /// <summary>Optional per-module emission context. When set, <see cref="ExistentialProjection"/> consults
    /// it to decide whether a proxy reference is suppressed (EveryProtocol conformance not emitted) — CONSUME
    /// arms drop the wrap fallback, PRODUCE arms throw <see cref="SuppressedProxyReferenceException"/>. Null on
    /// the overload-key/validation projection contexts, which never emit a proxy reference.</summary>
    public ModuleEmissionContext? EmissionContext { get; init; }
}

/// <summary>
/// Single entry point for producing type projections.
/// Given a TypeSpec and context, returns the appropriate ITypeProjection
/// that knows how to marshal the type between C# and Swift.
///
/// Supports all Swift type categories:
/// - Simple types (bool, string, enums, ObjC bridged, blittable, non-frozen)
/// - Generic containers (Array, Dictionary, Optional)
/// - Tuples (per-element composition)
/// - Closures (Action/Func with callback declarations)
/// - Protocol existentials (3-tier: well-known, proxy, object)
/// - Async (Task/Task&lt;T&gt; with Swift wrapper and callbacks)
/// </summary>
public class TypeProjectionFactory
{
    /// <summary>
    /// Produces a type projection for the given TypeSpec, or null if the type
    /// is not supported by the factory.
    /// </summary>
    /// <param name="typeSpec">The Swift type to project.</param>
    /// <param name="context">Context for the projection.</param>
    /// <returns>A type projection, or null if unsupported.</returns>
    public ITypeProjection? Project(TypeSpec typeSpec, ProjectionContext context)
    {
        // Async wrapping — must be before all TypeSpec dispatch.
        // When IsAsync && !IsParameter, wrap the inner return projection in AsyncProjection.
        // Strip IsAsync before recursing to prevent double-wrap.
        if (context.IsAsync && !context.IsParameter)
        {
            // Void async methods have empty tuple return → Task (no inner projection)
            if (typeSpec.IsEmptyTuple)
                return new AsyncProjection(null, context.Throws, context.CallbackNamePrefix);

            var innerProjection = Project(typeSpec, context with { IsAsync = false });
            if (innerProjection == null)
                return null;
            return new AsyncProjection(innerProjection, context.Throws, context.CallbackNamePrefix);
        }

        // TypeSpec dispatch (only reached when !IsAsync or IsParameter)
        if (typeSpec is TupleTypeSpec tupleType)
            return ProjectTuple(tupleType, context);

        if (typeSpec is ClosureTypeSpec closureType)
            return ProjectClosure(closureType, context);

        if (typeSpec is ProtocolListTypeSpec protocolList)
            return ProjectExistential(protocolList, context);

        if (typeSpec is NamedTypeSpec namedType)
            return ProjectNamedType(namedType, context);

        return null;
    }

    private ITypeProjection? ProjectNamedType(NamedTypeSpec namedType, ProjectionContext context)
    {
        var name = namedType.Name;

        // Generic type parameter resolution: trust GenericContext over shape-based check
        // (parity with BoundGenericsHandler.TranslateBoundGenericTypeToCSharp). Apple framework
        // ABI JSON emits sugared parameter names ("Value", "Element", "SignedType") directly
        // instead of the τ_0_0 form, so a context hit is the authoritative signal that the
        // typespec is a generic parameter in the current scope — even when IsGenericTypeParameter's
        // shape check would miss it (multi-character non-τ names).
        if (namedType.GenericParameters.Count == 0 && namedType.InnerType == null &&
            context.GenericContext?.TryResolve(name, out var resolvedCsName) == true)
        {
            return new BlittableProjection(resolvedCsName, isGenericParameter: true);
        }

        // Recognized as a generic param by shape but no resolution → can't project.
        if (TypeSpecHelpers.IsGenericTypeParameter(name))
            return null;

        // Parameter packs (Swift 5.9+ variadic generics) can't be projected
        if (name is "repeat")
            return null;

        // Self type: resolve to the concrete parent type when available
        if (name is "Self")
        {
            if (context.ParentTypeDecl == null)
                return null;
            if (!context.TypeDatabase.TryGetTypeRecord(context.ParentTypeDecl.SwiftTypeName, out var selfTypeRecord))
                return null;
            // For generic parent types (e.g., ServiceEntry<TService>), append the mapped C# generic
            // type parameters to the resolved type name. Without this, Self resolves to the bare name
            // "ServiceEntry" instead of "ServiceEntry<TService>", causing CS0305.
            string? typeNameOverride = null;
            if (context.ParentTypeDecl.IsGeneric && context.ParentTypeDecl.GenericParameters.Count > 0)
            {
                var genericContext = context.GenericContext ?? GenericContext.FromType(context.ParentTypeDecl);
                var csGenericParams = context.ParentTypeDecl.GenericParameters
                    .Select(gp => genericContext.TryResolve(gp.TypeName, out var csName) ? csName : gp.TypeName)
                    .ToList();
                typeNameOverride = $"{selfTypeRecord.CSharpTypeName.FullyQualifiedName}<{string.Join(", ", csGenericParams)}>";
            }
            return CreateProjectionForTypeRecord(selfTypeRecord, typeNameOverride);
        }

        // Route NamedTypeSpec.IsAny to existential; an existential metatype (any P.Type) is a
        // metatype, handled with the others below.
        if (ExistentialHandler.IsExistentialValue(namedType))
        {
            var handler = new ExistentialHandler(context.TypeDatabase, context.CompositionCollector)
            { CurrentModuleName = context.CurrentModuleName };
            var protocolList = handler.ToProtocolListTypeSpec(namedType);
            if (protocolList != null)
                return ProjectExistential(protocolList, context);
            return null;
        }

        // Generic container types
        if (name == "Swift.Optional" && namedType.GenericParameters.Count == 1)
        {
            var inner = namedType.GenericParameters[0];

            // CX-16: Reject nested optionals (Optional<Optional<T>>) — no clean C# representation.
            // Swift allows T?? but C# nullable doesn't nest. Skip these members.
            if (inner is NamedTypeSpec innerOpt && innerOpt.Name == "Swift.Optional")
                return null;

            var isExistentialInner = inner is ProtocolListTypeSpec ||
                (inner is NamedTypeSpec innerNamed && ExistentialHandler.IsExistentialValue(innerNamed));

            // Optional inner types always use IsParameter=false (return-style projection).
            // This matches the legacy GetIdiomaticCSharpType behavior where Optional<Dictionary<K,V>>
            // always produces IReadOnlyDictionary (not IDictionary), regardless of outer context.
            var innerProjection = Project(inner, context with { IsParameter = false });
            if (innerProjection == null)
            {
                // Bound-generic optional fallback: Optional<UserType<A,B>>, whose inner the factory
                // does not project (user-defined generics return null below).
                if (TryProjectUserBoundGeneric(inner, context) is { } baseProjection)
                    return new OptionalProjection(baseProjection, isExistentialInner);

                // Apple framework ObjC class fallback: for Optional<T> where T is from a known
                // Apple framework module AND has an ObjC class naming convention (2-3 letter
                // uppercase prefix like UI/MK/CL/CB/WK/etc.). This dual guard prevents
                // misprojecting Swift value types/enums (e.g., StoreKit.Transaction,
                // Vision.VNConfidence) that live in these same modules but are NOT ObjC classes.
                // Uses ObjCBridgedProjection for nullable pointer ABI (nil = IntPtr.Zero). The
                // guard + remap + report-recording is shared with the collection-element fallback
                // (TryProjectObjCElement) via TryProjectObjCPrefixBridged.
                if (inner is NamedTypeSpec innerUnresolved &&
                    TryProjectObjCPrefixBridged(innerUnresolved) is { } objcBridged)
                {
                    return new OptionalProjection(objcBridged, isExistentialInner);
                }

                // Concrete-class fallback for modules that ship Swift-native classes whose names
                // don't always match an ObjC class prefix (RealityFoundation.Entity,
                // RealityKit.AnchorEntity). Path 2 above already claimed ObjC-prefixed names (SCN*,
                // RE*) with ObjCBridgedProjection; anything reaching here is a non-ObjC Swift class.
                // See TryProjectConcreteClassFallback for the guard chain and why ClassProjection is
                // the matching C# side (shared with the collection-element fallback below).
                if (inner is NamedTypeSpec innerConcrete &&
                    TryProjectConcreteClassFallback(innerConcrete) is { } concreteBridged)
                {
                    return new OptionalProjection(concreteBridged, isExistentialInner);
                }

                return null;
            }
            return new OptionalProjection(innerProjection, isExistentialInner);
        }

        // A metatype ([T].Type, T.Type) is NOT a container, even though the ABI can give its
        // NamedTypeSpec a "Swift.Array" name (the array type's own metatype). It has no C# value
        // form. Returning null keeps it out of the container branches below, which would otherwise
        // read [T].Type as IEnumerable<T> — a signature that disagrees with the AnyType-based
        // (.Payload) marshalling body the emitter independently generates for the same argument
        // (the CS1061 this guards against). With the container path skipped, a metatype resolves
        // through GetTypeRecordOrAnyType to an AnyType placeholder, the same as a bare metatype;
        // a method taking one is then honestly skipped as unsupported (no faithful C# binding for
        // a metatype used purely as a return-type discriminator) rather than emitted with a
        // signature the body contradicts.
        if (WrapperValidation.IsMetatypeType(namedType))
            return null;

        if (name == "Swift.Array" && namedType.GenericParameters.Count == 1)
        {
            var elemProjection = ProjectCollectionSlot(namedType.GenericParameters[0], context);
            if (elemProjection == null || IsBoxedErrorElement(elemProjection))
                return null;
            return new ArrayProjection(AsCollectionValue(elemProjection, namedType.GenericParameters[0], context), context.IsParameter);
        }

        if (name == "Swift.Set" && namedType.GenericParameters.Count == 1)
        {
            var elemProjection = ProjectCollectionSlot(namedType.GenericParameters[0], context);
            if (elemProjection == null)
                return null;
            return new SetProjection(AsHashedKey(elemProjection, namedType.GenericParameters[0], context), context.IsParameter);
        }

        if (name == "Swift.Dictionary" && namedType.GenericParameters.Count == 2)
        {
            var keyProjection = ProjectCollectionSlot(namedType.GenericParameters[0], context);
            var valueProjection = ProjectCollectionSlot(namedType.GenericParameters[1], context);
            if (keyProjection == null || valueProjection == null || IsBoxedErrorElement(valueProjection))
                return null;
            return new DictionaryProjection(
                AsHashedKey(keyProjection, namedType.GenericParameters[0], context),
                AsCollectionValue(valueProjection, namedType.GenericParameters[1], context),
                context.IsParameter);
        }

        if (name == "Swift.Result" && namedType.GenericParameters.Count == 2)
        {
            var successProjection = Project(namedType.GenericParameters[0], context);
            var failureProjection = Project(namedType.GenericParameters[1], context);
            if (successProjection == null || failureProjection == null)
                return null;
            return new ResultProjection(successProjection, failureProjection);
        }

        // Swift KeyPath family — reference classes with single-pointer ABI at the @_cdecl
        // boundary. Same shape as Swift.Array/Dictionary/Result (handled by name above the
        // generic class fallback) so Optional<KeyPath<R,V>> composes correctly. Generic args
        // are projected for the public C# type only; runtime marshalling is opaque pass-through.
        if (KeyPathFamilyArities.TryGetValue(name, out var expectedKeyPathArity) &&
            namedType.GenericParameters.Count == expectedKeyPathArity)
        {
            var genericArgPublicTypes = new List<string>(expectedKeyPathArity);
            foreach (var gp in namedType.GenericParameters)
            {
                var argProjection = Project(gp, context with { IsParameter = false });
                if (argProjection == null)
                    return null;
                genericArgPublicTypes.Add(argProjection.PublicType);
            }
            // Strip the "Swift." module prefix for the bare class short name.
            var shortName = name.Substring("Swift.".Length);
            return new KeyPathProjection(shortName, genericArgPublicTypes);
        }

        // Well-known simple types
        if (name == "Swift.Bool")
            return new BoolProjection();

        if (name == "Swift.String")
            return new StringProjection();

        // Foundation.Data is hand-rolled in SwiftBindings.Apple under Swift.Foundation.Data.
        // This branch returns a projection outright and never reaches TryGetTypeRecord, so the
        // resolver-level recording that covers the XML and NamedTypeSpec paths cannot fire here —
        // record explicitly so the consumer's csproj picks up the PackageReference.
        if (name == "Foundation.Data")
        {
            AppleSupplementReferences.Record("Foundation.Data", "TypeProjectionFactory:FoundationData");
            return new DataProjection();
        }

        // Foundation.Date marshals as a plain Double at the P/Invoke boundary (see
        // DateProjection) and does not reference any Swift.Foundation type in emitted code,
        // so it does NOT require an Apple supplement dependency.
        if (name == "Foundation.Date")
            return new DateProjection();

        // Foundation.LocalizedStringResource (iOS 16+) projects to a C# string: its wire format
        // is identical to Swift.String (StringProjection), and the @_cdecl wrapper converts with
        // LocalizedStringResource(stringLiteral:) / String(localized:). Only reachable here for the
        // carved-out scalar param/return/property on the simple concrete wire path — every other
        // position (container/closure/protocol) is dropped by ClassifyUnsupportedReference before
        // projection, so no Apple supplement reference is needed (the emitted C# names only string).
        if (name == "Foundation.LocalizedStringResource")
            return new StringProjection();

        // Pointer types are always mapped to System.IntPtr
        if (AppleFrameworkRegistry.IsPointerType(name))
            return new BlittableProjection("System.IntPtr");

        // User-defined types with generic parameters: return null to fall through to
        // TranslateBoundGenericTypeToCSharp which handles raw ABI type names correctly.
        // The factory produces public types (string, IReadOnlyList) for generic args, which
        // violate ISwiftObject constraints on generic type parameters. Deferred to 5B when
        // proper public-vs-raw type distinction is implemented.
        if (namedType.GenericParameters.Count > 0)
            return null;

        // Guard: names without module qualification (no dot) can't be resolved.
        // Test fixtures may use bare names like "SomeUnknownProtocol".
        if (!name.Contains('.'))
            return null;

        // Foundation typealiases to stdlib primitives (e.g., Foundation.TimeInterval → Swift.Double → "double").
        // The ABI parser unwraps a TypeNameAlias node when it's the immediate target of CreateTypeSpec, but
        // when Optional<TimeInterval?> is encoded as a TypeNominal whose printedName is "Foundation.TimeInterval?",
        // the alias name survives in the resulting NamedTypeSpec. There's no TypeRecord for an alias, so the
        // DB lookup below misses and the caller falls back to BoundGenericsHandler, which renders the inner as
        // IntPtr — producing Swift.SwiftOptional<IntPtr> instead of double?. Resolve known aliases to their
        // primitive C# name here so OptionalProjection(BlittableProjection("double")) forms correctly.
        if (MarshallingHelpers.TypeAliasToCSPrimitive.TryGetValue(name, out var aliasCsName))
            return new BlittableProjection(aliasCsName);

        // Try to resolve from the type database
        if (!context.TypeDatabase.TryGetTypeRecord(
                SwiftTypeName.FromModuleQualifiedName(name), out var typeRecord))
        {
            // Fall back to extension method ONLY for types whose Swift module maps to a
            // different .NET namespace (e.g., QuartzCore → CoreAnimation). This handles
            // the case where QuartzCore.CALayer needs CoreAnimation.CALayer as its C# name.
            // Don't fall back for UIKit/Foundation types — they resolve via the normal DB
            // and falling through creates projection/marshalling mismatches.
            if (namedType.HasModule())
            {
                var mappedNs = MarshallingHelpers.MapSwiftModuleToNetNamespace(namedType.Module);
                if (mappedNs != namedType.Module)
                {
                    if (!context.TypeDatabase.TryGetTypeRecord(namedType, out typeRecord))
                        return null;
                }
                else
                {
                    return null;
                }
            }
            else
            {
                return null;
            }
        }

        return CreateProjectionForTypeRecord(typeRecord);
    }

    /// <summary>
    /// Creates the appropriate projection for a resolved type record.
    /// Dispatches based on the type's kind and flags (ObjC bridged, enum, class, struct, etc.).
    /// </summary>
    /// <param name="typeRecord">The resolved type record.</param>
    /// <param name="typeNameOverride">Optional override for the C# type name. When set, used instead of
    /// typeRecord.CSharpTypeName (e.g., for bound generics like "DateResult&lt;StringResult&gt;").</param>
    internal ITypeProjection? CreateProjectionForTypeRecord(TypeRecord typeRecord, string? typeNameOverride = null)
    {
        var typeName = typeNameOverride ?? typeRecord.CSharpTypeName.FullyQualifiedName;

        // ObjC bridged types
        if (MarshallingHelpers.IsObjCBridged(typeRecord))
            return new ObjCBridgedProjection(typeName);

        // Simple enums
        if (typeRecord.Kind == TypeRecordKind.Enum && typeRecord.Flags.HasFlag(TypeRecordFlags.SimpleEnum))
        {
            var underlyingType = EnumHandler.GetCSharpEnumUnderlyingType(typeRecord.RawValueTypeName);
            return new SimpleEnumProjection(typeName, underlyingType);
        }

        // Classes (non-frozen, pointer-based)
        if (typeRecord.Kind == TypeRecordKind.Class)
        {
            if (MarshallingHelpers.IsObjCRooted(typeRecord))
                return new ObjCRootedClassProjection(typeName);
            return new ClassProjection(typeName);
        }

        // ObjC-bridgeable value types (URL → NSUrl via ObjC bridge pointer)
        // Must be checked BEFORE nativeType so URL uses ObjCBridgeableProjection (IntPtr)
        // instead of NativeRemappedProjection (SafeHandle). Data (no objcBridgeable) is unaffected.
        if (typeRecord.Flags.HasFlag(TypeRecordFlags.ObjCBridgeable) && typeRecord.NativeTypeName != null)
        {
            // An Apple NS_STRING_ENUM/NS_TYPED_ENUM keeps the idiomatic C# enum in its public
            // signature and converts to/from the NSString carrier at the boundary; every other
            // bridgeable value type IS its carrier (URL's projection is NSUrl).
            var typedEnum = typeRecord.Flags.HasFlag(TypeRecordFlags.AppleTypedEnum)
                ? new AppleTypedEnumAdapter(typeName, typeRecord.NativeTypeName.FullyQualifiedName)
                : null;
            return new ObjCBridgeableProjection(typeRecord.NativeTypeName.FullyQualifiedName, typedEnum);
        }

        // Native remapped types (Data → NSData) — types with nativeType but NOT objcBridgeable
        if (typeRecord.NativeTypeName != null)
        {
            var isFrozen = MarshallingHelpers.IsTypeFrozen(typeRecord);
            var requiresDisposal = MarshallingHelpers.RequiresMemoryManagement(typeRecord);
            var nativeName = typeRecord.NativeTypeName.FullyQualifiedName;
            // Derive factory methods from the native type name suffix (NSUrl → FromNSUrl/ToNSUrl)
            var nativeShortName = nativeName.Contains('.') ? nativeName.Substring(nativeName.LastIndexOf('.') + 1) : nativeName;
            return new NativeRemappedProjection(
                nativeName,
                typeName,
                isFrozen,
                toConversionMethod: $"To{nativeShortName}",
                fromFactoryMethod: $"From{nativeShortName}",
                requiresDisposal: requiresDisposal);
        }

        // Complex enums (non-simple) are C# classes with SafeHandle — not blittable.
        // They need MarshalFromSwift marshalling. P/Invoke returns IntPtr.
        if (typeRecord.Kind == TypeRecordKind.Enum && !typeRecord.Flags.HasFlag(TypeRecordFlags.SimpleEnum))
            return new NonFrozenStructProjection(typeName, useMarshalFromSwift: true);

        // Non-frozen structs/classes
        if (!MarshallingHelpers.IsTypeFrozen(typeRecord))
            return new NonFrozenStructProjection(typeName);

        // Blittable frozen types
        if (!MarshallingHelpers.RequiresMemoryManagement(typeRecord))
            return new BlittableProjection(typeName);

        // Frozen with memory management (ClassWithBufferStruct) — P/Invoke returns .Buffer by value
        return new FrozenWithMemoryProjection(typeName);
    }

    private ITypeProjection? ProjectTuple(TupleTypeSpec tupleType, ProjectionContext context)
    {
        if (tupleType.Elements.Count == 0)
            return null;

        var elementProjections = new List<ITypeProjection>();
        foreach (var element in tupleType.Elements)
        {
            var proj = Project(element, context);
            if (proj == null)
                return null;
            elementProjections.Add(proj);
        }

        return new TupleProjection(elementProjections);
    }

    private ITypeProjection? ProjectClosure(ClosureTypeSpec closureType, ProjectionContext context)
    {
        var argProjections = new List<ITypeProjection>();
        foreach (var arg in closureType.EachArgument())
        {
            var proj = Project(arg, context with { IsParameter = true });
            if (proj == null)
                return null;
            argProjections.Add(proj);
        }

        ITypeProjection? returnProjection = null;
        if (closureType.HasReturn())
        {
            returnProjection = Project(closureType.ReturnType, context with { IsParameter = false });
            if (returnProjection == null)
                return null;
        }

        var callbackName = context.CallbackNamePrefix != null
            ? $"{context.CallbackNamePrefix}Callback"
            : "closureCallback";

        // The public delegate type and the trampoline's GetDelegateFrom(Boxed)Context<T> cast target
        // must be ONE computation, or a callback that stores Action<A> and casts to Action<B> throws
        // InvalidCastException on its first invocation (surfacing as FailFastUnhandledClosureException,
        // i.e. a process abort on any callback). ClosureHandler.GetCSharpDelegateType is that
        // computation — every trampoline emitter already reads it — so resolve it here and hand it to
        // the projection rather than re-deriving a parallel string from the sub-projections.
        var closureHandler = new ClosureHandler(context.TypeDatabase, context.CurrentModuleName);
        var resolvedDelegateType = closureHandler.GetCSharpDelegateType(closureType);

        return new ClosureProjection(
            argProjections,
            returnProjection,
            closureType.IsEscaping,
            closureType.Throws,
            closureType.IsAsync,
            callbackName,
            resolvedDelegateType);
    }

    /// <summary>
    /// Where a projected composition registers its interface: the context's own collector, or else
    /// the module's, which the module handler gives the emission context's marshaling handler. A
    /// composition projected through a context that carries no collector (an array element of a
    /// method-generic result, a specialization's result) otherwise registers nowhere, and the member
    /// names an interface and proxy the module never emits.
    /// </summary>
    private static SortedDictionary<string, List<string>>? CompositionCollectorFor(ProjectionContext context)
        => context.CompositionCollector ?? context.EmissionContext?.Marshaling?.Existential.CompositionCollector;

    private ITypeProjection? ProjectExistential(ProtocolListTypeSpec protocolList, ProjectionContext context)
    {
        var handler = new ExistentialHandler(context.TypeDatabase, CompositionCollectorFor(context))
        {
            CurrentModuleName = context.CurrentModuleName,
            SpecializationEngine = context.SpecializationEngine,
        };
        var containerType = handler.GetCSharpExistentialType(protocolList);
        // S12 ruling — do NOT thread allowUnionProjection:true into this factory-path oracle.
        // GetPublicExistentialType is called WITHOUT union projection on purpose. The union surface
        // (Swift.Runtime.ExistentialUnion, emitted for a PAT/Self-constrained protocol with known
        // conformers) is a pure-read RETURN-position projection reachable ONLY through the env-path
        // oracle, which passes allowUnionProjection from IEnvironment.AllowsExistentialReturnUnionProjection
        // — a position gate that EXCLUDES async / subscript / settable-accessor returns. The factory
        // context does not encode that position gate, so allowing union here would over-project those
        // excluded positions and change the protocol-return surface. The factory path is fully shadowed
        // for existential returns; it must keep degrading PATs to "object". Pinned by
        // TypeProjectionFactoryComplexTests.Project_PATProtocolWithConformers_FactoryPath_ReturnsObject_NotExistentialUnion.
        var publicType = handler.GetPublicExistentialType(protocolList);
        // Zero-witness existentials — bare `Any` AND marker-only compositions (`any Sendable`) — share
        // the ExistentialContainer0 ABI and marshal via Box/Unbox. Treat both as bare Any so the
        // projection's Box/Unbox arms are selected; the proxy / ISwiftExistentialConvertible arms cannot
        // apply to the `object` public surface a marker-only existential degrades to.
        bool isBareAny = ExistentialHandler.IsZeroWitnessExistential(protocolList, context.TypeDatabase);
        bool isClassBoundArity1 = handler.IsClassBoundArity1Existential(protocolList);
        // @objc protocol existentials are a single 8-byte ObjC object pointer (no witness table, no
        // descriptor). The projection routes them through the bare class-pointer wire representation
        // (IntPtr, nil = Zero, unknown-object ARC) rather than any ExistentialContainerN carrier.
        bool isObjCExistential = handler.IsObjCProtocolExistential(protocolList);

        // Determine proxy class name:
        // - well-known protocols (e.g. Swift.Error → AnyError): no proxy
        // - "object" fallback: no proxy
        // - bare Any: no proxy (uses Box/Unbox)
        // - ExistentialUnion: no proxy (uses try-cast)
        // - known protocols with interface: has proxy
        // A protocol declared in Objective-C projects as the platform or companion interface, which
        // has no generated proxy: the value crosses as its Handle.
        string? objCNativeInterface = isObjCExistential ? handler.GetObjCNativeInterface(protocolList) : null;
        string? proxyClassName = null;
        if (objCNativeInterface == null &&
            !handler.TryGetWellKnownProtocolType(protocolList, out _) &&
            publicType != "object" &&
            publicType != "Swift.Runtime.ExistentialUnion")
        {
            proxyClassName = handler.GetQualifiedProxyClassName(protocolList);
        }

        // Emit-time availability gate (the projection path's half of change 8): true when the proxy was
        // not emitted — either its EveryProtocol conformance was skipped (name-suppressed), or the
        // protocol carries a Self requirement / associated types, for which EmitProxyClass never writes
        // a class at all (a constrained `any P<X>` keeps its generic-interface public type here, so the
        // object-demotion fallback does not shield those arms). ExistentialProjection's CONSUME arms
        // then drop the wrap fallback and the PRODUCE arms throw to stub the member.
        bool proxyIsSuppressed = proxyClassName != null &&
            handler.IsProxyReferenceUnavailable(protocolList, context.EmissionContext);
        // A forward-only proxy is emitted (construction stays), but it carries no C# implementation to
        // Swift: recorded so the CONSUME sites that walk this projection report the degrade.
        bool proxyIsForwardOnly = proxyClassName != null && !proxyIsSuppressed &&
            handler.IsForwardOnlyProxyReference(protocolList, context.EmissionContext);

        return new ExistentialProjection(containerType, publicType, proxyClassName, isBareAny, isClassBoundArity1, proxyIsSuppressed, isObjCExistential,
            handler.HasOpaqueContainerLayout(protocolList),
            isAnyObject: ExistentialHandler.IsAnyObjectExistential(protocolList, context.TypeDatabase),
            objCNativeInterface: objCNativeInterface,
            proxyIsForwardOnly: proxyIsForwardOnly);
    }

    /// <summary>
    /// Determines whether a Swift type name is a stdlib container that has a dedicated projection handler.
    /// These should not be resolved via the bound-generic optional fallback.
    /// </summary>
    /// <remarks>
    /// Also the authoritative "already projects with a real generic context" boundary consumed by
    /// <see cref="ConcreteSpecializationEngine.FindSpecializableProperties"/>: a property whose return is
    /// a stdlib container of the parent param (e.g. <c>[Item]</c>) projects on the open generic shell
    /// (<c>IReadOnlyList&lt;TItem&gt;</c>) and must NOT also get a per-conformer CSM getter, whereas a
    /// USER-defined bound generic (<c>TypedBag&lt;Item&gt;</c>) falls through to the null → AnyType
    /// tombstone path below and IS the CSM target.
    /// </remarks>
    internal static bool IsStdlibContainer(string name) =>
        name is "Swift.Array" or "Swift.Dictionary" or "Swift.Set" or "Swift.Optional" or "Swift.Result"
            or "Swift.AnyKeyPath" or "Swift.PartialKeyPath" or "Swift.KeyPath"
            or "Swift.WritableKeyPath" or "Swift.ReferenceWritableKeyPath";

    /// <summary>
    /// Generic-parameter arity for each Swift KeyPath family class. Used to gate the
    /// KeyPath projection branch in <see cref="ProjectNamedType"/>.
    /// </summary>
    private static readonly Dictionary<string, int> KeyPathFamilyArities = new()
    {
        { "Swift.AnyKeyPath", 0 },
        { "Swift.PartialKeyPath", 1 },
        { "Swift.KeyPath", 2 },
        { "Swift.WritableKeyPath", 2 },
        { "Swift.ReferenceWritableKeyPath", 2 },
    };

    /// <summary>
    /// True when <paramref name="moduleQualifiedName"/> names a Swift KeyPath family class
    /// (AnyKeyPath / PartialKeyPath / KeyPath / WritableKeyPath / ReferenceWritableKeyPath).
    /// Single source of truth for KeyPath-family identification so ABI category classification
    /// (<see cref="MethodClosureBridge"/>) and projection (this factory) cannot drift.
    /// </summary>
    internal static bool IsKeyPathFamily(string moduleQualifiedName) =>
        KeyPathFamilyArities.ContainsKey(moduleQualifiedName);

    /// <summary>
    /// Returns the generic-parameter arity for a KeyPath family class, or -1 if
    /// <paramref name="moduleQualifiedName"/> isn't a KeyPath family member.
    /// </summary>
    internal static int GetKeyPathArity(string moduleQualifiedName) =>
        KeyPathFamilyArities.TryGetValue(moduleQualifiedName, out var arity) ? arity : -1;

    /// <summary>
    /// The shared ObjC-prefix bridge fold for an unresolved Apple-framework reference type, used by
    /// BOTH the Optional&lt;T&gt; inner fallback (Path 2 in <c>Project</c>) and the collection-element
    /// fallback (<see cref="TryProjectObjCElement"/>). The four-clause naming-heuristic core is
    /// <see cref="MarshallingHelpers.IsObjCPrefixBridgeCandidate"/> — the same predicate
    /// <see cref="MarshallingHelpers.IsOptionalObjCBridged"/> reads, so the projection sites and the
    /// marshalling-decision reader can no longer drift. The extra container/pointer/generic guards
    /// stay here because the projection sites carry them and the predicate-only reader does not. On a
    /// match the heuristic guess is recorded into the binding report
    /// (<see cref="ReportCollector.RecordObjCPrefixBridge"/>) so the naming-convention bridge is
    /// observable in <c>binding-report.json</c> rather than silent. Returns null when the element is
    /// not an ObjC-prefix bridge candidate.
    /// </summary>
    private static ObjCBridgedProjection? TryProjectObjCPrefixBridged(NamedTypeSpec named)
    {
        if (!named.HasModule() ||
            named.ContainsGenericParameters ||
            IsStdlibContainer(named.Name) ||
            AppleFrameworkRegistry.IsPointerType(named.Name) ||
            !MarshallingHelpers.IsObjCPrefixBridgeCandidate(named))
        {
            return null;
        }

        // Apply Swift→.NET typeRemap (e.g. Foundation.NSMutableURLRequest →
        // Foundation.NSMutableUrlRequest). Microsoft.iOS uses camelCased "Url" forms even though
        // the Swift overlay re-exports the all-caps ObjC name; without this the projected type
        // references a namespace member that doesn't exist in the .NET binding (CS0234).
        var bridgedName = AppleFrameworkRegistry.TryGetNetTypeName(named.Name, out var remappedName)
            ? remappedName
            : SurfaceConfirmedAcronymName(named.Name) ?? named.Name;
        ReportCollector.RecordObjCPrefixBridge(named.Name);
        return new ObjCBridgedProjection(bridgedName);
    }

    /// <summary>
    /// The .NET acronym spelling of a top-level Apple class (<c>Foundation.NSXPCConnection</c> →
    /// <c>Foundation.NSXpcConnection</c>) when the platform reference assembly declares that spelling
    /// and not the Swift one. The resolver confirms the same candidate against the same surface for
    /// a bare reference; this keeps an Optional or element reference from naming the Swift spelling.
    /// </summary>
    private static string? SurfaceConfirmedAcronymName(string swiftName)
    {
        int dot = swiftName.IndexOf('.');
        if (dot <= 0 || dot != swiftName.LastIndexOf('.') || AppleTypeSurfaceIndex.Default is not { } index)
            return null;
        var ns = MarshallingHelpers.MapSwiftModuleToNetNamespace(swiftName.Substring(0, dot));
        var leaf = swiftName.Substring(dot + 1);
        var acronym = BindingsGeneration.ObjC.ObjCTypeMapper.ApplyDotNetAcronymConvention(leaf);
        if (acronym == leaf || index.TryResolveQualified(ns, leaf, out _)
            || !index.TryResolveQualified(ns, acronym, out var entry) || entry.Kind != AppleTypeSurfaceKind.Class)
            return null;
        return $"{ns}.{acronym}";
    }

    /// <summary>
    /// Fallback projection for an unresolved concrete Swift reference class from a
    /// concrete-class-fallback Apple module (e.g. RealityFoundation.Entity, RealityKit.AnchorEntity).
    /// These ship Swift-native classes whose names don't carry an ObjC class prefix, so
    /// <see cref="TryProjectObjCPrefixBridged"/> misses them. Their C# binding follows the standard
    /// ISwiftObject/.Payload SafeHandle shape, so <see cref="ClassProjection"/> is the matching C#
    /// side (<c>.Payload.DangerousGetHandle()</c> parameter / MarshalFromSwiftObject return), NOT
    /// ObjCBridgedProjection (which would emit the NSObject <c>.Handle</c> / <c>GetNSObject&lt;T&gt;</c>
    /// path). This mirrors <c>WrapperValidation.IsOptionalWithReferenceInner</c> Path 3 so the C#
    /// projection stays in sync with the Swift <c>@_cdecl</c> wrapper's <c>UnsafeMutableRawPointer?</c>
    /// signature. Single source for the Optional-inner (Path 3) and collection-element callers so the
    /// two guard chains can no longer drift. Applies the same Swift→.NET name remap the projection
    /// sites carry. Returns null when the type is not a concrete-class-fallback candidate.
    /// </summary>
    private static ClassProjection? TryProjectConcreteClassFallback(NamedTypeSpec named)
    {
        if (!named.HasModule() ||
            named.ContainsGenericParameters ||
            IsStdlibContainer(named.Name) ||
            AppleFrameworkRegistry.IsPointerType(named.Name) ||
            AppleFrameworkRegistry.IsNestedType(named.Name) ||
            TypeDatabaseExtensions.IsKnownAppleValueType(named) ||
            !AppleFrameworkRegistry.IsConcreteClassFallbackModule(named.Module))
        {
            return null;
        }

        var bridgedName = AppleFrameworkRegistry.TryGetNetTypeName(named.Name, out var remappedConcreteName)
            ? remappedConcreteName
            : named.Name;

        // The emitted C# is about to name a type from another module's binding, so the csproj needs
        // that sibling's PackageReference — exactly as on the resolved path. The resolution-time
        // recorders cannot see this one: there is no TypeRecord, which is the whole premise of the
        // fallback. Recording here rather than at the two callers keeps the obligation attached to
        // the decision that creates it (both the Optional Path-3 and collection-element callers route
        // through this method), so a third caller inherits it instead of silently reopening the gap.
        ResolvedReferenceRecorder.RecordUnresolvedModuleReference(
            named.Module, "TypeProjectionFactory:ConcreteClassFallback");

        return new ClassProjection(bridgedName);
    }

    /// <summary>
    /// Fallback projection for collection element types that are unresolved Apple framework
    /// reference classes — both ObjC-bridged classes and non-ObjC concrete-class-fallback Swift
    /// classes. Mirrors the two-branch Optional fallback above so a collection element projects
    /// exactly when the same type would as an <c>Optional&lt;T&gt;</c> inner.
    /// Branch 1 (ObjC): same module set + guards as the Optional ObjC fallback
    /// (<see cref="AppleFrameworkRegistry.IsOptionalFallbackModule"/> + <c>!IsKnownAppleValueType</c>
    /// + <c>!IsNestedType</c> + <c>!IsPointerType</c> + <c>HasObjCClassPrefix</c>) so an unresolved
    /// ObjC class in any auto-bridged Apple module — not just Foundation/UIKit — round-trips inside
    /// Array/Set/Dictionary instead of failing element projection and silently dropping the whole
    /// member (e.g. <c>[AVFoundation.AVAsset]</c>). The value-type guard is load-bearing: an ObjC
    /// prefix alone does not prove a class (e.g. <c>PassKit.PKPaymentNetwork</c> is a value type
    /// with a PK prefix), and bridging a value type here would emit the wrong ARC shape.
    /// Branch 2 (concrete-class): mirrors Optional Path 3 for non-ObjC Swift classes from
    /// concrete-class-fallback modules (see the branch's own comment).
    /// Returns ObjCBridgedProjection if the element is an ObjC class, or ClassProjection if the
    /// element is a non-ObjC concrete-class-fallback Swift class; null otherwise.
    /// </summary>
    /// <summary>
    /// Gives an object-pointer key (a dictionary key or set element that projects as an
    /// Objective-C object) the identity of its Swift key type, so the collection C# builds or reads
    /// is one over that type rather than over <c>Swift.Int</c>; see <see cref="ObjectKeyIdentity"/>.
    /// A Swift class key is carried as its wrapper, as an array element is, and its <c>Hashable</c>
    /// witness table is recorded for the module's initializer (<see cref="HashedSwiftClass"/>).
    /// The identities are recorded for the module's initializer and wrapper. Every other key passes
    /// through unchanged.
    /// </summary>
    private static ITypeProjection AsHashedKey(ITypeProjection keyProjection, TypeSpec keyTypeSpec, ProjectionContext context)
    {
        if (keyProjection is ClassProjection or ObjCRootedClassProjection)
        {
            if (keyTypeSpec is NamedTypeSpec classKeySpec && HashedSwiftClass.For(classKeySpec, keyProjection.PublicType) is { } hashedClass)
                context.EmissionContext?.RecordHashedSwiftClass(hashedClass);
            return keyProjection is ClassProjection swiftClass
                ? swiftClass.AsCollectionSlot()
                : ((ObjCRootedClassProjection)keyProjection).AsCollectionSlot();
        }

        // An optional object (an Objective-C object, or a Swift class NSObject-rooted or not) is
        // Hashable as Optional<T> is: carried as that type, its collection hashes and retains as
        // Swift's does. The rule is the raw translator's
        // (BoundGenericsHandler.OptionalObjectCarrierIdentity), so an accessor's raw and projected
        // types agree.
        if (keyProjection is OptionalProjection { IsObjectReference: true, ObjectCarrier: null } optionalKey
            && keyTypeSpec is NamedTypeSpec optionalKeySpec
            && new BoundGenericsHandler(context.TypeDatabase).OptionalObjectCarrierIdentity(optionalKeySpec) is { } optionalIdentity)
        {
            context.EmissionContext?.RecordObjectKey(optionalIdentity);
            return optionalKey.AsObjectCarrier(optionalIdentity);
        }
        if (keyProjection is not ObjCBridgedProjection { KeyIdentity: null } objc)
            return keyProjection;
        var identity = ObjectIdentityOf(keyTypeSpec);
        context.EmissionContext?.RecordObjectKey(identity);
        return objc.AsHashedKey(identity);
    }

    /// <summary>
    /// Gives an object-reference array element or dictionary value its own Swift type inside the
    /// collection: an Objective-C object the identity of its Swift type (see
    /// <see cref="ObjectKeyIdentity"/>), a Swift class its wrapper. The collection C# builds then holds
    /// a reference on each element, and the one it reads is read as a collection of that type (an
    /// NSArray-backed array included) rather than of <c>Swift.Int</c>. Every other element passes
    /// through unchanged.
    /// </summary>
    private static ITypeProjection AsCollectionValue(ITypeProjection valueProjection, TypeSpec valueTypeSpec, ProjectionContext context)
    {
        // A Swift class (NSObject-rooted or not) is carried as its own wrapper.
        if (valueProjection is ClassProjection swiftClass)
            return swiftClass.AsCollectionSlot();
        if (valueProjection is ObjCRootedClassProjection objcRooted)
            return objcRooted.AsCollectionSlot();

        // An optional object reference is one pointer, null for nil, and Swift's storage retains it
        // like any element: carried as the optional type, not as a bare pointer (a Swift.Int), by
        // the raw translator's rule (BoundGenericsHandler.OptionalObjectCarrierIdentity).
        if (valueProjection is OptionalProjection { IsObjectReference: true, ObjectCarrier: null } optional
            && valueTypeSpec is NamedTypeSpec optionalValueSpec
            && new BoundGenericsHandler(context.TypeDatabase).OptionalObjectCarrierIdentity(optionalValueSpec) is { } optionalIdentity)
        {
            context.EmissionContext?.RecordObjectKey(optionalIdentity, hashed: false);
            return optional.AsObjectCarrier(optionalIdentity);
        }

        // A bound generic Objective-C class (NSCache<NSString, NSUUID>) is named with its arguments.
        if (valueProjection is not ObjCBridgedProjection { KeyIdentity: null } objc)
            return valueProjection;
        var identity = ObjectIdentityOf(valueTypeSpec);
        context.EmissionContext?.RecordObjectKey(identity, hashed: false);
        return objc.AsCollectionValue(identity);
    }

    private static ObjectKeyIdentity ObjectIdentityOf(TypeSpec typeSpec)
        => ObjectKeyIdentity.For(typeSpec) ?? throw new InvalidOperationException(
            $"The object type '{typeSpec}' has no module-qualified Swift name, so its collection "
            + "cannot be given the type's own metadata.");

    /// <summary>
    /// A collection element, key or value that is a bound generic Objective-C class
    /// (<c>[NSCache&lt;NSString, NSUUID&gt;]</c>): one object pointer, whose Swift generic arguments
    /// .NET's binding of the class does not carry. It projects as the class, and its slot carries the
    /// identity spelled with the arguments (<see cref="AsCollectionValue"/>, <see cref="AsHashedKey"/>),
    /// as the raw translator's does (BoundGenericsHandler.IsBoundGenericObjCClass).
    /// <para>
    /// A user-defined bound generic over the enclosing declaration's type parameter
    /// (<c>[Box&lt;T&gt;]</c> in <c>Holder&lt;T&gt;</c>) projects as it does inside an Optional
    /// (<see cref="TryProjectContextBoundGeneric"/>).
    /// </para>
    /// </summary>
    /// <summary>
    /// Whether a collection slot holds <c>any Error</c>, which Swift stores as one boxed reference
    /// while a collection projection carries existential elements as the five-word opaque container.
    /// Such a collection gets no projection: a member binds it as the runtime collection of
    /// <c>AnyError</c>, which sizes each element from the error's own metadata.
    /// </summary>
    private static bool IsBoxedErrorElement(ITypeProjection slotProjection)
        => slotProjection is ExistentialProjection { IsWellKnownCarrier: true };

    private ITypeProjection? ProjectCollectionSlot(TypeSpec slotTypeSpec, ProjectionContext context)
        => TryProjectOptionalBoundGenericObjCElement(slotTypeSpec, context)
           ?? Project(slotTypeSpec, context)
           ?? TryProjectObjCElement(slotTypeSpec)
           ?? TryProjectBoundGenericObjCElement(slotTypeSpec, context)
           ?? TryProjectContextBoundGeneric(slotTypeSpec, context);

    /// <summary>
    /// A collection slot holding a user-defined bound generic whose arguments name a type parameter
    /// of the enclosing declaration (<c>[Box&lt;T&gt;]</c>, <c>[String: Box&lt;T&gt;]?</c> in
    /// <c>Holder&lt;T&gt;</c>), in a member whose raw spelling carries no generic context
    /// (<see cref="ProjectionContext.RawSpellingLacksGenericContext"/>). Such a collection has no
    /// other spelling: the raw translation answers an <c>AnyType</c> placeholder and the member is
    /// skipped. Here the slot projects as the same type inside an Optional does
    /// (<see cref="TryProjectUserBoundGeneric"/>). A slot whose arguments are all concrete
    /// (<c>[Box&lt;Int32&gt;]</c>) keeps the raw spelling it has always had, so that member's C#
    /// signature does not change.
    /// </summary>
    private ITypeProjection? TryProjectContextBoundGeneric(TypeSpec slotTypeSpec, ProjectionContext context)
    {
        if (!context.RawSpellingLacksGenericContext || context.GenericContext is null
            || slotTypeSpec is not NamedTypeSpec { ContainsGenericParameters: true })
            return null;
        var contextFree = new BoundGenericsHandler(context.TypeDatabase, conformanceGraph: null,
                currentModuleName: context.CurrentModuleName)
            .TranslateBoundGenericTypeToCSharp(slotTypeSpec, GenericContext.Empty, context.ParentTypeDecl?.ModuleDecl);
        return contextFree.Contains("AnyType") ? TryProjectUserBoundGeneric(slotTypeSpec, context) : null;
    }

    /// <summary>
    /// A user-defined bound generic (<c>UserType&lt;A, B&gt;</c>), which the factory itself does not
    /// project: the type record of its base, carrying the raw C# spelling of the bound type, which
    /// <see cref="BoundGenericsHandler"/> translates with the enclosing declaration's generic context
    /// (a parent's <c>T</c> stays <c>T</c>). Null when the type is not one, or when an argument has no
    /// spelling (the translator answers an <c>AnyType</c> placeholder).
    /// </summary>
    private ITypeProjection? TryProjectUserBoundGeneric(TypeSpec typeSpec, ProjectionContext context)
    {
        if (typeSpec is not NamedTypeSpec boundGeneric || !boundGeneric.ContainsGenericParameters ||
            !boundGeneric.HasModule() || IsStdlibContainer(boundGeneric.Name))
            return null;
        // This raw name becomes the projection's emitted C# type, and a generic argument that is a
        // closure renders its delegate signature here — so an existential inside it has to name the
        // module owning the protocol.
        var bgh = new BoundGenericsHandler(context.TypeDatabase, conformanceGraph: null,
            currentModuleName: context.CurrentModuleName);
        // The module context lets the translator walk the declaration chain, the same way a plain
        // return is spelled, when the type names a type nested in a bound generic
        // (`Outer<Int32>.Leaf`). That nested leaf, not its outer, is the type the projection wraps,
        // so its record is looked up through the full InnerType chain.
        var rawCSharpName = bgh.TranslateBoundGenericTypeToCSharp(typeSpec,
            context.GenericContext ?? GenericContext.Empty, context.ParentTypeDecl?.ModuleDecl);
        if (rawCSharpName.Contains("AnyType") ||
            !context.TypeDatabase.TryGetTypeRecord(SwiftTypeName.FromTypeSpec(boundGeneric), out var baseRecord))
            return null;
        return CreateProjectionForTypeRecord(baseRecord, rawCSharpName);
    }

    /// <summary>
    /// The optional of a bound generic Objective-C class in a collection slot
    /// (<c>[NSCache&lt;NSString, NSUUID&gt;?]</c>): the optional of the class's projection
    /// (<see cref="TryProjectBoundGenericObjCElement"/>), whose slot carries the optional type's identity.
    /// Checked before the general optional projection, whose bound-generic fallback spells the class
    /// with its Swift generic arguments.
    /// </summary>
    private static OptionalProjection? TryProjectOptionalBoundGenericObjCElement(TypeSpec slotTypeSpec, ProjectionContext context)
        => slotTypeSpec is NamedTypeSpec { Name: "Swift.Optional", GenericParameters.Count: 1 } optional
           && TryProjectBoundGenericObjCElement(optional.GenericParameters[0], context) is { } inner
            ? new OptionalProjection(inner)
            : null;

    private static ObjCBridgedProjection? TryProjectBoundGenericObjCElement(TypeSpec elementTypeSpec, ProjectionContext context)
    {
        if (elementTypeSpec is not NamedTypeSpec named)
            return null;
        var boundGenerics = new BoundGenericsHandler(context.TypeDatabase);
        if (!boundGenerics.IsBoundGenericObjCClass(named) || !boundGenerics.IsObjectPointerContainerArgument(named) ||
            !context.TypeDatabase.TryGetTypeRecord(named, out var record))
            return null;
        return new ObjCBridgedProjection(record.CSharpTypeName.FullyQualifiedName);
    }

    private static ITypeProjection? TryProjectObjCElement(TypeSpec elementTypeSpec)
    {
        if (elementTypeSpec is NamedTypeSpec elemNamed &&
            TryProjectObjCPrefixBridged(elemNamed) is { } objcBridged)
        {
            return objcBridged;
        }

        // Concrete-class fallback element parity: mirror the Optional concrete-class branch
        // (Project()'s Path 3) inside collection element projection. A concrete-class-fallback
        // module ships Swift-native classes whose names don't carry an ObjC class prefix
        // (RealityFoundation.Entity, RealityKit.AnchorEntity), so the ObjC branch above misses
        // them. Without this, Optional<Entity> projected fine but [Entity] / Set<Entity> /
        // [K: Entity] returned null and the whole member was silently dropped. Shares the single
        // guard chain in TryProjectConcreteClassFallback with the Optional Path-3 caller.
        if (elementTypeSpec is NamedTypeSpec elemConcrete &&
            TryProjectConcreteClassFallback(elemConcrete) is { } concreteBridged)
        {
            return concreteBridged;
        }
        return null;
    }

}
