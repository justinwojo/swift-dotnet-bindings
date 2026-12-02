// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Shared validation logic for determining if a member can be emitted.
/// Used by both handlers (for emission) and conformance checking (for interface selection).
/// </summary>
public static class MemberEmissionValidator
{
    /// <summary>
    /// Checks whether a property's type is unsupported for naming collision purposes.
    /// Returns true for properties that will be skipped by the emitter — these should not
    /// trigger nested type renames. Checks both unsupported modules (SwiftUI/Combine) and
    /// unresolvable named types (AnyType fallbacks).
    /// For non-NamedTypeSpec types (closures, tuples, generics), conservatively returns false
    /// (includes them in collision set — false positive renames are safer than missing collisions).
    /// </summary>
    public static bool HasUnsupportedPropertyType(PropertyDecl property, ITypeDatabase typeDatabase)
    {
        if (ReferencesUnsupportedModule(property.SwiftTypeSpec, typeDatabase))
            return true;

        // For named types, check if the type can be resolved in the database.
        // Unresolvable types fall through to AnyType and the emitter skips them.
        if (property.SwiftTypeSpec is NamedTypeSpec namedType)
        {
            // Generic type parameters are always handled by the emitter
            if (TypeSpecHelpers.IsGenericTypeParameter(namedType.Name))
                return false;

            // Well-known Swift standard library types are always resolvable at runtime
            // even if not registered in a unit test's type database
            var moduleName = namedType.Name.Contains('.')
                ? namedType.Name.Substring(0, namedType.Name.IndexOf('.'))
                : null;
            if (moduleName is "Swift" or "Foundation" or "CoreFoundation" or "CoreGraphics" or "Darwin")
                return false;

            // Check type database — if resolvable to a concrete type, property will be emitted.
            // TryGetTypeRecord returns true with AnyType for existentials and generics that
            // can't be concretely resolved — those are NOT truly supported and the emitter
            // will skip them, so we must treat them as unsupported here too.
            if (typeDatabase.TryGetTypeRecord(property.SwiftTypeSpec, out var record)
                && record != TypeDatabaseExtensions.AnyType)
            {
                // Types that are present in the database but marked Unemittable (e.g.,
                // single-case no-payload enums) are stripped by the emitter. Treat
                // references to them as unsupported.
                if (record.Flags.HasFlag(TypeRecordFlags.Unemittable))
                    return true;
                return false;
            }

            // Unresolvable type from non-standard module → will be AnyType → skipped
            return true;
        }

        // Non-named types (closures, tuples, existentials) — conservatively include
        return false;
    }

    /// <summary>
    /// Whether <paramref name="property"/> is the projected value (<c>$name</c>) of a property-wrapper
    /// property its type declares publicly.
    /// </summary>
    internal static bool IsProjectionOfPublicWrappedProperty(PropertyDecl property, out string wrappedName)
    {
        wrappedName = string.Empty;
        if (property.OriginalSwiftName is not { Length: > 1 } original || original[0] != '$')
            return false;
        var name = original[1..];
        if (property.ParentDecl is not TypeDecl parent
            || !parent.Properties.Any(p => p.Name == name && p.IsStatic == property.IsStatic && !p.IsModuleInternal))
            return false;
        wrappedName = name;
        return true;
    }

    /// <summary>
    /// Checks if a property can be emitted. Returns null if valid, SkipReason if not.
    /// </summary>
    public static SkipReason? CanEmitProperty(
        PropertyDecl property,
        ITypeDatabase typeDatabase,
        out string? skipDetails,
        out string? projectedTypeName,
        ConcreteSpecializationEngine? specializationEngine = null)
    {
        skipDetails = null;
        projectedTypeName = null;

        // Gate 0: a property a previous attempt threw while lowering. This is the validator the
        // concrete-type handlers consult before their containment seam, so denying it here is what
        // turns the seam's silent refusal into a tombstone the consumer can find.
        if (EmitterFaultGate.IsDenied(DeclIdFactory.ForProperty(property), out var faultDetails))
        {
            skipDetails = faultDetails;
            return SkipReason.EmitterFault;
        }

        var asyncStreamHandler = new AsyncStreamHandler(typeDatabase);
        var existentialHandler = new ExistentialHandler(typeDatabase)
            { SpecializationEngine = specializationEngine };
        var closureHandler = new ClosureHandler(typeDatabase);
        var boundGenericsHandler = new BoundGenericsHandler(typeDatabase);

        // A property-wrapper projection (`$url`) of a public wrapped property is public too, but the
        // interface prints only the wrapped property, so the parser's negative-space check marks the
        // projection internal. Projected values are not bound (the wrapped property is validated on its
        // own), and the row says so instead of calling a public member internal.
        if (property.IsModuleInternal && IsProjectionOfPublicWrappedProperty(property, out var wrappedName))
        {
            skipDetails = $"Property-wrapper projection of the public property '{wrappedName}': the projected " +
                          "value of a property wrapper is not bound.";
            return SkipReason.UnsupportedSignature;
        }

        // Skip internal properties — not accessible from the wrapper module
        if (property.IsModuleInternal)
        {
            skipDetails = "Internal property suppressed from bindings.";
            return SkipReason.ModuleInternal;
        }

        // Skip @_spi properties — only visible to SPI consumers
        if (property.IsSpiProtected)
        {
            skipDetails = "@_spi property suppressed from bindings.";
            return SkipReason.ModuleInternal;
        }

        // Constrained-extension specialization handling.
        //
        // Properties declared on `extension Wrapper where T == Concrete` carry
        // accessor mangled names bound to the closed generic instantiation
        // (e.g., `Forecast<MinuteWeather>.Summary`), not the open generic. If
        // PropertyHandler emits such a property at the open-generic class level,
        // the resulting P/Invoke calls a specialization-specific symbol for ALL
        // closed instantiations — returning the wrong data, or throwing
        // EntryPointNotFoundException when the symbol does not exist for the
        // requested instantiation.
        //
        // Both single- and multi-specialization shapes are *re-surfaced* as
        // closed-generic extension methods by ConstrainedExtensionEmitter (each
        // specialization gets its own SBW_CEGet_* @_cdecl wrapper). The skip
        // reason returned here only suppresses the *open-generic-class-level*
        // emission that would PInvoke the wrong symbol — the property still
        // reaches consumers via the extension-method projection.
        //
        //   - Multi-specialization (sibling count > 1): suppressed at the open-
        //     generic level; emitted as one extension method per concrete type
        //     by ConstrainedExtensionEmitter (multi-spec branch in
        //     FindConstrainedSpecializations).
        //   - Single-specialization (sibling count == 1) with a same-type
        //     constraint: suppressed at the open-generic level; emitted as a
        //     single closed-generic extension method (e.g.,
        //     GetSummary(this Forecast<MinuteWeather> self)) backed by an
        //     SBW_CEGet_* @_cdecl wrapper.
        //
        // Regression coverage lives in
        // BindingTests/.../Generics/ConstrainedExtensionDedup.swift and
        // ConstrainedExtensionSingleSpec.swift.
        if (property.ParentDecl is TypeDecl constrainedExtensionParent && constrainedExtensionParent.IsGeneric)
        {
            // Walk the full sibling group (all same-name, same-IsStatic properties
            // on the parent) and classify it. ConstrainedExtensionEmitter only
            // re-surfaces groups whose siblings ALL carry a same-type constraint
            // — mixed open + constrained groups are rejected there to avoid
            // namespace collision with the open-generic property emission.
            int siblingCount = 0;
            bool allSiblingsConstrained = true;
            foreach (var sibling in constrainedExtensionParent.Properties)
            {
                // A sibling that is not public in the interface is never emitted and is left out of
                // the emitter's grouping too (ConstrainedExtensionEmitter), so it is not counted.
                if (sibling.IsModuleInternal || sibling.IsSpiProtected)
                    continue;
                if (sibling.Name == property.Name && sibling.IsStatic == property.IsStatic)
                {
                    siblingCount++;
                    if (ConstrainedExtensionEmitter.ExtractSameTypeConstraint(sibling) == null)
                        allSiblingsConstrained = false;
                }
            }
            // The re-surfacing does not happen when the closed parent has no C# spelling for an
            // instance member (a keyword-spelled pin on a constrained parent), in a single- or a
            // multi-specialization group: say so here, since this is the row the report keeps for
            // the member. A mixed group re-surfaces nothing and keeps its own reason.
            if (allSiblingsConstrained
                && ConstrainedExtensionEmitter.ExtractSameTypeConstraint(property) is { } ownPin
                && ConstrainedExtensionEmitter.WithholdsPinnedInstanceMember(
                    constrainedExtensionParent, ownPin, property.IsStatic, typeDatabase, out var withheldDetails))
            {
                skipDetails = $"Constrained-extension property '{property.Name}' is withheld {withheldDetails}, so no closed-generic extension method can take it.";
                return SkipReason.UnsatisfiedGenericConstraint;
            }
            if (siblingCount > 1)
            {
                skipDetails = allSiblingsConstrained
                    ? $"Multi-specialization constrained-extension property '{property.Name}' on generic type '{constrainedExtensionParent.Name}' is suppressed at the open-generic class level; each specialization is emitted as a closed-generic extension method via ConstrainedExtensionEmitter."
                    : $"Mixed open-generic + constrained-extension property '{property.Name}' on generic type '{constrainedExtensionParent.Name}' is skipped: ConstrainedExtensionEmitter rejects mixed groups to avoid namespace collision with the open-generic emission.";
                return SkipReason.UnsupportedType;
            }
            // Single-specialization same-type constraint: route to
            // ConstrainedExtensionEmitter so the property is emitted as a
            // closed-generic extension method bound to the correct concrete
            // mangled symbol. Open-generic emission here would PInvoke a symbol
            // that only exists for one instantiation.
            if (ConstrainedExtensionEmitter.ExtractSameTypeConstraint(property) is not null)
            {
                skipDetails = $"Single-specialization constrained-extension property '{property.Name}' on generic type '{constrainedExtensionParent.Name}' is suppressed at the open-generic class level; emitted as a closed-generic extension method via ConstrainedExtensionEmitter.";
                return SkipReason.UnsupportedType;
            }
            // Dependent-member same-type constraint (e.g. `where Value.ValueType == X`):
            // the property only exists for a specific instantiation of the parent
            // generic, but the constraint targets an associated type rather than the
            // generic parameter itself. ConstrainedExtensionEmitter cannot re-surface
            // these as closed extensions (no single concrete `Value` argument satisfies
            // `Value.ValueType == X`), and emitting a PG conformance extension at the
            // open-generic class level produces an unsatisfiable
            // `extension Wrapper<Value>: _SBW_PG_X {}` (Swift compile error
            // "type does not conform"). Drop the property at the open-generic level.
            // A direct pin on a multi-parameter parent (e.g. `where Lo == Fine, Hi == Coarse`) is
            // NOT dropped: the member exists only for the instantiations the `where` clause admits,
            // so the open-generic class cannot declare it, but the concrete-specialization emitter
            // re-surfaces it on each closed parent tuple — the only place a parent with N type
            // arguments can be spelled. This marker records where the member went, not its loss.
            if (ConstrainedExtensionEmitter.HasUnclosableDirectParentPin(property))
            {
                skipDetails = $"Constrained-extension property '{property.Name}' on generic type '{constrainedExtensionParent.Name}' pins a generic parameter of a multi-parameter parent to a concrete type, so it has no open-generic form; it is emitted per closed parent instantiation as a concrete-specialization extension method.";
                return SkipReason.UnsupportedType;
            }

            if (ConstrainedExtensionEmitter.HasParentExtensionSameTypeConstraint(property))
            {
                skipDetails = $"Constrained-extension property '{property.Name}' on generic type '{constrainedExtensionParent.Name}' requires a dependent-member same-type constraint on a parent associated type (e.g. `where Value.ValueType == Concrete`); not re-surfaceable as a closed-generic extension method and would emit an unsatisfiable protocol-group conformance at the open-generic level.";
                return SkipReason.UnsupportedType;
            }
            // Protocol-kind narrowing on a parent-declared generic parameter
            // (`extension Box where Base : UIView`) — the concrete-side mirror of the
            // pipeline gate in MemberValidationPipeline.ValidatePropertyEmissionCore.
            // Only reached when NO ConcreteType same-type constraint exists (those return
            // above and, for the direct variant, are re-surfaced by ConstrainedExtensionEmitter),
            // so it fires exclusively on the `: X` shape that has no closed-generic
            // re-surfacing path: the wrapper's unconditional conformance extension is
            // rejected by swiftc because the accessor is only available under the
            // where-clause. Drop it predictively rather than let the verify-recover loop
            // withdraw the emitted-broken wrapper.
            var accessorGenericParams = property.Accessors.SelectMany(a => a.Method.GenericParameters);
            if (WrapperValidation.GenericParamsNarrowParentConstraints(accessorGenericParams, constrainedExtensionParent))
            {
                skipDetails = $"Property '{property.Name}' on generic type '{constrainedExtensionParent.Name}' declares a protocol/superclass generic constraint (e.g. `where Base : X`) narrower than its parent; the wrapper conformance extension is emitted unconditionally, so the accessor is invisible at the call site (conditional-conformance wrapper not yet supported).";
                return SkipReason.ConstrainedExtensionWrapper;
            }
        }

        // B19: Skip properties referencing SwiftUI/Combine types (unless registered in type database).
        // A bare scalar LocalizedStringResource property is carved out on the simple concrete wire
        // path (non-generic-parent) so it projects to a C# string; net-unavailable types in any other
        // position drop with an accurate NetUnavailableType reason rather than a false SwiftUIConstraint.
        var propAllowScalar = MarshallingHelpers.AllowsProjectableScalarCarveOut(property);
        var propKind = ValidationRuleSet.ClassifyUnsupportedReference(
            property.SwiftTypeSpec, typeDatabase, out var propOffending, allowProjectableScalar: propAllowScalar);
        if (propKind != ValidationRuleSet.UnsupportedReferenceKind.None)
        {
            skipDetails =
                $"Property type references {ValidationRuleSet.DescribeUnsupportedReference(propKind, propOffending)}.";
            return ValidationRuleSet.ToSkipReason(propKind);
        }

        // Check AsyncStream properties — IsAsyncStream now admits AsyncThrowingStream too. The
        // throwing variant's finish(throwing:) termination is surfaced through a separate Swift
        // producer-error callback that faults the channel (so await foreach rethrows), so it routes
        // to the same supported-stream emission path rather than failing closed.
        if (asyncStreamHandler.IsAsyncStream(property.SwiftTypeSpec))
        {
            if (!asyncStreamHandler.IsSupportedAsyncStream(property.SwiftTypeSpec))
            {
                skipDetails = "AsyncStream element type is not supported.";
                return SkipReason.UnsupportedAsyncStream;
            }
            // Custom actor AsyncStream properties are emitted as `Task { for await e in await __self.prop { ... } }`.
            // The `await` on the property access hops to the actor's serial executor; the stream itself
            // is Sendable and iterates without further isolation. Parameterized-protocol element types
            // are still blocked: the @_cdecl top-level function can't spell iOS 16+ parameterized
            // protocol types at an earlier deployment target.
            //
            // Two-pass isolation policy: this validator is pass 1 — it decides WHETHER the
            // property can be emitted based on element type + actor/parameterized-protocol shape,
            // and reads `property.IsNonisolated` only through that lens. AsyncStreamEmitter is
            // pass 2 — given the property passes here, it decides HOW the Swift wrapper body
            // hops into actor isolation (`await __self.prop` vs direct access) by re-reading
            // `IsNonisolated` to suppress the `await` on nonisolated actor members. The two
            // reads serve orthogonal purposes; changing one without the other would either emit
            // uncompilable Swift (missing/extra `await`) or silently skip emittable members.
            // See AsyncStreamEmitter.EmitSwiftWrapperFunction (needsActorAwait).
            if (!property.IsStatic && property.ParentDecl is ClassDecl { IsActor: true } &&
                WrapperValidation.StreamContainsParameterizedProtocol(property.SwiftTypeSpec, typeDatabase))
            {
                skipDetails = "Actor AsyncStream property has parameterized-protocol element type (@_cdecl wrapper cannot spell iOS 16+ parameterized protocol).";
                return SkipReason.ActorIsolatedAsyncStream;
            }
            // AsyncStream is handled specially - it's emittable
            projectedTypeName = asyncStreamHandler.GetCSharpElementType(property.SwiftTypeSpec);
            return null;
        }

        // Check existential types (any Protocol)
        bool isExistential = existentialHandler.IsExistential(property.SwiftTypeSpec);
        if (isExistential)
        {
            var protocolList = existentialHandler.ToProtocolListTypeSpec(property.SwiftTypeSpec);
            if (protocolList == null || !existentialHandler.IsSupportedExistential(protocolList))
            {
                skipDetails = "Existential contains unsupported protocol count.";
                return SkipReason.UnsupportedExistential;
            }
            projectedTypeName = existentialHandler.GetPublicExistentialType(protocolList);
        }

        // Check Optional-wrapped existential types like (any DataCaching)?
        bool isOptionalExistential = existentialHandler.IsOptionalExistential(property.SwiftTypeSpec);
        if (isOptionalExistential)
        {
            var innerProtocolList = existentialHandler.UnwrapOptionalExistential(property.SwiftTypeSpec);
            if (innerProtocolList == null || !existentialHandler.IsSupportedExistential(innerProtocolList))
            {
                skipDetails = "Optional existential contains unsupported protocol count.";
                return SkipReason.UnsupportedExistential;
            }
            projectedTypeName = existentialHandler.GetPublicOptionalExistentialType(innerProtocolList);
        }

        // @objc protocol existential nested in a container/tuple/closure — unsupported ABI
        // (see ShouldSkipMethodEmission). Bare `any P` / `Optional<any P>` property types are
        // handled above and marshal correctly as a single object pointer; only nested positions
        // route through the ExistentialContainer1 carrier that fails for @objc. Fail closed.
        if (ExistentialHandler.HasUnsupportedObjCProtocolExistentialPosition(property.SwiftTypeSpec, typeDatabase))
        {
            skipDetails = "Property has an @objc protocol existential in an unsupported nested position (container/tuple/closure).";
            return SkipReason.UnsupportedExistential;
        }

        // Check closure properties
        bool isClosure = closureHandler.IsClosure(property);
        if (isClosure)
        {
            var closureTypeSpec = closureHandler.GetClosureTypeSpec(property);
            // allowInOutArguments: false to match PropertyHandler, which declines an `inout`
            // argument on a closure handed OUT to C#. Prevalidating on the permissive default
            // would approve a member the emitter then refuses, which is how a shape ends up
            // neither emitted nor recorded as skipped.
            if (closureTypeSpec == null || !closureHandler.IsSupportedClosure(closureTypeSpec, allowInOutArguments: false))
            {
                skipDetails = "Closure type is not supported.";
                return SkipReason.UnsupportedClosure;
            }
            // Whether C# can call the closure the getter returns is decided in PropertyHandler: when
            // the closure has no invoke thunk, the getter is dropped and the property is emitted
            // setter-only, so the callback (setter) path still works.
            bool isOptionalClosure = closureHandler.IsOptionalClosure(property.SwiftTypeSpec);
            projectedTypeName = isOptionalClosure
                ? closureHandler.GetCSharpOptionalDelegateType(property.SwiftTypeSpec)
                : closureHandler.GetCSharpDelegateType(closureTypeSpec);
        }

        // C1: Check for tuples (including inside Optional/generic wrappers) with unsupported elements
        if (ContainsUnsupportedTupleElement(property.SwiftTypeSpec, typeDatabase))
        {
            skipDetails = "Type contains tuple with unsupported element (closure or AnyType).";
            return SkipReason.UnsupportedSignature;
        }

        // Type resolution
        bool processed = typeDatabase.TryGetTypeRecord(property.SwiftTypeSpec, out var typeRecord);
        bool isGenericTypeParam = TypeSpecHelpers.IsGenericTypeParameter(property.SwiftTypeSpec) &&
                                  property.ParentDecl is TypeDecl gtParent && gtParent.IsGeneric;
        bool isBoundGeneric = boundGenericsHandler.IsBoundGeneric(property);

        // Only skip if not a special type that's handled above
        if (!processed && !isExistential && !isOptionalExistential && !isClosure && !isGenericTypeParam && !isBoundGeneric)
        {
            skipDetails = $"Type resolution failed for property type '{property.SwiftTypeSpec}'.";
            return SkipReason.UnsupportedType;
        }

        // Check for no public accessors
        if (property.Accessors.Count == 0)
        {
            skipDetails = "Property has no public accessors to emit.";
            return SkipReason.UnsupportedType;
        }

        if (boundGenericsHandler.HasBareGenericUsage(property.SwiftTypeSpec, property.ModuleDecl))
        {
            skipDetails = $"Type '{property.SwiftTypeSpec}' contains generic declaration used without type arguments.";
            return SkipReason.UnsupportedSignature;
        }

        // Calculate projected type name if not already set
        if (projectedTypeName == null)
        {
            if (isBoundGeneric)
            {
                if (boundGenericsHandler.HasNonSwiftObjectGenericArg(property.SwiftTypeSpec))
                {
                    skipDetails = "Bound generic contains type argument that cannot satisfy C# ISwiftObject constraint.";
                    return SkipReason.UnsatisfiedGenericConstraint;
                }

                if (boundGenericsHandler.TryGetFirstUnsatisfiedConstraint(property.SwiftTypeSpec, property, out var constraintDetails))
                {
                    skipDetails = constraintDetails;
                    return SkipReason.UnsatisfiedGenericConstraint;
                }

                if (boundGenericsHandler.TryGetFirstExistentialTypeArgument(property.SwiftTypeSpec, out var existentialType))
                {
                    if (!boundGenericsHandler.IsContainerWithSupportedDirectExistential(property.SwiftTypeSpec))
                    {
                        skipDetails = $"Bound generic contains existential type argument '{existentialType}'.";
                        return SkipReason.UnsupportedExistential;
                    }
                }

                var boundGenericContext = property.ParentDecl is TypeDecl boundParentType && boundParentType.IsGeneric
                    ? GenericContext.FromType(boundParentType)
                    : GenericContext.Empty;
                var factory = new TypeProjectionFactory();
                var projection = factory.Project(property.SwiftTypeSpec, new ProjectionContext
                {
                    TypeDatabase = typeDatabase,
                    IsParameter = false,
                    GenericContext = boundGenericContext,
                    // The property emits the type this projection names (PropertyHandler).
                    RawSpellingLacksGenericContext = true,
                    ParentTypeDecl = property.ParentDecl as TypeDecl
                });
                if (projection != null)
                {
                    projectedTypeName = projection.PublicType;
                }
                else if (property.SwiftTypeSpec is NamedTypeSpec propBoundGeneric && propBoundGeneric.ContainsGenericParameters)
                {
                    var bgh = new BoundGenericsHandler(typeDatabase);
                    projectedTypeName = bgh.TranslateBoundGenericTypeToCSharp(property.SwiftTypeSpec, boundGenericContext);
                }
                else
                {
                    projectedTypeName = typeDatabase.GetTypeRecordOrAnyType(property.SwiftTypeSpec).CSharpTypeName.FullyQualifiedName;
                }
            }
            else if (isGenericTypeParam && property.ParentDecl is TypeDecl genericParentType && genericParentType.IsGeneric)
            {
                var context = GenericContext.FromType(genericParentType);
                var typeName = (property.SwiftTypeSpec as NamedTypeSpec)?.Name;
                if (typeName != null && context.TryResolve(typeName, out var resolved))
                    projectedTypeName = resolved;
                else if (typeRecord != null)
                    projectedTypeName = typeRecord.CSharpTypeName.FullyQualifiedName;
                else
                {
                    skipDetails = $"Generic type parameter not resolvable for property {property.Name}.";
                    return SkipReason.AnyTypeFallback;
                }
            }
            else if (typeRecord != null)
            {
                // Try factory-based projection first for parity with interface type projection
                // (mirrors CanEmitMethod's return type projection via TypeProjectionFactory).
                // Without this, String properties project to "Swift.SwiftString" here but
                // GetInterfacePropertyType projects to "string", causing AreTypesCompatible
                // to reject valid protocol conformances.
                var propFactory = new TypeProjectionFactory();
                var propProjection = propFactory.Project(property.SwiftTypeSpec, new ProjectionContext
                {
                    TypeDatabase = typeDatabase,
                    IsParameter = false,
                    GenericContext = GenericContext.Empty,
                    ParentTypeDecl = property.ParentDecl as TypeDecl
                });
                projectedTypeName = propProjection?.PublicType
                    ?? typeRecord.CSharpTypeName.FullyQualifiedName;
            }
            else
            {
                skipDetails = $"Property type not resolved for {property.Name}.";
                return SkipReason.UnsupportedType;
            }
        }

        // Check for AnyType fallback
        if (projectedTypeName != null && projectedTypeName.Contains("AnyType"))
        {
            skipDetails = $"Property type resolved to AnyType ({projectedTypeName}).";
            return SkipReason.AnyTypeFallback;
        }

        if (projectedTypeName != null && TypeDatabaseExtensions.IsBareGenericTypeName(projectedTypeName))
        {
            skipDetails = $"Property type resolved to bare generic type ({projectedTypeName}).";
            return SkipReason.UnsupportedSignature;
        }

        // NOTE: Non-simple enum property types are now supported (B18 gate removed).
        // PInvokeEmitter handles them via SwiftIndirectResult (non-frozen) or IntPtr (frozen).
        // The .Buffer suffix at PInvokeEmitter:173 is never reached for enums.

        // NOTE: Async properties are now supported — emitted as Task-returning methods
        // (e.g., GetPropertyNameAsync()) via PropertyHandler.EmitAsyncPropertyAsMethods().

        // Accessor preflight: Check each accessor method can be emitted
        // This mirrors PropertyHandler.Emit lines 261-323
        foreach (var accessor in property.Accessors)
        {
            var accessorMethod = accessor.Method;

            // Mark as accessor before preflight - mirrors PropertyHandler.cs:269
            // This affects type conversion behavior (e.g., native remapping is skipped for accessors)
            accessorMethod.IsAccessor = true;

            // Check generic protocol constraints on accessor.
            //
            // Parent-baseline conformances (declared on the parent type's own generic params,
            // e.g. `Bag<Item: BagItem>`) are ALWAYS skipped here — supported OR unsupported —
            // because the type-level where clause carries them and CSM specializes per closed
            // conformer. Only constraints the accessor adds on top of the parent baseline
            // (e.g. `func foo<U: SomePAT>()`) can still block. This matches the policy in
            // MethodValidationGates.HasAccessorOwnUnsupportedProtocolConstraints and the
            // sibling preflight in PropertyHandler.
            //
            // Closed-static-factory bypass: a STATIC property whose accessor takes no value
            // params and returns a fully closed bound generic of the parent nominal does NOT
            // depend on the receiver's open T, so PAT constraints inherited from the parent
            // are irrelevant — the Swift compiler resolves all metadata + PWTs at the
            // hard-coded concrete instantiation. See ClosedStaticFactoryGate for the rule.
            if (accessorMethod.IsGeneric &&
                !ClosedStaticFactoryGate.IsClosedStaticFactoryAccessor(property, accessorMethod) &&
                MethodValidationGates.HasAccessorOwnUnsupportedProtocolConstraints(accessorMethod, typeDatabase))
            {
                skipDetails = MethodValidationGates.DescribeUnsupportedProtocolConstraints(
                    accessorMethod, typeDatabase, $"Accessor '{accessorMethod.Name}'", excludeParentBaseline: true);
                return SkipReason.GenericProtocolConstraint;
            }

            // Check bound generic constraints on accessor return type
            if (accessorMethod.CSSignature.Count > 0)
            {
                var returnArg = accessorMethod.CSSignature[0];
                if (boundGenericsHandler.IsBoundGeneric(returnArg) &&
                    boundGenericsHandler.TryGetFirstUnsatisfiedConstraint(returnArg.SwiftTypeSpec, accessorMethod, out var returnConstraintDetails))
                {
                    skipDetails = $"Accessor '{accessorMethod.Name}' return type: {returnConstraintDetails}";
                    return SkipReason.UnsatisfiedGenericConstraint;
                }
            }

            // Check bound generic constraints on accessor parameters
            foreach (var argument in accessorMethod.CSSignature.Skip(1))
            {
                if (boundGenericsHandler.IsBoundGeneric(argument) &&
                    boundGenericsHandler.TryGetFirstUnsatisfiedConstraint(argument.SwiftTypeSpec, accessorMethod, out var paramConstraintDetails))
                {
                    skipDetails = $"Accessor '{accessorMethod.Name}' parameter: {paramConstraintDetails}";
                    return SkipReason.UnsatisfiedGenericConstraint;
                }
            }

            // Check accessor signature for placeholders
            var accessorEnv = new MethodEnvironment(accessorMethod, typeDatabase);
            var signatureHandler = new SignatureHandler(accessorEnv);
            if (signatureHandler.GetWrapperSignature().ContainsPlaceholder)
            {
                skipDetails = $"Accessor '{accessorMethod.Name}' has unsupported signature.";
                return SkipReason.UnsupportedSignature;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns true if a closure property would be emitted as setter-only by PropertyHandler.
    /// This happens when the getter cannot return a closure C# can call
    /// (<see cref="PropertyWrapperEmitter.GetClosureGetterRefusal"/>) —
    /// the getter is stripped but the setter (callback path) still works.
    /// Used by ProtocolConformanceValidator to detect accessor contract mismatches.
    /// </summary>
    public static bool IsSetterOnlyClosureProperty(PropertyDecl property, ITypeDatabase typeDatabase)
    {
        var closureHandler = new ClosureHandler(typeDatabase);
        if (!closureHandler.IsClosure(property))
            return false;
        var closureTypeSpec = closureHandler.GetClosureTypeSpec(property);
        // Same inout view as the CanEmitProperty gate above, so the two agree on which
        // properties are skipped outright versus degraded to setter-only.
        if (closureTypeSpec == null || !closureHandler.IsSupportedClosure(closureTypeSpec, allowInOutArguments: false))
            return false; // Would be skipped entirely, not setter-only
        // The getter hands the closure back for C# to call, which only the invoke thunk does
        // correctly; without it the getter is dropped and the setter stays.
        return PropertyWrapperEmitter.GetClosureGetterRefusal(property, closureTypeSpec, typeDatabase, closureHandler) != null;
    }

    /// <summary>
    /// Returns true if a closure property would be emitted as getter-only by PropertyHandler: its
    /// setter hands the closure to Swift through a direct-lane trampoline whose callback argument
    /// lowering this generator does not model
    /// (<see cref="ClosureEmitter.HasUnmodelledDirectLaneClosureAccessorArg(PropertyDecl, ClosureHandler, ITypeDatabase, out DirectLaneClosureGap)"/>),
    /// while its getter returns the closure through the invoke thunk, a different convention the
    /// refusal does not touch. The setter alone is dropped. A property whose getter is refused too
    /// (<see cref="IsSetterOnlyClosureProperty"/>'s ground) has no accessor left and is skipped whole.
    /// The twin of <see cref="IsSetterOnlyClosureProperty"/>.
    /// </summary>
    internal static bool IsGetterOnlyClosureProperty(PropertyDecl property, ITypeDatabase typeDatabase, out DirectLaneClosureGap setterGap)
    {
        setterGap = default;
        var closureHandler = new ClosureHandler(typeDatabase);
        if (!closureHandler.IsClosure(property)
            || !property.Accessors.OfType<GetAccessorDecl>().Any()
            || !property.Accessors.OfType<SetAccessorDecl>().Any())
            return false;
        var closureTypeSpec = closureHandler.GetClosureTypeSpec(property);
        if (closureTypeSpec == null || !closureHandler.IsSupportedClosure(closureTypeSpec, allowInOutArguments: false))
            return false; // Would be skipped entirely
        if (PropertyWrapperEmitter.GetClosureGetterRefusal(property, closureTypeSpec, typeDatabase, closureHandler) != null)
            return false; // The getter is refused as well
        return ClosureEmitter.HasUnmodelledDirectLaneClosureAccessorArg(property, closureHandler, typeDatabase, out setterGap);
    }

    /// <summary>The skip detail for a closure property setter the direct lane refuses.</summary>
    internal static string UnmodelledClosureSetterDetails(DirectLaneClosureGap gap)
        => gap.Describe("Closure-typed property setter");

    /// <summary>
    /// The skip detail for a member whose returned closure the invoke thunk cannot carry.
    /// </summary>
    internal static string ReturnedClosureRefusalDetails(string refusal)
        => $"Return type is a closure C# cannot invoke: {refusal}.";

    /// <summary>
    /// Checks if a method can be emitted. Returns null if valid, SkipReason if not.
    /// </summary>
    public static SkipReason? CanEmitMethod(
        MethodDecl method,
        ITypeDatabase typeDatabase,
        out string? skipDetails,
        out string? projectedReturnTypeName)
    {
        skipDetails = null;
        projectedReturnTypeName = null;

        // Early-out: shared hard gates via MemberGateEvaluator
        // Checks bare generic, non-ISwiftObject bound generic, unsupported module (SwiftUI/Combine).
        // Must run BEFORE the constructor early-return so constructors with unsupported params are also caught.
        var gateEvaluator = new MemberGateEvaluator(typeDatabase);
        var hardGateResult = gateEvaluator.EvaluateHardGates(method, method.ModuleDecl);
        if (hardGateResult.IsSkipped)
        {
            skipDetails = hardGateResult.Details;
            return hardGateResult.Reason!.Value;
        }

        // Skip constructors for remaining checks
        if (method.IsConstructor)
            return null;

        var boundGenericsHandler = new BoundGenericsHandler(typeDatabase);

        // Check for protocol constraints with associated types — parent-baseline constraints
        // on SUPPORTED protocols are skipped (handled by type-level where clause).
        // Unsupported protocols (PAT or Self) always block, even if parent-declared.
        // Extra constraints (conditional extension) on supported protocols pass through.
        if (method.IsGeneric)
        {
            var parentTypeGenericParams = method.ParentDecl is TypeDecl methodParentType
                ? methodParentType.GenericParameters
                : null;

            foreach (var param in method.GenericParameters)
            {
                foreach (var conformance in param.GenericConformances)
                {
                    if (conformance.Kind != ConformanceKind.Protocol)
                        continue;

                    // Skip parent-baseline constraints only when the protocol is supported
                    if (!MethodValidationGates.IsConditionalExtensionConstraint(param, conformance, parentTypeGenericParams) &&
                        !MethodValidationGates.IsUnsupportedProtocolConstraint(conformance.ConformanceTarget, typeDatabase))
                        continue;

                    // Block if unsupported (associated types or Self)
                    if (MethodValidationGates.IsUnsupportedProtocolConstraint(conformance.ConformanceTarget, typeDatabase))
                    {
                        skipDetails = MethodValidationGates.DescribeUnsupportedProtocolConstraints(method, typeDatabase, "Method");
                        return SkipReason.GenericProtocolConstraint;
                    }
                }
            }
        }

        // Check bound generic arguments for emission-specific issues (unsatisfied constraints, existentials)
        // Note: bare generic and non-ISwiftObject checks are handled by EvaluateHardGates above
        foreach (var argument in method.CSSignature)
        {
            if (!boundGenericsHandler.IsBoundGeneric(argument))
                continue;

            if (boundGenericsHandler.TryGetFirstUnsatisfiedConstraint(argument.SwiftTypeSpec, method, out var constraintDetails))
            {
                skipDetails = constraintDetails;
                return SkipReason.UnsatisfiedGenericConstraint;
            }

            // Array<any P.Type> with known hint conformers is handled by MetatypeArrayBridgeEmitter.
            // Only exempt when the method shape is actually bridge-eligible (free functions in the
            // MVP). Instance methods/constructors that slip through the exemption would fall into
            // an incompatible fallback and produce broken wrappers — let the existential skip apply.
            if (BoundGenericsHandler.IsArrayOfExistentialMetatypes(
                    argument.SwiftTypeSpec,
                    method.ModuleDecl?.Name,
                    out _) &&
                MetatypeArrayBridgeEmitter.IsEligible(method))
                continue;

            // B6: Catch existentials in non-container bound generics.
            // Allow through containers with supported direct existential elements:
            // Array<any P>, Dictionary<K, any P>, Optional<any P>, and Optional-wrapped containers.
            // This matches the same check in MethodHandler.Emit() to keep validator and emitter consistent.
            if (boundGenericsHandler.TryGetFirstExistentialTypeArgument(argument.SwiftTypeSpec, out var existentialType))
            {
                if (!boundGenericsHandler.IsContainerWithSupportedDirectExistential(argument.SwiftTypeSpec))
                {
                    skipDetails = $"Bound generic contains existential type argument '{existentialType}'.";
                    return SkipReason.UnsupportedExistential;
                }
            }
        }

        // Reject methods whose return type or any parameter is a DIRECT existential
        // that IsSupportedExistential rejects — currently class-bounded compositions
        // like `any ClassA & ProtoP`. WrapperEmitter.EmitExistentialContainerMarshalling
        // would silently skip the container allocation for those args, leaving the body
        // to pass the raw managed reference into a P/Invoke that expects a container.
        // Skip the method instead of emitting an unsound cast / signature mismatch.
        var existentialHandler = new ExistentialHandler(typeDatabase);
        foreach (var argument in method.CSSignature)
        {
            if (existentialHandler.IsExistential(argument.SwiftTypeSpec))
            {
                var protocolList = existentialHandler.ToProtocolListTypeSpec(argument.SwiftTypeSpec);
                if (protocolList != null && !existentialHandler.IsSupportedExistential(protocolList))
                {
                    skipDetails = "Method has a direct existential parameter or return type that is unsupported (class-bounded composition or unsupported protocol count).";
                    return SkipReason.UnsupportedExistential;
                }
            }
            if (existentialHandler.IsOptionalExistential(argument.SwiftTypeSpec))
            {
                var innerProtocolList = existentialHandler.UnwrapOptionalExistential(argument.SwiftTypeSpec);
                if (innerProtocolList != null && !existentialHandler.IsSupportedExistential(innerProtocolList))
                {
                    skipDetails = "Method has an Optional existential parameter or return type that is unsupported (class-bounded composition or unsupported protocol count).";
                    return SkipReason.UnsupportedExistential;
                }
            }

            // @objc protocol existential in an unsupported position — mirror of the concrete-path
            // gate in ShouldSkipMethodEmission. Only bare `any P` / `Optional<any P>` in synchronous
            // param/return position are supported (single ObjC object-pointer ABI); a nested
            // container/tuple/closure position, or any position in an async method, routes through
            // the ExistentialContainer1 carrier that fails for @objc. Fail closed.
            if (ExistentialHandler.HasUnsupportedObjCProtocolExistentialPosition(argument.SwiftTypeSpec, typeDatabase))
            {
                skipDetails = "Method has an @objc protocol existential in an unsupported nested position (container/tuple/closure); only bare `any P` / `Optional<any P>` are supported.";
                return SkipReason.UnsupportedExistential;
            }
            if (method.IsAsync && ExistentialHandler.ContainsObjCProtocolExistential(argument.SwiftTypeSpec, typeDatabase))
            {
                skipDetails = "Async method references an @objc protocol existential; @objc existentials are only supported in synchronous param/return position.";
                return SkipReason.UnsupportedExistential;
            }
        }

        // B20: Check for unsupported closures in method parameters.
        // Mirrors property closure check in CanEmitProperty (lines 121-150).
        var closureHandler = new ClosureHandler(typeDatabase);
        foreach (var argument in method.CSSignature.Skip(1))
        {
            if (closureHandler.IsClosure(argument))
            {
                var closureTypeSpec = closureHandler.GetClosureTypeSpec(argument);
                if (closureTypeSpec == null || !closureHandler.IsSupportedClosure(closureTypeSpec))
                {
                    skipDetails = $"Parameter '{argument.Name}' has unsupported closure type.";
                    return SkipReason.UnsupportedClosure;
                }
            }
        }

        // B21: Check for unsupported closure return types.
        // Methods returning closures where IsSupportedClosure is false will crash in
        // EmitReturnMethod (fallthrough to GetTypeRecordOrThrow on ClosureTypeSpec).
        // A returned closure is invocable only through the cdecl invoke thunk, so a shape the
        // thunk cannot carry is refused here: any other call compiles and then calls the closure
        // at the wrong abstraction.
        if (method.CSSignature.Count > 0)
        {
            var returnArg = method.CSSignature[0];
            if (closureHandler.IsClosure(returnArg))
            {
                var closureTypeSpec = closureHandler.GetClosureTypeSpec(returnArg);
                // allowInOutArguments: false to match the returned-closure emission path, which
                // declines `inout` because the write-back lives on the callback the binding
                // SUPPLIES, not on a function pointer it receives and invokes.
                if (closureTypeSpec == null || !closureHandler.IsSupportedClosure(closureTypeSpec, allowInOutArguments: false))
                {
                    skipDetails = "Return type is an unsupported closure type.";
                    return SkipReason.UnsupportedClosure;
                }
                if (ClosureEmitter.GetInvokeThunkRefusal(closureTypeSpec, closureHandler) is { } refusal)
                {
                    skipDetails = ReturnedClosureRefusalDetails(refusal);
                    return SkipReason.UnsupportedClosure;
                }
            }
        }

        // NOTE: Non-simple enum method return types are now supported (B18 gate removed).
        // PInvokeEmitter handles them via SwiftIndirectResult (non-frozen) or IntPtr (frozen).

        // C6: For async methods with tuple returns, the tuple elements are flattened into
        // [UnmanagedCallersOnly] callback parameters. Non-simple enums (managed classes) are
        // non-blittable and cause CS8894 in callback signatures. Check tuple elements.
        if (method.IsAsync && method.CSSignature.Count > 0)
        {
            var returnArg = method.CSSignature[0];
            if (returnArg.SwiftTypeSpec is TupleTypeSpec tupleReturn && !tupleReturn.IsEmptyTuple)
            {
                foreach (var element in tupleReturn.Elements)
                {
                    // Unwrap Optional<T> to check inner type
                    var elementToCheck = element;
                    if (element is NamedTypeSpec optionalElement &&
                        optionalElement.Name == "Swift.Optional" &&
                        optionalElement.GenericParameters.Count == 1)
                    {
                        elementToCheck = optionalElement.GenericParameters[0];
                    }

                    if (elementToCheck is NamedTypeSpec namedElement &&
                        namedElement.HasModule() && !namedElement.ContainsGenericParameters)
                    {
                        var elementSwiftName = SwiftTypeName.FromModuleQualifiedName(namedElement.Name);
                        if (typeDatabase.TryGetTypeRecord(elementSwiftName, out var elementRecord) &&
                            elementRecord.Kind == TypeRecordKind.Enum &&
                            !elementRecord.Flags.HasFlag(TypeRecordFlags.SimpleEnum))
                        {
                            skipDetails = $"Async tuple return contains non-simple enum '{namedElement.Name}' which is non-blittable in callback.";
                            return SkipReason.UnsupportedSignature;
                        }
                    }
                }
            }
        }

        // Check signature for placeholders using SignatureHandler pattern
        // Create a temporary environment just to check the signature
        var tempEnv = new MethodEnvironment(method, typeDatabase);
        var signatureHandler = new SignatureHandler(tempEnv);
        if (signatureHandler.GetWrapperSignature().ContainsPlaceholder)
        {
            skipDetails = "Method signature contains unsupported placeholder type."
                + MethodLevelGenericOpening.DescribeUnsupportedMetatypeParameters(tempEnv);
            return SkipReason.UnsupportedSignature;
        }

        // Get projected return type - must mirror MethodSignature.HandleReturnType exactly
        if (method.CSSignature.Count > 0)
        {
            var returnArg = method.CSSignature[0];
            if (returnArg.SwiftTypeSpec is not TupleTypeSpec tuple || !tuple.IsEmptyTuple)
            {
                // Try factory-based projection (mirrors WrapperSignatureBuilder.HandleReturnType)
                var factory = new TypeProjectionFactory();
                var projection = factory.Project(returnArg.SwiftTypeSpec, new ProjectionContext
                {
                    TypeDatabase = typeDatabase,
                    IsParameter = false,
                    ParentTypeDecl = method.ParentDecl as TypeDecl
                });
                if (projection != null)
                {
                    projectedReturnTypeName = projection.PublicType;
                }
                else if (returnArg.SwiftTypeSpec is NamedTypeSpec retBoundGeneric && retBoundGeneric.ContainsGenericParameters)
                {
                    // Bound generic fallback: produce raw ABI type name (mirrors MethodSignature.HandleReturnType)
                    var bgh = new BoundGenericsHandler(typeDatabase);
                    projectedReturnTypeName = bgh.TranslateBoundGenericTypeToCSharp(returnArg.SwiftTypeSpec, GenericContext.Empty);
                }
                else
                {
                    // Fallback: TypeRecord lookup (protocol → AnyType, others → CSharpTypeName)
                    var typeRecord = typeDatabase.GetTypeRecordOrAnyType(returnArg.SwiftTypeSpec);
                    if (typeRecord.Kind == TypeRecordKind.Protocol)
                    {
                        projectedReturnTypeName = TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName;
                    }
                    else
                    {
                        projectedReturnTypeName = typeRecord.CSharpTypeName.FullyQualifiedName;
                    }
                }
            }
            else
            {
                projectedReturnTypeName = "void";
            }
        }
        else
        {
            projectedReturnTypeName = "void";
        }

        // Handle async methods
        if (method.IsAsync)
        {
            if (projectedReturnTypeName == "void")
                projectedReturnTypeName = "Task";
            else
                projectedReturnTypeName = $"Task<{projectedReturnTypeName}>";
        }

        if (projectedReturnTypeName != null && TypeDatabaseExtensions.IsBareGenericTypeName(projectedReturnTypeName))
        {
            skipDetails = $"Method return type resolved to bare generic type ({projectedReturnTypeName}).";
            return SkipReason.UnsupportedSignature;
        }

        return null;
    }

    /// <summary>
    /// Checks whether a subscript will be emitted as a C# indexer on its concrete parent.
    /// Returns null when it will, otherwise the reason it is skipped.
    ///
    /// <para>This is <see cref="SubscriptHandler.TryPlanIndexer"/> — the statically-decidable
    /// half of the indexer emission gate chain — and nothing else. It runs while a class header
    /// is being written, before any member has been emitted, so the emission-time gates
    /// (accessor marshalling, wrapper signature shape, signature dedup) have no state to run
    /// against and are deliberately outside the shared predicate. Consulting the emitter's own
    /// planner rather than re-deriving the answer is what keeps a concrete type's protocol
    /// conformance from being dropped over a subscript requirement the type in fact satisfies:
    /// the two used to be independent, and this one answered a blanket "not supported" long
    /// after SubscriptHandler started emitting indexers on concrete types.</para>
    /// </summary>
    public static SkipReason? CanEmitSubscript(
        SubscriptDecl subscript,
        ITypeDatabase typeDatabase,
        out string? skipDetails,
        out string? projectedReturnTypeName)
    {
        // The module the subscript's own parent belongs to — the same oracle SubscriptHandler
        // derives, so a sibling-module element resolves to the identical projected spelling.
        var parentType = subscript.ParentDecl as TypeDecl;
        var currentModuleName = parentType?.SwiftTypeName?.Module ?? parentType?.ModuleDecl?.Name;

        return SubscriptHandler.TryPlanIndexer(
            subscript,
            typeDatabase,
            new BoundGenericsHandler(typeDatabase, conformanceGraph: null, currentModuleName: currentModuleName),
            new MemberValidationPipeline(typeDatabase),
            currentModuleName,
            out skipDetails,
            out projectedReturnTypeName,
            out _);
    }

    /// <summary>
    /// Returns true if the TypeSpec references a type from an unsupported module (SwiftUI, Combine, etc.)
    /// that is NOT registered in the type database.
    /// Delegates to <see cref="ValidationRuleSet.ReferencesUnsupportedModule"/> as the canonical implementation.
    /// </summary>
    internal static bool ReferencesUnsupportedModule(TypeSpec? typeSpec, ITypeDatabase? typeDatabase = null)
        => ValidationRuleSet.ReferencesUnsupportedModule(typeSpec, typeDatabase);

    /// <summary>
    /// Returns true if the TypeSpec contains an associated type reference (e.g., Self.Element, τ_0_0.ID).
    /// Delegates to <see cref="ValidationRuleSet.ContainsAssociatedTypeReference"/> as the canonical implementation.
    /// </summary>
    internal static bool ContainsAssociatedTypeReference(TypeSpec? typeSpec)
        => ValidationRuleSet.ContainsAssociatedTypeReference(typeSpec);

    /// <summary>
    /// Lightweight method emission check for the main HandleBaseDecl path.
    /// Only checks conditions that cause compilation errors and aren't handled by the
    /// downstream method handler's UnsupportedSwiftType fallback mechanism.
    /// For full validation (e.g., conformance checking), use CanEmitMethod instead.
    /// </summary>
    public static SkipReason? ShouldSkipMethodEmission(
        MethodDecl method,
        ITypeDatabase typeDatabase,
        out string? skipDetails)
    {
        skipDetails = null;

        // Prune synthesized Codable members — encode(to: Encoder) and init(from: Decoder)
        // are always unusable because Encoder/Decoder are unresolvable existential protocols.
        if (IsSynthesizedCodableMember(method))
        {
            skipDetails = "Synthesized Codable member (Encoder/Decoder are unresolvable existential protocols).";
            return SkipReason.SynthesizedCodable;
        }

        // B20: Skip methods/constructors with unsupported closure parameters.
        // P/Invoke emits AnyType for unsupported closures, but TypeProjectionFactory
        // projects them to Action<>/Func<> — wrapper body gets CS1503 type mismatch.
        // Must run BEFORE the constructor early-return so constructors are also covered.
        // Exception: generic closures eligible for the monomorphized bridge pattern are
        // allowed through — GenericClosureBridgeEmitter.TryEmit handles them in MethodHandler.
        var closureHandler = new ClosureHandler(typeDatabase);
        foreach (var arg in method.CSSignature.Skip(1)) // Skip return type (element 0)
        {
            if (closureHandler.IsClosure(arg))
            {
                var closureTypeSpec = closureHandler.GetClosureTypeSpec(arg);
                if (closureTypeSpec != null && !closureHandler.IsSupportedClosure(closureTypeSpec))
                {
                    // Check if this is a generic closure eligible for the bridge pattern.
                    // Also verify all non-closure params are IntPtr-compatible (classes, primitives)
                    // to avoid emitting methods the bridge can't fully handle.
                    if (ClosureHandler.HasGenericTypeParameters(closureTypeSpec) &&
                        closureHandler.IsMethodGenericClosureEligible(closureTypeSpec, method) &&
                        GenericClosureBridgeEmitter.AreNonClosureParamsCompatible(method, arg, typeDatabase))
                    {
                        // Allow through — GenericClosureBridgeEmitter will handle this
                        continue;
                    }

                    // Allow protocol extension methods with bridgeable closures through —
                    // ProtocolExtensionClosureBridge handles them in MethodHandler.
                    if (method.IsProtocolExtensionMethod &&
                        ProtocolExtensionEmitter.IsClosureBridgeable(closureTypeSpec, typeDatabase))
                    {
                        continue;
                    }

                    // Allow methods with bound-generic closure args through —
                    // MethodClosureBridge handles them in MethodHandler.
                    if (MethodClosureBridge.IsEligible(method, closureHandler, typeDatabase))
                    {
                        continue;
                    }

                    // Allow methods with nested closures eligible for NestedClosureBridge through
                    if (NestedClosureBridge.IsEligible(method, closureHandler, typeDatabase))
                    {
                        continue;
                    }

                    // Allow Optional<Closure> params with default values through —
                    // ExistentialBypassEmitter omits these, letting Swift fill nil.
                    if (closureHandler.IsOptionalClosure(arg.SwiftTypeSpec) && arg.HasDefaultArg)
                    {
                        continue;
                    }

                    skipDetails = $"Parameter '{arg.Name}' has unsupported closure type that cannot be marshalled.";
                    return SkipReason.UnsupportedClosure;
                }
            }
        }

        // Direct-lane closure argument ABI. Swift hands a loadable closure argument to the callback
        // BY VALUE, exploded into registers; the direct CallConvSwift trampoline reconstructs the
        // value from those registers for the shapes whose register schema is modelled. A shape
        // outside that set would still compile — the trampoline would simply read the wrong memory
        // and fault somewhere else — so it is rejected here instead, which is the only point that
        // can see it. Shapes on the @_cdecl and bridge lanes are untouched.
        if (ClosureEmitter.HasUnmodelledDirectLaneClosureParam(
                method, closureHandler, typeDatabase, out var directLaneGap))
        {
            skipDetails = directLaneGap.Describe("Closure parameter");
            return SkipReason.UnsupportedClosure;
        }

        // B21 (return position): a returned closure (throwing OR non-throwing) is invocable only
        // through the cdecl invoke thunk; a shape the thunk cannot carry has no correct call and is
        // refused. Mirrors the CanEmitMethod check, for the paths that reach emission through here.
        if (method.CSSignature.Count > 0)
        {
            var returnArg = method.CSSignature[0];
            if (closureHandler.IsClosure(returnArg))
            {
                var returnClosureSpec = closureHandler.GetClosureTypeSpec(returnArg);
                if (returnClosureSpec != null
                    && ClosureEmitter.GetInvokeThunkRefusal(returnClosureSpec, closureHandler) is { } refusal)
                {
                    skipDetails = ReturnedClosureRefusalDetails(refusal);
                    return SkipReason.UnsupportedClosure;
                }
            }
        }

        // B19: Skip methods whose return type or parameters reference SwiftUI/Combine types (unless registered in type database).
        // Must run BEFORE the constructor early-return so constructors with unsupported params are also skipped.
        // Mirrors the scalar LocalizedStringResource carve-out in EvaluateHardGates (which ran first):
        // without it, a method EvaluateHardGates admitted would be re-rejected here.
        var methodAllowScalar = MarshallingHelpers.AllowsProjectableScalarCarveOut(method);
        foreach (var arg in method.CSSignature)
        {
            var kind = ValidationRuleSet.ClassifyUnsupportedReference(
                arg.SwiftTypeSpec, typeDatabase, out var offending, allowProjectableScalar: methodAllowScalar);
            if (kind != ValidationRuleSet.UnsupportedReferenceKind.None)
            {
                skipDetails =
                    $"Method signature references {ValidationRuleSet.DescribeUnsupportedReference(kind, offending)} in '{arg.SwiftTypeSpec}'.";
                return ValidationRuleSet.ToSkipReason(kind);
            }
        }

        // Swift.UnsafeRawBufferPointer / UnsafeMutableRawBufferPointer parameters in synchronous,
        // nonescaping positions are supported by splitting into (ptr, len) at the @_cdecl boundary
        // and bridging to ReadOnlySpan<byte> / Span<byte> on the C# side. See CdeclParamMapper.Map
        // Fail-closed shapes are listed in the out-of-scope comment below.
        //
        // Out-of-scope shapes for v1:
        //   - Return-position buffers (no fixed-block scope to pin under).
        //   - Async method parameters (the fixed block scopes only the synchronous P/Invoke start;
        //     the await would cross out of the pin, leaving Swift with a dangling pointer if it
        //     retained the address).
        //   - Escaping closure parameters are already filtered out earlier by
        //     MethodClosureBridge.IsSwiftPointerType, which excludes both buffer pointer variants
        //     from closure bridging.
        // Fail closed with SWIFTBIND104 so consumers see the warning at generate time rather than
        // a runtime crash.
        if (method.CSSignature.Count > 0
            && MarshallingHelpers.IsAnyUnsafeRawBufferPointer(method.CSSignature[0].SwiftTypeSpec))
        {
            var returnTypeName = ((NamedTypeSpec)method.CSSignature[0].SwiftTypeSpec!).Name;
            skipDetails = $"SWIFTBIND104: '{returnTypeName}' is not supported as a return type. " +
                          "v1 supports synchronous, nonescaping parameters only.";
            return SkipReason.UnsupportedSignature;
        }
        if (method.IsAsync
            && method.CSSignature.Skip(1).FirstOrDefault(arg =>
                MarshallingHelpers.IsAnyUnsafeRawBufferPointer(arg.SwiftTypeSpec)) is { } asyncBufArg)
        {
            var bufTypeName = ((NamedTypeSpec)asyncBufArg.SwiftTypeSpec!).Name;
            skipDetails = $"SWIFTBIND104: '{bufTypeName}' is not supported as a parameter on async methods. " +
                          "v1 supports synchronous, nonescaping parameters only.";
            return SkipReason.UnsupportedSignature;
        }
        // inout raw-buffer params are an ABI mismatch: PInvokeEmitter splits raw buffers
        // into (IntPtr, nint) on the C# side, but CdeclParamMapper.MapInout produces a
        // single UnsafeMutableRawPointer reconstructed via assumingMemoryBound to a
        // buffer-pointer struct. The two halves disagree, so Swift would reinterpret
        // caller bytes as a Swift buffer-pointer value (memory corruption). Until both
        // sides agree on a split/writeback shape, reject inout raw-buffer parameters.
        if (method.CSSignature.Skip(1).FirstOrDefault(arg =>
            arg.IsInOut && MarshallingHelpers.IsAnyUnsafeRawBufferPointer(arg.SwiftTypeSpec)) is { } inoutBufArg)
        {
            var bufTypeName = ((NamedTypeSpec)inoutBufArg.SwiftTypeSpec!).Name;
            skipDetails = $"SWIFTBIND104: 'inout {bufTypeName}' is not supported as a parameter. " +
                          "v1 supports synchronous, nonescaping by-value raw-buffer parameters only.";
            return SkipReason.UnsupportedSignature;
        }

        // Reject methods whose return type or any parameter is a DIRECT existential
        // that IsSupportedExistential rejects — currently class-bounded compositions
        // like `any ClassA & ProtoP`. WrapperEmitter.EmitExistentialContainerMarshalling
        // would silently skip the container allocation for those args, leaving the body
        // to pass the raw managed reference into a P/Invoke that expects an ExistentialContainerN.
        // Skip the method instead of emitting an unsound signature mismatch.
        var directExistentialHandler = new ExistentialHandler(typeDatabase);
        foreach (var arg in method.CSSignature)
        {
            if (directExistentialHandler.IsExistential(arg.SwiftTypeSpec))
            {
                var protocolList = directExistentialHandler.ToProtocolListTypeSpec(arg.SwiftTypeSpec);
                if (protocolList != null && !directExistentialHandler.IsSupportedExistential(protocolList))
                {
                    skipDetails = $"Method has an unsupported direct existential on '{arg.Name}' (class-bounded composition or unsupported protocol count).";
                    return SkipReason.UnsupportedExistential;
                }
            }
            if (directExistentialHandler.IsOptionalExistential(arg.SwiftTypeSpec))
            {
                var innerProtocolList = directExistentialHandler.UnwrapOptionalExistential(arg.SwiftTypeSpec);
                if (innerProtocolList != null && !directExistentialHandler.IsSupportedExistential(innerProtocolList))
                {
                    skipDetails = $"Method has an unsupported Optional existential on '{arg.Name}' (class-bounded composition or unsupported protocol count).";
                    return SkipReason.UnsupportedExistential;
                }
            }

            // @objc protocol existentials have a single ObjC object-pointer ABI (AnyObject-shaped,
            // no witness table). Only the bare `any P` / `Optional<any P>` forms in a synchronous
            // param/return position marshal correctly (nullable object pointer). Any other position
            // — nested inside a container/tuple/closure, or ANY position in an async method — would
            // route the @objc existential through the 40-byte ExistentialContainer1 carrier whose
            // descriptor registration silently fails for @objc, yielding a wrong-ABI mis-emission
            // or a buffer over-read crash. Fail closed: drop the member rather than emit unsound
            // marshalling.
            if (ExistentialHandler.HasUnsupportedObjCProtocolExistentialPosition(arg.SwiftTypeSpec, typeDatabase))
            {
                skipDetails = $"Method has an @objc protocol existential in an unsupported nested position on '{arg.Name}' (container/tuple/closure); only bare `any P` / `Optional<any P>` are supported.";
                return SkipReason.UnsupportedExistential;
            }
            if (method.IsAsync && ExistentialHandler.ContainsObjCProtocolExistential(arg.SwiftTypeSpec, typeDatabase))
            {
                skipDetails = $"Async method references an @objc protocol existential on '{arg.Name}'; @objc existentials are only supported in synchronous param/return position.";
                return SkipReason.UnsupportedExistential;
            }
        }

        // Skip constructors (always allowed through for remaining checks)
        if (method.IsConstructor)
            return null;

        // NOTE: Non-simple enum method return types are now supported (B18 gate removed).

        // C6: Async methods with tuple returns containing non-simple enums
        // (flattened into [UnmanagedCallersOnly] callback — non-blittable CS8894)
        if (method.IsAsync && method.CSSignature.Count > 0)
        {
            var returnArg = method.CSSignature[0];
            if (returnArg.SwiftTypeSpec is TupleTypeSpec tupleReturn && !tupleReturn.IsEmptyTuple)
            {
                foreach (var element in tupleReturn.Elements)
                {
                    var elementToCheck = element;
                    if (element is NamedTypeSpec optionalElement &&
                        optionalElement.Name == "Swift.Optional" &&
                        optionalElement.GenericParameters.Count == 1)
                    {
                        elementToCheck = optionalElement.GenericParameters[0];
                    }

                    if (elementToCheck is NamedTypeSpec namedElement &&
                        namedElement.HasModule() && !namedElement.ContainsGenericParameters)
                    {
                        var elementSwiftName = SwiftTypeName.FromModuleQualifiedName(namedElement.Name);
                        if (typeDatabase.TryGetTypeRecord(elementSwiftName, out var elementRecord) &&
                            elementRecord.Kind == TypeRecordKind.Enum &&
                            !elementRecord.Flags.HasFlag(TypeRecordFlags.SimpleEnum))
                        {
                            skipDetails = $"Async tuple return contains non-simple enum '{namedElement.Name}' which is non-blittable in callback.";
                            return SkipReason.UnsupportedSignature;
                        }
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Gets the projected C# type for a property using the same resolution as PropertyHandler.
    /// </summary>
    public static string? GetProjectedPropertyType(
        PropertyDecl property,
        ITypeDatabase typeDatabase)
    {
        var skipReason = CanEmitProperty(property, typeDatabase, out _, out var projectedTypeName);
        if (skipReason != null)
            return null;
        return projectedTypeName;
    }

    /// <summary>
    /// Gets the projected C# return type for a method using the same resolution as MethodHandler.
    /// </summary>
    public static string? GetProjectedMethodReturnType(
        MethodDecl method,
        ITypeDatabase typeDatabase)
    {
        var skipReason = CanEmitMethod(method, typeDatabase, out _, out var projectedReturnTypeName);
        if (skipReason != null)
            return null;
        return projectedReturnTypeName;
    }

    /// <summary>
    /// Gets the projected C# return type for a subscript.
    /// </summary>
    public static string? GetProjectedSubscriptReturnType(
        SubscriptDecl subscript,
        ITypeDatabase typeDatabase)
    {
        var skipReason = CanEmitSubscript(subscript, typeDatabase, out _, out var projectedReturnTypeName);
        if (skipReason != null)
            return null;
        return projectedReturnTypeName;
    }

    /// <summary>
    /// Recursively checks whether a TypeSpec contains a tuple with unsupported elements
    /// (closures or types that resolve to AnyType). Also checks inside Optional/generic wrappers. (C1)
    /// </summary>
    private static bool ContainsUnsupportedTupleElement(TypeSpec? typeSpec, ITypeDatabase typeDatabase)
    {
        if (typeSpec == null)
            return false;

        switch (typeSpec)
        {
            case TupleTypeSpec tuple when !tuple.IsEmptyTuple:
                foreach (var element in tuple.Elements)
                {
                    if (element is ClosureTypeSpec)
                        return true;
                    if (element is TupleTypeSpec)
                        return true;
                    if (element is NamedTypeSpec namedElement && namedElement.HasModule())
                    {
                        var record = typeDatabase.GetTypeRecordOrAnyType(namedElement);
                        if (record.CSharpTypeName.FullyQualifiedName.Contains("AnyType"))
                            return true;
                    }
                    if (ContainsUnsupportedTupleElement(element, typeDatabase))
                        return true;
                }
                return false;

            case NamedTypeSpec named when named.GenericParameters.Count > 0:
                // Check inside Optional<T> and other generic wrappers
                foreach (var genericParam in named.GenericParameters)
                {
                    if (ContainsUnsupportedTupleElement(genericParam, typeDatabase))
                        return true;
                }
                return false;

            default:
                return false;
        }
    }

    /// <summary>
    /// Detects synthesized Codable members: encode(to: any Encoder) and init(from: any Decoder).
    /// These are always unusable because Encoder/Decoder are unresolvable existential protocols.
    /// </summary>
    private static bool IsSynthesizedCodableMember(MethodDecl method)
    {
        // encode(to: any Encoder) — always exactly 2 elements in CSSignature (return + encoder param)
        if (!method.IsConstructor && method.Name == "encode" &&
            method.CSSignature.Count == 2 &&
            HasEncoderDecoderParam(method.CSSignature[1], "Encoder"))
            return true;

        // init(from: any Decoder) — constructor with exactly 2 elements (return + decoder param)
        if (method.IsConstructor &&
            method.CSSignature.Count == 2 &&
            HasEncoderDecoderParam(method.CSSignature[1], "Decoder"))
            return true;

        return false;
    }

    /// <summary>
    /// Checks if an argument's Swift type spec references the given Encoder/Decoder protocol.
    /// </summary>
    private static bool HasEncoderDecoderParam(ArgumentDecl arg, string protocolName)
    {
        var typeStr = arg.SwiftTypeSpec?.ToString() ?? "";
        return typeStr.Contains($"Swift.{protocolName}");
    }

    // ==================== Synthesized Protocol Member Detection ====================

    /// <summary>
    /// Returns true for properties that are synthesized by Swift protocol conformance and
    /// should be suppressed in favor of .NET equivalents (e.g., hashValue → GetHashCode()).
    /// Only matches instance members on types conforming to the relevant protocol.
    /// </summary>
    public static bool IsSynthesizedProtocolProperty(PropertyDecl property, TypeDecl typeDecl)
    {
        if (property.IsStatic)
            return false;

        if (property.Name == "hashValue"
            && GetConformances(typeDecl).Any(c => c.Protocol.Name == "Hashable"))
            return true;

        return false;
    }

    /// <summary>
    /// Returns true for methods that are synthesized by Swift protocol conformance and
    /// should be suppressed in favor of .NET equivalents (e.g., hash(into:) → GetHashCode()).
    /// Only matches instance methods on types conforming to the relevant protocol.
    /// </summary>
    public static bool IsSynthesizedProtocolMethod(MethodDecl method, TypeDecl typeDecl)
    {
        if (method.IsConstructor)
            return false;

        if (method.MethodType == MethodType.Static)
            return false;

        if (method.Name == "hash"
            && method.CSSignature.Skip(1).Any(a => a.Name == "into")
            && GetConformances(typeDecl).Any(c => c.Protocol.Name == "Hashable"))
            return true;

        return false;
    }

    /// <summary>
    /// Gets the conformances for a type declaration. Conformances are declared individually
    /// on ClassDecl, StructDecl, and EnumDecl (not on the base TypeDecl).
    /// </summary>
    private static IEnumerable<TypeConformance> GetConformances(TypeDecl typeDecl)
    {
        return typeDecl switch
        {
            ClassDecl c => c.Conformances,
            StructDecl s => s.Conformances,
            EnumDecl e => e.Conformances,
            _ => Enumerable.Empty<TypeConformance>()
        };
    }

    // ==================== Emittable Member Count (Opaque Type Pre-Scan) ====================

    /// <summary>
    /// Pre-scans a type's members to count how many are emittable vs skipped.
    /// Uses the same gates as actual emission to ensure accurate counts.
    /// Synthesized members (e.g., hashValue for Hashable) count as available (not skipped).
    /// </summary>
    public static (int emittable, int skipped) CountEmittableMembers(TypeDecl typeDecl, ITypeDatabase typeDatabase)
    {
        int emittable = 0;
        int skipped = 0;

        // Count properties
        foreach (var property in typeDecl.Properties)
        {
            if (IsSynthesizedProtocolProperty(property, typeDecl))
            {
                // Synthesized members count as available — functionality exists via .NET equivalent
                emittable++;
                continue;
            }

            var skipReason = CanEmitProperty(property, typeDatabase, out _, out _);
            if (skipReason == null)
                emittable++;
            else
                skipped++;
        }

        // Count methods (Methods is on the base TypeDecl, no switch needed)
        foreach (var method in typeDecl.Methods)
        {
            // Accessors are property getter/setter implementations, not standalone public methods.
            // Module-internal methods cannot be called from external consumers.
            // Both are excluded from public API shape, matching the emit paths in IHandler.cs
            // and EnumHandler.SimpleEnum.cs.
            if (method.IsAccessor || method.IsModuleInternal)
                continue;

            if (IsSynthesizedProtocolMethod(method, typeDecl))
            {
                emittable++;
                continue;
            }

            if (method.IsConstructor)
            {
                emittable++;
                continue;
            }

            var methodSkipReason = ShouldSkipMethodEmission(method, typeDatabase, out _);
            if (methodSkipReason == null)
                emittable++;
            else
                skipped++;
        }

        return (emittable, skipped);
    }

    /// <summary>
    /// Apple framework types that are static classes in .NET iOS.
    /// In Swift these are typically RawRepresentable structs (NSString-backed),
    /// but .NET iOS maps them to static classes with string constants.
    /// Static classes cannot be used as variables, parameters, return types,
    /// or generic type arguments (CS0718/CS0723).
    /// Delegates to <see cref="ValidationRuleSet.IsNetStaticClassType"/> as the canonical implementation.
    /// </summary>
    internal static bool IsNetStaticClassType(string moduleQualifiedName)
        => ValidationRuleSet.IsNetStaticClassType(moduleQualifiedName);
}
