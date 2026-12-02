// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Helper class for handling bound generic types in Swift bindings.
/// It translates Swift generic types into their C# representations and provides
/// type information for marshalling.
/// </summary>
public class BoundGenericsHandler
{
    private static readonly HashSet<string> s_stdlibGenerics = new(StringComparer.Ordinal)
    {
        "Swift.Dictionary", "Swift.Array", "Swift.Set", "Swift.Optional", "Swift.Result", "Swift.ClosedRange",
    };

    private readonly ITypeDatabase _typeDatabase;
    private readonly ClosureHandler _closureHandler;
    private readonly TupleHandler _tupleHandler;
    private readonly ExistentialHandler _existentialHandler;
    private readonly ConformanceGraph? _conformanceGraph;
    private readonly ConformanceOracle _conformanceOracle;

    /// <param name="typeDatabase">The type database.</param>
    /// <param name="conformanceGraph">Conformance graph used for associated-type resolution.</param>
    /// <param name="currentModuleName">
    /// Name of the module being emitted. Threaded into the private existential oracle (and the
    /// nested closure/tuple handlers) so an existential ELEMENT of a bound generic — <c>[any P]</c>,
    /// <c>Optional&lt;any P&gt;</c>, <c>[K: any P]</c> — whose protocol lives in a SIBLING module
    /// renders its module-qualified interface and proxy names. Null for the bare (non-emission)
    /// handlers, which only classify shapes.
    /// </param>
    public BoundGenericsHandler(ITypeDatabase typeDatabase, ConformanceGraph? conformanceGraph = null, string? currentModuleName = null)
    {
        _typeDatabase = typeDatabase;
        _closureHandler = new ClosureHandler(typeDatabase, currentModuleName);
        _tupleHandler = new TupleHandler(typeDatabase, currentModuleName);
        _existentialHandler = new ExistentialHandler(typeDatabase) { CurrentModuleName = currentModuleName };
        _conformanceGraph = conformanceGraph;
        _conformanceOracle = new ConformanceOracle(typeDatabase);
    }

    // Almost all generics will be projected into C# as classes.
    // This collection contains types that must be marshalled as structs.
    // We might introduce a new field in the TypeRecord to indicate this
    private static readonly HashSet<SwiftTypeName> s_structGenerics = new()
        {
            SwiftTypeName.FromModuleQualifiedName("Swift.UnsafeMutableBufferPointer"),
            SwiftTypeName.FromModuleQualifiedName("Swift.UnsafeMutablePointer"),
        };

    // Mapping of Swift generic types to their corresponding buffer types.
    private static readonly Dictionary<SwiftTypeName, string> s_bufferTypeMap = new()
        {
            { SwiftTypeName.FromModuleQualifiedName("Swift.Array"), "IntPtr" },
            { SwiftTypeName.FromModuleQualifiedName("Swift.Set"), "IntPtr" },
            { SwiftTypeName.FromModuleQualifiedName("Swift.Optional"), "IntPtr" },
            { SwiftTypeName.FromModuleQualifiedName("Swift.Dictionary"), "IntPtr" },
            { SwiftTypeName.FromModuleQualifiedName("Swift.ClosedRange"), "IntPtr" }
        };

    /// <summary>
    /// Core bound-generic check on a raw <see cref="TypeSpec"/>.
    /// A type is considered bound generic when it is a <see cref="NamedTypeSpec"/> that contains
    /// generic parameters, is NOT an optional closure, and is NOT a pointer type.
    ///
    /// Direct existentials (<c>any P</c>, <c>any P&lt;X&gt;</c>) are intentionally
    /// excluded: even when the protocol carries generic arguments, the runtime ABI is an
    /// existential container — boxed via <see cref="ExistentialHandler"/> with proxy
    /// dispatch — not a parametric struct. Treating <c>any P&lt;X&gt;</c> as a bound
    /// generic would route the parameter through the concrete-type marshaller and emit
    /// <c>arg.Payload</c> / <c>SafeHandlePin</c> against an interface reference (CS1061).
    /// Constrained existential Cases 1 and 2: concrete-arg `any P&lt;X&gt;` and plain `any P`.
    /// </summary>
    private bool IsBoundGenericTypeSpec(TypeSpec? typeSpec) =>
        typeSpec is NamedTypeSpec namedTypeSpec &&
        namedTypeSpec.ContainsGenericParameters &&
        !_closureHandler.IsOptionalClosure(typeSpec) &&
        !TypeDatabaseExtensions.IsPointerType(namedTypeSpec) &&
        !_existentialHandler.IsExistential(typeSpec);

    /// <summary>
    /// Determines whether the specified property declaration represents a bound generic type.
    /// </summary>
    public bool IsBoundGeneric(PropertyDecl propertyDecl) =>
        IsBoundGenericTypeSpec(propertyDecl.SwiftTypeSpec);

    /// <summary>
    /// Determines whether the specified argument declaration represents a bound generic type.
    /// Additionally rejects method-level generic parameters (<c>argumentDecl.IsGeneric</c>).
    /// </summary>
    public bool IsBoundGeneric(ArgumentDecl argumentDecl) =>
        !argumentDecl.IsGeneric &&
        IsBoundGenericTypeSpec(argumentDecl.SwiftTypeSpec);

    /// <summary>
    /// Determines whether the bound generic type requires special marshalling.
    /// </summary>
    /// <param name="argumentDecl">The argument declaration to check.</param>
    /// <returns><c>true</c> if the type requires bound generic marshalling; otherwise, <c>false</c>.</returns>
    public bool RequiresBoundGenericMarshalling(ArgumentDecl argumentDecl)
    {
        if (!IsBoundGeneric(argumentDecl))
            return false;

        var namedTypeSpec = (NamedTypeSpec)argumentDecl.SwiftTypeSpec;
        var swiftTypeName = SwiftTypeName.FromTypeSpec(namedTypeSpec);
        if (s_structGenerics.Contains(swiftTypeName))
            return false;

        // Bound-generic SIMD aliases (Swift.SIMD2/3/4<Swift.Float>) resolve to non-generic
        // concrete managed projections (System.Numerics.Vector2/3/4) that are bit-compatible
        // with Swift's simd_floatN by-value ABI. Opt them out of the buffer-marshalling path
        // so the PInvoke signature + call-site emit the managed type directly instead of
        // IntPtr + `.Payload.DangerousGetHandle()` (which would fail CS1061 — Vector4 has no
        // Payload member, and the Swift @_cdecl wrapper expects the 16-byte value by value,
        // not an 8-byte pointer).
        if (TypeDatabaseExtensions.TryResolveBoundGenericAlias(_typeDatabase, namedTypeSpec, out _))
            return false;

        return true;
    }

    /// <summary>
    /// Translates the Swift generic type of the given property declaration into a C# type name.
    /// </summary>
    /// <param name="propertyDecl">The property declaration.</param>
    /// <returns>The C# type name with generic parameters.</returns>
    /// <exception cref="NotSupportedException">Thrown when the property is not bound generic.</exception>
    public string TranslateBoundGenericTypeToCSharp(PropertyDecl propertyDecl)
    {
        return TranslateBoundGenericTypeToCSharp(propertyDecl, GenericContext.Empty);
    }

    /// <summary>
    /// Translates the Swift generic type of the given property declaration into a C# type name,
    /// using a generic context to resolve type parameters.
    /// </summary>
    public string TranslateBoundGenericTypeToCSharp(PropertyDecl propertyDecl, GenericContext genericContext)
    {
        if (!IsBoundGeneric(propertyDecl))
            throw new NotSupportedException(
                $"Attempted to translate to C# name for a non-bound generic property {propertyDecl.Name}");
        var namedTypeSpec = (NamedTypeSpec)propertyDecl.SwiftTypeSpec;
        return TranslateBoundGenericTypeToCSharp(namedTypeSpec, genericContext, propertyDecl.ModuleDecl,
            propertyDecl.ParentDecl as TypeDecl);
    }

    /// <summary>
    /// Translates the Swift generic type of the given argument declaration into a C# type name.
    /// </summary>
    /// <param name="argumentDecl">The argument declaration.</param>
    /// <returns>The C# type name with generic parameters.</returns>
    /// <exception cref="NotSupportedException">Thrown when the argument is not bound generic.</exception>
    public string TranslateBoundGenericTypeToCSharp(ArgumentDecl argumentDecl)
    {
        return TranslateBoundGenericTypeToCSharp(argumentDecl, GenericContext.Empty);
    }

    /// <summary>
    /// Translates the Swift generic type of the given argument declaration into a C# type name,
    /// using a generic context to resolve type parameters.
    /// </summary>
    public string TranslateBoundGenericTypeToCSharp(ArgumentDecl argumentDecl, GenericContext genericContext)
    {
        if (!IsBoundGeneric(argumentDecl))
            throw new NotSupportedException(
                $"Attempted to translate to C# name for a non-bound generic argument {argumentDecl.Name}");
        var namedTypeSpec = (NamedTypeSpec)argumentDecl.SwiftTypeSpec;
        return TranslateBoundGenericTypeToCSharp(namedTypeSpec, genericContext, argumentDecl.ModuleDecl,
            argumentDecl.ParentDecl as TypeDecl);
    }

    /// <summary>
    /// Translates a bound generic TypeSpec into a C# type name.
    /// Used by protocol/proxy emission paths that have a TypeSpec but no parent declaration.
    /// </summary>
    public string TranslateBoundGenericTypeToCSharp(TypeSpec typeSpec, GenericContext genericContext)
        => TranslateBoundGenericTypeToCSharp(typeSpec, genericContext, moduleDecl: null);

    /// <summary>
    /// Translates a bound generic TypeSpec into a C# type name, with module context for
    /// nested-generic-owner resolution. When <paramref name="moduleDecl"/> is non-null,
    /// <c>QualifyNestedGenericOwners</c> can walk the TypeDecl chain to place outer generic
    /// arguments on the correct segment (e.g., <c>Outer&lt;T&gt;.Inner</c> vs
    /// <c>Outer.Inner&lt;T&gt;</c>).
    /// </summary>
    public string TranslateBoundGenericTypeToCSharp(TypeSpec typeSpec, GenericContext genericContext, ModuleDecl? moduleDecl)
    {
        if (typeSpec is not NamedTypeSpec namedTypeSpec || !namedTypeSpec.ContainsGenericParameters)
            throw new NotSupportedException(
                $"Attempted to translate non-bound-generic TypeSpec: {typeSpec}");
        return TranslateBoundGenericTypeToCSharp(namedTypeSpec, genericContext, moduleDecl);
    }

    /// <summary>
    /// Returns true when the type is a <c>Swift.Array&lt;any P.Type&gt;</c> — an array of
    /// existential protocol metatypes. The element type must be both existential
    /// (<c>IsAny=true</c>) and a metatype (trailing <c>.Type</c>). The protocol itself is
    /// returned via <paramref name="protocolName"/> as a module-qualified string (e.g.,
    /// <c>"MusicKit.MusicCatalogSearchable"</c>).
    ///
    /// This pattern is handled by <c>MetatypeArrayBridgeEmitter</c>: the Swift side
    /// accepts a C array of metatype pointers + count and reconstructs <c>[any P.Type]</c>
    /// via <c>unsafeBitCast</c>. The validator allows this pattern through so the bridge
    /// can fire.
    /// </summary>
    /// <summary>
    /// Returns true when <paramref name="typeSpec"/> is <c>Array&lt;any P.Type&gt;</c> and the
    /// specialization-hints registry has at least one conformer for P that is allowed while
    /// generating bindings for <paramref name="moduleFilter"/>. Scoped hints (e.g.
    /// MusicKit-owned conformers) fail closed when <paramref name="moduleFilter"/> is null —
    /// unscoped global hints still match.
    /// </summary>
    public static bool IsArrayOfExistentialMetatypes(TypeSpec typeSpec, string? moduleFilter, out string? protocolName)
    {
        protocolName = null;
        if (typeSpec is not NamedTypeSpec outer || !MarshallingHelpers.IsSwiftArray(outer))
            return false;
        if (outer.GenericParameters.Count != 1)
            return false;
        var element = outer.GenericParameters[0];
        if (element is not NamedTypeSpec namedElement || !namedElement.IsAny)
            return false;
        if (!WrapperValidation.IsMetatypeType(namedElement))
            return false;

        // The TypeSpecTokenizer treats '.' as a valid name character, so dotted qualified
        // metatype names arrive flat in Name (e.g., "SwiftBindingsTestLib.SearchableItem.Type").
        // Strip the trailing ".Type" to get the protocol's qualified name.
        var qualified = namedElement.Name;
        if (!qualified.EndsWith(".Type", StringComparison.Ordinal))
            return false;
        qualified = qualified.Substring(0, qualified.Length - ".Type".Length);
        if (!ConcreteSpecializationEngine.HasKnownHintConformers(qualified, moduleFilter))
            return false;
        protocolName = qualified;
        return true;
    }

    /// <summary>
    /// Returns true when the type is a supported container with existential elements that can
    /// be marshalled. Handles direct containers (Array, Dictionary, KeyPath family) and
    /// Optional-wrapped containers (Optional&lt;Array&lt;any P&gt;&gt;,
    /// Optional&lt;Dictionary&lt;K, any P&gt;&gt;, Optional&lt;KeyPath&lt;any P, V&gt;&gt;). Also
    /// handles direct Optional&lt;any P&gt; as a supported pattern. All existential elements are
    /// validated for TypeRecord availability, non-object public type, and ObjC filter parity.
    /// For KeyPath family containers, the Root (slot 0) must be a supported existential and the
    /// Value (slot 1, where present) must be non-existential and projectable.
    /// </summary>
    public bool IsContainerWithSupportedDirectExistential(TypeSpec typeSpec)
    {
        if (typeSpec is not NamedTypeSpec outerNamedType || !outerNamedType.ContainsGenericParameters)
            return false;

        // Optional wrapping: unwrap one layer and check if inner is a supported container
        if (MarshallingHelpers.IsSwiftOptional(outerNamedType) &&
            outerNamedType.GenericParameters.Count > 0)
        {
            var inner = outerNamedType.GenericParameters[0];
            // Optional<any P> — direct existential in optional
            if (_existentialHandler.IsExistential(inner))
                return IsValidExistentialForContainer(inner);
            // Optional<Array<any P>> or Optional<Dictionary<K, any P>>
            return IsContainerWithSupportedDirectExistential(inner);
        }

        // Array<any P> — element directly existential, OR Array<<nested supported container>>
        // (e.g. Array<Array<any P>>, Array<Dictionary<K, any P>>). The nested case recurses (audit
        // L229) but ONLY into genuine Array/Dictionary leaves (see IsNestedExistentialContainer):
        // TypeProjectionFactory builds a nested ArrayProjection whose every direction —
        // forward param (GetParameterElementConversion), forward/owned return
        // (GetReturnElementConversion / GetOwnedReturnElementConversion), and the protocol-receiver
        // getter/setter (which fall back to the projection's recursive conversions when the
        // single-level existential fast paths in ProtocolProxyEmitter.Receivers return null) —
        // threads the existential adoption down to the buried leaf. Real-world libs DO exercise this
        // (nested collections like [String: [String: any P]] and nested dictionary returns), so it is
        // covered by validate as well as the BindingTests owned-return LifetimeTracker probe +
        // reverse-dispatch/param round-trip fixtures.
        if (MarshallingHelpers.IsSwiftArray(outerNamedType) &&
            outerNamedType.GenericParameters.Count > 0)
        {
            var elementSpec = outerNamedType.GenericParameters[0];
            if (_existentialHandler.IsExistential(elementSpec))
                return IsValidExistentialForContainer(elementSpec);
            if (IsNestedExistentialContainer(elementSpec))
                return true;
        }

        // Dictionary<K, any P> — only VALUE position (GenericParameters[1]) may be existential.
        // Key position (GenericParameters[0]) is not allowed (Swift requires Hashable,
        // ExistentialContainer is not Hashable). Reject if key is also existential. The VALUE may
        // also be a nested supported container (e.g. Dictionary<K, Array<any P>>) — recurse, again
        // only into genuine Array/Dictionary leaves (see IsNestedExistentialContainer).
        if (MarshallingHelpers.IsSwiftDictionary(outerNamedType) &&
            outerNamedType.GenericParameters.Count > 1 &&
            !_existentialHandler.IsExistential(outerNamedType.GenericParameters[0]))
        {
            var valueSpec = outerNamedType.GenericParameters[1];
            if (_existentialHandler.IsExistential(valueSpec))
                return IsValidExistentialForContainer(valueSpec);
            if (IsNestedExistentialContainer(valueSpec))
                return true;
        }

        // KeyPath family (KeyPath, PartialKeyPath, WritableKeyPath, ReferenceWritableKeyPath) —
        // Root (slot 0) may be an existential. AnyKeyPath has arity 0 and is rejected here
        // because it has no Root slot to be existential. PartialKeyPath<Root> has arity 1.
        // KeyPath / WritableKeyPath / ReferenceWritableKeyPath have arity 2 (Root + Value).
        // Slot 1 (Value, where present) must not itself be existential, and must project to
        // a real C# type — otherwise the emitted KeyPath<Root, TValue> public signature
        // would not compile.
        if (TypeProjectionFactory.IsKeyPathFamily(outerNamedType.Name))
        {
            var arity = TypeProjectionFactory.GetKeyPathArity(outerNamedType.Name);
            if (arity != outerNamedType.GenericParameters.Count || arity < 1)
                return false;
            var rootSpec = outerNamedType.GenericParameters[0];
            if (!_existentialHandler.IsExistential(rootSpec))
                return false;
            if (!IsValidExistentialForContainer(rootSpec))
                return false;
            if (arity >= 2)
            {
                var valueSpec = outerNamedType.GenericParameters[1];
                if (_existentialHandler.IsExistential(valueSpec))
                    return false;
                // Minimal ProjectionContext is sufficient: Value is non-existential per the
                // gate above, and CurrentModuleName / GenericContext only affect existential
                // qualification (see ProjectExistential). This admission check has no parent
                // or method context to thread.
                var projector = new TypeProjectionFactory();
                var projection = projector.Project(valueSpec, new ProjectionContext
                {
                    TypeDatabase = _typeDatabase,
                    IsParameter = false,
                });
                if (projection is null)
                    return false;
            }
            return true;
        }

        // Result<Success, Failure> — either type argument may be existential, most commonly the Failure
        // arm `any Error` (the Lottie `Result<DotLottieFile, any Error>` shape). ResultProjection marshals
        // each arm through its OWN ITypeProjection, so admit when every existential arm is valid-for-container
        // AND every non-existential arm projects to a real C# type (else the emitted Result<TSuccess, TFailure>
        // public signature would not compile).
        if (MarshallingHelpers.IsSwiftResult(outerNamedType) &&
            outerNamedType.GenericParameters.Count == 2)
        {
            foreach (var arg in outerNamedType.GenericParameters)
            {
                if (_existentialHandler.IsExistential(arg))
                {
                    if (!IsValidExistentialForContainer(arg))
                        return false;
                }
                else
                {
                    // Minimal ProjectionContext is sufficient here: a non-existential arm's projectability
                    // does not depend on module/generic context (only existential qualification does — see
                    // ProjectExistential). Mirrors the KeyPath Value-slot admission check above.
                    var projector = new TypeProjectionFactory();
                    var projection = projector.Project(arg, new ProjectionContext
                    {
                        TypeDatabase = _typeDatabase,
                        IsParameter = false,
                    });
                    if (projection is null)
                        return false;
                }
            }
            return true;
        }

        return false;
    }

    /// <summary>
    /// The nested-container recursion admits a buried existential ONLY through genuine
    /// nested Array/Dictionary leaves — <c>Array&lt;Array&lt;any P&gt;&gt;</c>,
    /// <c>Array&lt;Dictionary&lt;K, any P&gt;&gt;</c>, <c>Dictionary&lt;K, Array&lt;any P&gt;&gt;</c>,
    /// <c>Dictionary&lt;K, Dictionary&lt;K2, any P&gt;&gt;</c>. It must NOT descend into an Optional-wrapped
    /// existential element (e.g. <c>Array&lt;Optional&lt;any P&gt;&gt;</c>): that lowers to the SAME
    /// <c>Array&lt;Optional&lt;existential&gt;&gt;</c> ABI shape as a variadic array-literal initializer
    /// (<c>ExpressibleByArrayLiteral</c>'s <c>init(arrayLiteral: Element...)</c> → <c>Array&lt;Element&gt;</c>),
    /// which the @_cdecl wrapper cannot forward — it would pass <c>[T]</c> where <c>T...</c> is required, and
    /// the variadic guards in ConstructorWrapperEmitter/MethodHandler key off <c>HasVariadicParameter</c>,
    /// which such an init does not carry, so an uncompilable wrapper would be emitted.
    /// The top-level Optional branch in <see cref="IsContainerWithSupportedDirectExistential"/> still admits an
    /// Optional OUTER container; only the element/value RECURSION is restricted here. (Optional-of-existential
    /// element support needs variadic-init handling that is out of scope; until then it stays unadmitted as at
    /// baseline.)
    /// </summary>
    private bool IsNestedExistentialContainer(TypeSpec spec)
        => spec is NamedTypeSpec named &&
           (MarshallingHelpers.IsSwiftArray(named) || MarshallingHelpers.IsSwiftDictionary(named)) &&
           IsContainerWithSupportedDirectExistential(named);

    /// <summary>
    /// Validates that an existential TypeSpec is supported for use inside a container:
    /// resolvable protocols, supported count (≤8), non-object public type, and ObjC filter parity.
    /// </summary>
    private bool IsValidExistentialForContainer(TypeSpec existentialTypeSpec)
    {
        var protocolList = _existentialHandler.ToProtocolListTypeSpec(existentialTypeSpec);
        if (protocolList == null)
            return false;
        // An Objective-C protocol the platform or companion binding projects as an interface
        // (`any NSCopying` → INSCopying): one object pointer per element, carried as the Handle.
        if (_existentialHandler.GetObjCNativeInterface(protocolList) != null)
            return true;
        if (!_existentialHandler.IsSupportedExistential(protocolList))
            return false;
        // Zero-witness existentials are intentionally supported via ExistentialContainer0 (Box/Unbox):
        // bare `Any` (0 protocols) AND marker-only compositions (`any Sendable`), which filter to zero
        // non-marker protocols. Both degrade to the `object` public surface, but that surface IS the
        // correct Box/Unbox marshalling type — not the unmarshallable-PAT/unknown-protocol `object`
        // rejected below. (`any Sendable`-valued dictionaries are the cross-library Nuke userInfo shape.)
        if (ExistentialHandler.IsZeroWitnessExistential(protocolList, _typeDatabase))
            return true;
        // Well-known stdlib existential (`any Error` → Swift.Foundation.AnyError): the projection
        // marshals it through the hand-rolled AnyError supplement type, independent of any emitted proxy
        // or Protocol TypeRecord (Swift.Error resolves via SwiftErrorStrategy, not a registered record),
        // so admit it directly here rather than depending on AllProtocolsHaveTypeRecords below.
        if (_existentialHandler.TryGetWellKnownProtocolType(protocolList, out _))
            return true;
        if (!_existentialHandler.AllProtocolsHaveTypeRecords(protocolList))
            return false;
        if (_existentialHandler.GetPublicExistentialType(protocolList) == "object")
            return false;
        // P1 fix: Mixed compositions where ObjC filtering drops protocols
        // would produce proxy/container size mismatch at runtime.
        // Mirrors ExistentialHandler.GetEffectiveProtocols (per-module ObjC-prefix gate).
        var filteredCount = protocolList.Protocols.Keys
            .Count(p => !TypeDatabaseExtensions.IsObjCExistentialBridgedProtocol(p));
        if (filteredCount != protocolList.Protocols.Count)
            return false;
        return true;
    }

    /// <summary>
    /// Tries to find the first existential type ARGUMENT carried by a bound-generic
    /// container — e.g. <c>Array&lt;any P&gt;</c>, <c>Optional&lt;any P&gt;</c>,
    /// <c>Dictionary&lt;K, any P&gt;</c>. Direct existential parameters
    /// (<c>any P</c>, <c>any P&lt;X&gt;</c>) are intentionally excluded: they are
    /// routed through <see cref="ExistentialHandler"/> with their own gates and
    /// projection through <see cref="ExistentialHandler"/> with proxy dispatch. If
    /// this method matched on the outer existential too, parameters of type
    /// <c>any P&lt;X&gt;</c> would short-circuit at the bound-generic-existential
    /// gate and never reach the constrained-existential lowering.
    /// </summary>
    /// <param name="typeSpec">The type specification to inspect.</param>
    /// <param name="existentialType">The first existential type argument encountered.</param>
    /// <returns><c>true</c> if a nested existential type argument was found; otherwise, <c>false</c>.</returns>
    public bool TryGetFirstExistentialTypeArgument(TypeSpec typeSpec, out string existentialType)
    {
        existentialType = string.Empty;
        // Direct existentials are not "bound-generic-with-existential-arg" — they're
        // existentials handled separately. Inner-position existentials (Array<any P>)
        // are still caught by the descent below because the recursive call uses
        // `TryGetExistentialInsideTypeArgs`.
        if (_existentialHandler.IsExistential(typeSpec))
            return false;

        return TryGetExistentialInsideTypeArgs(typeSpec, out existentialType);
    }

    /// <summary>
    /// Recursive helper: at every nested position, both direct existentials and
    /// existentials carried inside further generic args count as a hit.
    /// </summary>
    private bool TryGetExistentialInsideTypeArgs(TypeSpec typeSpec, out string existentialType)
    {
        if (_existentialHandler.IsExistential(typeSpec))
        {
            existentialType = typeSpec.ToString();
            return true;
        }

        switch (typeSpec)
        {
            case NamedTypeSpec namedTypeSpec:
                foreach (var genericParameter in namedTypeSpec.GenericParameters)
                {
                    if (TryGetExistentialInsideTypeArgs(genericParameter, out existentialType))
                    {
                        return true;
                    }
                }
                break;
            case TupleTypeSpec tupleTypeSpec:
                foreach (var element in tupleTypeSpec.Elements)
                {
                    if (TryGetExistentialInsideTypeArgs(element, out existentialType))
                    {
                        return true;
                    }
                }
                break;
            case ClosureTypeSpec closureTypeSpec:
                if (TryGetExistentialInsideTypeArgs(closureTypeSpec.Arguments, out existentialType))
                {
                    return true;
                }

                if (TryGetExistentialInsideTypeArgs(closureTypeSpec.ReturnType, out existentialType))
                {
                    return true;
                }
                break;
        }

        existentialType = string.Empty;
        return false;
    }

    /// <summary>
    /// True when <paramref name="arg"/> is a bound generic carrying an existential type argument
    /// that no container lane marshals (anything but <c>Array&lt;any P&gt;</c>,
    /// <c>Dictionary&lt;K, any P&gt;</c>, <c>Optional&lt;any P&gt;</c> and their nestings over a
    /// supported existential). The constructor path refuses such a parameter, and a default-trimmed
    /// overload that still passes one is refused the same way.
    /// </summary>
    public bool HasUnroutedExistentialArgument(ArgumentDecl arg, out string existentialType)
    {
        existentialType = string.Empty;
        if (!IsBoundGeneric(arg))
            return false;
        if (!TryGetFirstExistentialTypeArgument(arg.SwiftTypeSpec, out var found))
            return false;
        if (IsContainerWithSupportedDirectExistential(arg.SwiftTypeSpec))
            return false;
        existentialType = found;
        return true;
    }

    /// <summary>
    /// Tries to find the first existential type argument within a bound generic type
    /// that is NOT supported (i.e., has more than 8 protocols).
    /// Supported existentials (0-8 protocols) are skipped so they can be emitted as ExistentialContainer types.
    /// </summary>
    /// <param name="typeSpec">The type specification to inspect.</param>
    /// <param name="existentialType">The first unsupported existential type encountered.</param>
    /// <returns><c>true</c> if an unsupported existential type argument was found; otherwise, <c>false</c>.</returns>
    public bool TryGetFirstUnsupportedExistentialTypeArgument(TypeSpec typeSpec, out string existentialType)
    {
        if (_existentialHandler.IsExistential(typeSpec))
        {
            var protocolList = _existentialHandler.ToProtocolListTypeSpec(typeSpec);
            if (protocolList == null || !_existentialHandler.IsSupportedExistential(protocolList))
            {
                existentialType = typeSpec.ToString();
                return true;
            }
            existentialType = string.Empty;
            return false;
        }

        switch (typeSpec)
        {
            case NamedTypeSpec namedTypeSpec:
                foreach (var genericParameter in namedTypeSpec.GenericParameters)
                {
                    if (TryGetFirstUnsupportedExistentialTypeArgument(genericParameter, out existentialType))
                    {
                        return true;
                    }
                }
                break;
            case TupleTypeSpec tupleTypeSpec:
                foreach (var element in tupleTypeSpec.Elements)
                {
                    if (TryGetFirstUnsupportedExistentialTypeArgument(element, out existentialType))
                    {
                        return true;
                    }
                }
                break;
            case ClosureTypeSpec closureTypeSpec:
                if (TryGetFirstUnsupportedExistentialTypeArgument(closureTypeSpec.Arguments, out existentialType))
                {
                    return true;
                }

                if (TryGetFirstUnsupportedExistentialTypeArgument(closureTypeSpec.ReturnType, out existentialType))
                {
                    return true;
                }
                break;
        }

        existentialType = string.Empty;
        return false;
    }

    /// <summary>
    /// Tries to find the first bound generic argument that cannot satisfy emitted C# constraints.
    /// </summary>
    /// <param name="typeSpec">The type specification to inspect.</param>
    /// <param name="contextDecl">Declaration context used to resolve local type declarations.</param>
    /// <param name="details">Diagnostic details for the unsatisfied constraint.</param>
    /// <returns><c>true</c> if an unsatisfied constraint is found; otherwise, <c>false</c>.</returns>
    public bool TryGetFirstUnsatisfiedConstraint(TypeSpec typeSpec, BaseDecl? contextDecl, out string details)
    {
        details = string.Empty;

        var moduleDecl = contextDecl?.ModuleDecl;
        if (moduleDecl == null)
            return false;

        // Collect the parent type's generic parameters — these represent the constraints
        // actually emitted in C#. Methods from conditional extensions have additional
        // constraints in their genericSig that are NOT on the parent type, so a generic
        // type parameter (e.g., T0) only satisfies a bound generic constraint if the
        // parent type declares that constraint.
        var parentTypeGenericParams = contextDecl?.ParentDecl is TypeDecl parentType
            ? parentType.GenericParameters
            : null;

        // Extract method-level generic params for conditional extension constraint fallback.
        // When contextDecl is a MethodDecl, its GenericParameters include both parent-type
        // constraints AND conditional extension constraints. The fallback in
        // GenericTypeParamSatisfiesConstraint uses these to accept constraints that the
        // parent type doesn't declare but the extension does.
        var methodGenericParams = contextDecl is MethodDecl methodDecl
            ? methodDecl.GenericParameters
            : null;

        return TryGetFirstUnsatisfiedConstraint(typeSpec, moduleDecl, parentTypeGenericParams, methodGenericParams, out details);
    }

    /// <summary>
    /// Returns true when a named type is a generic declaration used without type arguments.
    /// Uses module-local declaration lookup first, then stdlib fallback names.
    /// </summary>
    public bool IsBareGenericUsage(TypeSpec typeSpec, ModuleDecl? moduleDecl)
    {
        if (typeSpec is not NamedTypeSpec namedTypeSpec)
            return false;

        if (namedTypeSpec.ContainsGenericParameters)
            return false;

        if (TypeSpecHelpers.IsGenericTypeParameter(namedTypeSpec.Name))
            return false;

        if (!namedTypeSpec.HasModule())
            return false;

        if (moduleDecl == null)
        {
            if (_typeDatabase.TryGetTypeRecord(namedTypeSpec, out var typeRecord) &&
                TypeDatabaseExtensions.IsBareGenericTypeName(typeRecord.CSharpTypeName.FullyQualifiedName))
            {
                return true;
            }

            return IsBareStdlibGeneric(namedTypeSpec);
        }

        var typeName = SwiftTypeName.FromTypeSpec(namedTypeSpec);
        var typeDecl = FindTypeDecl(moduleDecl, typeName);
        if (typeDecl != null)
            return typeDecl.IsGeneric;

        if (_typeDatabase.TryGetTypeRecord(namedTypeSpec, out var record) &&
            TypeDatabaseExtensions.IsBareGenericTypeName(record.CSharpTypeName.FullyQualifiedName))
        {
            return true;
        }

        return IsBareStdlibGeneric(namedTypeSpec);
    }

    /// <summary>
    /// Returns true when any nested type within the specification is a generic declaration
    /// used without type arguments.
    /// </summary>
    public bool HasBareGenericUsage(TypeSpec typeSpec, ModuleDecl? moduleDecl)
    {
        if (typeSpec is NamedTypeSpec namedTypeSpec)
        {
            if (IsBareGenericUsage(namedTypeSpec, moduleDecl))
                return true;

            foreach (var genericParameter in namedTypeSpec.GenericParameters)
            {
                if (HasBareGenericUsage(genericParameter, moduleDecl))
                    return true;
            }

            return false;
        }

        if (typeSpec is TupleTypeSpec tupleTypeSpec)
        {
            foreach (var element in tupleTypeSpec.Elements)
            {
                if (HasBareGenericUsage(element, moduleDecl))
                    return true;
            }

            return false;
        }

        if (typeSpec is ClosureTypeSpec closureTypeSpec)
        {
            return HasBareGenericUsage(closureTypeSpec.Arguments, moduleDecl) ||
                   HasBareGenericUsage(closureTypeSpec.ReturnType, moduleDecl);
        }

        return false;
    }

    /// <summary>
    /// Returns true when any concrete bound generic argument cannot satisfy C#'s implicit
    /// ISwiftObject constraint. Checks ObjC-bridged types, native-remapped types, and tuples
    /// — all blocked except inside Swift.Optional, which has no ISwiftObject constraint on T.
    /// Closures are NOT checked — they fall back to object via AnyType/ContainsPlaceholder,
    /// so the entire type becomes [UnsupportedSwiftType] object (compiles fine).
    /// </summary>
    public bool HasNonSwiftObjectGenericArg(TypeSpec typeSpec)
        => HasNonSwiftObjectGenericArg(typeSpec, isParameterPosition: false);

    /// <summary>
    /// Position-aware variant of <see cref="HasNonSwiftObjectGenericArg(TypeSpec)"/>.
    /// When <paramref name="isParameterPosition"/> is true, <c>Swift.Result</c> is NOT
    /// granted the ISwiftObject bypass — outbound Result marshalling is unsupported
    /// (<see cref="ResultProjection.GetParameterPlan"/> throws), and
    /// <c>SwiftResult.FromSuccess</c>/<c>FromFailure</c> produce C#-only instances whose
    /// <c>Payload</c> access throws. Return/property contexts retain the bypass.
    /// </summary>
    public bool HasNonSwiftObjectGenericArg(TypeSpec typeSpec, bool isParameterPosition)
    {
        if (typeSpec is not NamedTypeSpec namedTypeSpec || !namedTypeSpec.ContainsGenericParameters)
            return false;

        // ObjC-bridgeable containers (e.g., [URL], [String: URL], Set<URL>, [[URL]])
        // bypass the ISwiftObject check entirely — the whole container bridges to its ObjC
        // collection counterpart at the @_cdecl boundary, so SwiftArray<T>/SwiftDictionary<K,V>
        // are never created and ISwiftObject conformance is irrelevant.
        if (CdeclParamMapper.IsObjCBridgeableContainer(namedTypeSpec, _typeDatabase) ||
            CdeclParamMapper.IsOptionalObjCBridgeableContainer(namedTypeSpec, _typeDatabase))
            return false;

        // Containers with ObjC-bridged or native-remapped elements (e.g., [UIImage], [URL: UIColor])
        // bypass the ISwiftObject check. SwiftArray/SwiftDictionary/SwiftSet have no ISwiftObject
        // constraint on their type parameters, and the projection system handles element-to-IntPtr
        // mapping. This is separate from IsObjCBridgeableContainer which also changes the @_cdecl
        // marshalling strategy — this bypass only relaxes the constraint check. It relaxes it for
        // the Objective-C arguments alone: every sibling argument still answers to this gate, so a
        // `[UIImage: Result<Int, E>]` parameter is refused like any other Result parameter.
        if (IsUnconstrainedContainerWithProjectableElements(namedTypeSpec))
            return HasNonSwiftObjectSiblingArg(namedTypeSpec, isParameterPosition);

        // Measurement<UnitType> — non-frozen generic struct with ObjC-bridged unit args.
        // The C# Measurement<T> class has no ISwiftObject constraint on T (it uses VWT-backed
        // storage and resolves unit metadata via the ObjC runtime). Bypass the check so members
        // with Measurement parameters/returns are not skipped.
        if (namedTypeSpec.Name == "Foundation.Measurement")
            return false;

        // ManagedSettings.Token<Kind> — non-frozen generic struct used as typed identifier.
        // The marker type args (Application, ActivityCategory, WebDomain) are phantom types
        // that don't implement ISwiftObject. Bypass so FamilyControls token properties are emitted.
        if (namedTypeSpec.Name == "ManagedSettings.Token")
            return false;

        // Swift.Optional (SwiftOptional<T>) and Swift.Result (SwiftResult<TSuccess, TFailure>)
        // have no ISwiftObject constraint on their type parameters, so tuples (incl. empty tuple
        // = Void) and ObjC-bridged types are valid generic args; their projections
        // (OptionalProjection / ResultProjection) handle marshalling. All other emitted generics
        // have 'where T : ISwiftObject', making ValueTuple args a CS0311 error.
        bool outerIsOptional = namedTypeSpec.Name == "Swift.Optional";
        bool outerIsResult = namedTypeSpec.Name == "Swift.Result";

        // Result is RETURN/property-only, and this gate is the authoritative enforcer of that
        // invariant: drop any member carrying a Result argument so it never reaches emission.
        // ResultProjection.GetParameterPlan unconditionally throws (SwiftResult.FromSuccess/
        // FromFailure yields a C#-only instance with no native payload to synthesise outbound), but
        // emission never reaches GetParameterPlan for a Result parameter: the bound-generic fast
        // path (EmitBoundGenericArguments) treats Result like Array/Dictionary/Set and pins
        // value.Payload, emitting a wrapper that COMPILES yet mis-marshals at runtime (the pinned
        // handle is meaningless for a C#-constructed Result). The per-arm checks below only reject a
        // Result whose arm is itself non-ISwiftObject, so this explicit guard is what actually holds
        // the return-only invariant across every arm shape (existential `any Error`, concrete
        // class/enum success payloads, etc.). Return position keeps the bypass (resultBypassApplies).
        if (outerIsResult && isParameterPosition)
            return true;

        bool resultBypassApplies = outerIsResult && !isParameterPosition;
        bool outerBypassesISwiftObject = outerIsOptional || resultBypassApplies;

        foreach (var genericParam in namedTypeSpec.GenericParameters)
        {
            // Swift.Void (named) maps to SwiftVoid, which doesn't implement ISwiftObject
            if (!outerBypassesISwiftObject && genericParam is NamedTypeSpec { Name: "Swift.Void" })
                return true;

            // All tuples (including empty tuple = Void) don't implement ISwiftObject
            if (!outerBypassesISwiftObject && genericParam is TupleTypeSpec)
                return true;

            // B5: Optional/Result tuple with existential element — check tuple elements for unresolvable existentials
            if (outerBypassesISwiftObject && genericParam is TupleTypeSpec optTuple && !optTuple.IsEmptyTuple)
            {
                foreach (var element in optTuple.Elements)
                {
                    if (_existentialHandler.IsExistential(element))
                    {
                        var protocolList = _existentialHandler.ToProtocolListTypeSpec(element);
                        if (protocolList == null || !_existentialHandler.IsSupportedExistential(protocolList))
                            return true;
                        var publicType = _existentialHandler.GetPublicExistentialType(protocolList);
                        if (publicType == "object")
                            return true;
                    }
                }
            }

            // ObjC-bridged (UIImage) and native-remapped (Foundation.URL → NSUrl) types don't implement
            // ISwiftObject — blocked in constrained generics. But SwiftOptional<T> and SwiftResult<.,.>
            // have no constraint, so Optional<URL>, Optional<UIImage>, Result<UIImage, E> etc.
            // are valid (projection factory handles marshalling).
            if (!outerBypassesISwiftObject && genericParam is NamedTypeSpec namedArg && (IsObjCBridgedType(namedArg) || IsNonSwiftObjectMappedType(namedArg)))
                return true;

            if (HasNonSwiftObjectGenericArg(genericParam, isParameterPosition))
                return true;
        }

        return false;
    }

    /// <summary>
    /// True iff <paramref name="spec"/> carries a <c>Swift.Result</c> anywhere this detector walks:
    /// the spec itself, or recursively any named type's generic arguments (stdlib value containers
    /// Array/Optional/Dictionary/Set, and user generics alike) and any tuple element. Result is
    /// read/return only: a C#-constructed <c>SwiftResult</c> (FromSuccess/FromFailure) has no native
    /// payload to marshal outbound, so a <em>write-in</em> slot carrying a Result — a property setter
    /// value, a subscript index, or a subscript setter newValue — must drop its member rather than
    /// emit a wrapper that pins a meaningless <c>value.Payload</c>.
    ///
    /// The walk is deliberately broad and fail-safe: the targeted defect is the bound-generic
    /// value-decompose path (a value container synthesises each element outbound), and over-matching
    /// a Result nested in some other named generic only DROPS a member gracefully — strictly better
    /// than risking broken outbound marshalling by under-matching. It does NOT descend into closure
    /// signatures (<see cref="ClosureTypeSpec"/>): a closure-typed slot marshals through the closure
    /// thunk path, not this value-pin path, and Result inside a closure signature was never admitted
    /// by the Result-container change this guards.
    ///
    /// This is the accessor-path counterpart to the parameter-direction Result drop in
    /// <see cref="HasNonSwiftObjectGenericArg(TypeSpec, bool)"/>. Accessors deliberately bypass that
    /// gate (so the handler's existential bypass/bridge logic can run), so they need this narrow
    /// Result-only check; reusing the broad non-ISwiftObject predicate here would over-drop
    /// legitimate existential setters (e.g. <c>[any Describable]</c>).
    /// </summary>
    public bool ContainsResultArgument(TypeSpec spec)
    {
        switch (spec)
        {
            case NamedTypeSpec named:
                if (named.Name == "Swift.Result")
                    return true;
                foreach (var arg in named.GenericParameters)
                {
                    if (ContainsResultArgument(arg))
                        return true;
                }
                return false;
            case TupleTypeSpec tuple:
                foreach (var element in tuple.Elements)
                {
                    if (ContainsResultArgument(element))
                        return true;
                }
                return false;
            default:
                return false;
        }
    }

    /// <summary>
    /// Helper method to convert a Swift <see cref="NamedTypeSpec"/> into its corresponding C# type name.
    /// </summary>
    /// <param name="namedTypeSpec">The named type specification.</param>
    /// <returns>The C# type name string.</returns>
    private string TranslateBoundGenericTypeToCSharp(NamedTypeSpec namedTypeSpec) =>
        TranslateBoundGenericTypeToCSharp(namedTypeSpec, GenericContext.Empty, moduleDecl: null);

    /// <summary>
    /// Helper method to convert a Swift <see cref="NamedTypeSpec"/> into its corresponding C# type name,
    /// using a generic context to resolve type parameters within generic arguments.
    /// </summary>
    private string TranslateBoundGenericTypeToCSharp(NamedTypeSpec namedTypeSpec, GenericContext genericContext)
        => TranslateBoundGenericTypeToCSharp(namedTypeSpec, genericContext, moduleDecl: null);

    /// <summary>
    /// Helper method to convert a Swift <see cref="NamedTypeSpec"/> into its corresponding C# type name,
    /// using declaration context to qualify nested generic owners when needed.
    /// </summary>
    private string TranslateBoundGenericTypeToCSharp(
        NamedTypeSpec namedTypeSpec,
        GenericContext genericContext,
        ModuleDecl? moduleDecl,
        TypeDecl? parentTypeDecl = null)
    {
        if (namedTypeSpec.Name == "Swift.Void")
            return "Swift.SwiftVoid";

        // Check if this named type is itself a generic type parameter.
        // Trust the context resolution over the IsGenericTypeParameter shape check:
        // Apple framework ABI JSON emits sugared parameter names ("SignedType", "Element")
        // directly as typespec names instead of the τ_0_0 form. When BuildGenericContextFrom…
        // has stored the sugared name as a context key, TryResolve is the authoritative
        // signal that the typespec is a generic parameter in the current scope.
        if (namedTypeSpec.GenericParameters.Count == 0 && namedTypeSpec.InnerType == null &&
            genericContext.TryResolve(namedTypeSpec.Name, out var resolvedName))
        {
            return resolvedName;
        }

        // Bound-generic SIMD aliases collapse to a non-generic managed type
        // (e.g. Swift.SIMD3<Swift.Float> → System.Numerics.Vector3). The resolved record IS the
        // final C# type — don't append the bound-generic's type arguments, which would produce
        // invalid syntax like `System.Numerics.Vector3<float>` on a non-generic typealias. Shared
        // with the closure/tuple translators via BoundGenericTranslation.
        if (BoundGenericTranslation.TryResolveSimdAliasCSharp(_typeDatabase, namedTypeSpec, out var aliasCSharp))
        {
            return aliasCSharp;
        }

        var typeReference = _typeDatabase.GetTypeRecordOrAnyType(namedTypeSpec);

        // If the type falls back to AnyType or is IntPtr (pointer types), don't append generic parameters
        // since these are not generic types in C# and adding <T1, T2> would be invalid C#
        // Pointer types like UnsafeMutablePointer<T> resolve to IntPtr which doesn't support generics
        if (typeReference == TypeDatabaseExtensions.AnyType ||
            typeReference == TypeDatabaseExtensions.IntPtrType)
        {
            return typeReference.CSharpTypeName.FullyQualifiedName;
        }

        List<string> translatedGenericParameters = new();
        bool isStdlibContainer = s_stdlibGenerics.Contains(namedTypeSpec.Name);
        for (int genericIndex = 0; genericIndex < namedTypeSpec.GenericParameters.Count; genericIndex++)
        {
            var genericParameter = namedTypeSpec.GenericParameters[genericIndex];
            // Zero-witness existentials (bare `Any`, marker-only `any Sendable`) inside stdlib containers
            // use ExistentialContainer0 — the correct ABI type for [String: Any], [Any], [K: any Sendable].
            // Both share the 0-witness-table container, so the raw element type must match the bare-Any
            // Box/Unbox the projection emits. For user-defined generics, they stay as AnyType to avoid
            // ISwiftObject constraint violations.
            if (isStdlibContainer &&
                _existentialHandler.IsExistential(genericParameter))
            {
                var protocolList = _existentialHandler.ToProtocolListTypeSpec(genericParameter);
                if (protocolList != null && ExistentialHandler.IsZeroWitnessExistential(protocolList, _typeDatabase))
                {
                    translatedGenericParameters.Add("Swift.Runtime.ExistentialContainer0");
                    continue;
                }
            }

            // ObjC-bridged class types (UIView, NSURLSessionTask) in stdlib containers
            // map to IntPtr — the raw pointer representation. The projection system handles
            // element conversion (GetNSObject<T> for return, .Handle for parameter).
            // In a collection's slot (a Dictionary key or value, a Set or Array element) it carries
            // its Swift type's identity instead (see ObjectKeyIdentity): a collection over IntPtr is
            // one over Swift.Int, holding its elements unretained and hashing by address.
            // ModuleHandler records the identity from the same predicates.
            if (isStdlibContainer &&
                genericParameter is NamedTypeSpec namedGenericParam &&
                IsObjectPointerContainerArgument(namedGenericParam))
            {
                translatedGenericParameters.Add(IsObjectCarrierSlot(namedTypeSpec.Name, genericIndex)
                    ? ObjectKeyIdentity.For(namedGenericParam)!.CarrierType
                    : "IntPtr");
                continue;
            }

            // An optional object reference in a collection's slot is one pointer, null for nil, which
            // Swift's storage retains like any element: it carries the optional type's identity too,
            // not SwiftOptional<IntPtr> (an Optional<Int>, whose stride is not the element's).
            if (isStdlibContainer &&
                IsObjectCarrierSlot(namedTypeSpec.Name, genericIndex) &&
                genericParameter is NamedTypeSpec optionalSlotArgument &&
                OptionalObjectCarrierIdentity(optionalSlotArgument) is { } optionalIdentity)
            {
                translatedGenericParameters.Add(optionalIdentity.CarrierType);
                continue;
            }

            translatedGenericParameters.Add(TranslateTypeSpecToCSharp(genericParameter, genericContext, moduleDecl, parentTypeDecl));
        }

        var (typeName, outerArgsPlaced) = QualifyNestedGenericOwners(
            typeReference.CSharpTypeName.FullyQualifiedName, namedTypeSpec, genericContext, moduleDecl,
            translatedGenericParameters, parentTypeDecl);

        // For nested-type references encoded via InnerType chain (e.g., the parser's output
        // for `VerificationOutcome<String>.Failure`: outer NamedTypeSpec carries the generic
        // args, InnerType points at the non-generic leaf), the outer args belong to the outer
        // segment of the dotted FQN. QualifyNestedGenericOwners places them there (and places any
        // args carried by the InnerType chain on their own segments — the doubly-generic
        // Outer<X>.Inner<Y> case, Step 1b); appending the outer args again at the end would
        // mis-place them on the leaf (producing "Outer.Inner<T>" instead of "Outer<T>.Inner").
        if (namedTypeSpec.InnerType != null && outerArgsPlaced)
            return typeName;

        return typeName +
               (translatedGenericParameters.Count > 0
                    ? $"<{string.Join(", ", translatedGenericParameters)}>"
                    : "");
    }

    /// <summary>
    /// Translates any TypeSpec to its C# equivalent.
    /// Handles NamedTypeSpec, ClosureTypeSpec, TupleTypeSpec, and ProtocolListTypeSpec (existentials).
    /// </summary>
    /// <param name="typeSpec">The type specification to translate.</param>
    /// <returns>The C# type name string.</returns>
    /// <exception cref="NotSupportedException">
    /// Thrown when the type specification is not supported.
    /// </exception>
    private string TranslateTypeSpecToCSharp(TypeSpec typeSpec) =>
        TranslateTypeSpecToCSharp(typeSpec, GenericContext.Empty, moduleDecl: null);

    /// <summary>
    /// Translates any TypeSpec to its C# equivalent, using a generic context to resolve type parameters.
    /// </summary>
    private string TranslateTypeSpecToCSharp(TypeSpec typeSpec, GenericContext genericContext, ModuleDecl? moduleDecl,
        TypeDecl? parentTypeDecl = null)
    {
        // Handle existential types (including bare 'Any' with 0 protocols and 'any Protocol' syntax).
        // For fully supported existentials (resolvable, known protocols, non-object), return
        // ExistentialContainer{N} — the correct ABI type for containers like
        // SwiftDictionary<SwiftString, ExistentialContainer1>.
        // For unsupported/unresolvable existentials, return AnyType (blocked by B6 gate anyway).
        if (_existentialHandler.IsExistential(typeSpec))
        {
            var protocolList = _existentialHandler.ToProtocolListTypeSpec(typeSpec);
            // A well-known existential (`any Error`) projects as its own runtime type, as it does
            // as a direct parameter or return and as a closure's type argument: a consumer handed
            // the raw one-protocol container for a Result's failure has nothing to read it with.
            if (protocolList != null &&
                _existentialHandler.TryGetWellKnownProtocolType(protocolList, out var wellKnownType))
            {
                return wellKnownType;
            }
            if (protocolList != null &&
                _existentialHandler.IsSupportedExistential(protocolList) &&
                _existentialHandler.AllProtocolsHaveTypeRecords(protocolList) &&
                _existentialHandler.GetPublicExistentialType(protocolList) != "object")
            {
                return _existentialHandler.GetCSharpExistentialType(protocolList);
            }
            return TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName;
        }

        // Check if the type is a generic type parameter before other dispatch.
        // Trust the context as the authoritative signal (see TranslateBoundGenericTypeToCSharp
        // for why the IsGenericTypeParameter shape check is insufficient for Apple-framework ABIs).
        if (typeSpec is NamedTypeSpec namedSpec &&
            namedSpec.GenericParameters.Count == 0 && namedSpec.InnerType == null &&
            genericContext.TryResolve(namedSpec.Name, out var csName))
        {
            return csName;
        }

        return typeSpec switch
        {
            NamedTypeSpec { Name: "Swift.Void" } => "Swift.SwiftVoid",
            NamedTypeSpec namedTypeSpec => TranslateBoundGenericTypeToCSharp(namedTypeSpec, genericContext, moduleDecl, parentTypeDecl),
            ClosureTypeSpec closureTypeSpec => TranslateClosureTypeToCSharp(closureTypeSpec),
            TupleTypeSpec { IsEmptyTuple: true } => "Swift.SwiftVoid",
            TupleTypeSpec tupleTypeSpec => _tupleHandler.GetCSharpTupleType(tupleTypeSpec,
                ts => TranslateTypeSpecToCSharp(ts, genericContext, moduleDecl, parentTypeDecl)),
            // Associated type references (e.g., Self.Element inside Array<Self.Element>).
            // Try to resolve via ConformanceGraph when parent type context is available.
            AssociatedTypeReferenceSpec assocRef when
                _conformanceGraph != null && parentTypeDecl != null &&
                IsParentSelfReference(assocRef, parentTypeDecl) =>
                ResolveAssociatedTypeViaGraph(assocRef, parentTypeDecl, genericContext, moduleDecl),
            AssociatedTypeReferenceSpec => TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName,
            ProtocolListTypeSpec => TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName,
            _ => throw new NotSupportedException(
                $"Type spec {typeSpec.GetType().Name} ({typeSpec}) is not supported as a generic parameter")
        };
    }

    /// <summary>
    /// Checks whether the associated type reference's base type refers to the parent type's Self
    /// (type-level generic params at depth 0), not method-level generic params (depth > 0).
    /// </summary>
    private static bool IsParentSelfReference(AssociatedTypeReferenceSpec assocRef, TypeDecl parentTypeDecl)
    {
        var baseType = assocRef.BaseType;
        if (baseType == "Self")
            return true;

        // τ_D_I format: depth D, index I. Type-level params have depth 0.
        if (baseType.StartsWith("τ_", StringComparison.Ordinal))
        {
            var parts = baseType.Substring(2).Split('_');
            if (parts.Length >= 2 && int.TryParse(parts[0], out var depth))
            {
                // Depth 0 = type-level generic params (Self in protocol context)
                // Depth > 0 = method-level generic params — skip graph resolution
                return depth == 0;
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves an associated type reference by iterating the parent type's conformances
    /// and querying the ConformanceGraph for each protocol until a match is found.
    /// When multiple protocols resolve the same associated type name to different concrete
    /// types, falls back to AnyType to avoid silently picking the wrong witness.
    /// </summary>
    private string ResolveAssociatedTypeViaGraph(AssociatedTypeReferenceSpec assocRef,
        TypeDecl parentTypeDecl, GenericContext genericContext, ModuleDecl? moduleDecl)
    {
        var conformingTypeName = parentTypeDecl.SwiftTypeName.ModuleQualifiedName;
        var conformances = GetConformances(parentTypeDecl);

        TypeSpec? firstMatch = null;

        foreach (var conformance in conformances)
        {
            if (_conformanceGraph!.TryResolve(
                conformingTypeName,
                conformance.Protocol.ModuleQualifiedName,
                assocRef.AssociatedTypeName,
                out var resolved) && resolved != null)
            {
                // Chained references (AssociatedTypeReferenceSpec) can't be resolved further
                if (resolved is AssociatedTypeReferenceSpec)
                    continue;

                if (firstMatch == null)
                {
                    firstMatch = resolved;
                }
                else if (firstMatch.ToString() != resolved.ToString())
                {
                    // Ambiguity: two protocols map the same associated type name to
                    // different concrete types. Fall back to AnyType rather than
                    // silently picking one that could produce a valid-but-wrong signature.
                    return TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName;
                }
            }
        }

        if (firstMatch != null)
        {
            return TranslateTypeSpecToCSharp(firstMatch, genericContext, moduleDecl, parentTypeDecl);
        }

        return TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName;
    }

    /// <summary>
    /// Gets conformances from a TypeDecl, handling the fact that Conformances is defined
    /// on ClassDecl/StructDecl/EnumDecl, not on the base TypeDecl.
    /// </summary>
    private static IReadOnlyList<TypeConformance> GetConformances(TypeDecl typeDecl) => typeDecl switch
    {
        ClassDecl classDecl => classDecl.Conformances,
        StructDecl structDecl => structDecl.Conformances,
        EnumDecl enumDecl => enumDecl.Conformances,
        _ => Array.Empty<TypeConformance>(),
    };

    private (string name, bool outerArgsPlaced) QualifyNestedGenericOwners(
        string fullyQualifiedTypeName,
        NamedTypeSpec namedTypeSpec,
        GenericContext genericContext,
        ModuleDecl? moduleDecl,
        List<string> translatedOwnArgs,
        TypeDecl? parentTypeDecl)
    {
        if (!namedTypeSpec.HasModule())
            return (fullyQualifiedTypeName, false);

        var typeDecl = moduleDecl == null ? null : FindTypeDecl(moduleDecl, SwiftTypeName.FromTypeSpec(namedTypeSpec));
        if (typeDecl == null)
        {
            // No declaration chain to walk (a caller without module context, or an outer declared
            // in another module). A nested reference still carries its own structure: the InnerType
            // chain says which segment each argument list belongs to, and the type database gives
            // each segment's C# name, so the arguments never land after the leaf.
            if (namedTypeSpec.InnerType != null &&
                BoundGenericTranslation.TryTranslateNestedInBoundGeneric(_typeDatabase, namedTypeSpec,
                    arg => TranslateTypeSpecToCSharp(arg, genericContext, moduleDecl, parentTypeDecl),
                    out var nestedName, translatedOwnArgs))
            {
                return (nestedName, true);
            }
            return (fullyQualifiedTypeName, false);
        }

        var typeChain = GetTypeDeclChain(typeDecl);
        if (typeChain.Count <= 1)
            return (fullyQualifiedTypeName, false);

        var segments = fullyQualifiedTypeName.Split('.');
        if (segments.Length < typeChain.Count)
            return (fullyQualifiedTypeName, false);

        var firstTypeSegment = segments.Length - typeChain.Count;

        // Step 1: when the typespec carries its own translated args (e.g., the outer segment of
        // "VerificationOutcome<T>.Failure"), place them on the OUTERMOST generic ancestor whose
        // declared param count matches. This is the fix for the nested-type-on-generic-outer
        // reference shape — ABI parser encodes outer args on the OUTER NamedTypeSpec with an
        // InnerType chain for the leaf, so the args must land on an outer segment not the leaf.
        var outerArgsPlaced = false;
        if (namedTypeSpec.InnerType != null && translatedOwnArgs.Count > 0)
        {
            for (var i = 0; i < typeChain.Count - 1; i++)
            {
                var ownerType = typeChain[i];
                if (!ownerType.IsGeneric)
                    continue;
                if (ownerType.GenericParameters.Count != translatedOwnArgs.Count)
                    continue;

                segments[firstTypeSegment + i] = $"{segments[firstTypeSegment + i]}<{string.Join(", ", translatedOwnArgs)}>";
                outerArgsPlaced = true;
                break;
            }
        }

        // Step 1b: place generic args carried by the InnerType chain on their own segments. A
        // doubly-generic nested type (e.g. Outer<Int>.Inner<String>) encodes the inner args on
        // namedTypeSpec.InnerType.GenericParameters — the outer loop in the caller only translates
        // the OUTER's args (namedTypeSpec.GenericParameters), so without this the leaf renders bare
        // (Outer<nint>.Inner) and Roslyn rejects it with CS0305 ("requires N type arguments"). The
        // InnerType chain aligns positionally with the type-decl chain below the outer: link k maps
        // to typeChain[1 + k] and segment[firstTypeSegment + 1 + k]. Translate here (while segments
        // are still bare) rather than after qualification — re-splitting an already-qualified name
        // on '.' would break on dotted args like Outer<Module.Foo>.
        var innerLink = namedTypeSpec.InnerType;
        for (var i = 1; i < typeChain.Count && innerLink != null; i++, innerLink = innerLink.InnerType)
        {
            if (innerLink.GenericParameters.Count == 0)
                continue;
            // Skip a segment already qualified (defensive; inner segments are untouched by Step 1).
            if (segments[firstTypeSegment + i].EndsWith('>'))
                continue;
            var innerArgs = new List<string>(innerLink.GenericParameters.Count);
            foreach (var innerArg in innerLink.GenericParameters)
                innerArgs.Add(TranslateTypeSpecToCSharp(innerArg, genericContext, moduleDecl, parentTypeDecl));
            segments[firstTypeSegment + i] = $"{segments[firstTypeSegment + i]}<{string.Join(", ", innerArgs)}>";
        }

        // Step 2: for remaining generic ancestors without args yet, fall back to context-based
        // resolution. Preserves the flat-name path (typespec FQN has all segments in one Name,
        // no InnerType) where the args come from the caller's GenericContext.
        if (!genericContext.IsEmpty)
        {
            for (var i = 0; i < typeChain.Count - 1; i++)
            {
                var ownerType = typeChain[i];
                if (!ownerType.IsGeneric)
                    continue;
                // Skip segments already qualified by Step 1 (avoid double-placement).
                if (segments[firstTypeSegment + i].EndsWith('>'))
                    continue;

                var ownerArgs = ResolveTypeDeclGenericArguments(ownerType, genericContext);
                if (ownerArgs.Count != ownerType.GenericParameters.Count || ownerArgs.Count == 0)
                    continue;

                segments[firstTypeSegment + i] = $"{segments[firstTypeSegment + i]}<{string.Join(", ", ownerArgs)}>";
            }
        }

        return (string.Join(".", segments), outerArgsPlaced);
    }

    private static List<TypeDecl> GetTypeDeclChain(TypeDecl typeDecl)
    {
        var chain = new List<TypeDecl>();
        for (BaseDecl? current = typeDecl; current is TypeDecl currentType; current = currentType.ParentDecl)
        {
            chain.Add(currentType);
        }
        chain.Reverse();
        return chain;
    }

    private static List<string> ResolveTypeDeclGenericArguments(TypeDecl typeDecl, GenericContext genericContext)
    {
        var args = new List<string>();
        foreach (var genericParam in typeDecl.GenericParameters)
        {
            if (!genericContext.TryResolve(genericParam.TypeName, out var resolvedArg))
                return new List<string>();

            args.Add(resolvedArg);
        }

        return args;
    }

    /// <summary>
    /// Translates a closure type spec to its C# delegate type.
    /// Falls back to object for unsupported closures.
    /// </summary>
    /// <param name="closureTypeSpec">The closure type specification.</param>
    /// <returns>The C# delegate type name.</returns>
    private string TranslateClosureTypeToCSharp(ClosureTypeSpec closureTypeSpec)
    {
        // Check if the closure is supported
        if (!_closureHandler.IsSupportedClosure(closureTypeSpec))
        {
            // For unsupported closures (async, throwing, etc.), fall back to object
            // This allows the binding to compile, though the closure won't be directly usable
            return "object";
        }

        return _closureHandler.GetCSharpDelegateType(closureTypeSpec);
    }

    /// <summary>
    /// Gets the buffer type name used for marshalling the specified bound generic argument.
    /// </summary>
    /// <param name="argumentDecl">The argument declaration.</param>
    /// <returns>The buffer type name.</returns>
    /// <exception cref="NotSupportedException">
    /// Thrown if the argument is not a bound generic type.
    /// </exception>
    public string GetBufferType(ArgumentDecl argumentDecl)
    {
        if (!IsBoundGeneric(argumentDecl))
            throw new NotSupportedException(
                $"Attempted to get buffer type for a non-bound generic argument {argumentDecl.Name}");
        var namedTypeSpec = (NamedTypeSpec)argumentDecl.SwiftTypeSpec;

        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName(namedTypeSpec.Name);
        if (s_bufferTypeMap.TryGetValue(swiftTypeName, out var bufferType))
            return bufferType;

        // Fallback when no mapping is available.
        // Use IntPtr (safe opaque pointer) instead of AnyType (managed type → CS8500 warnings)
        return "IntPtr";
    }

    private bool TryGetFirstUnsatisfiedConstraint(TypeSpec typeSpec, ModuleDecl moduleDecl,
        IReadOnlyList<GenericArgumentDecl>? parentTypeGenericParams,
        IReadOnlyList<GenericArgumentDecl>? methodGenericParams, out string details)
    {
        details = string.Empty;

        switch (typeSpec)
        {
            case NamedTypeSpec namedTypeSpec:
                // ObjC-bridgeable containers (e.g., [URL], [String: URL], Set<URL>, [[URL]])
                // bypass constraint validation entirely — the whole container bridges to its ObjC
                // collection counterpart (NSArray/NSDictionary/NSSet) at the @_cdecl boundary,
                // so we never create SwiftArray<T>/SwiftDictionary<K,V> and ISwiftObject is irrelevant.
                if (CdeclParamMapper.IsObjCBridgeableContainer(namedTypeSpec, _typeDatabase) ||
                    CdeclParamMapper.IsOptionalObjCBridgeableContainer(namedTypeSpec, _typeDatabase))
                    return false;

                if (namedTypeSpec.ContainsGenericParameters &&
                    TryValidateGenericTypeConstraints(namedTypeSpec, moduleDecl, parentTypeGenericParams, methodGenericParams, out details))
                {
                    return true;
                }

                foreach (var genericParameter in namedTypeSpec.GenericParameters)
                {
                    if (TryGetFirstUnsatisfiedConstraint(genericParameter, moduleDecl, parentTypeGenericParams, methodGenericParams, out details))
                        return true;
                }
                return false;

            case TupleTypeSpec tupleTypeSpec:
                foreach (var element in tupleTypeSpec.Elements)
                {
                    if (TryGetFirstUnsatisfiedConstraint(element, moduleDecl, parentTypeGenericParams, methodGenericParams, out details))
                        return true;
                }
                return false;

            case ClosureTypeSpec closureTypeSpec:
                if (TryGetFirstUnsatisfiedConstraint(closureTypeSpec.Arguments, moduleDecl, parentTypeGenericParams, methodGenericParams, out details))
                    return true;
                return TryGetFirstUnsatisfiedConstraint(closureTypeSpec.ReturnType, moduleDecl, parentTypeGenericParams, methodGenericParams, out details);

            default:
                return false;
        }
    }

    private bool TryValidateGenericTypeConstraints(NamedTypeSpec boundGenericType, ModuleDecl moduleDecl,
        IReadOnlyList<GenericArgumentDecl>? parentTypeGenericParams,
        IReadOnlyList<GenericArgumentDecl>? methodGenericParams, out string details)
    {
        details = string.Empty;

        if (!boundGenericType.HasModule())
            return false;

        var genericTypeName = SwiftTypeName.FromTypeSpec(boundGenericType);
        var genericTypeDecl = FindTypeDecl(moduleDecl, genericTypeName);
        if (genericTypeDecl == null || !genericTypeDecl.IsGeneric)
            return false;

        var count = Math.Min(genericTypeDecl.GenericParameters.Count, boundGenericType.GenericParameters.Count);
        for (var i = 0; i < count; i++)
        {
            var parameterConstraint = genericTypeDecl.GenericParameters[i];
            var typeArgument = boundGenericType.GenericParameters[i];

            foreach (var conformance in parameterConstraint.GenericConformances)
            {
                if (conformance.Kind != ConformanceKind.Protocol)
                    continue;

                if (ShouldSkipConstraint(conformance.ConformanceTarget, typeArgument, parentTypeGenericParams, methodGenericParams))
                    continue;

                if (SatisfiesConstraint(typeArgument, conformance.ConformanceTarget, moduleDecl, parentTypeGenericParams, methodGenericParams)
                    && !ConformanceUnreachableInCSharp(typeArgument, conformance.ConformanceTarget, moduleDecl))
                    continue;

                details = $"Type argument '{typeArgument}' does not satisfy constraint '{conformance.ConformanceTarget.ModuleQualifiedName}' on '{boundGenericType.NameWithoutModule}'.";
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Detects the Swift-extension-on-foreign-type pattern that <see cref="SatisfiesConstraint"/>
    /// cannot reject by itself: the current module owns an <c>extension</c> on a type from a
    /// different module that adds protocol conformance (e.g.
    /// <c>extension Foundation.Data: DataTransformable</c>). Swift permits this freely; C#
    /// does not — you cannot post-hoc add an interface implementation to a type declared in
    /// another assembly. The bound type <c>Backend&lt;Foundation.Data&gt;</c> is emitted with
    /// the C# constraint <c>where T : IDataTransformable</c> on the Apple-supplement
    /// <c>Foundation.Data</c>, which does not implement that interface, producing CS0315.
    ///
    /// Returns true when (a) the type argument lives in a different Swift module than the
    /// bound generic's emitting module, AND (b) the local TypeDecl carrying the conformance
    /// evidence is itself an extension (Kind=Struct/Class/Enum with no own primary declaration
    /// in the type argument's source module). Pragmatic detection: if the typeArgument's
    /// Swift module differs from the emitting module, the conformance has to come from a
    /// local extension — and that extension is unreachable in the C# projection.
    /// </summary>
    private bool ConformanceUnreachableInCSharp(TypeSpec typeArgument, SwiftTypeName protocolConstraint, ModuleDecl moduleDecl)
    {
        if (typeArgument is not NamedTypeSpec namedTypeArgument || !namedTypeArgument.HasModule())
            return false;

        // Generic parameter — propagates through the surrounding `where` clause; not subject
        // to this filter.
        if (TypeSpecHelpers.IsGenericTypeParameter(namedTypeArgument))
            return false;

        // Class-bound constraints (`<T : SomeClass>`) flow through C# inheritance, not
        // interface implementation — `IsSubclassOfViaTypeDatabase` and the local
        // SuperclassNames walk in SatisfiesConstraint already verify them correctly.
        // The "extension on foreign type" problem is interface-implementation-shaped
        // (you can't post-hoc add an interface to a type in another assembly), so it
        // doesn't apply to class subtyping at all. Without this gate, a valid binding
        // site like `Box<PDFKit.PDFView>` for `Box<T: UIKit.UIView>` emitted from a
        // third module would be rejected — PDFKit ≠ emittingModule and UIKit ≠ PDFKit
        // triggers the module-difference heuristic even though the inheritance chain
        // is reachable in C#.
        if (_typeDatabase.TryGetTypeRecord(protocolConstraint, out var constraintRecord) &&
            constraintRecord.Kind != TypeRecordKind.Protocol)
            return false;

        var typeArgumentName = SwiftTypeName.FromTypeSpec(namedTypeArgument);

        // Self-conformance (typeArgument == protocolConstraint) and stdlib well-knowns
        // resolve to real C#-visible relationships — keep them.
        if (typeArgumentName == protocolConstraint)
            return false;
        if (_conformanceOracle.HasStdlibConformance(typeArgumentName, protocolConstraint))
            return false;

        // The "extension on foreign type" shape: the typeArgument's home module differs from
        // the module currently being emitted. Any conformance evidence we found inside
        // moduleDecl can only have come from a Swift extension on a foreign type — which the
        // C# side projects via the foreign module's existing static class and cannot retrofit
        // an interface onto.
        var emittingModule = moduleDecl.Name;
        if (string.IsNullOrEmpty(typeArgumentName.Module) || typeArgumentName.Module == emittingModule)
            return false;

        // Constraint protocol owned by the foreign module too → conformance must already
        // exist in that module's projection. Only Swift extensions inside the emitting
        // module produce the unreachable shape.
        if (protocolConstraint.Module == typeArgumentName.Module)
            return false;

        return true;
    }

    /// <summary>
    /// Decides whether a protocol-conformance constraint on a generic parameter should be
    /// skipped at bound-generic validation time. Sendable and constraints from unsupported
    /// modules (e.g. SwiftUI) are always skipped — they aren't modeled in C# at all.
    ///
    /// For PAT / Self-requirement / method-Self protocols, the skip is conditional on the
    /// type argument. When the argument is itself a generic parameter visible in scope
    /// (parent type or method generics), the constraint propagates through the surrounding
    /// C# `where` clause and bound-time validation has nothing to verify — skip. When the
    /// argument is a CONCRETE type (e.g. <c>Backend&lt;Swift.Foundation.Data&gt;</c>),
    /// the C# constraint emitted on the bound type's declaration (<c>where T : IDataTransformable</c>)
    /// still needs to be satisfied at the binding site, and a foreign supplement type with
    /// no local conformance evidence will fail <c>CS0315</c>. Letting the skip fire here
    /// silently emitted bound generics whose constraints could never be satisfied. Falling
    /// through to <see cref="SatisfiesConstraint"/> for concrete arguments fail-closes
    /// correctly — the member is dropped from the binding instead of emitting unbuildable code.
    /// </summary>
    private bool ShouldSkipConstraint(SwiftTypeName protocolType, TypeSpec typeArgument,
        IReadOnlyList<GenericArgumentDecl>? parentTypeGenericParams,
        IReadOnlyList<GenericArgumentDecl>? methodGenericParams)
    {
        if (protocolType.Name == "Sendable")
            return true;

        if (ValidationRuleSet.IsUnsupportedConstraintModule(protocolType.Module))
            return true;

        if (_typeDatabase.TryGetTypeRecord(protocolType, out var protocolRecord) &&
            protocolRecord.Kind == TypeRecordKind.Protocol &&
            (protocolRecord.Flags.HasFlag(TypeRecordFlags.HasAssociatedTypes) ||
             protocolRecord.Flags.HasFlag(TypeRecordFlags.HasSelfRequirement) ||
             protocolRecord.Flags.HasFlag(TypeRecordFlags.HasMethodSelfTypeParams)))
        {
            // Generic-param argument → constraint flows through the C# `where` clause
            // of the enclosing type/method. Concrete argument → must verify conformance.
            return TypeSpecHelpers.IsGenericTypeParameter(typeArgument)
                || IsDeclaredGenericParam(typeArgument, parentTypeGenericParams)
                || IsDeclaredGenericParam(typeArgument, methodGenericParams);
        }

        return false;
    }

    private bool SatisfiesConstraint(TypeSpec typeArgument, SwiftTypeName protocolConstraint, ModuleDecl moduleDecl,
        IReadOnlyList<GenericArgumentDecl>? parentTypeGenericParams,
        IReadOnlyList<GenericArgumentDecl>? methodGenericParams = null)
    {
        if (TypeSpecHelpers.IsGenericTypeParameter(typeArgument)
            || IsDeclaredGenericParam(typeArgument, parentTypeGenericParams)
            || IsDeclaredGenericParam(typeArgument, methodGenericParams))
        {
            // A generic type parameter (e.g., τ_0_0 / T0 or a sugared multi-char name like
            // 'MusicItemType' that matches a parent/method generic parameter declaration)
            // satisfies a constraint if:
            // 1. The parent type's generic declaration includes that constraint, OR
            // 2. The method's generic parameters include a conditional extension constraint
            //    for that protocol (and the protocol is emittable — no associated types or Self).
            return GenericTypeParamSatisfiesConstraint(typeArgument, protocolConstraint, parentTypeGenericParams, moduleDecl, methodGenericParams);
        }

        if (typeArgument is not NamedTypeSpec namedTypeArgument || !namedTypeArgument.HasModule())
            return false;

        var typeArgumentName = SwiftTypeName.FromTypeSpec(namedTypeArgument);

        // Concrete type argument. Delegate the "does T satisfy C" decision to the single
        // conformance oracle, which consolidates self-conformance, the committed stdlib fact
        // table, stripped foreign conformances, class-subtyping walks, and transitive protocol
        // inheritance behind one fail-closed {Yes, No, Unknown} answer. Only Yes emits; both No
        // (Swift never promised the conformance) and Unknown (genuinely unprovable) fail closed.
        _typeDatabase.TryGetTypeRecord(protocolConstraint, out var constraintRecord);
        var typeArgumentDecl = FindTypeDecl(moduleDecl, typeArgumentName);
        return _conformanceOracle.ConcreteConforms(
            typeArgumentName, protocolConstraint, constraintRecord, typeArgumentDecl, moduleDecl)
            == ConformanceResult.Yes;
    }


    /// <summary>
    /// Checks whether a TypeSpec references a generic parameter declared by the supplied list.
    /// Matches by <see cref="NamedTypeSpec.Name"/> against <see cref="GenericArgumentDecl.TypeName"/>.
    /// This catches multi-character sugared names (e.g. Swift-source names like 'MusicItemType')
    /// that <see cref="TypeSpecHelpers.IsGenericTypeParameter(string)"/> cannot detect by shape alone.
    /// </summary>
    private static bool IsDeclaredGenericParam(TypeSpec typeArgument, IReadOnlyList<GenericArgumentDecl>? declaredParams)
    {
        if (declaredParams == null || declaredParams.Count == 0)
            return false;

        if (typeArgument is not NamedTypeSpec named)
            return false;

        if (named.GenericParameters.Count != 0 || named.InnerType != null)
            return false;

        var name = named.Name;
        if (string.IsNullOrEmpty(name))
            return false;

        foreach (var param in declaredParams)
        {
            if (param.TypeName == name || param.SugaredTypeName == name)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Checks whether a generic-type-parameter type argument provably satisfies a protocol
    /// constraint. Fail-closed (Finding 20): the conformance is accepted only when an
    /// emittable C# <c>where</c> clause guarantees it.
    ///
    /// The parameter is resolved against its declaring scope: if it is a parent-type generic
    /// parameter, the decision rests solely on the parent's declared constraints (a method-level
    /// <c>where</c> on a parent parameter is illegal — CS0699 — so conditional extension
    /// constraints are rejected); if it is a method-level generic parameter, the method's own
    /// constraints decide. A generic parameter that belongs to neither scope carries no
    /// emittable constraint and is rejected, rather than emitting a binding that references an
    /// unconstrained type parameter.
    /// </summary>
    private bool GenericTypeParamSatisfiesConstraint(
        TypeSpec typeArgument, SwiftTypeName protocolConstraint,
        IReadOnlyList<GenericArgumentDecl>? parentTypeGenericParams,
        ModuleDecl? moduleDecl = null,
        IReadOnlyList<GenericArgumentDecl>? methodGenericParams = null)
    {
        var paramName = typeArgument is NamedTypeSpec namedArg ? namedArg.Name : typeArgument.ToString();

        // A generic parameter's conformance is provable only when an emittable C# `where`
        // clause guarantees it. This local checks whether a declared generic parameter
        // carries the required protocol, directly or via protocol inheritance — the same
        // basis the parent and method scopes share.
        bool ParamCarriesConstraint(GenericArgumentDecl param)
        {
            foreach (var conformance in param.GenericConformances)
            {
                if (conformance.Kind != ConformanceKind.Protocol)
                    continue;

                // Direct match.
                if (conformance.ConformanceTarget == protocolConstraint)
                    return true;

                // Inherited match: the declared protocol inherits from the required one
                // (e.g. T: ChildProtocol satisfies T: ParentProtocol).
                if (moduleDecl != null &&
                    _conformanceOracle.ProtocolInheritsFrom(conformance.ConformanceTarget, protocolConstraint, moduleDecl))
                    return true;
            }

            return false;
        }

        // 1) Is the type argument a generic parameter of the *parent* type? Match on both
        //    TypeName (ABI internal, e.g. τ_0_0) and SugaredTypeName (source-level name,
        //    e.g. 'MusicItemType') since a type-argument reference may use either form
        //    depending on the ABI capture.
        var parentParam = parentTypeGenericParams?.FirstOrDefault(
            p => p.TypeName == paramName || p.SugaredTypeName == paramName);
        if (parentParam != null)
        {
            // The parameter belongs to the parent type, so C# can only honor the constraints
            // the parent type itself declares on it. A method-level `where` on a parent type
            // parameter is illegal (CS0699), so conditional extension constraints
            // (e.g. `extension Table<T> where T: FetchableRecord`) — which surface on the
            // method's generic parameters but not on the parent — are correctly rejected here.
            return ParamCarriesConstraint(parentParam);
        }

        // 2) Not a parent parameter — is it a *method-level* generic parameter (including a
        //    free function's own generics)? Those carry an emittable `where` clause on the
        //    generated method, so the constraint is provable when the method declares it.
        var methodParam = methodGenericParams?.FirstOrDefault(
            p => p.TypeName == paramName || p.SugaredTypeName == paramName);
        if (methodParam != null)
            return ParamCarriesConstraint(methodParam);

        // 3) The type argument is a generic parameter that belongs to NO emittable scope —
        //    neither the parent type nor any method-level generics. There is no `where`
        //    clause we can attach, so the conformance is genuinely unprovable. Fail closed:
        //    drop the member rather than emit a binding that references an unconstrained
        //    type parameter. (This path previously returned true — the fail-open that
        //    Finding 20 targets.)
        return false;
    }

    /// <summary>
    /// Delegates to <see cref="MethodValidationGates.IsProtocolAvailableForConstraint(SwiftTypeName, ITypeDatabase)"/>
    /// so the constraint-emission filter has a single source of truth. Used here to gate
    /// <em>conditional</em> extension constraints — a method-level constraint that doesn't
    /// appear on the parent type's generic parameters.
    /// </summary>
    private bool IsProtocolEmittableForConditionalConstraint(SwiftTypeName protocolTypeName)
        => MethodValidationGates.IsProtocolAvailableForConstraint(protocolTypeName, _typeDatabase);

    /// <summary>
    /// True when <paramref name="typeSpec"/>, as a stdlib container's type argument, crosses as one
    /// Objective-C object pointer (an ObjC class or a string-backed ObjC key type).
    /// </summary>
    /// <remarks>
    /// A bound generic Objective-C class (<c>NSCache&lt;NSString, NSUUID&gt;</c>) is one object pointer
    /// too: its Swift generic arguments are erased in Objective-C and in .NET, and its identity is
    /// spelled with them (<see cref="ObjectKeyIdentity.For"/>).
    /// </remarks>
    internal bool IsObjectPointerContainerArgument(NamedTypeSpec typeSpec)
        => (!typeSpec.ContainsGenericParameters || IsBoundGenericObjCClass(typeSpec))
            && IsObjCBridgedType(typeSpec) && !IsNonSwiftObjectMappedType(typeSpec);

    /// <summary>
    /// True for a bound generic Objective-C class the type database records
    /// (<c>Foundation.NSCache&lt;Foundation.NSString, Foundation.NSUUID&gt;</c>) whose every argument
    /// has a module-qualified Swift name.
    /// </summary>
    internal bool IsBoundGenericObjCClass(NamedTypeSpec typeSpec)
        => typeSpec.ContainsGenericParameters && typeSpec.InnerType == null && typeSpec.HasModule()
            && !s_stdlibGenerics.Contains(typeSpec.Name)
            && _typeDatabase.TryGetTypeRecord(typeSpec, out var record)
            && record.Kind == TypeRecordKind.Class && record.Flags.HasFlag(TypeRecordFlags.ObjCBridged)
            && ObjectKeyIdentity.For(typeSpec) is not null;

    /// <summary>
    /// The identity an optional collection slot argument (<c>Swift.Optional&lt;T&gt;</c>) carries, or
    /// <c>null</c> when <c>T</c> is not one object reference: an Objective-C object
    /// (<see cref="IsObjectPointerContainerArgument"/>) or a Swift class (NSObject-rooted or not, bound generic or not), in
    /// any slot. In a hashed slot the carrier is registered from <c>Set&lt;Optional&lt;T&gt;&gt;</c>, whose
    /// metadata holds <c>Optional&lt;T&gt;</c>'s <c>Hashable</c> conformance. TypeProjectionFactory's
    /// collection slots apply the same rule.
    /// </summary>
    internal ObjectKeyIdentity? OptionalObjectCarrierIdentity(NamedTypeSpec argument)
    {
        if (argument is not { Name: "Swift.Optional", GenericParameters.Count: 1, InnerType: null } ||
            argument.GenericParameters[0] is not NamedTypeSpec inner)
            return null;
        if (!IsObjectPointerContainerArgument(inner) && !IsSwiftClassSlotArgument(inner))
            return null;
        return ObjectKeyIdentity.For(argument);
    }

    /// <summary>
    /// The Swift class (NSObject-rooted or not) a hashed slot argument names, as the raw translator
    /// spells it (its wrapper), or <c>null</c> for any other argument. The module initializer
    /// registers its <c>Hashable</c> witness table for the wrapper (<see cref="HashedSwiftClass"/>).
    /// </summary>
    internal HashedSwiftClass? HashedSwiftClassArgument(NamedTypeSpec typeSpec)
        => IsSwiftClassSlotArgument(typeSpec) && SwiftClassWrapperSpelling(typeSpec) is { } wrapperType
            ? HashedSwiftClass.For(typeSpec, wrapperType)
            : null;

    /// <summary>
    /// A Swift class (NSObject-rooted or not) as a collection slot argument: a non-generic class, or a
    /// bound generic one (<c>Box&lt;Swift.String&gt;</c>) whose every argument has a module-qualified
    /// Swift name and a C# spelling. A bound generic class is a type of its own: its metadata and its
    /// <c>Hashable</c> conformance (a conditional one included) are those of the instantiation, which
    /// the wrapper spells as Swift does and the binding spells as the raw translator does.
    /// </summary>
    private bool IsSwiftClassSlotArgument(NamedTypeSpec typeSpec)
        => typeSpec.HasModule() && typeSpec.InnerType == null
            && (!typeSpec.ContainsGenericParameters
                || (!s_stdlibGenerics.Contains(typeSpec.Name) && ObjectKeyIdentity.For(typeSpec) is not null
                    && SwiftClassWrapperSpelling(typeSpec) is not null))
            && _typeDatabase.TryGetTypeRecord(typeSpec, out var record)
            && record.Kind == TypeRecordKind.Class && record.NativeTypeName == null
            && !record.Flags.HasFlag(TypeRecordFlags.ObjCBridged);

    /// <summary>
    /// The C# wrapper a Swift class slot argument is carried as: the class's wrapper, closed over its
    /// arguments as the raw translator spells them for a bound generic class
    /// (<c>Module.Box&lt;Swift.SwiftString&gt;</c>), or <c>null</c> when an argument has no C# spelling.
    /// </summary>
    private string? SwiftClassWrapperSpelling(NamedTypeSpec typeSpec)
    {
        if (!_typeDatabase.TryGetTypeRecord(typeSpec, out var record))
            return null;
        if (!typeSpec.ContainsGenericParameters)
            return record.CSharpTypeName.FullyQualifiedName;
        string spelled;
        try
        {
            spelled = TranslateBoundGenericTypeToCSharp(typeSpec, GenericContext.Empty);
        }
        catch (NotSupportedException)
        {
            return null;
        }
        return spelled.Contains(TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName, StringComparison.Ordinal)
            ? null
            : spelled;
    }

    /// <summary>True for the hashed type argument of a stdlib container: a Dictionary's key, a Set's element.</summary>
    internal static bool IsHashedContainerSlot(string containerName, int genericIndex)
        => genericIndex == 0 && (containerName == "Swift.Dictionary" || containerName == "Swift.Set");

    /// <summary>True for an unhashed element type argument of a stdlib collection: an Array's element, a Dictionary's value.</summary>
    internal static bool IsCollectionValueSlot(string containerName, int genericIndex)
        => (genericIndex == 0 && containerName == "Swift.Array") || (genericIndex == 1 && containerName == "Swift.Dictionary");

    /// <summary>
    /// True when an object-pointer type argument (<see cref="IsObjectPointerContainerArgument"/>, or an
    /// optional of one, <see cref="OptionalObjectCarrierIdentity"/>) in this slot crosses as its
    /// <see cref="ObjectKeyIdentity"/> carrier: every hashed slot, every array element and every
    /// dictionary value.
    /// </summary>
    internal static bool IsObjectCarrierSlot(string containerName, int genericIndex)
        => IsHashedContainerSlot(containerName, genericIndex) || IsCollectionValueSlot(containerName, genericIndex);

    private bool IsObjCBridgedType(NamedTypeSpec typeSpec)
    {
        if (!typeSpec.HasModule())
            return false;

        if (_typeDatabase.TryGetTypeRecord(typeSpec, out var record))
            return record.Flags.HasFlag(TypeRecordFlags.ObjCBridged);

        return TypeDatabaseExtensions.IsObjCModuleType(typeSpec);
    }

    /// <summary>
    /// Returns true when a type maps to a .NET type that doesn't implement ISwiftObject.
    /// Catches NativeTypeName mappings (e.g., Foundation.URL → NSUrl) and non-Swift module types
    /// mapped to System.* namespace (e.g., Foundation.Date → System.DateTimeOffset, Foundation.UUID → System.Guid).
    /// Swift module types like Swift.Bool → System.Boolean are excluded — they're primitives
    /// handled by special marshalling paths and never appear in bound generic constraints.
    /// </summary>
    private bool IsNonSwiftObjectMappedType(NamedTypeSpec typeSpec)
    {
        if (!typeSpec.HasModule())
            return false;

        // Foundation.Data implements ISwiftObject at runtime — don't block from generics
        if (typeSpec.Name == "Foundation.Data")
            return false;

        if (_typeDatabase.TryGetTypeRecord(typeSpec, out var record))
        {
            if (record.NativeTypeName != null)
                return true;

            // C3: Non-Swift module types mapped to System.* (e.g., Foundation.Date → DateTimeOffset)
            // don't implement ISwiftObject. Exclude Swift module types (Swift.Bool → System.Boolean,
            // Swift.Int → System.Int32) which are primitives handled by special marshalling paths.
            if (record.CSharpTypeName.Namespace == "System")
            {
                var module = typeSpec.Name.Split('.')[0];
                if (module != "Swift")
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// For a container <see cref="IsUnconstrainedContainerWithProjectableElements"/> admits: true when
    /// an argument other than the Objective-C ones it admits the container for (an Objective-C class,
    /// the optional of a bound generic Objective-C class, an unconstrained <c>Any</c>) is refused by
    /// <see cref="HasNonSwiftObjectGenericArg(TypeSpec, bool)"/>. The bypass exists for those
    /// arguments; every other argument is projected by its own rules and must be bindable on its own.
    /// </summary>
    private bool HasNonSwiftObjectSiblingArg(NamedTypeSpec typeSpec, bool isParameterPosition)
    {
        var target = typeSpec;
        if (target.Name == "Swift.Optional" && target.GenericParameters.Count == 1 &&
            target.GenericParameters[0] is NamedTypeSpec inner)
            target = inner;

        foreach (var param in target.GenericParameters)
        {
            if (param is ProtocolListTypeSpec { IsOpaque: false } protocolList && protocolList.Protocols.Count == 0)
                continue;
            if (param is NamedTypeSpec namedParam)
            {
                if (IsObjCBridgedType(namedParam) && !IsNonSwiftObjectMappedType(namedParam))
                    continue;
                if (namedParam is { Name: "Swift.Optional", GenericParameters.Count: 1 }
                    && namedParam.GenericParameters[0] is NamedTypeSpec wrapped
                    && IsBoundGenericObjCClass(wrapped) && IsObjectPointerContainerArgument(wrapped))
                    continue;
            }
            if (HasNonSwiftObjectGenericArg(param, isParameterPosition))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns true when a type is a container (Array/Dictionary/Set, optionally wrapped in Optional)
    /// whose element types that would fail the ISwiftObject check are all ObjC-bridged class types
    /// (UIImage → IntPtr). The TranslateBoundGenericTypeToCSharp method maps these to IntPtr, or to
    /// the key's SwiftObjectKey carrier in a Dictionary key or Set element slot, and the projection
    /// system handles element conversion (GetNSObject for return, .Handle for param).
    /// Native-remapped types (Foundation.URL → NSUrl, Foundation.Date → DateTimeOffset) are NOT
    /// included because they need different marshalling that the container path doesn't support.
    /// </summary>
    private bool IsUnconstrainedContainerWithProjectableElements(NamedTypeSpec typeSpec)
    {
        var target = typeSpec;
        // Unwrap one level of Optional
        if (target.Name == "Swift.Optional" && target.GenericParameters.Count == 1 &&
            target.GenericParameters[0] is NamedTypeSpec inner)
            target = inner;

        if (target.Name != "Swift.Array" && target.Name != "Swift.Dictionary" && target.Name != "Swift.Set")
            return false;

        // At least one element must be ObjC-bridged for the bypass to be meaningful
        bool hasObjCBridgedElement = false;

        foreach (var param in target.GenericParameters)
        {
            // Unconstrained `Any` — parsed as an empty protocol composition, not a NamedTypeSpec.
            // SwiftDictionary/SwiftArray/SwiftSet put no ISwiftObject constraint on their type
            // parameters and the existential element already marshals on its own (`[String: Any]`
            // binds today), so an `Any` slot must not veto the bypass for its sibling element.
            // Constrained existentials (`any Foo`) are deliberately NOT covered — their element
            // conversion goes through the proxy path, which the container fast path does not run.
            if (param is ProtocolListTypeSpec { IsOpaque: false } protocolList && protocolList.Protocols.Count == 0)
                continue;

            if (param is not NamedTypeSpec namedParam)
                return false;

            // ObjC-bridged class types project to IntPtr
            if (IsObjCBridgedType(namedParam) && !IsNonSwiftObjectMappedType(namedParam))
            {
                hasObjCBridgedElement = true;
                continue;
            }

            // The optional of a bound generic Objective-C class ([NSCache<NSString, NSUUID>?]) projects
            // as the optional of the class's .NET type, carried by its own object key
            // (TypeProjectionFactory.ProjectCollectionSlot): its Swift generic arguments never reach C#.
            if (namedParam is { Name: "Swift.Optional", GenericParameters.Count: 1 }
                && namedParam.GenericParameters[0] is NamedTypeSpec wrapped
                && IsBoundGenericObjCClass(wrapped) && IsObjectPointerContainerArgument(wrapped))
            {
                hasObjCBridgedElement = true;
                continue;
            }

            // Normal types that implement ISwiftObject are fine in containers
            // (they wouldn't trigger the non-ISwiftObject check on their own)
            if (!IsObjCBridgedType(namedParam) && !IsNonSwiftObjectMappedType(namedParam))
                continue;

            // Recurse into nested containers (e.g., [[UIImage]])
            if (namedParam.ContainsGenericParameters && IsUnconstrainedContainerWithProjectableElements(namedParam))
            {
                hasObjCBridgedElement = true;
                continue;
            }

            // Native-remapped or other non-ISwiftObject types without projections — block
            return false;
        }
        return hasObjCBridgedElement;
    }

    // Swift value types < 8 bytes whose Optional<T> fits within IntPtr (8 bytes).
    // Optional<T> = T + discriminant byte for value types. Only types < 8 bytes are safe.
    // Types ≥ 8 bytes (Int, String, URL, non-frozen structs, etc.) produce Optionals > 8 bytes.
    //
    // Also exposed via SmallOptionalInnerTypes for OptionalMarshalClassifier consistency.
    private static readonly HashSet<string> s_smallOptionalInnerTypes = new(StringComparer.Ordinal)
    {
        "Swift.Bool",       // 1 byte  → Optional = 2 bytes
        "Swift.Int8",       // 1 byte  → Optional = 2 bytes
        "Swift.UInt8",      // 1 byte  → Optional = 2 bytes
        "Swift.Int16",      // 2 bytes → Optional = 3 bytes
        "Swift.UInt16",     // 2 bytes → Optional = 3 bytes
        "Swift.Int32",      // 4 bytes → Optional = 5 bytes
        "Swift.UInt32",     // 4 bytes → Optional = 5 bytes
        "Swift.Float",      // 4 bytes → Optional = 5 bytes
    };

    /// <summary>
    /// Public accessor for the small-optional inner types set, used by
    /// <see cref="OptionalMarshalClassifier"/> to keep strategy classification in sync.
    /// </summary>
    public static IReadOnlyCollection<string> SmallOptionalInnerTypes => s_smallOptionalInnerTypes;

    /// <summary>
    /// Returns true if typeSpec is Optional&lt;T&gt; where T's size makes the Optional too large
    /// for IntPtr (8 bytes) to hold without truncation. This includes all value types ≥ 8 bytes
    /// (Int, String, URL, non-frozen structs, etc.). Only reference types (classes, ObjC-bridged)
    /// and small primitives (&lt; 8 bytes) produce Optionals that fit in IntPtr.
    /// </summary>
    public bool IsLargeOptionalParam(TypeSpec typeSpec)
    {
        if (typeSpec is not NamedTypeSpec namedType || namedType.Name != "Swift.Optional")
            return false;
        var innerElement = namedType.GenericParameters.FirstOrDefault();
        if (innerElement is not NamedTypeSpec innerNamed)
            return false;

        // Reference types (classes, ObjC-bridged) → Optional is pointer-sized → NOT large.
        if (CdeclParamMapper.IsOptionalWithReferenceInner(typeSpec, _typeDatabase))
            return false;

        // Optional containers whose leaves bridge to Objective-C cross every established
        // @_cdecl wrapper as one nullable NSArray/NSDictionary/NSSet pointer. Treating that
        // transport as a large Swift Optional makes the managed side add an out buffer while
        // the Swift wrapper returns the nullable pointer directly. Besides disagreeing on
        // arity, the accessor helper then promises IntPtr but returns a
        // SwiftOptional<SwiftArray<...>> carrier (CS0029). This is a transport-size query, so
        // answer from the selected bridged carrier rather than the native container spelling.
        if (CdeclParamMapper.IsOptionalObjCBridgeableContainer(typeSpec, _typeDatabase))
            return false;

        // Protocol existentials → Optional uses nullable pointer ABI → NOT large.
        // ExistentialContainer is large but the P/Invoke marshals it as IntPtr.
        // Note: For PARAMETERS passed to @_cdecl wrappers, Optional<Protocol> still needs
        // DangerousGetHandle — this is handled separately via IsLargeOptionalProtocolParam().
        if (_typeDatabase.TryGetTypeRecord(innerNamed, out var innerRecord) &&
            innerRecord.Kind == TypeRecordKind.Protocol)
            return false;
        // Also check for unresolved protocol existentials (not in TypeDatabase but in ProtocolList form).
        if (CdeclParamMapper.IsProtocolExistentialType(typeSpec, _typeDatabase))
            return false;

        // Small value types (< 8 bytes) → Optional fits in IntPtr → NOT large.
        if (s_smallOptionalInnerTypes.Contains(innerNamed.Name))
            return false;

        // Everything else (Int, String, URL, non-frozen structs, enums, etc.) → large.
        // The previous approach used a hardcoded "known large" list that missed types like
        // Foundation.URL (~40 bytes), causing buffer truncation → SIGSEGV on NativeAOT.
        return true;
    }

    /// <summary>
    /// Returns true if any non-return parameter is a large Optional.
    /// </summary>
    public bool HasLargeOptionalParams(MethodDecl methodDecl)
    {
        return methodDecl.CSSignature.Skip(1)
            .Any(p => IsLargeOptionalParam(p.SwiftTypeSpec) || IsLargeOptionalProtocolParam(p.SwiftTypeSpec));
    }

    /// <summary>
    /// Returns true if the method's return type is a large Optional (Optional&lt;T&gt; where T ≥ 8B).
    /// Async methods and constructors are excluded — async returns go through heap-allocated callbacks,
    /// and constructors return Self (not Optional) in normal path.
    /// </summary>
    public bool IsLargeOptionalReturn(MethodDecl methodDecl)
    {
        if (methodDecl.IsAsync || methodDecl.IsConstructor)
            return false;
        var returnType = methodDecl.CSSignature.FirstOrDefault();
        return returnType != null && IsLargeOptionalParam(returnType.SwiftTypeSpec);
    }

    /// <summary>
    /// Returns true if typeSpec is Optional&lt;Protocol&gt; — an Optional wrapping a protocol existential.
    /// These are excluded from <see cref="IsLargeOptionalParam"/> (returns false) because the return
    /// type path uses ExistentialContainer1 projection. But for PARAMETERS passed to @_cdecl wrappers,
    /// the SwiftOptional buffer contains the full Optional&lt;ExistentialContainer&gt; (40+ bytes on arm64),
    /// so the C# side must pass the buffer ADDRESS (DangerousGetHandle), not a truncated
    /// PayloadBuffer&lt;IntPtr&gt;.Buffer (8 bytes). This method detects that case.
    /// </summary>
    public bool IsLargeOptionalProtocolParam(TypeSpec typeSpec)
    {
        if (typeSpec is not NamedTypeSpec namedType || namedType.Name != "Swift.Optional")
            return false;
        var innerElement = namedType.GenericParameters.FirstOrDefault();

        // @objc protocol existentials are a single 8-byte object pointer — never "large". They
        // marshal through the regular @_cdecl path as a nullable class pointer (OptionalClassPointer),
        // NOT the @_silgen_name _optbuf by-value buffer this method would otherwise force.
        if (ExistentialHandler.IsObjCProtocolExistentialSpec(typeSpec, _typeDatabase))
            return false;

        // Check TypeDatabase for protocol kind (NamedTypeSpec inner types only).
        if (innerElement is NamedTypeSpec innerNamed &&
            _typeDatabase.TryGetTypeRecord(innerNamed, out var innerRecord) &&
            innerRecord.Kind == TypeRecordKind.Protocol)
            return true;

        // Check for protocol existentials including ProtocolListTypeSpec (any P & Q)
        // and other non-NamedTypeSpec forms. IsProtocolExistentialType handles both
        // Optional<ProtocolListTypeSpec> and Optional<NamedTypeSpec> protocol forms.
        if (CdeclParamMapper.IsProtocolExistentialType(typeSpec, _typeDatabase))
            return true;

        return false;
    }

    private static bool IsBareStdlibGeneric(NamedTypeSpec typeSpec) => s_stdlibGenerics.Contains(typeSpec.Name);

    private static TypeDecl? FindTypeDecl(ModuleDecl moduleDecl, SwiftTypeName swiftTypeName)
    {
        foreach (var type in moduleDecl.Types)
        {
            var found = FindTypeDeclRecursive(type, swiftTypeName);
            if (found != null)
                return found;
        }

        foreach (var protocol in moduleDecl.Protocols)
        {
            var found = FindTypeDeclRecursive(protocol, swiftTypeName);
            if (found != null)
                return found;
        }

        return null;
    }

    private static TypeDecl? FindTypeDeclRecursive(TypeDecl typeDecl, SwiftTypeName swiftTypeName)
    {
        if (typeDecl.SwiftTypeName == swiftTypeName)
            return typeDecl;

        foreach (var nestedType in typeDecl.Types)
        {
            var found = FindTypeDeclRecursive(nestedType, swiftTypeName);
            if (found != null)
                return found;
        }

        return null;
    }
}
