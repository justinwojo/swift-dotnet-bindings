// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.CodeDom.Compiler;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

[assembly: InternalsVisibleTo("Swift.Bindings.Unit.Tests")]

namespace BindingsGeneration;

/// <summary>
/// Factory class for creating instances of PropertyHandler.
/// </summary>
public class PropertyHandlerFactory : IFactory<BaseDecl, IPropertyHandler>
{
    private readonly ILogger _handlerLogger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PropertyHandlerFactory"/> class.
    /// </summary>
    /// <param name="loggerFactory">The logger factory instance.</param>
    public PropertyHandlerFactory(ILoggerFactory loggerFactory)
    {
        _handlerLogger = loggerFactory.CreateLogger<PropertyHandler>();
    }

    public bool Handles(BaseDecl decl)
    {
        return decl is PropertyDecl;
    }

    public IPropertyHandler Construct()
    {
        return new PropertyHandler(_handlerLogger);
    }
}

/// <summary>
/// Handler class for property declarations that generates the binding code for Swift properties.
/// </summary>
public class PropertyHandler : BaseHandler, IPropertyHandler
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PropertyHandler"/> class.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    public PropertyHandler(ILogger logger) : base(logger)
    {
    }

    /// <inheritdoc/>
    public IEnvironment Marshal(BaseDecl baseDecl, ITypeDatabase typeDatabase)
    {
        if (baseDecl is not PropertyDecl propertyDecl)
        {
            throw new ArgumentException("The provided decl must be a PropertyDecl.", nameof(baseDecl));
        }
        return new PropertyEnvironment(propertyDecl, typeDatabase);
    }

    /// <inheritdoc/>
    public void Emit(CSharpWriter csWriter, SwiftWriter swiftWriter, IEnvironment env, Conductor conductor, TypeHandlerContext context)
    {
        // This will emit the C# equivalent of the Swift property.
        // To achieve this, the process is divided into the following steps:
        // 1. Check if accessor methods can be emitted (no unsupported types)
        // 2. Emit Accessor Methods: Generate the C# methods that correspond to the Swift property's accessors (getter, setter, etc.).
        // 3. Emit Property Definition: Define the C# property itself, including its type, name, and accessors.
        //    This step utilizes the previously generated accessor methods to implement the property's behavior.

        var propertyEnv = (PropertyEnvironment)env;
        // Inject composition collector into existing ExistentialHandler if not already set.
        // Marshal() creates environments without the collector; Emit() has the context.
        if (context.CompositionCollector != null)
            propertyEnv.ExistentialHandler.SetCompositionCollector(context.CompositionCollector);
        // Publish the module emission context (and, through its setter, the conformer oracle) onto
        // this property environment so a get-only existential getter can project a PAT-with-conformers
        // existential to ExistentialUnion. Direction safety is gated by allowUnionProjection below.
        propertyEnv.EmissionContext = context.GetEmissionContext();
        var propertyDecl = propertyEnv.PropertyDecl;

        // Register the per-module SBW_CreateError_{module} helper if this property is a
        // throwing closure (optionally Optional-wrapped), BEFORE the setter's Swift wrapper
        // and the C# binding's wrapper-symbol contract check. The non-optional closure-setter
        // branch in PropertyWrapperEmitter forwards the closure natively without funneling
        // through the adapter, so the C# setter callback's SBW_CreateError reference would
        // otherwise be unregistered → stripped → CS0103. See SwiftErrorMintEmitter.EmitForPropertyIfNeeded.
        SwiftErrorMintEmitter.EmitForPropertyIfNeeded(swiftWriter, propertyDecl, context.GetEmissionContext());

        // reportDetailSuffix is appended to the report row ONLY. The same details string feeds the
        // `// Unsupported:` comment in the generated C#, and that comment's text is a compared
        // artifact — enriching it there would move generated source for a diagnostics-only change.
        void SkipProperty(SkipReason reason, string details, string reportDetailSuffix = "")
        {
            // Record for binding-report.json AND emit an `// Unsupported:` tombstone in the
            // generated C# so consumers can `grep` to see *why* the property is missing.
            // Mirrors MethodHandler's skip pattern (UnsupportedCommentEmitter.EmitMemberSkipped).
            // Does NOT touch propertyDecl.WasEmitted — that flag is only set after successful
            // accessor emission downstream (line ~808 sync, ~1308 async).
            ReportCollector.RecordMemberSkipped(propertyDecl, reason, details + reportDetailSuffix);
            UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, propertyDecl.Name, BindingItemKind.Property, reason, details, containingDecl: propertyDecl.ParentDecl);
        }

        // Pipeline: property-level bound generic gates (bare generic, non-ISwiftObject, unsatisfied constraint)
        var pipeline = new MemberValidationPipeline(propertyEnv.TypeDatabase);
        var propertyValidation = pipeline.ValidatePropertyEmission(propertyDecl, null);
        if (!propertyValidation.ShouldEmit)
        {
            SkipProperty(propertyValidation.Reason ?? SkipReason.Unknown, propertyValidation.Details ?? "");
            return;
        }

        // Handle AsyncStream properties - emit as IAsyncEnumerable<T>. IsAsyncStream now admits
        // AsyncThrowingStream too; the throwing variant's finish(throwing:) termination is surfaced
        // through a separate Swift producer-error callback that faults the channel so await foreach
        // rethrows (see EmitAsyncStreamProperty / AsyncStreamEmitter).
        bool isAsyncStream = propertyEnv.AsyncStreamHandler.IsAsyncStream(propertyDecl.SwiftTypeSpec);
        if (isAsyncStream)
        {
            if (!propertyEnv.AsyncStreamHandler.IsSupportedAsyncStream(propertyDecl.SwiftTypeSpec))
            {
                _logger.LogWarning($"PropertyHandler: Skipping AsyncStream property {propertyDecl.Name} - element type not supported.");
                SkipProperty(SkipReason.UnsupportedAsyncStream, "AsyncStream element type is not supported.");
                return;
            }
            if (context.PInvokeHelperContext != null)
            {
                SkipProperty(SkipReason.GenericTypeCallback,
                    "AsyncStream property requires [UnmanagedCallersOnly] callback inside generic type.");
                return;
            }
            // Custom actor AsyncStream properties are emitted as `Task { for await e in await __self.prop { ... } }`.
            // The `await` on the property access hops to the actor's serial executor; the stream itself
            // is Sendable and iterates without further isolation. Parameterized-protocol element types
            // are still blocked: the @_cdecl top-level function can't spell iOS 16+ parameterized
            // protocol types at an earlier deployment target.
            if (!propertyDecl.IsStatic && propertyDecl.ParentDecl is ClassDecl { IsActor: true } &&
                WrapperValidation.StreamContainsParameterizedProtocol(propertyDecl.SwiftTypeSpec, propertyEnv.TypeDatabase))
            {
                SkipProperty(SkipReason.ActorIsolatedAsyncStream,
                    "Actor AsyncStream property has parameterized-protocol element type (@_cdecl wrapper cannot spell iOS 16+ parameterized protocol).");
                return;
            }
            EmitAsyncStreamProperty(csWriter, swiftWriter, propertyEnv, propertyDecl, context.GetEmissionContext(), context.PropertyRenames);
            propertyDecl.MarkEmitted();
            RecordPropertyApiManifestEntry(context.GetEmissionContext(), propertyDecl, propertyEnv.TypeDatabase);
            ReportCollector.RecordMemberEmitted(propertyDecl);
            return;
        }

        // Handle existential types (any Protocol) - check if supported (0-8 protocols)
        bool isExistential = propertyEnv.ExistentialHandler.IsExistential(propertyDecl.SwiftTypeSpec);
        if (isExistential)
        {
            var protocolList = propertyEnv.ExistentialHandler.ToProtocolListTypeSpec(propertyDecl.SwiftTypeSpec);
            if (protocolList == null || !propertyEnv.ExistentialHandler.IsSupportedExistential(protocolList))
            {
                _logger.LogWarning($"PropertyHandler: Skipping property {propertyDecl.Name} with unsupported existential (9+ protocols).");
                SkipProperty(SkipReason.UnsupportedExistential, "Existential contains unsupported protocol count.");
                return;
            }
        }

        // Handle Optional-wrapped existential types like (any DataCaching)?
        bool isOptionalExistential = propertyEnv.ExistentialHandler.IsOptionalExistential(propertyDecl.SwiftTypeSpec);
        if (isOptionalExistential)
        {
            var innerProtocolList = propertyEnv.ExistentialHandler.UnwrapOptionalExistential(propertyDecl.SwiftTypeSpec);
            if (innerProtocolList == null || !propertyEnv.ExistentialHandler.IsSupportedExistential(innerProtocolList))
            {
                _logger.LogWarning($"PropertyHandler: Skipping property {propertyDecl.Name} with unsupported Optional-wrapped existential.");
                SkipProperty(SkipReason.UnsupportedExistential, "Optional existential contains unsupported protocol count.");
                return;
            }
        }

        // Handle closure properties (property type is a closure/function type)
        bool isClosure = propertyEnv.ClosureHandler.IsClosure(propertyDecl);
        bool isSetterOnlyClosure = false;
        bool isGetterOnlyClosure = false;
        if (isClosure)
        {
            var closureTypeSpec = propertyEnv.ClosureHandler.GetClosureTypeSpec(propertyDecl);
            // allowInOutArguments: false — a closure-typed property is read back OUT to C# through
            // the invoke-thunk lane, which has no write-back cell for a closure `inout` parameter.
            if (closureTypeSpec == null || !propertyEnv.ClosureHandler.IsSupportedClosure(closureTypeSpec, allowInOutArguments: false))
            {
                _logger.LogWarning($"PropertyHandler: Skipping closure property {propertyDecl.Name} with unsupported closure type.");
                SkipProperty(SkipReason.UnsupportedClosure, "Closure type is not supported.");
                return;
            }
            // Async closure-typed properties cannot be safely stored. The async-throwing
            // and async-non-throwing baselines bridge closure *invocation* inside an
            // async outer method frame (Task { await closure(args) } via
            // withCheckedThrowingContinuation). A property setter is sync and only
            // needs to *store* the closure, but Swift has no way to synthesize a
            // (Args...) async (throws) -> T closure value from a C# (funcPtr, context)
            // pair without that bridge. Without the skip, PInvokeEmitter emits a
            // Swift.AnyType placeholder for the setter argument (asyncBridgeEligible
            // is false on accessor frames) and MethodMarshalPlanBuilder + the
            // marshalling emitter disagree on the handle declaration site.
            if (closureTypeSpec.IsAsync)
            {
                _logger.LogWarning($"PropertyHandler: Skipping closure property {propertyDecl.Name} — async closure-typed properties cannot be stored via a sync accessor (no Swift-side closure synthesis from a C# function pointer).");
                SkipProperty(SkipReason.UnsupportedClosure,
                    "Async closure-typed properties cannot be stored via a sync accessor: Swift cannot synthesize a (Args...) async (throws) -> T closure from a C# (funcPtr, context) pair.");
                return;
            }
            // The getter hands the closure back for C# to call, and only the invoke thunk calls it
            // correctly — which a getter has only on the @_cdecl wrapper route. A shape the thunk
            // cannot carry, or a getter the wrapper cannot take, drops the getter; the setter
            // (callback) marshalling still works, so the property is emitted setter-only when it
            // has one. Mirrors MemberEmissionValidator.IsSetterOnlyClosureProperty.
            var getterRefusal = PropertyWrapperEmitter.GetClosureGetterRefusal(
                propertyDecl, closureTypeSpec, propertyEnv.TypeDatabase, propertyEnv.ClosureHandler);
            if (getterRefusal != null)
            {
                isSetterOnlyClosure = true;
            }
            // Setter-only closures require a setter accessor — skip if none available.
            if (isSetterOnlyClosure && !propertyDecl.Accessors.Any(a => a is SetAccessorDecl))
            {
                _logger.LogWarning($"PropertyHandler: Skipping closure property {propertyDecl.Name} — getter-only closure C# cannot invoke ({getterRefusal}).");
                SkipProperty(SkipReason.UnsupportedClosure, MemberEmissionValidator.ReturnedClosureRefusalDetails(getterRefusal!));
                return;
            }
            // The setter's twin: a setter the direct lane refuses is dropped and the getter stays.
            // Mirrors MemberEmissionValidator.IsGetterOnlyClosureProperty, which the pipeline above
            // consulted before letting the property through.
            if (!isSetterOnlyClosure &&
                MemberEmissionValidator.IsGetterOnlyClosureProperty(propertyDecl, propertyEnv.TypeDatabase, out var setterGap))
            {
                isGetterOnlyClosure = true;
                ReportCollector.RecordMemberDegraded(propertyDecl, propertyDecl.ParentDecl, SkipReason.UnsupportedClosure,
                    "Setter not bound, getter kept: " + MemberEmissionValidator.UnmodelledClosureSetterDetails(setterGap));
            }
        }

        bool processed = propertyEnv.TypeDatabase.TryGetTypeRecord(propertyDecl.SwiftTypeSpec, out var typeRecord);

        // Generic type parameters (τ_0_0 etc.) and bound generics (Optional<T>) won't have type records in the database
        bool isGenericTypeParam = TypeSpecHelpers.IsGenericTypeParameter(propertyDecl.SwiftTypeSpec) &&
                                  propertyDecl.ParentDecl is TypeDecl gtParent && gtParent.IsGeneric;
        bool isBoundGeneric = propertyEnv.BoundGenericsHandler.IsBoundGeneric(propertyDecl);

        // Only skip if not an existential, Optional-existential, closure, generic type param, or bound generic
        if (!processed && !isExistential && !isOptionalExistential && !isClosure && !isGenericTypeParam && !isBoundGeneric)
        {
            _logger.LogWarning($"PropertyHandler: Couldn't process property {propertyDecl.Name} of type {propertyDecl.SwiftTypeSpec}. Skipping.");
            SkipProperty(SkipReason.UnsupportedType, $"Type resolution failed for property type '{propertyDecl.SwiftTypeSpec}'.");
            return;
        }

        if (propertyDecl.Accessors.Count == 0)
        {
            // No public accessors, so we don't need to emit anything
            SkipProperty(SkipReason.UnsupportedType, "Property has no public accessors to emit.");
            return;
        }

        // Bare generic, non-ISwiftObject, and unsatisfied constraint gates are now
        // in MemberValidationPipeline.ValidatePropertyEmission (called above).

        // Build generic context early — needed for bound generic translation, factory projection, and getter/setter emission.
        var propertyGenericContext = propertyDecl.ParentDecl is TypeDecl propParentType && propParentType.IsGeneric
            ? GenericContext.FromType(propParentType)
            : (GenericContext?)null;

        // A get-only existential property getter is a pure-read position, so a PAT-with-conformers
        // existential may project to ExistentialUnion (read-only try-cast). A settable property shares
        // ONE C# type across getter and setter, and ExistentialUnion has no input marshalling, so an
        // emitted setter forces the type back to object. For a non-closure existential property
        // accessorsToEmit (computed below) equals propertyDecl.Accessors, so checking the decl's
        // accessors here is equivalent to "will emit a public setter". This SAME flag gates both (a) the
        // public property type immediately below and (b) whether the engine is wired onto the accessor
        // env that emits the backing getter method (further below) — they MUST agree, else a settable
        // property would expose `object` publicly while its backing getter returns ExistentialUnion.
        bool isGetOnlyProperty = !propertyDecl.Accessors.OfType<SetAccessorDecl>().Any();
        // A property that witnesses a protocol requirement implements the interface property, which
        // keeps an existential at `object`; the union would be CS0738 (ProtocolRequirementWitness).
        bool witnessesRequirement = ProtocolRequirementWitness.WitnessesConformedRequirement(
            propertyDecl.ParentDecl, propertyDecl.Name, isProperty: true);
        bool unionEligibleProperty = isGetOnlyProperty && !witnessesRequirement;

        string csTypeName;
        if (isExistential)
        {
            var protocolList = propertyEnv.ExistentialHandler.ToProtocolListTypeSpec(propertyDecl.SwiftTypeSpec)!;
            csTypeName = propertyEnv.ExistentialHandler.GetPublicExistentialType(protocolList, allowUnionProjection: unionEligibleProperty);
        }
        else if (isOptionalExistential)
        {
            var innerProtocolList = propertyEnv.ExistentialHandler.UnwrapOptionalExistential(propertyDecl.SwiftTypeSpec)!;
            var publicInnerType = propertyEnv.ExistentialHandler.GetPublicExistentialType(innerProtocolList);
            if (publicInnerType == "object")
            {
                // Inner protocol not in TypeDatabase — can't properly convert
                // SwiftOptional<ExistentialContainer> to a meaningful nullable type.
                _logger.LogWarning($"PropertyHandler: Skipping optional existential property {propertyDecl.Name} - inner protocol resolves to fallback.");
                SkipProperty(SkipReason.AnyTypeFallback, "Optional existential inner protocol not in TypeDatabase.");
                return;
            }
            csTypeName = propertyEnv.ExistentialHandler.GetPublicOptionalExistentialType(innerProtocolList);
        }
        else if (isClosure)
        {
            var closureTypeSpec = propertyEnv.ClosureHandler.GetClosureTypeSpec(propertyDecl)!;
            // Check if it's an optional closure and use nullable delegate type if so
            bool isOptionalClosure = propertyEnv.ClosureHandler.IsOptionalClosure(propertyDecl.SwiftTypeSpec);
            csTypeName = isOptionalClosure
                ? propertyEnv.ClosureHandler.GetCSharpOptionalDelegateType(propertyDecl.SwiftTypeSpec)
                : propertyEnv.ClosureHandler.GetCSharpDelegateType(closureTypeSpec);
        }
        else if (propertyEnv.BoundGenericsHandler.IsBoundGeneric(propertyDecl))
        {
            // Non-ISwiftObject and unsatisfied constraint gates moved to pipeline.
            // Existential check stays inline (feeds skip logic that requires emission context).
            if (propertyEnv.BoundGenericsHandler.TryGetFirstExistentialTypeArgument(propertyDecl.SwiftTypeSpec, out var existentialType))
            {
                if (!propertyEnv.BoundGenericsHandler.IsContainerWithSupportedDirectExistential(propertyDecl.SwiftTypeSpec))
                {
                    _logger.LogWarning($"PropertyHandler: Skipping property {propertyDecl.Name} with unsupported existential generic argument '{existentialType}'.");
                    SkipProperty(SkipReason.UnsupportedExistential, $"Bound generic contains existential type argument '{existentialType}'.");
                    return;
                }
            }

            // Bound generic property types use TranslateBoundGenericTypeToCSharp for the raw ABI
            // type name (e.g., SwiftOptional<SwiftArray<int>>). WrapperEmitter uses this raw type for
            // marshalling in getter/setter bodies. The public property type (e.g., IReadOnlyList<int>?)
            // is resolved separately by the factory call below.
            // NOTE: Intentionally uses GenericContext.Empty (not propertyGenericContext) so that generic
            // type params (τ_0_0) resolve to AnyType. This causes the AnyType skip below to fire for
            // bound generics containing unresolvable generic params (e.g., Optional<Array<Foo<τ_0_0>>>).
            // Without this, the property would be emitted with ABI type but WrapperEmitter's getter body
            // applies public type conversions (Array→IReadOnlyList), causing a type mismatch (CS0266).
            // The factory projection (with GenericContext) runs after and correctly overrides csTypeName
            // for types it CAN project (standard containers without user-defined bound generics).
            // Deferred to 5B: once WrapperEmitter is replaced by plan-based rendering, use GenericContext.
            csTypeName = propertyEnv.BoundGenericsHandler.TranslateBoundGenericTypeToCSharp(propertyDecl);
        }
        else if (TypeSpecHelpers.IsGenericTypeParameter(propertyDecl.SwiftTypeSpec) &&
                 propertyDecl.ParentDecl is TypeDecl genericParentType && genericParentType.IsGeneric)
        {
            // Property type is a generic type parameter (e.g., T in Wrapper<T>)
            var genCtx = GenericContext.FromType(genericParentType);
            var typeName = (propertyDecl.SwiftTypeSpec as NamedTypeSpec)?.Name;
            if (typeName != null && genCtx.TryResolve(typeName, out var resolved))
                csTypeName = resolved;
            else if (typeRecord != null)
                csTypeName = typeRecord.CSharpTypeName.FullyQualifiedName;
            else
            {
                _logger.LogWarning($"PropertyHandler: Skipping property {propertyDecl.Name} - generic param not resolvable and no type record.");
                SkipProperty(SkipReason.AnyTypeFallback, $"Generic type parameter not resolvable for property {propertyDecl.Name}.");
                return;
            }
        }
        else if (typeRecord != null)
        {
            csTypeName = typeRecord.CSharpTypeName.FullyQualifiedName;
        }
        else
        {
            _logger.LogWarning($"PropertyHandler: Skipping property {propertyDecl.Name} - type not resolved.");
            SkipProperty(SkipReason.UnsupportedType, $"Property type not resolved for {propertyDecl.Name}.");
            return;
        }

        // Apply idiomatic type projection (SwiftString -> string, SwiftArray -> IReadOnlyList, etc.)
        // This unifies property types with method return types.
        // Skip for existential/optional-existential properties — their types are already
        // determined by ExistentialHandler and shouldn't be overridden by generic Optional handling.
        // For bound generics, the factory with GenericContext may project correctly even if the raw
        // ABI name contains AnyType (e.g., Optional<τ_0_0> → T0? when GenericContext resolves τ_0_0).
        if (!isExistential && !isOptionalExistential)
        {
            var projection = s_projectionFactory.Project(propertyDecl.SwiftTypeSpec, new ProjectionContext
            {
                TypeDatabase = propertyEnv.TypeDatabase,
                IsParameter = false,
                GenericContext = propertyGenericContext,
                RawSpellingLacksGenericContext = true,
                // This projection OVERRIDES the type name for container-shaped properties, so it needs
                // the same module context the scalar existential path above already has: an element
                // owned by a sibling module must name that module, or `[any SiblingProtocol]` emits a
                // bare element interface the consuming assembly cannot resolve.
                CurrentModuleName = propertyEnv.ExistentialHandler.CurrentModuleName
            });
            if (projection != null)
            {
                csTypeName = projection.PublicType;
            }
        }

        // F1: Narrow nint/nuint properties to int/uint for idiomatic C#.
        // P/Invoke accessor methods still use nint; getter/setter add casts.
        // Only narrow non-existential, non-closure properties.
        bool isNarrowedNint = false;
        string? nativePropertyType = null;
        if (!isExistential && !isOptionalExistential && !isClosure)
        {
            var narrowed = NativeIntOverloadEmitter.NarrowNativeIntType(csTypeName);
            if (narrowed != csTypeName)
            {
                nativePropertyType = csTypeName;
                csTypeName = narrowed;
                isNarrowedNint = true;
            }
        }

        // An async property of a generic class reaches C# as a Get{Name}Async method, which the
        // generic-parent async bridge decides on from the Swift type, not from this projection:
        // a result such as `Response<Value>` has no property projection here yet binds as a
        // method. Route it before the AnyType gate so the bridge's own verdict is the one reported.
        if (context.PInvokeHelperContext != null
            && propertyDecl.Accessors.Any(a => a.Method.IsAsync && a is GetAccessorDecl)
            && propertyDecl.Accessors.FirstOrDefault(a => a.Method.IsAsync && a is GetAccessorDecl) is { } asyncGetter
            && GenericParentAsyncBridgeEmitter.Evaluate(AsAsyncPropertyMethodProbe(asyncGetter.Method, propertyDecl), propertyEnv.TypeDatabase).IsCandidate)
        {
            EmitAsyncPropertyAsMethods(csWriter, swiftWriter, propertyDecl, propertyEnv, conductor, context);
            return;
        }

        // Skip properties with AnyType - the accessor methods will be skipped due to unsupported types.
        // This check runs AFTER factory projection, so types that the factory can resolve (e.g.,
        // Optional<τ_0_0> with GenericContext) won't be incorrectly skipped.
        if (csTypeName.Contains("AnyType"))
        {
            _logger.LogWarning($"PropertyHandler: Skipping property {propertyDecl.Name} with unsupported AnyType in type {csTypeName}.");
            SkipProperty(
                SkipReason.AnyTypeFallback,
                $"Property type resolved to AnyType ({csTypeName}).",
                UnresolvedAppleTypes.DescribeSuffix(
                    new[] { propertyDecl.SwiftTypeSpec }, propertyEnv.TypeDatabase, propertyDecl.ModuleDecl?.Name));
            return;
        }

        // Async properties: emit as Task-returning methods (C# properties can't be async).
        // Route the async getter through MethodHandler's async emission pipeline.
        if (propertyDecl.Accessors.Any(a => a.Method.IsAsync))
        {
            EmitAsyncPropertyAsMethods(csWriter, swiftWriter, propertyDecl, propertyEnv, conductor, context);
            return;
        }

        // Get the C# property name, handling reserved keywords, special cases, and type collisions.
        // Property/nested-type collisions are resolved by renaming the property (not the type),
        // computed by ComputePropertyRenames in the parent type handler.
        var baseName = NameProvider.GetPropertyName(propertyDecl, propertyDecl.ParentDecl as TypeDecl);
        var propertyName = NameProvider.GetFinalMemberName(baseName, context.PropertyRenames);
        // Apply the enum property-only rename channel (Image -> ImageValue) for an enum computed
        // property that collides with a same-named case constructor. Keyed on the post-PropertyRenames
        // name; null (and thus a no-op) for every non-enum-collision property.
        propertyName = NameProvider.GetFinalMemberName(propertyName, context.EnumPropertyRenames);
        // Record the settled name. This is the only point that has seen every property-side naming
        // scheme, so the module database's rename ledger reads it rather than re-deriving a name
        // from a sibling set it no longer has.
        propertyDecl.MarkEmittedCSharpName(propertyName);

        // For setter-only closures, filter out getter accessors — the callback (setter) path works
        // but the getter (invocation) path can't marshal the closure's non-primitive parameters.
        var accessorsToEmit = isSetterOnlyClosure
            ? propertyDecl.Accessors.Where(a => a is SetAccessorDecl).ToList()
            : isGetterOnlyClosure
                ? propertyDecl.Accessors.Where(a => a is not SetAccessorDecl).ToList()
                : propertyDecl.Accessors.ToList();

        // Issue #33: Determine wrapper strategy (thunk / @_cdecl / ObjC override) BEFORE the preflight.
        // The preflight's `ContainsPlaceholder` check builds the accessor signature by calling
        // `SignatureHandler.GetWrapperSignature()`, which routes through
        // `MethodSignature.HandleReturnType()`. When the accessor will be emitted through the
        // @_cdecl property-wrapper path, HandleReturnType's String-Utf8Slice branch (line ~433)
        // and decomposed-optional branch (line ~443) both gate on `UsesCdeclPropertyWrapper`.
        // Previously that flag was only set inside the real emission loop (~579), so preflight
        // silently took the factory-projection path, passed, then real emission went down a
        // different branch that could resolve the return type to AnyType — emitting an orphaned
        // accessor P/Invoke with no matching public property body. Compute wrapper eligibility
        // here and propagate `UsesCdeclPropertyWrapper` to the MethodDecl before preflight so
        // both phases see the same `HandleReturnType` branch.
        // AccessorDecl is a record — structural equality/hashing includes Method, whose
        // UsesCdeclPropertyWrapper flag we mutate below. Keying the dictionary on the record
        // would invalidate the hash as soon as we set that flag. Use reference equality so the
        // emission loop can still locate entries by the original accessor instance.
        var accessorThunkFlags = new Dictionary<AccessorDecl, bool>(ReferenceEqualityComparer.Instance);
        var accessorCdeclFlags = new Dictionary<AccessorDecl, bool>(ReferenceEqualityComparer.Instance);
        bool needsObjCOverrideWrapper = false;
        foreach (var accessor in accessorsToEmit)
        {
            bool thunkEligible = false;
            bool cdeclEligible = false;
            accessor.Method.IsAccessor = true;
            if (conductor.TryGetMethodHandler(accessor.Method, out var preflightCheckHandler))
            {
                var preflightCheckEnv = (MethodEnvironment)preflightCheckHandler.Marshal(accessor.Method, propertyEnv.TypeDatabase);
                // Try native ARM64 thunk first (preferred over @_cdecl)
                thunkEligible = NativeThunkEmitter.ShouldEmitThunk(preflightCheckEnv);
                if (!thunkEligible)
                {
                    cdeclEligible = WrapperValidation.DeterminePropertyWrapperDecision(propertyDecl, preflightCheckEnv, accessor) == WrapperDecision.WrapperRequired;
                    // Only check ObjC override if no accessor got @_cdecl or thunk
                    if (!cdeclEligible && !needsObjCOverrideWrapper)
                        needsObjCOverrideWrapper = ObjCOverridePropertyWrapperEmitter.ShouldEmitWrapper(propertyDecl, preflightCheckEnv);
                }
            }
            accessorThunkFlags[accessor] = thunkEligible;
            accessorCdeclFlags[accessor] = cdeclEligible;

            // Propagate @_cdecl flag to MethodDecl so the preflight's Marshal() sees the same
            // branch selection as real emission. The flag is persistent on the decl — real
            // emission re-sets it to the same value at line 579 (idempotent). If the property
            // is ultimately skipped, the flag is harmless because no accessor emission runs.
            if (cdeclEligible)
                accessor.Method.UsesCdeclPropertyWrapper = true;
        }

        // Check if all accessor methods can be emitted before actually emitting them.
        // If any accessor would be skipped (due to unsupported types like AnyType),
        // skip the entire property to avoid generating a property that references non-existent methods.
        foreach (var accessor in accessorsToEmit)
        {
            if (conductor.TryGetMethodHandler(accessor.Method, out var methodHandler))
            {
                // Preflight must mirror actual accessor emission behavior.
                // Note: This mutation is persistent on the MethodDecl graph, but idempotent —
                // property accessor methods should always have IsAccessor = true. The same
                // flag is set again in the emission loop below.
                accessor.Method.IsAccessor = true;
                var accessorEnv = (MethodEnvironment)methodHandler.Marshal(accessor.Method, propertyEnv.TypeDatabase);
                if (context.PInvokeHelperContext != null && accessorEnv.PInvokeHelperContext == null)
                {
                    accessorEnv = new MethodEnvironment(accessorEnv.MethodDecl, accessorEnv.TypeDatabase, accessorEnv.SiblingPropertyNames, context.PInvokeHelperContext, context.CompositionCollector);
                }
                // Inject composition collector into accessor's ExistentialHandler
                if (context.CompositionCollector != null)
                    accessorEnv.ExistentialHandler.SetCompositionCollector(context.CompositionCollector);
                // Closed-static-factory bypass: parent-PAT constraints inherited by a static
                // accessor whose return type is a fully closed bound generic of the parent
                // are irrelevant — see ClosedStaticFactoryGate for the rule.
                //
                // For the general case, use the accessor-own variant of the predicate:
                // parent-baseline conformances (those inherited from the parent type's
                // generic-param declaration) are ignored regardless of whether the protocol
                // is supported. The parent type's own where clause already governs them,
                // and per-conformer CSM emission supplies witness tables when needed.
                // Only constraints introduced by the accessor's OWN generic parameters
                // (the standard MethodHandler case) still block here.
                if (!ClosedStaticFactoryGate.IsClosedStaticFactoryAccessor(propertyDecl, accessor.Method)
                    && MethodValidationGates.HasAccessorOwnUnsupportedProtocolConstraints(accessorEnv))
                {
                    _logger.LogWarning($"PropertyHandler: Skipping property {propertyDecl.Name} because accessor {accessor.Method.Name} has unsupported protocol constraints.");
                    SkipProperty(SkipReason.GenericProtocolConstraint, MethodValidationGates.DescribeUnsupportedProtocolConstraints(
                        accessor.Method, accessorEnv.TypeDatabase, $"Accessor '{accessor.Method.Name}'", excludeParentBaseline: true));
                    return;
                }

                if (accessor.Method.CSSignature.Count > 0)
                {
                    var returnArgument = accessor.Method.CSSignature[0];
                    if (accessorEnv.BoundGenericsHandler.IsBoundGeneric(returnArgument) &&
                        accessorEnv.BoundGenericsHandler.TryGetFirstUnsatisfiedConstraint(returnArgument.SwiftTypeSpec, accessor.Method, out var returnConstraintDetails))
                    {
                        _logger.LogWarning($"PropertyHandler: Skipping property {propertyDecl.Name} because accessor {accessor.Method.Name} return type has unsatisfied generic constraints: {returnConstraintDetails}");
                        SkipProperty(SkipReason.UnsatisfiedGenericConstraint, $"Accessor '{accessor.Method.Name}' return type: {returnConstraintDetails}");
                        return;
                    }
                }

                foreach (var argument in accessor.Method.CSSignature.Skip(1))
                {
                    // Result is read/return-only: a setter value carrying a Result (the parameter
                    // direction) would marshal a C#-constructed SwiftResult outbound (no native
                    // payload to pin). Drop the whole property — the read-only Result getter stays
                    // supported because it has no setter accessor. Method parameters are gated for
                    // this in MemberValidationPipeline Gate 5, which accessors bypass.
                    if (accessorEnv.BoundGenericsHandler.ContainsResultArgument(argument.SwiftTypeSpec))
                    {
                        _logger.LogWarning($"PropertyHandler: Skipping property {propertyDecl.Name} because accessor {accessor.Method.Name} has a Result-typed parameter, unsupported in the write-in direction.");
                        SkipProperty(SkipReason.UnsupportedSignature, $"Accessor '{accessor.Method.Name}' has a Result-typed parameter; Result is unsupported in the write-in direction.");
                        return;
                    }

                    if (!accessorEnv.BoundGenericsHandler.IsBoundGeneric(argument))
                    {
                        continue;
                    }

                    if (accessorEnv.BoundGenericsHandler.TryGetFirstUnsatisfiedConstraint(argument.SwiftTypeSpec, accessor.Method, out var parameterConstraintDetails))
                    {
                        _logger.LogWarning($"PropertyHandler: Skipping property {propertyDecl.Name} because accessor {accessor.Method.Name} parameter has unsatisfied generic constraints: {parameterConstraintDetails}");
                        SkipProperty(SkipReason.UnsatisfiedGenericConstraint, $"Accessor '{accessor.Method.Name}' parameter: {parameterConstraintDetails}");
                        return;
                    }
                }

                var signatureHandler = new SignatureHandler(accessorEnv);
                if (signatureHandler.GetWrapperSignature().ContainsPlaceholder)
                {
                    _logger.LogWarning($"PropertyHandler: Skipping property {propertyDecl.Name} because accessor {accessor.Method.Name} has unsupported signature.");
                    SkipProperty(SkipReason.UnsupportedSignature, $"Accessor '{accessor.Method.Name}' has unsupported signature.");
                    return;
                }
            }
            else
            {
                _logger.LogWarning($"No handler found for property accessor {accessor.Method.Name}. Skipping property {propertyDecl.Name}.");
                SkipProperty(SkipReason.MissingHandler, $"No method handler for accessor '{accessor.Method.Name}'.");
                return;
            }
        }

        // Wrapper-strategy eligibility (thunk / @_cdecl / ObjC override) was computed before the
        // preflight above (#33). Each accessor's flags live in accessorThunkFlags/accessorCdeclFlags;
        // `needsObjCOverrideWrapper` holds the shared ObjC-override decision.

        // Track property wrapper strategy and skip reasons for emission report (per accessor).
        if (WrapperValidation.IsXCFrameworkMode(propertyEnv.TypeDatabase))
        {
            foreach (var acc in accessorsToEmit)
            {
                if (accessorThunkFlags.TryGetValue(acc, out var thunk) && thunk)
                {
                    context.GetEmissionContext().IncrementWrapperStrategy("NativeThunk");
                }
                else if (accessorCdeclFlags.TryGetValue(acc, out var cdecl) && cdecl)
                {
                    context.GetEmissionContext().IncrementWrapperStrategy("CdeclProperty");
                }
                else
                {
                    context.GetEmissionContext().IncrementWrapperStrategy("DirectCdecl");
                    if (conductor.TryGetMethodHandler(acc.Method, out var skipCheckHandler))
                    {
                        var skipCheckEnv = (MethodEnvironment)skipCheckHandler.Marshal(acc.Method, propertyEnv.TypeDatabase);
                        var skipReason = PropertyWrapperEmitter.GetRejectionReason(propertyDecl, skipCheckEnv, acc);
                        if (skipReason != null)
                        {
                            context.GetEmissionContext().IncrementWrapperSkipReason(skipReason);
                            // The histogram bucket above counts the rejection; this names it. Without a
                            // named row the persisted report says nothing about WHICH property lost its
                            // wrapper and fell through to the direct P/Invoke — and an invisible
                            // fall-through is how a mis-detected async getter reached a synchronous
                            // CallConvSwift entry point unnoticed. Degraded, not skipped: the property
                            // IS emitted (see the note below), so the emitted/skipped counters must not
                            // move. RecordMemberDegraded dedups on (member identity, reason), so a
                            // property whose getter AND setter are both rejected yields one row.
                            ReportCollector.RecordMemberDegraded(
                                propertyDecl,
                                propertyDecl.ParentDecl,
                                SkipReason.PropertyWrapperDeclinedDirectPInvoke,
                                skipReason);
                        }
                    }
                }
            }
        }

        // Note: properties without @_cdecl wrappers or native thunks may crash at runtime
        // with non-blittable parameters. They are still emitted (suppression would break
        // protocol conformance CS0535). Do NOT call RecordMemberSkipped here —
        // the member IS emitted, and marking it skipped prevents RecordMemberEmitted from
        // tracking it, causing incorrect coverage data. The degraded row recorded above is
        // the reporting-only counterpart: it names the fall-through without claiming a loss.

        // Now emit the accessor methods using MethodHandler
        foreach (var accessor in accessorsToEmit)
        {
            if (conductor.TryGetMethodHandler(accessor.Method, out var methodHandler))
            {
                // Mark the method as an accessor to prevent type conversions
                // Type conversions would cause a mismatch between property type and accessor return/param types
                accessor.Method.IsAccessor = true;

                // AF13: the cdecl/thunk/objc symbol decided below is carried on the emission env via
                // PromoteSymbol rather than mutated onto the shared accessor decl. null = no promotion
                // (the accessor's original silgen MangledName is the entry point).
                string? promotedSymbol = null;

                // Native ARM64 thunk: set flags BEFORE Marshal/Emit.
                // If EmitThunk fails, revert flags and fall through to @_cdecl path.
                // Per-accessor thunk eligibility: each accessor independently decides thunk vs @_cdecl.
                bool thunkHandled = false;
                if (accessorThunkFlags.TryGetValue(accessor, out var useThunk) && useThunk &&
                    propertyDecl.ParentDecl is TypeDecl thunkParentType && thunkParentType.SwiftTypeName != null)
                {
                    var originalMangledName = accessor.Method.MangledName;
                    var thunkSymbol = NativeThunkEmitter.GetThunkSymbol(accessor.Method, thunkParentType.SwiftTypeName.Module);
                    accessor.Method.WrapperStrategy = WrapperStrategy.NativeThunk;
                    accessor.Method.UsesWrapperLibrary = true;

                    // Emit the thunk assembly. The accessor decl keeps its original silgen MangledName
                    // (the thunk symbol is carried on the emission env via PromoteSymbol below); pass that
                    // name so EmitThunk derives the thunk + Swift call-target symbols from it.
                    var thunkEnv = (MethodEnvironment)methodHandler.Marshal(accessor.Method, propertyEnv.TypeDatabase);
                    bool emitted = NativeThunkEmitter.EmitThunk(thunkEnv, thunkParentType.SwiftTypeName.Module, context.GetEmissionContext().AssemblyBuilder, originalMangledName, context.GetEmissionContext().X64AssemblyBuilder);
                    if (emitted)
                    {
                        // Mark as emitted to prevent duplicate emission in MethodHandler.Emit
                        accessor.Method.ThunkAssemblyEmitted = true;
                        thunkHandled = true;
                        promotedSymbol = thunkSymbol;
                    }
                    else
                    {
                        // Revert thunk state — fall through to @_cdecl path below
                        accessor.Method.WrapperStrategy = WrapperStrategy.None;
                        accessor.Method.UsesWrapperLibrary = false;
                    }
                }
                // @_cdecl property wrapper: set flags BEFORE Marshal/Emit so that
                // SignatureHandler and PInvokeEmitter see the updated MangledName and flags.
                // Per-accessor @_cdecl eligibility: each accessor independently decides.
                // Also fires as fallback when thunk emission fails above — in that case,
                // accessorCdeclFlags may not have been computed (only set when thunk was rejected
                // upfront), so we re-evaluate eligibility on-the-fly.
                bool cdeclEligible = accessorCdeclFlags.TryGetValue(accessor, out var useCdecl) && useCdecl;
                if (!thunkHandled && !cdeclEligible && !accessor.Method.UsesCdeclPropertyWrapper)
                {
                    // Thunk failed at emission time — check @_cdecl eligibility now
                    if (conductor.TryGetMethodHandler(accessor.Method, out var fallbackHandler))
                    {
                        var fallbackEnv = (MethodEnvironment)fallbackHandler.Marshal(accessor.Method, propertyEnv.TypeDatabase);
                        cdeclEligible = WrapperValidation.DeterminePropertyWrapperDecision(propertyDecl, fallbackEnv, accessor) == WrapperDecision.WrapperRequired;
                        if (cdeclEligible)
                            accessorCdeclFlags[accessor] = true; // Update for downstream bookkeeping (SBW_Free, etc.)
                    }
                }
                if (!thunkHandled && cdeclEligible &&
                    propertyDecl.ParentDecl is TypeDecl parentTypeDecl3 && parentTypeDecl3.SwiftTypeName != null)
                {
                    bool isGetter = accessor is GetAccessorDecl;

                    // Use nested type name (e.g., "OrderContainer.Status") not just leaf name ("Status")
                    // to avoid @_cdecl collisions between nested types with the same name.
                    var symbol = PropertyWrapperEmitter.GetAccessorSymbolName(
                        parentTypeDecl3.SwiftTypeName.Module,
                        TypeScopedWrapperSymbol.TypePath(parentTypeDecl3),
                        propertyDecl.Name,
                        isGetter,
                        TypeScopedWrapperSymbol.PropertyDisambiguator(propertyDecl),
                        TypeScopedWrapperSymbol.IsSpellingShared(propertyDecl));

                    accessor.Method.UsesCdeclPropertyWrapper = true;
                    accessor.Method.UsesWrapperLibrary = true;
                    accessor.Method.UsesFreeFunctionWrapper = true;
                    promotedSymbol = symbol;

                    // Stored closure setter: mark closure params for Cdecl marshalling so
                    // PInvokeEmitter emits funcPtr + context. The setter-specific escaping flag
                    // keeps handle declaration, callback recovery, transfer and finally cleanup
                    // on the same ownership decision even when a direct ClosureTypeSpec lacks an
                    // @escaping parser attribute.
                    if (!isGetter && propertyEnv.ClosureHandler.IsClosure(propertyDecl))
                    {
                        accessor.Method.HasClosureParams = true;
                        accessor.Method.IsStoredClosurePropertySetter = true;
                    }

                    // Get the accessor env for emission
                    var cdeclCheckEnv = (MethodEnvironment)methodHandler.Marshal(accessor.Method, propertyEnv.TypeDatabase);

                    // Emit the Swift @_cdecl wrapper function
                    if (isGetter)
                    {
                        PropertyWrapperEmitter.EmitSwiftGetterWrapper(
                            swiftWriter, propertyDecl, symbol, cdeclCheckEnv, context.GetEmissionContext());

                        // Emit invoke thunk for closure-returning property getters.
                        // Pass context.GetEmissionContext() directly — cdeclCheckEnv is freshly
                        // marshaled and never receives EmissionContext, so threading it through
                        // env.EmissionContext would silently skip thunk-symbol registration.
                        EmitPropertyClosureInvokeThunkIfNeeded(swiftWriter, propertyDecl, symbol, cdeclCheckEnv,
                            context.GetEmissionContext());
                    }
                    else
                    {
                        PropertyWrapperEmitter.EmitSwiftSetterWrapper(
                            swiftWriter, propertyDecl, symbol, cdeclCheckEnv, context.GetEmissionContext());
                    }
                }
                // ObjC override property wrapper: set flags BEFORE Marshal/Emit so that
                // SignatureHandler and PInvokeEmitter see the updated MangledName and flags.
                // Must happen before methodHandler.Marshal since the environment captures MangledName.
                else if (needsObjCOverrideWrapper && propertyDecl.ParentDecl is TypeDecl parentTypeDecl2 && parentTypeDecl2.SwiftTypeName != null)
                {
                    bool isGetter = accessor is GetAccessorDecl;
                    var symbol = ObjCOverridePropertyWrapperEmitter.GetAccessorSymbolName(
                        parentTypeDecl2.SwiftTypeName.Module,
                        parentTypeDecl2.Name,
                        propertyDecl.Name,
                        isGetter,
                        TypeScopedWrapperSymbol.PropertyDisambiguator(propertyDecl),
                        TypeScopedWrapperSymbol.IsSpellingShared(propertyDecl, byTypeName: true),
                        TypeScopedWrapperSymbol.TypePath(parentTypeDecl2));
                    accessor.Method.UsesWrapperLibrary = true;
                    accessor.Method.UsesFreeFunctionWrapper = true;
                    promotedSymbol = symbol;

                    // Emit the Swift wrapper function
                    if (isGetter)
                    {
                        ObjCOverridePropertyWrapperEmitter.EmitSwiftGetterWrapper(
                            swiftWriter, propertyDecl, symbol, context.GetEmissionContext(),
                            PInvokeEmitHelper.ResolveWrapperLibrary(propertyEnv.TypeDatabase));
                    }
                    else
                    {
                        ObjCOverridePropertyWrapperEmitter.EmitSwiftSetterWrapper(
                            swiftWriter, propertyDecl, symbol, context.GetEmissionContext(),
                            PInvokeEmitHelper.ResolveWrapperLibrary(propertyEnv.TypeDatabase));
                    }
                }

                var accessorEnv = (MethodEnvironment)methodHandler.Marshal(accessor.Method, propertyEnv.TypeDatabase);
                // Thread PInvokeHelperContext from parent type context into the accessor's environment.
                // PropertyHandler calls methodHandler.Emit directly (bypassing HandleBaseDecl),
                // so we must manually inject the context's PInvokeHelperContext.
                if (context.PInvokeHelperContext != null && accessorEnv.PInvokeHelperContext == null)
                {
                    accessorEnv = new MethodEnvironment(accessorEnv.MethodDecl, accessorEnv.TypeDatabase, accessorEnv.SiblingPropertyNames, context.PInvokeHelperContext, context.CompositionCollector);
                }
                // Inject composition collector into accessor's ExistentialHandler
                if (context.CompositionCollector != null)
                    accessorEnv.ExistentialHandler.SetCompositionCollector(context.CompositionCollector);
                // AF13: carry the wrapper/thunk symbol decided above onto the emission env. Every
                // intermediate emitter (thunk asm, @_cdecl/objc wrappers) took the symbol explicitly, so
                // promoting only this final env is parity-identical to mutating the shared accessor decl.
                if (promotedSymbol != null)
                    accessorEnv.PromoteSymbol(promotedSymbol);
                // Wire the specialization engine onto the accessor's existential oracle so the backing
                // accessor method's RETURN TYPE projects to ExistentialUnion in lockstep with the
                // property type and the accessor body. MethodHandler.Emit only sets EmissionContext for
                // non-accessor paths (!isAccessor), and the property-wrapper accessor gets a fresh env
                // here, so without this the signature path (MethodSignature.HandleReturnType) would see a
                // null engine and degrade a PAT existential return to `object` — yielding a property of
                // type ExistentialUnion backed by an `object`-returning method (CS0266). We wire only the
                // engine, not the full EmissionContext, to avoid enabling the EmissionContext-gated
                // wrapper-symbol contract check on the accessor path.
                //
                // A settable property keeps its public type at `object` (union has no input marshalling),
                // so its backing getter must ALSO stay `object`. We mark the accessor env directly via
                // IsSettablePropertyAccessor so AllowsExistentialReturnUnionProjection forces
                // allowUnionProjection: false at every return-projection site (signature, body,
                // degradation) — keeping the getter consistent with the public `object` type and
                // round-trip-safe (`holder.P = holder.P` never feeds an ExistentialUnion into the setter's
                // input marshalling). This is robust where "just don't wire the engine" was NOT: MethodHandler.Emit
                // re-publishes the EmissionContext (hence the engine) onto the accessor env after the
                // signature is built, which would otherwise let the body project to union while the
                // signature stayed `object`.
                accessorEnv.IsSettablePropertyAccessor = !isGetOnlyProperty;
                accessorEnv.WitnessesProtocolRequirement = witnessesRequirement;

                // For the get-only case we still wire the engine here so the SIGNATURE path
                // (MethodSignature.HandleReturnType) sees it: MethodHandler.Emit only sets EmissionContext
                // for non-accessor paths (!isAccessor), and the property-wrapper accessor gets a fresh env
                // here, so without this the signature path would see a null engine and degrade a get-only
                // PAT existential return to `object` — yielding a property of type ExistentialUnion backed
                // by an `object`-returning method (CS0266). We wire only the engine, not the full
                // EmissionContext, to avoid enabling the EmissionContext-gated wrapper-symbol contract
                // check on the accessor path.
                if (unionEligibleProperty)
                    accessorEnv.ExistentialHandler.SpecializationEngine = context.GetEmissionContext()?.SpecializationEngine;
                methodHandler.Emit(csWriter, swiftWriter, accessorEnv, conductor, context);
                // The accessor was emitted here rather than through IHandler's type-body loop, so
                // IHandler's post-emit side-table write never fires for it. Record the promoted
                // symbol at this site instead: it is the EntryPoint the P/Invoke just above binds
                // (a `Tj` dispatch thunk for a non-final class property, a wrapper symbol for a
                // cdecl-backed one), and the API manifest reads the side table to name it. Without
                // this the manifest records the accessor's silgen name — a symbol nothing binds —
                // and the retarget gate watches an entry point the consumer never calls.
                // Keyed on accessor.Method, the reference the manifest record path looks up — the
                // side table compares by reference identity, so an equal-valued clone would miss.
                context.GetEmissionContext()?.RecordMethodEmissionSymbol(
                    accessor.Method, accessorEnv.EmissionSymbol);
            }
        }

        // @_cdecl property wrapper: emit SBW_Free P/Invoke for string getters (once per type)
        bool anyCdeclWrapper = accessorCdeclFlags.Values.Any(v => v);
        if (anyCdeclWrapper && WitnessDispatchEmitter.IsStringType(propertyDecl.SwiftTypeSpec))
        {
            var typeKey = (propertyDecl.ParentDecl as TypeDecl)?.SwiftTypeName?.ModuleQualifiedName
                ?? propertyDecl.ModuleDecl?.Name ?? "";
            if (!Utf8SliceEmitter.HasFreePInvokeForType(typeKey, context.GetEmissionContext()))
            {
                Utf8SliceEmitter.MarkFreePInvokeEmittedForType(typeKey, context.GetEmissionContext());
                var moduleName = propertyDecl.ModuleDecl?.Name ?? "";
                var wrapperLibPath = propertyEnv.TypeDatabase.AsyncLibraryName
                    ?? propertyEnv.TypeDatabase.GetLibraryPath(moduleName);
                var freeSymbol = Utf8SliceEmitter.GetFreeSymbolName(moduleName);
                if (context.PInvokeHelperContext != null)
                {
                    // CS7042: LibraryImport cannot appear inside generic types.
                    // Collect into PInvokeHelperContext for emission in non-generic helper class.
                    context.PInvokeHelperContext.AddDeclaration(new PInvokeDeclaration
                    {
                        LibraryPath = wrapperLibPath,
                        EntryPoint = freeSymbol,
                        MethodName = "SBW_Free",
                        ReturnType = "void",
                        ParametersString = "IntPtr ptr",
                        UsePrivateVisibility = false,
                    });
                }
                else
                {
                    PInvokeEmitHelper.EmitDeclaration(csWriter, new PInvokeEmissionInfo
                    {
                        LibraryPath = wrapperLibPath,
                        EntryPoint = freeSymbol,
                        MethodName = "SBW_Free",
                        ReturnType = "void",
                        ParametersString = "IntPtr ptr",
                        CallingConvention = PInvokeCallingConvention.Cdecl,
                        Visibility = PInvokeVisibility.Private,
                    });
                    csWriter.WriteLine();
                }
            }
        }

        // A get-only existential property projected to Swift.Runtime.ExistentialUnion is NOT a
        // degradation — it is a supported read-only try-cast projection. Suppress both the
        // [UnsupportedSwiftType] marker and the SWIFTBIND023 degradation record for that position.
        // The degradation oracle (TryFindFallbackInfo / RecordExistentialDegradations) is type-based
        // and direction-blind — it always tags `any PAT` as degrading — so suppression is the
        // emission position's responsibility: a settable property keeps csTypeName == "object" (no
        // ExistentialUnion setter marshalling) and a non-PAT / unresolved property keeps its proxy
        // or "object" type, so their markers still fire unchanged.
        bool isUnionProjectedProperty = csTypeName == "Swift.Runtime.ExistentialUnion";

        TypeDatabaseExtensions.AnyTypeFallbackInfo? fallbackInfo = null;
        if (!isUnionProjectedProperty &&
            UnsupportedSwiftTypeSupport.TryFindFallbackInfo(propertyEnv.TypeDatabase, propertyEnv.ClosureHandler, propertyDecl.SwiftTypeSpec, out var foundFallbackInfo))
        {
            fallbackInfo = foundFallbackInfo;
        }

        // The single flag above names only the first degraded existential, but SWIFTBIND023 promises
        // one loud warning per DISTINCT degraded existential. Record the whole property type so a
        // second-or-later existential (e.g. a property typed `(any P, any Q)`) is not silently
        // degraded to object; dedup makes the overlap with the flag above harmless.
        if (!isUnionProjectedProperty)
        {
            UnsupportedSwiftTypeSupport.RecordExistentialDegradations(
                context.GetEmissionContext(), propertyEnv.TypeDatabase, propertyEnv.ClosureHandler,
                new[] { propertyDecl.SwiftTypeSpec });
        }

        var staticModifier = propertyDecl.IsStatic ? "static " : string.Empty;

        // Compute virtual/override/sealed override modifier for class instance properties.
        // Can only emit "override" if a resolved ancestor actually has this property in C#.
        // Otherwise CS0115 occurs when the property comes from an external ancestor or was skipped.
        string dispatchModifier = "";
        // Set when the declaration may hide a member of a base whose C# surface the generator
        // cannot know for every platform (see ObjCInheritedMemberSurface).
        bool suppressHidingWarnings = false;
        if (propertyDecl.ParentDecl is ClassDecl classParent && !propertyDecl.IsStatic)
        {
            // C# binds an `override` to the nearest ancestor member of its C# name, which must be the
            // Swift property this one overrides, with a slot. A nearer different member of the name
            // (`Root.color` and `Middle.Color`) or a slotless target leaves this one hiding it instead.
            var ancestorSlot = propertyDecl.IsOverride
                ? WrapperEmitter.ResolveAncestorPropertySlot(classParent, propertyDecl, propertyName)
                : WrapperEmitter.AncestorMethodSlot.None;
            bool overridesEmittedAncestor = ancestorSlot == WrapperEmitter.AncestorMethodSlot.Overridable;
            var inherited = ancestorSlot == WrapperEmitter.AncestorMethodSlot.None && classParent.IsObjCRooted
                ? ObjCInheritedMemberSurface.ClassifyProperty(
                    propertyName, csTypeName, accessorsToEmit.OfType<SetAccessorDecl>().Any(), propertyDecl.IsOverride)
                : ObjCInheritedMemberSurface.Disposition.None;
            // Only a property Swift lets a subclass override introduces an overridable C# slot: one
            // an outside subclass may override (`open`), or one a subclass of this module overrides.
            // An override keeps the slot it inherits, sealed only where Swift says `final` (of the
            // property or its class).
            bool projectsVirtualSlot = SwiftOverridability.ProjectsVirtualSlot(propertyDecl);
            if (overridesEmittedAncestor || inherited == ObjCInheritedMemberSurface.Disposition.Override)
            {
                // Overriding NSObject's own member (Description, DebugDescription, ...) is what makes
                // a call through an NSObject-typed reference, and NSObject.ToString, reach the Swift
                // override instead of NSObject's implementation.
                dispatchModifier = propertyDecl.IsFinal || classParent.IsFinal ? "sealed override " : "override ";
            }
            else
            {
                if (projectsVirtualSlot)
                    dispatchModifier = "virtual ";
                // Any member an ancestor emitted under this name is hidden by the property: another
                // Swift property renamed onto it (a `recordTag` on class `RecordTag` becomes
                // `RecordTagValue`, which a subclass's own `recordTagValue` also projects to), a method
                // of the name, or the Swift property this one overrides where that has no slot.
                // Without `new` it is CS0108, or CS0114 against a virtual member, errors that fail the
                // whole binding. The members stay distinct, as they are in Swift.
                if (WrapperEmitter.HidesAncestorMember(classParent, propertyName, csharpSignature: null))
                    dispatchModifier = "new " + dispatchModifier;
                suppressHidingWarnings = inherited == ObjCInheritedMemberSurface.Disposition.Hide
                    || (propertyDecl.IsOverride && (classParent.IsObjCRooted || classParent.HasCrossModuleSwiftSuperclass))
                    || ObjCInheritedMemberSurface.InheritsUnknownObjCSurface(classParent);
            }
            propertyDecl.EmittedWithVirtualSlot = dispatchModifier is "virtual " or "new virtual " or "override ";
        }
        else if (propertyDecl.ParentDecl is ClassDecl staticParent && propertyDecl.IsStatic && propertyDecl.IsOverride
            && WrapperEmitter.HasPropertyInResolvedAncestors(staticParent, propertyDecl.Name))
        {
            // An override of a `class` property projects to a static in each class; the derived one
            // hides the ancestor's (CS0108 without `new`). Reading it on the derived class passes the
            // derived metatype, which reaches the Swift override.
            dispatchModifier = "new ";
        }

        // Then emit the property: every doc line first, then the attributes. A doc comment written
        // after any attribute documents nothing (CS1587).
        XmlDocCommentEmitter.EmitDocComment(csWriter, propertyDecl);
        // Swift `weak`/`unowned` storage does not retain what it holds, so assigning a C#
        // implementation of the protocol here transfers no ownership: the Swift side clears (weak)
        // or dangles (unowned) as soon as the managed object it wraps becomes unreachable. Say so
        // on the public surface — the consumer's own reference is the only thing that decides how
        // long callbacks keep arriving.
        if ((isExistential || isOptionalExistential) &&
            propertyDecl.ReferenceOwnership != SwiftReferenceOwnership.Strong &&
            accessorsToEmit.OfType<SetAccessorDecl>().Any())
        {
            csWriter.WriteLine("/// <remarks>");
            csWriter.WriteLine($"/// Non-retaining ({propertyDecl.ReferenceOwnership.ToString().ToLowerInvariant()}) Swift storage: assigning here does not keep the assigned");
            csWriter.WriteLine("/// object alive. Hold your own reference to the implementation for as long as you want");
            csWriter.WriteLine("/// callbacks to arrive; once nothing in your code references it, the Swift side stops");
            csWriter.WriteLine("/// seeing it.");
            csWriter.WriteLine("/// <para>");
            csWriter.WriteLine("/// A value handed to an initializer rather than assigned here does not get that treatment:");
            csWriter.WriteLine("/// an initializer parameter carries no indication of the storage it ends up in. Assign it");
            csWriter.WriteLine("/// through this property once after construction to put it on the same footing.");
            csWriter.WriteLine("/// </para>");
            csWriter.WriteLine("/// </remarks>");
        }
        // Surface Swift @MainActor isolation on the public property: a <remarks> line plus the
        // [SwiftMainActor] marker, using the same oracle the wrapper method/constructor paths consult.
        // The type-level [SwiftMainActor] already carries the signal for a @MainActor type; this also
        // catches a per-member @MainActor property on an otherwise non-isolated type, and stays silent
        // for a `nonisolated` property of a @MainActor type (the oracle honors the nonisolated opt-out
        // and returns false even though the parent type is isolated).
        // Held in a local rather than re-evaluated, so the native-width companion below carries the
        // marker off the SAME decision: the companion reads the same Swift storage through the same
        // accessor, so a main-thread contract that binds the narrowed property binds it identically.
        // Re-asking the oracle at the companion site would let the two drift apart silently.
        var needsMainActorMarker = WrapperValidation.NeedsMainActorAnnotation(
            propertyDecl.ParentDecl, propertyDecl.IsMainActorIsolated, propertyDecl.IsNonisolated);
        if (needsMainActorMarker)
            TypeAnnotationHelper.EmitSwiftMainActorMemberRemarks(csWriter);

        if (fallbackInfo.HasValue)
        {
            UnsupportedSwiftTypeSupport.EmitAttribute(csWriter, fallbackInfo.Value, context.GetEmissionContext());
        }
        if (needsMainActorMarker)
            TypeAnnotationHelper.EmitSwiftMainActorMemberAttribute(csWriter);
        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, propertyDecl, propertyDecl.ParentDecl, emitObsolete: true);

        // A narrowed property gets a lossless companion reading the same storage at Swift's own
        // pointer width, so a value the narrow accessor now refuses to truncate is still reachable.
        // Skipped for an override: the Swift accessor this delegates to already goes through the
        // class dispatch thunk, so the companion the declaring level emitted returns the derived
        // value for a derived instance, and re-declaring it here would only shadow that.
        string? nativeCompanionName = null;
        if (isNarrowedNint && nativePropertyType != null &&
            !dispatchModifier.StartsWith("override", StringComparison.Ordinal) &&
            !dispatchModifier.StartsWith("sealed override", StringComparison.Ordinal) &&
            propertyDecl.ParentDecl is TypeDecl companionParent)
        {
            nativeCompanionName = NativeIntOverloadEmitter.ChooseNativeWidthCompanionName(
                companionParent, propertyName, propertyEnv.TypeDatabase);
        }

        if (suppressHidingWarnings)
            csWriter.WriteLine(ObjCInheritedMemberSurface.SuppressHidingWarnings);
        csWriter.WriteLine($"public {staticModifier}{dispatchModifier}{csTypeName} {propertyName}");
        csWriter.WriteLine("{");
        csWriter.Indent++;

        var getter = accessorsToEmit.OfType<GetAccessorDecl>().FirstOrDefault();
        var helperPrefixForGetter = context.PInvokeHelperContext != null ? $"{context.PInvokeHelperContext.HelperClassName}." : "";
        if (getter != null)
        {
            EmitGetter(csWriter, getter, propertyEnv, propertyDecl, isExistential, isOptionalExistential, propertyGenericContext,
                isNarrowedNint, csTypeName, helperPrefixForGetter, propertyName, nativeCompanionName);
        }

        var setter = accessorsToEmit.OfType<SetAccessorDecl>().FirstOrDefault();
        if (setter != null)
        {
            EmitSetter(csWriter, setter, propertyEnv, propertyDecl, isExistential, isOptionalExistential, propertyGenericContext,
                isNarrowedNint, nativePropertyType);
        }

        csWriter.Indent--;
        csWriter.WriteLine("}");
        // Restored after the body, not after the declaration line: a directive between the name and
        // its brace would split the declaration for line-oriented readers of the emitted C#.
        if (suppressHidingWarnings)
            csWriter.WriteLine(ObjCInheritedMemberSurface.RestoreHidingWarnings);

        if (nativeCompanionName != null)
        {
            csWriter.WriteLine();
            csWriter.WriteLine("/// <summary>");
            csWriter.WriteLine($"/// <see cref=\"{propertyName}\"/> at the pointer width Swift declares it with.");
            csWriter.WriteLine("/// </summary>");
            csWriter.WriteLine("/// <remarks>");
            csWriter.WriteLine($"/// Swift's <c>Int</c>/<c>UInt</c> are pointer-width, so <see cref=\"{propertyName}\"/> narrows on a");
            csWriter.WriteLine("/// 64-bit target and throws <see cref=\"global::System.OverflowException\"/> for a value it cannot");
            csWriter.WriteLine("/// represent. This accessor reads the same storage without narrowing.");
            csWriter.WriteLine("/// </remarks>");
            // Same marker as the narrowed property above, off the same decision: the companion is that
            // property's accessor bodies with the conversion removed, so it inherits the isolation the
            // Swift accessor is declared under. Emitting availability alone here would tell a consumer
            // the lossless read is free of the main-thread contract its narrowed sibling carries.
            if (needsMainActorMarker)
            {
                TypeAnnotationHelper.EmitSwiftMainActorMemberRemarks(csWriter);
                TypeAnnotationHelper.EmitSwiftMainActorMemberAttribute(csWriter);
            }
            AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, propertyDecl, propertyDecl.ParentDecl, emitObsolete: true);
            // A hiding static override hides the ancestor's companion too, and so does a companion
            // that meets a member an ancestor emitted under its name (another property's companion).
            // An instance property's own `new` says nothing about its companion: the ancestor's
            // property may have had none (an `Int32` under an `Int`), and `new` on a member that
            // hides nothing is CS0109.
            var companionHiding = (propertyDecl.IsStatic && dispatchModifier == "new ")
                || (propertyDecl.ParentDecl is ClassDecl hidingParent && !propertyDecl.IsStatic
                    && WrapperEmitter.HidesAncestorMember(hidingParent, nativeCompanionName, csharpSignature: null))
                ? "new " : string.Empty;
            csWriter.WriteLine($"public {staticModifier}{companionHiding}{nativePropertyType} {nativeCompanionName}");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            // Re-emitted through the same accessor bodies with narrowing switched off, so the
            // companion can only ever be the public property's body minus the conversion.
            if (getter != null)
            {
                EmitGetter(csWriter, getter, propertyEnv, propertyDecl, isExistential, isOptionalExistential, propertyGenericContext,
                    isNarrowedNint: false, narrowedTypeName: null, helperPrefixForGetter);
            }
            if (setter != null)
            {
                EmitSetter(csWriter, setter, propertyEnv, propertyDecl, isExistential, isOptionalExistential, propertyGenericContext,
                    isNarrowedNint: false, nativePropertyType: null);
            }
            csWriter.Indent--;
            csWriter.WriteLine("}");
            propertyDecl.MarkEmittedNativeWidthCSharpName(nativeCompanionName);
        }

        // A `T?` property of a bare generic parameter cannot say nil for a value-type T; the
        // additive TryGet{Name}/Set{Name} pair beside it can.
        if (getter != null && !isExistential && !isOptionalExistential && !isNarrowedNint
            && !dispatchModifier.Contains("override", StringComparison.Ordinal))
        {
            EmitNilCapablePropertyCompanions(csWriter, propertyDecl, propertyEnv, getter, setter, propertyName,
                csTypeName, staticModifier, propertyGenericContext, needsMainActorMarker, context.GetEmissionContext());
        }

        // CS0535 fix: When a property was renamed off its projected name — CS0542 (DatabaseValue →
        // DatabaseValueValue), or off a name an Objective-C-rooted class inherits from NSObject
        // (handle → HandleValue) — any conformance interface that declares the projected name won't
        // be satisfied. Emit explicit interface implementations to bridge the gap.
        if (propertyName != NameProvider.GetPropertyBaseName(propertyDecl) && !propertyDecl.IsStatic)
        {
            EmitExplicitInterfaceImplementations(csWriter, propertyDecl, propertyName, csTypeName, propertyEnv.TypeDatabase, context);
        }

        csWriter.WriteLine();
        propertyDecl.MarkEmitted();
        RecordPropertyApiManifestEntry(context.GetEmissionContext(), propertyDecl, propertyEnv.TypeDatabase);
        ReportCollector.RecordMemberEmitted(propertyDecl);
    }

    /// <summary>
    /// Writes the nil-capable companions of a property whose C# type is <c>T?</c> for a bare
    /// generic parameter <c>T</c> (see <see cref="NilCapableOptionalCompanion"/>):
    /// <c>bool TryGet{Name}(out T value)</c>, and <c>void Set{Name}(SwiftOptional&lt;T&gt; value)</c>
    /// when the property is settable.
    /// </summary>
    /// <remarks>
    /// The companions call the same private accessors the property does, so they are written only
    /// when those accessors carry the Swift Optional itself (<c>SwiftOptional&lt;T&gt;</c>), which
    /// is what a direct call to the Swift accessor declares. An accessor routed through a C wrapper
    /// has already folded nil into <c>default</c>, and gets no companion.
    /// </remarks>
    private static void EmitNilCapablePropertyCompanions(CSharpWriter csWriter, PropertyDecl propertyDecl,
        PropertyEnvironment propertyEnv, GetAccessorDecl getter, SetAccessorDecl? setter, string propertyName,
        string csTypeName, string staticModifier, GenericContext? genericContext, bool needsMainActorMarker,
        ModuleEmissionContext? emissionContext)
    {
        if (emissionContext == null || propertyDecl.ParentDecl is not TypeDecl parent
            || !NilCapableOptionalCompanion.IsGenericParameterOptional(propertyDecl.SwiftTypeSpec, genericContext)
            || !csTypeName.EndsWith("?", StringComparison.Ordinal))
            return;
        var valueType = csTypeName[..^1];
        var carrier = $"global::Swift.SwiftOptional<{valueType}>";
        // The accessor's recorded types are spelled as its signature wrote them, with or without
        // the global:: qualifier; compare them unqualified.
        static string Unqualified(string type) => type.Replace("global::", "", StringComparison.Ordinal);
        var carrierUnqualified = Unqualified(carrier);
        if (!emissionContext.TryGetEmittedAccessorSignature(getter.Method, out var getterReturn, out var getterParams)
            || Unqualified(getterReturn) != carrierUnqualified || getterParams.Count != 0)
            return;

        void EmitAttributes()
        {
            if (needsMainActorMarker)
            {
                TypeAnnotationHelper.EmitSwiftMainActorMemberRemarks(csWriter);
                TypeAnnotationHelper.EmitSwiftMainActorMemberAttribute(csWriter);
            }
            AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, propertyDecl, parent, emitObsolete: true);
        }
        void Record(string name, string parameterType) =>
            emissionContext.RecordSwiftDeclaration(
                ModuleEmissionContext.BuildApiManifestKey(parent, name, $"{name}()", propertyEnv.TypeDatabase,
                    new ModuleEmissionContext.EmittedApiShape(null, ModuleEmissionContext.FormatParameterPortion(new[] { parameterType }))),
                propertyDecl, propertyEnv.TypeDatabase);

        var getterName = NilCapableOptionalCompanion.PropertyGetterName(propertyName);
        if (!NilCapableOptionalCompanion.IsNameTaken(parent, getterName))
        {
            csWriter.WriteLines($$"""
                /// <summary>
                /// Nil-capable read of <see cref="{{propertyName}}"/>: <see langword="true"/> with the value in
                /// <paramref name="value"/> when Swift holds one, <see langword="false"/> when it holds <c>nil</c>.
                /// </summary>
                /// <remarks>
                /// <see cref="{{propertyName}}"/> is <c>{{valueType}}?</c>, which for a value-type <c>{{valueType}}</c> is
                /// <c>{{valueType}}</c> itself: Swift's <c>nil</c> reads back as <c>default</c>. This member tells the two apart.
                /// </remarks>
                """);
            EmitAttributes();
            var getterAccessor = NameProvider.GetMethodName(getter.Method.Name, null);
            csWriter.WriteLines($$"""
                public {{staticModifier}}bool {{getterName}}(out {{valueType}} value)
                {
                    using var _swiftOpt = {{getterAccessor}}();
                    value = _swiftOpt.HasValue ? _swiftOpt.Some : default!;
                    return _swiftOpt.HasValue;
                }

                """);
            Record(getterName, $"out {valueType}");
        }

        var setterName = NilCapableOptionalCompanion.PropertySetterName(propertyName);
        if (setter == null
            || !emissionContext.TryGetEmittedAccessorSignature(setter.Method, out _, out var setterParams)
            || setterParams.Count != 1 || Unqualified(setterParams[0]) != carrierUnqualified
            || NilCapableOptionalCompanion.IsNameTaken(parent, setterName))
            return;
        csWriter.WriteLines($$"""
            /// <summary>
            /// Nil-capable write of <see cref="{{propertyName}}"/>: stores <paramref name="value"/>, including
            /// <c>nil</c> (<c>SwiftOptional&lt;{{valueType}}&gt;.NewNone()</c>).
            /// </summary>
            /// <remarks>
            /// Assigning <see cref="{{propertyName}}"/> cannot store <c>nil</c> for a value-type <c>{{valueType}}</c>:
            /// <c>{{valueType}}?</c> is <c>{{valueType}}</c> itself, so every value it receives is a value. The caller
            /// keeps ownership of <paramref name="value"/>; Swift stores a copy.
            /// </remarks>
            """);
        EmitAttributes();
        var setterAccessor = NameProvider.GetMethodName(setter.Method.Name, null);
        csWriter.WriteLines($$"""
            public {{staticModifier}}void {{setterName}}({{carrier}} value)
            {
                global::System.ArgumentNullException.ThrowIfNull(value);
                using var _copy = value.HasValue ? {{carrier}}.NewSome(value.Some) : {{carrier}}.NewNone();
                {{setterAccessor}}(_copy);
            }

            """);
        Record(setterName, setterParams[0]);
    }

    /// <summary>
    /// Records an emitted property in the API manifest, keyed by its parent-qualified settled C#
    /// name. The entry symbol covers every accessor the property has — both, joined, for a
    /// read/write one — so a property that rebinds EITHER native accessor is visible to the
    /// retarget gate the same way a method is. Nothing is recorded when the property never settled on a C# name —
    /// an async property emits as <c>Get{Name}</c> methods rather than a C# property, and those
    /// members are recorded by the method path that writes them, not here.
    /// </summary>
    private static void RecordPropertyApiManifestEntry(ModuleEmissionContext? emissionCtx,
        PropertyDecl propertyDecl, ITypeDatabase typeDatabase)
    {
        if (emissionCtx is null || propertyDecl.EmittedCSharpName is not { Length: > 0 } name)
            return;
        if (emissionCtx.BuildAccessorEntrySymbol(propertyDecl.Accessors) is not { } symbol)
            return;
        emissionCtx.RecordApiManifestEntry(
            ModuleEmissionContext.BuildPropertyApiManifestKey(propertyDecl.ParentDecl, name, typeDatabase),
            symbol, propertyDecl, typeDatabase);
        // The native-width companion is public surface bound to the same accessors, so the retarget
        // gate sees it the same way; dropping it would let the companion disappear unnoticed.
        if (propertyDecl.EmittedNativeWidthCSharpName is { Length: > 0 } companionName)
        {
            emissionCtx.RecordApiManifestEntry(
                ModuleEmissionContext.BuildPropertyApiManifestKey(propertyDecl.ParentDecl, companionName, typeDatabase),
                symbol, propertyDecl, typeDatabase);
        }
    }

    /// <summary>
    /// Emits explicit interface implementations when a property was renamed off its projected name.
    /// Searches the parent type's conformances for protocols that declare a property with
    /// the same Swift name, and emits forwarding properties like:
    ///   Type IInterface.InterfaceName => RenamedName;
    /// for each one whose interface member is named differently from the emitted property.
    /// Only emits for interfaces that the type actually implements (validated by GetImplementedInterfaces).
    /// </summary>
    private void EmitExplicitInterfaceImplementations(CSharpWriter csWriter, PropertyDecl propertyDecl,
        string renamedName, string csTypeName, ITypeDatabase typeDatabase, TypeHandlerContext context)
    {
        // Get conformances from parent type
        var parentTypeDecl = propertyDecl.ParentDecl as TypeDecl;
        if (parentTypeDecl == null)
            return;

        var conformances = parentTypeDecl switch
        {
            StructDecl s => s.Conformances,
            ClassDecl c => c.Conformances,
            EnumDecl e => e.Conformances,
            _ => null
        };
        if (conformances == null || conformances.Count == 0)
            return;

        var moduleDecl = propertyDecl.ModuleDecl;
        if (moduleDecl == null)
            return;

        // Build the actual list of interfaces this type implements (after all validation gates).
        // Must use a ProtocolConformanceValidator to match the same gates used in the type handler
        // (ShouldEmitConformance + CanFullyImplementProtocol). Without this, we'd emit CS0540
        // for protocols the type conforms to in Swift but that were filtered out during C# emission.
        var validatorEmissionCtx = context.GetEmissionContext();
        var extensionDefaultsIndex = validatorEmissionCtx?.ExtensionDefaultsIndex;
        var conformanceValidator = new ProtocolConformanceValidator(moduleDecl, typeDatabase, extensionDefaultsIndex, validatorEmissionCtx);
        var implementedInterfaces = new HashSet<string>(
            ProtocolConformanceHelper.GetImplementedInterfaces(parentTypeDecl, parentTypeDecl.Name, moduleDecl.Name, typeDatabase, conformanceValidator));

        // For each conformance, check if the protocol declares a property with the original Swift name
        foreach (var conformance in conformances)
        {
            var protocolDecl = moduleDecl.Protocols
                .FirstOrDefault(p => p.SwiftTypeName.Module == conformance.Protocol.Module
                    && p.SwiftTypeName.Name == conformance.Protocol.Name);
            if (protocolDecl == null)
                continue;

            // Check if this protocol declares a property with the same Swift name
            var protocolProperty = protocolDecl.Properties.FirstOrDefault(p => p.Name == propertyDecl.Name && !p.IsStatic);
            if (protocolProperty == null)
                continue;
            // The name the interface declares (ProtocolHandler names it the same way).
            var originalName = NameProvider.GetPropertyName(protocolProperty);
            if (originalName == renamedName)
                continue;

            var interfaceName = NameProvider.GetInterfaceName(protocolDecl.Name, moduleName: protocolDecl.ModuleDecl?.Name ?? "");

            // Only emit explicit implementation if the type actually implements this interface.
            // This prevents CS0540 when a conformance exists in Swift but the interface was
            // filtered out during C# emission (e.g., protocol not in TypeDatabase).
            if (!implementedInterfaces.Contains(interfaceName))
                continue;

            // Use the protocol property's accessor shape, not the concrete type's.
            // A protocol may declare { get } while the concrete type exposes { get; set; }.
            var hasSetter = protocolProperty.Accessors.OfType<SetAccessorDecl>().Any();

            csWriter.WriteLine();
            csWriter.WriteLine($"{csTypeName} {interfaceName}.{originalName}");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            // If the renamed public getter is compile-poisoned (SB0006) — its suppressed-proxy read can
            // only throw — the bridge must NOT read the poisoned public property (`get => {renamedName}`
            // would be a CS0619 build error). Emit a direct throw instead, so this explicit-interface read
            // stays a *runtime* throw like the interface contract it fulfills (interface-contract reads stay
            // runtime-throws, never compile-poisoned). A direct throw covers BOTH poison shapes uniformly —
            // the scalar/optional-existential getter (which delegates to a restubbed private accessor) and
            // the collection/optional-element getter (whose private accessor returns the raw type, so the
            // bridge cannot delegate to it either).
            if (validatorEmissionCtx?.WasGetterProduceThrow(propertyDecl) == true)
                csWriter.WriteLine($"get => throw new NotSupportedException(\"{WrapperEmitter.ProxySuppressedMessage}\");");
            else
                csWriter.WriteLine($"get => {renamedName};");
            if (hasSetter)
                csWriter.WriteLine($"set => {renamedName} = value;");
            csWriter.Indent--;
            csWriter.WriteLine("}");
        }
    }

    private static readonly TypeProjectionFactory s_projectionFactory = new();

    /// <summary>
    /// Emits the getter implementation for a property.
    /// Uses TypeProjectionFactory to determine if the property type needs conversion
    /// from Swift ABI to idiomatic C# (e.g., SwiftString → string, SwiftArray → IReadOnlyList).
    /// </summary>
    private void EmitGetter(CSharpWriter csWriter, GetAccessorDecl getter, PropertyEnvironment propertyEnv, PropertyDecl propertyDecl,
        bool isExistential = false, bool isOptionalExistential = false, GenericContext? genericContext = null,
        bool isNarrowedNint = false, string? narrowedTypeName = null, string helperPrefix = "",
        string? propertyName = null, string? nativeCompanionName = null)
    {
        var methodName = NameProvider.GetMethodName(getter.Method.Name, null);

        // The narrowing conversion reports what it cannot represent rather than dropping the high
        // bits of a pointer-width Swift value. Building it once here keeps the three getter body
        // shapes below (projected-with-disposal, projected, passthrough) on one policy.
        string Narrow(string expression) =>
            NativeIntOverloadEmitter.BuildCheckedNarrowingExpression(
                narrowedTypeName ?? string.Empty, expression, propertyName ?? propertyDecl.Name, nativeCompanionName)
            ?? $"({narrowedTypeName})({expression})";

        // Existential/optional-existential properties: accessor methods already handle
        // proxy wrapping/unwrapping via WrapperEmitter.Return — just delegate directly
        if (isExistential || isOptionalExistential)
        {
            // If the private accessor {methodName}() restubbed to a suppressed-proxy throw (recorded by
            // WrapperEmitter, which cannot poison the private accessor without breaking this delegation),
            // poison the PUBLIC getter at compile time (SB0006). The delegation body stays as the runtime
            // backstop; where a setter exists it remains usable.
            if (propertyEnv.EmissionContext?.WasAccessorProduceThrow(getter.Method) == true)
            {
                WrapperEmitter.EmitSuppressedProxyReadPoison(csWriter);
                // Record property-level so a CS0542 interface bridge routes its read to a throw (not the
                // poisoned public property → CS0619). See ModuleEmissionContext._produceThrowGetters.
                propertyEnv.EmissionContext?.RecordGetterProduceThrow(propertyDecl);
            }
            csWriter.WriteLine($"get => {methodName}();");
            return;
        }

        // @_cdecl property wrapper: String getters return SBW_Utf8Slice → decode to string.
        // A carved-out scalar LocalizedStringResource getter is resolved Swift-side with
        // String(localized:) and rides the same Utf8Slice wire, so it decodes identically.
        // (Broadened locally, not via WitnessDispatchEmitter.IsStringType — LSR stays out of
        // witness/protocol dispatch.)
        if (getter.Method.UsesCdeclPropertyWrapper &&
            (WitnessDispatchEmitter.IsStringType(propertyDecl.SwiftTypeSpec) ||
             MarshallingHelpers.IsLocalizedStringResource(propertyDecl.SwiftTypeSpec)))
        {
            csWriter.WriteLine($"get => SwiftMarshal.ReadUtf8Slice({methodName}());");
            return;
        }

        var projection = s_projectionFactory.Project(propertyDecl.SwiftTypeSpec,
            new ProjectionContext
            {
                TypeDatabase = propertyEnv.TypeDatabase,
                IsParameter = false,
                GenericContext = genericContext,
                RawSpellingLacksGenericContext = true,
                // Thread EmissionContext so a collection/optional getter whose existential element's proxy
                // was suppressed (its EveryProtocol conformance was not emitted) throws
                // SuppressedProxyReferenceException during the AsProjected element projection below,
                // instead of silently emitting a dangling `new {Proxy}(` (the change-8 suppressed-proxy
                // emit-time gate). The scalar/optional-existential getter took the early-return wrapper
                // path above; this projection path is the collection-of-existential case.
                EmissionContext = propertyEnv.EmissionContext,
                // The getter body converts through this projection, so a sibling module's existential
                // element must name its owning module here too.
                CurrentModuleName = propertyEnv.ExistentialHandler.CurrentModuleName,
            });
        // A decomposed Optional getter returns the inner value as a C# nullable, not the
        // SwiftOptional<T> carrier every other getter route returns; the conversion differs.
        bool optionalIsDecomposed = getter.Method.UsesCdeclPropertyWrapper &&
            OptionalMarshalClassifier.IsDecomposed(propertyDecl.SwiftTypeSpec, propertyEnv.TypeDatabase);
        if (projection != null)
        {
            string? conv;
            bool requiresDisposal;
            try
            {
                (conv, requiresDisposal) = GetAccessorGetterConversion(projection, $"{methodName}()", optionalIsDecomposed);
            }
            catch (SuppressedProxyReferenceException ex)
            {
                // A collection/optional getter element's existential proxy was suppressed. Keep the public
                // property present with a throwing getter — matching the scalar existential getter (which
                // delegates to a wrapper accessor that WrapperEmitter restubs) and the retired CoGater's
                // public-member rewrite. The throw fires during pure string projection (no getter body
                // written yet), so this is a clean check-via-catch with nothing to roll back (Hazard D).
                // Poison the getter at compile time (SB0006) so reads fail visibly, not just at runtime.
                WrapperEmitter.EmitSuppressedProxyReadPoison(csWriter);
                csWriter.WriteLine($"get => throw new NotSupportedException(\"{WrapperEmitter.ProxySuppressedMessage}\");");
                SuppressedProxyReporting.Record(propertyDecl, SuppressedProxyReporting.Site.ProduceThrow, ex.ProxyClassName, AccessorKind.Getter);
                // Record property-level so a CS0542 interface bridge routes its read to a throw (not the
                // poisoned public property → CS0619). This path has no accessor side-table entry (the
                // private accessor returns the raw type, un-restubbed), so the bridge cannot delegate to it.
                propertyEnv.EmissionContext?.RecordGetterProduceThrow(propertyDecl);
                return;
            }
            if (conv != null)
            {
                // F1: Wrap projection getter conversion with the narrowing conversion.
                // For Optional<nint>, projection returns ((nint?)MethodName()) but property is int?.
                if (isNarrowedNint)
                {
                    if (requiresDisposal)
                    {
                        var (usingConv, _) = GetAccessorGetterConversion(projection, "__ret", optionalIsDecomposed);
                        // The disposal-variant conversion comes from the same projection that just
                        // produced a non-null `conv`, so it is non-null here for the same reason the
                        // un-narrowed branch below interpolates it directly.
                        csWriter.WriteLine($"get {{ using var __ret = {methodName}(); return {Narrow(usingConv!)}; }}");
                    }
                    else
                    {
                        csWriter.WriteLine($"get => {Narrow(conv)};");
                    }
                }
                else
                {
                    if (requiresDisposal)
                    {
                        var (usingConv, _) = GetAccessorGetterConversion(projection, "__ret", optionalIsDecomposed);
                        csWriter.WriteLine($"get {{ using var __ret = {methodName}(); return {usingConv}; }}");
                    }
                    else
                    {
                        // Check if the expression references the method call more than once
                        // (e.g., Optional<ObjC> ternary). Cache to avoid calling P/Invoke twice (ARC leak).
                        var methodCall = $"{methodName}()";
                        var firstIdx = conv.IndexOf(methodCall, StringComparison.Ordinal);
                        if (firstIdx >= 0 && conv.IndexOf(methodCall, firstIdx + 1, StringComparison.Ordinal) >= 0)
                        {
                            var (cachedConv, _) = GetAccessorGetterConversion(projection, "__ptr", optionalIsDecomposed);
                            csWriter.WriteLine($"get {{ var __ptr = {methodName}(); return {cachedConv}; }}");
                        }
                        else
                        {
                            csWriter.WriteLine($"get => {conv};");
                        }
                    }
                }
                return;
            }
        }
        // F1: Passthrough path — narrow nint→int through the reporting conversion
        if (isNarrowedNint)
            csWriter.WriteLine($"get => {Narrow($"{methodName}()")};");
        else
            csWriter.WriteLine($"get => {methodName}();");
    }

    /// <summary>
    /// Emits the setter implementation for a property.
    /// Uses TypeProjectionFactory to determine if the property type needs conversion
    /// from idiomatic C# to Swift ABI (e.g., string → SwiftString, IEnumerable → SwiftArray).
    /// </summary>
    private void EmitSetter(CSharpWriter csWriter, SetAccessorDecl setter, PropertyEnvironment propertyEnv, PropertyDecl propertyDecl,
        bool isExistential = false, bool isOptionalExistential = false, GenericContext? genericContext = null,
        bool isNarrowedNint = false, string? nativePropertyType = null)
    {
        var methodName = NameProvider.GetMethodName(setter.Method.Name, null);

        // Setter-specific OS guard: when the ABI JSON marks the setter with a tighter
        // introduced version than the property getter, emit accessor-level
        // [SupportedOSPlatform] so C# consumers cannot call the setter under the
        // getter's lower OS floor. Returns true when it emitted a `#pragma warning
        // disable CA1416` that must be closed with a matching restore after the
        // set accessor body — CA1416 does not narrow the inner backing-method call
        // based on accessor attributes alone.
        var emittedSetterPragma = AvailabilityAttributeEmitter.EmitSetterAccessorAvailability(
            csWriter,
            propertyDecl.AvailabilityAnnotations,
            propertyDecl.SetterAvailabilityAnnotations);
        try
        {
            EmitSetterBody(csWriter, setter, propertyEnv, propertyDecl, isExistential,
                isOptionalExistential, genericContext, isNarrowedNint, nativePropertyType, methodName);
        }
        finally
        {
            if (emittedSetterPragma)
                AvailabilityAttributeEmitter.EmitSetterAccessorAvailabilityEpilogue(csWriter);
        }
    }

    private void EmitSetterBody(CSharpWriter csWriter, SetAccessorDecl setter, PropertyEnvironment propertyEnv, PropertyDecl propertyDecl,
        bool isExistential, bool isOptionalExistential, GenericContext? genericContext,
        bool isNarrowedNint, string? nativePropertyType, string methodName)
    {

        // @_cdecl optional existential setter: marshal value to existential container
        // pointer + hasValue flag. The accessor method accepts (IntPtr, bool) matching
        // the Swift @_cdecl wrapper's decomposed optional parameters.
        //
        // An @objc-protocol existential is excluded: its existential is a single by-value
        // ObjC object pointer (nil → null), NOT the 16-byte ClassExistentialContainer1
        // decomposed (container + hasValue) carrier. Its setter accessor takes the projected
        // single value (the {name}Buffer IntPtr declared by WrapperEmitter.EmitTypeConversions),
        // so it falls through to the plain `set => {method}(value)` delegation below.
        if (isOptionalExistential && setter.Method.UsesCdeclPropertyWrapper &&
            !ExistentialHandler.IsObjCProtocolExistentialSpec(propertyDecl.SwiftTypeSpec, propertyEnv.TypeDatabase))
        {
            var innerProtocolList = propertyEnv.ExistentialHandler.UnwrapOptionalExistential(propertyDecl.SwiftTypeSpec);
            if (innerProtocolList != null)
            {
                var containerType = propertyEnv.ExistentialHandler.GetPInvokeExistentialType(innerProtocolList);
                var publicType = propertyEnv.ExistentialHandler.GetPublicExistentialType(innerProtocolList);
                // EC1 uses factory method; EC2+ and well-known types use direct cast
                bool useFactory = containerType == "Swift.Runtime.ExistentialContainer1" &&
                    !propertyEnv.ExistentialHandler.TryGetWellKnownProtocolType(innerProtocolList, out _);
                // Resolve proxy class name so users can assign plain C# implementations of the
                // interface directly (generator auto-wraps them in the hidden {Protocol}Proxy).
                // Skip stdlib/external protocols that project to "object" or lack TypeRecords —
                // no proxy class is emitted for them, so the wrap fallback would not compile.
                string? proxyClassName = null;
                if (useFactory && publicType != "object" &&
                    propertyEnv.ExistentialHandler.AllProtocolsHaveTypeRecords(innerProtocolList) &&
                    propertyEnv.ExistentialHandler.TryGetFilteredProxyClassName(innerProtocolList, out var filteredProxy))
                {
                    var qualifiedProxy = propertyEnv.ExistentialHandler.QualifyProxyClassName(filteredProxy, innerProtocolList);
                    // CONSUME gate: when the proxy class is not present in the output — name-suppressed
                    // (EveryProtocol conformance not emitted) OR structurally never emitted (a Self/AT
                    // protocol, reachable here as a CONSTRAINED `any P<X>` whose public type stays the
                    // generic interface, not `object`) — drop the wrap fallback; the setter keeps working
                    // for Swift-vended conformers. Replaces the retired generate-then-strip wrap-fallback
                    // downgrade post-pass.
                    if (!propertyEnv.ExistentialHandler.IsProxyNameSuppressed(filteredProxy, qualifiedProxy, propertyEnv.EmissionContext) &&
                        !propertyEnv.ExistentialHandler.IsProxyStructurallyNeverEmitted(innerProtocolList))
                        proxyClassName = qualifiedProxy;
                    // A forward-only proxy keeps the fallback but has no reverse carrier: still a degrade.
                    if (proxyClassName == null || propertyEnv.ExistentialHandler.IsForwardOnlyProxyReference(innerProtocolList, propertyEnv.EmissionContext))
                        // Persist the CONSUME degrade: a C#-authored conformer can't be marshalled into
                        // this setter (no proxy to wrap it), so it accepts only Swift-vended values.
                        SuppressedProxyReporting.Record(propertyDecl, SuppressedProxyReporting.Site.ConsumeDegraded, qualifiedProxy, AccessorKind.Setter);
                }
                // When the factory boxes a value conformer at +1, the @in_guaranteed setter
                // wrapper only borrows the buffer (reads via .pointee, copies into the property), so
                // the caller must run the existential value-witness destroy afterward. Thread the
                // runtime owns-bit; borrowed proxy/class containers (and the non-factory EC2+/
                // well-known path) report owns=false and are only freed, never over-released.
                // Also thread the keep-alive proxy (change 4) so the finally pins it past the native
                // call — an auto-wrapped proxy is otherwise unrooted while Swift reads the container,
                // and a GC could finalize it and release R0 mid-call.
                // Swift storage that does not retain (weak/unowned) takes no reference on the
                // conformer box behind the existential, so nothing on the Swift side keeps an
                // auto-wrapped carrier alive once the setter returns — the next collection
                // finalizes it, releases the construction +1, deinitializes the box, and the
                // property reads back nil while the consumer still holds their implementation.
                // Route those setters through the consumer-owned lane, where the carrier's memo is
                // keyed on the implementation and the proxy holds the implementation strongly, so
                // the carrier lives for exactly as long as the implementation does. Nothing on this
                // path roots the implementation from the Swift side, which is what makes dropping
                // it nil the Swift slot the way the Swift declaration promises. Only the auto-wrap
                // arm needs it: without a wrap fallback (and on the EC2+/well-known path below) the
                // value already IS the carrier, which the consumer holds directly.
                var consumerOwnsCarrier = NonRetainingSinkLane.ConsumerOwnsCarrier(propertyDecl);
                var factoryMethod = NonRetainingSinkLane.FactoryMethodName(consumerOwnsCarrier, proxyClassName != null);
                var proxyOwnershipArg = NonRetainingSinkLane.ProxyOwnershipArgument(consumerOwnsCarrier);
                var createExpr = useFactory
                    ? (proxyClassName != null
                        ? $"global::Swift.Runtime.ExistentialContainerFactory.{factoryMethod}<{publicType}>(__v, static __p => new {proxyClassName}(__p{proxyOwnershipArg}), out __owns, out __keepAlive)"
                        : $"global::Swift.Runtime.ExistentialContainerFactory.GetOrCreate<{publicType}>(__v, out __owns, out __keepAlive)")
                    : $"((global::Swift.Runtime.ISwiftExistentialConvertible<{containerType}>)__v).GetExistentialContainer()";
                var ownsArg = useFactory ? "__owns" : "false";
                var ownsDecl = useFactory ? "\n        bool __owns = false;\n        object? __keepAlive = null;" : "";
                // EC2+/well-known (!useFactory): no auto-wrap, so a non-null `value` IS the Swift-vended
                // proxy aliasing its sole R0 — pin it directly across the native setter call, the same
                // hazard the EC1 useFactory path closes via __keepAlive.
                var keepAliveStmt = useFactory
                    ? "\n                                global::System.GC.KeepAlive(__keepAlive);"
                    : "\n                                global::System.GC.KeepAlive(value);";
                csWriter.WriteLines($$"""
                    set {
                        unsafe {
                            void* __heap = null;{{ownsDecl}}
                            try {
                                IntPtr __ptr = IntPtr.Zero;
                                bool __hasVal = value != null;
                                if (value is { } __v) {
                                    var __container = {{createExpr}};
                                    __heap = NativeMemory.Alloc((nuint)Unsafe.SizeOf<{{containerType}}>());
                                    Unsafe.Copy(__heap, ref __container);
                                    __ptr = (IntPtr)__heap;
                                }
                                {{methodName}}(__ptr, __hasVal);
                            } finally {
                                global::Swift.Runtime.ExistentialContainerFactory.DestroyAndFreeExistential(__heap, 1, {{ownsArg}});{{keepAliveStmt}}
                            }
                        }
                    }
                    """);
                return;
            }
        }

        // Existential/optional-existential properties: accessor methods already handle
        // proxy wrapping/unwrapping — just delegate directly
        if (isExistential || isOptionalExistential)
        {
            csWriter.WriteLine($"set => {methodName}(value);");
            return;
        }

        // @_cdecl property wrapper: String setters encode to UTF-8 bytes, pin, and pass pointer + length.
        // A carved-out scalar LocalizedStringResource setter takes the same UTF-8 bytes; the Swift
        // wrapper rebuilds the resource via LocalizedStringResource(stringLiteral:). (Broadened
        // locally, not via WitnessDispatchEmitter.IsStringType — LSR stays out of witness dispatch.)
        if (setter.Method.UsesCdeclPropertyWrapper &&
            (WitnessDispatchEmitter.IsStringType(propertyDecl.SwiftTypeSpec) ||
             MarshallingHelpers.IsLocalizedStringResource(propertyDecl.SwiftTypeSpec)))
        {
            csWriter.WriteLines($$"""
                set {
                    var __utf8 = global::System.Text.Encoding.UTF8.GetBytes(value);
                    unsafe { fixed (byte* __p = __utf8) { {{methodName}}((IntPtr)__p, __utf8.Length); } }
                }
                """);
            return;
        }

        // Decomposed Optional setter: pass raw payload pointer + hasValue flag directly.
        // The accessor method takes (IntPtr payload, bool hasValue) — Swift reconstructs Optional<T>.
        if (setter.Method.UsesCdeclPropertyWrapper &&
            OptionalMarshalClassifier.IsDecomposed(propertyDecl.SwiftTypeSpec, propertyEnv.TypeDatabase))
        {
            // Generic param inner: TValue is unconstrained, so .Payload is not available. Allocate a
            // buffer of TValue.Size bytes, marshal the value into it via SwiftMarshal, and pass the
            // pointer. Mirrors the getter's decomposed buffer layout (resultPtr + hasValuePtr).
            if (propertyDecl.ParentDecl is TypeDecl parentTd && parentTd.IsGeneric &&
                propertyDecl.SwiftTypeSpec is NamedTypeSpec namedOpt &&
                namedOpt.GenericParameters.Count == 1 &&
                namedOpt.GenericParameters[0] is NamedTypeSpec innerNamed &&
                (genericContext ?? GenericContext.Empty).TryResolve(innerNamed.Name, out var innerCs))
            {
                csWriter.WriteLines($$"""
                    set {
                        unsafe {
                            void* __heap = null;
                            bool __initialized = false;
                            try {
                                IntPtr __ptr = IntPtr.Zero;
                                bool __hasVal = value is not null;
                                if (__hasVal) {
                                    var __meta = TypeMetadata.GetTypeMetadataOrThrow<{{innerCs}}>();
                                    __heap = NativeMemory.AllocZeroed((nuint)__meta.Size);
                                    var __span = new global::System.Span<byte>(__heap, (int)__meta.Size);
                                    SwiftMarshal.MarshalToSwift<{{innerCs}}>(value!, ref __span);
                                    __initialized = true;
                                    __ptr = (IntPtr)__heap;
                                }
                                {{methodName}}(__ptr, __hasVal);
                            } finally {
                                if (__heap != null) {
                                    if (__initialized) {
                                        var __meta = TypeMetadata.GetTypeMetadataOrThrow<{{innerCs}}>();
                                        __meta.ValueWitnessTable->Destroy(__heap, __meta);
                                    }
                                    NativeMemory.Free(__heap);
                                }
                            }
                        }
                    }
                    """);
                return;
            }
            // Bracket the value's payload with DangerousAddRef/Release via SafeHandlePin
            // for the duration of the P/Invoke. Without the pin, GC running between
            // DangerousGetHandle() and the P/Invoke return could collect `value`, run its
            // SafeHandle finalizer, and free the buffer while Swift is still reading from it.
            // The receiver's own SafeHandle is already bracketed inside the accessor method body.
            //
            // `value is { } __value` unwraps the optional uniformly for both inner kinds: a
            // reference type T? narrows to a non-null T, and a value type Nullable<T> (e.g.
            // AnyHashable?/AnyType? — both are structs that carry a .Payload) unwraps to T. A
            // bare `value.Payload` after `value is not null` is a CS1061 for the Nullable<T> case
            // because the SafeHandle-bearing member lives on T, not Nullable<T>.
            csWriter.WriteLines($$"""
                set {
                    if (value is { } __value) {
                        using var __valuePin = new global::Swift.Runtime.SafeHandlePin(__value.Payload);
                        {{methodName}}(__valuePin.Handle, true);
                    } else {
                        {{methodName}}(IntPtr.Zero, false);
                    }
                }
                """);
            return;
        }

        var projection = s_projectionFactory.Project(propertyDecl.SwiftTypeSpec,
            // Thread EmissionContext so a COLLECTION-valued setter whose existential element's proxy
            // is unavailable (name-suppressed or structurally never emitted) drops the per-element
            // `static __v => new {Proxy}(__v)` wrap lambda (CONSUME arm) instead of emitting a
            // dangling reference. The scalar-existential setter special-case above already gates on
            // the same two-half oracle (IsProxyNameSuppressed + IsProxyStructurallyNeverEmitted);
            // the general projection path (containers) reached here was the symmetric gap.
            // The setter body converts through this projection, so a sibling module's existential
            // element must name its owning module here too (same reason as the getter).
            new ProjectionContext { TypeDatabase = propertyEnv.TypeDatabase, IsParameter = true, GenericContext = genericContext, RawSpellingLacksGenericContext = true, EmissionContext = propertyEnv.EmissionContext, CurrentModuleName = propertyEnv.ExistentialHandler.CurrentModuleName });
        if (projection != null)
        {
            // Persist the CONSUME degrade for the COLLECTION setter surface: a `[any P]`/`Set`/`[K: any P]`/
            // `(any P)?` value whose existential element's proxy is unavailable drops its per-element wrap
            // fallback inside the leaf projection (which owns no decl). The scalar-existential setter special
            // case above already records under its own two-half gate; this is the symmetric container gap.
            foreach (var proxyName in SuppressedProxyProjectionWalk.CollectConsumeDegradedProxyNames(projection))
                SuppressedProxyReporting.Record(propertyDecl, SuppressedProxyReporting.Site.ConsumeDegraded, proxyName, AccessorKind.Setter);

            // A floored enum case inside the value is refused while it is still the public value,
            // before the conversion builds the Swift container the accessor method takes.
            var refusal = SimpleEnumCaseFloors.ContainedValueRefusalLine(propertyDecl.SwiftTypeSpec, "value", "value", propertyEnv.TypeDatabase);
            var (conv, requiresDisposal) = GetAccessorSetterConversion(projection, "value");
            if (conv != null)
            {
                // F1: Setter projections use implicit int→nint widening (e.g., SwiftOptional<nint>.NewSome(int)),
                // so no explicit cast needed in the projection path.
                if (requiresDisposal)
                {
                    // An ObjC container bridge passes the handle of the collection `__val` keeps alive.
                    var valArg = AccessorSetterConversionVisitor.HandleArgument(projection, "__val");
                    csWriter.WriteLine($"set {{ {(refusal is null ? "" : refusal + " ")}using var __val = {conv}; {methodName}({valArg}); }}");
                }
                else if (LiveHandleExpressions.PassesBorrowedObjectPointer(projection))
                {
                    // The conversion reads the new value's object pointer, its last use; the value is
                    // held until the accessor (and the retain a consuming one takes) has returned.
                    csWriter.WriteLine($"set {{ {(refusal is null ? "" : refusal + " ")}{methodName}({conv}); {LiveHandleExpressions.ArgumentKeepAlive("value")} }}");
                }
                else if (refusal != null)
                {
                    csWriter.WriteLine($"set {{ {refusal} {methodName}({conv}); }}");
                }
                else
                {
                    csWriter.WriteLine($"set => {methodName}({conv});");
                }
                return;
            }
            // No conversion: the accessor method takes the public value as it is.
            if (refusal != null && !isNarrowedNint)
            {
                csWriter.WriteLine($"set {{ {refusal} {methodName}(value); }}");
                return;
            }
        }
        // F1: Passthrough path — widen int→nint for the accessor method
        if (isNarrowedNint)
            csWriter.WriteLine($"set => {methodName}(({nativePropertyType})value);");
        else
            csWriter.WriteLine($"set => {methodName}(value);");
    }

    /// <summary>
    /// Gets a getter conversion expression by dispatching on projection type via visitor.
    /// Returns (conversion_expression, requires_disposal). Null conversion means passthrough.
    /// </summary>
    private static (string? conversion, bool requiresDisposal) GetAccessorGetterConversion(
        ITypeProjection projection, string resultExpr, bool optionalIsDecomposed = false)
    {
        return projection.Accept(new AccessorGetterConversionVisitor(resultExpr, optionalIsDecomposed));
    }

    internal static (string? conversion, bool requiresDisposal) GetOptionalAccessorGetterConversion(
        OptionalProjection opt, string resultExpr)
    {
        return AccessorGetterConversionVisitor.OptionalAccessorGetterConversion(opt, resultExpr);
    }

    /// <summary>
    /// Gets a setter conversion expression by dispatching on projection type via visitor.
    /// Returns (conversion_expression, requires_disposal). Null conversion means passthrough.
    /// </summary>
    private static (string? conversion, bool requiresDisposal) GetAccessorSetterConversion(
        ITypeProjection projection, string valueExpr)
    {
        return projection.Accept(new AccessorSetterConversionVisitor(valueExpr));
    }

    internal static (string? conversion, bool requiresDisposal) GetDictAccessorSetterConversion(
        DictionaryProjection dict, string valueExpr)
    {
        return AccessorSetterConversionVisitor.DictSetterConversion(dict, valueExpr);
    }

    internal static (string? conversion, bool requiresDisposal) GetSetAccessorSetterConversion(
        SetProjection set, string valueExpr)
    {
        return AccessorSetterConversionVisitor.SetSetterConversion(set, valueExpr);
    }

    internal static (string? conversion, bool requiresDisposal) GetOptionalAccessorSetterConversion(
        OptionalProjection opt, string valueExpr)
    {
        return AccessorSetterConversionVisitor.OptionalSetterConversion(opt, valueExpr);
    }

    /// <summary>
    /// Emits an AsyncStream property as IAsyncEnumerable&lt;T&gt;.
    /// AsyncStream properties require a Swift wrapper function to iterate the stream
    /// and call C# callbacks for each element.
    /// </summary>
    /// <param name="csWriter">The C# code writer to emit to</param>
    /// <param name="swiftWriter">The Swift code writer to emit to</param>
    /// <param name="propertyEnv">The property environment</param>
    /// <param name="propertyDecl">The property declaration</param>
    /// <summary>
    /// The key a property claims among its type's properties, the first emitting claimant of a key
    /// winning. A property with an async accessor binds as a <c>Get{Name}Async</c> method, not as a
    /// C# property, so it claims that method rather than the property name: a static and an
    /// instance namesake collide in C# only when both bind the same way. A stream property binds as
    /// an <c>IAsyncEnumerable</c> property whatever its accessor, so it claims the property name.
    /// </summary>
    internal static string PropertyNameClaim(PropertyDecl propertyDecl, string csPropertyName)
        => propertyDecl.Accessors.Any(a => a.Method.IsAsync) && !AsyncStreamHandler.IsStreamType(propertyDecl.SwiftTypeSpec)
            ? $"Get{csPropertyName}Async()"
            : csPropertyName;

    /// <summary>
    /// Emits async property getters as Task-returning methods.
    /// C# properties cannot be async, so async property getters are emitted as methods
    /// like <c>public Task&lt;T&gt; GetPropertyName(CancellationToken cancellationToken = default)</c>.
    /// Routes through the standard async method emission pipeline (MethodHandler → WrapperEmitter.Async).
    /// </summary>
    private void EmitAsyncPropertyAsMethods(
        CSharpWriter csWriter,
        SwiftWriter swiftWriter,
        PropertyDecl propertyDecl,
        PropertyEnvironment propertyEnv,
        Conductor conductor,
        TypeHandlerContext context)
    {
        void SkipProperty(SkipReason reason, string details)
        {
            // Mirror of the sync-path SkipProperty: record for binding-report.json and emit
            // a tombstone in the generated C# so the omission is visible to consumers grepping
            // the output. Does NOT touch WasEmitted (set only on the successful-emission
            // path at the tail of this method).
            ReportCollector.RecordMemberSkipped(propertyDecl, reason, details);
            UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, propertyDecl.Name, BindingItemKind.Property, reason, details, containingDecl: propertyDecl.ParentDecl);
        }

        // Async members require [UnmanagedCallersOnly] callbacks, which are illegal inside generic
        // types (CS8895). The generic-parent async bridge hosts them in the type's non-generic
        // helper instead; a getter it does not carry is skipped with the bridge's reason.
        if (context.PInvokeHelperContext != null)
        {
            var asyncGetter = propertyDecl.Accessors.FirstOrDefault(a => a.Method.IsAsync && a is GetAccessorDecl);
            var verdict = asyncGetter == null
                ? default
                : GenericParentAsyncBridgeEmitter.Evaluate(AsAsyncPropertyMethodProbe(asyncGetter.Method, propertyDecl), propertyEnv.TypeDatabase);
            if (verdict.Plan == null)
            {
                SkipProperty(SkipReason.GenericTypeCallback,
                    verdict.Refusal ?? "Async property requires [UnmanagedCallersOnly] callback inside generic type.");
                return;
            }
        }

        foreach (var accessor in propertyDecl.Accessors)
        {
            if (!accessor.Method.IsAsync)
                continue; // Only emit async accessors as methods; sync accessors on async properties are skipped

            // Only getters are supported — Swift has no async setters, but guard defensively.
            if (accessor is not GetAccessorDecl)
            {
                _logger.LogWarning($"PropertyHandler: Skipping non-getter async accessor on property {propertyDecl.Name}.");
                continue;
            }

            if (!conductor.TryGetMethodHandler(accessor.Method, out var methodHandler))
            {
                _logger.LogWarning($"PropertyHandler: No handler for async property accessor {accessor.Method.Name}. Skipping property {propertyDecl.Name}.");
                SkipProperty(SkipReason.MissingHandler, $"No method handler for async accessor '{accessor.Method.Name}'.");
                return;
            }

            // Transform the accessor MethodDecl for method-style emission.
            // Note: These mutations are persistent on the MethodDecl graph (same pattern as line 358),
            // but safe because emission is single-pass and no downstream code re-reads these fields.
            // - AsyncPropertyName carries the Swift property name for the wrapper call expression
            // - Name becomes "get{PropertyName}" → PascalCase → "GetPropertyName" in C#
            // - IsAccessor = false so WrapperEmitter emits a public method (not private accessor)
            // - IsSynthesizedAccessor = false so it emits public (not a private synthesized accessor)
            var propertyPascalName = NameProvider.GetPropertyBaseName(propertyDecl);
            accessor.Method.AsyncPropertyName = propertyDecl.Name;
            accessor.Method.Name = $"get{propertyPascalName}";
            accessor.Method.IsAccessor = false;
            accessor.Method.IsSynthesizedAccessor = false;

            // Propagate the property's @available annotations onto the synthesized async-property
            // method so the @_cdecl wrapper carries them. Ensures wrappers for newly-introduced
            // async properties (e.g., StoreKit's iOS 26.2 AppStore.ageRatingCode) carry matching
            // deployment attributes. SwiftABIParser already copies the property's availability
            // onto every accessor via CreatePropertyDecl — reassigning a fresh copy here is
            // idempotent with that propagation and guards against future parser-side skips.
            if (propertyDecl.AvailabilityAnnotations is { Count: > 0 } propertyAvailability)
            {
                accessor.Method.AvailabilityAnnotations = new List<AvailabilityAnnotation>(propertyAvailability);
            }

            var accessorEnv = (MethodEnvironment)methodHandler.Marshal(accessor.Method, propertyEnv.TypeDatabase);
            // The getter becomes a method beside the type's other properties, so it is named against
            // them the way the type's own methods are: a sibling property spelling `Get{Name}Async`
            // (Swift `getCountAsync` beside an async `count`) is a CS0102 duplicate otherwise.
            // Thread PInvokeHelperContext from parent type context.
            accessorEnv = new MethodEnvironment(accessorEnv.MethodDecl, accessorEnv.TypeDatabase,
                AsyncGetterSiblingMemberNames(propertyDecl, context, propertyEnv.TypeDatabase),
                accessorEnv.PInvokeHelperContext ?? context.PInvokeHelperContext, context.CompositionCollector);
            if (context.CompositionCollector != null)
                accessorEnv.ExistentialHandler.SetCompositionCollector(context.CompositionCollector);

            methodHandler.Emit(csWriter, swiftWriter, accessorEnv, conductor, context);
            // Emitted directly, so IHandler's post-emit side-table write never fires — record the
            // symbol this env settled on (an async accessor's steering symbol is promoted during
            // Emit) so the manifest read just below names what the P/Invoke binds.
            context.GetEmissionContext()?.RecordMethodEmissionSymbol(
                accessor.Method, accessorEnv.EmissionSymbol);

            // An async property's C# surface is this Get{Name} method, not a C# property, so it is
            // recorded as the method it is. The wrapper emitter stamped the emitted name and
            // parameter list (including the trailing CancellationToken) on the way past; an
            // accessor that wrote no declaration leaves nothing stamped and records nothing.
            if (context.GetEmissionContext() is { } asyncPropCtx
                && asyncPropCtx.GetEmittedApiShape(accessor.Method) is { CSharpName.Length: > 0 } shape)
            {
                asyncPropCtx.RecordApiManifestEntry(
                    ModuleEmissionContext.BuildApiManifestKey(
                        propertyDecl.ParentDecl, shape.CSharpName, "()", propertyEnv.TypeDatabase, shape),
                    asyncPropCtx.GetMethodEntryPointSymbol(accessor.Method), propertyDecl, propertyEnv.TypeDatabase);
            }
        }

        propertyDecl.MarkEmitted();
        ReportCollector.RecordMemberEmitted(propertyDecl);
    }

    /// <summary>
    /// The C# names the type's other properties and its nested types take, which the method an
    /// async getter becomes must not repeat. Mirrors the sibling set the type handlers give their
    /// own methods (property names after the type's rename channels, nested-type leaves).
    /// </summary>
    private static IReadOnlySet<string>? AsyncGetterSiblingMemberNames(PropertyDecl propertyDecl, TypeHandlerContext context, ITypeDatabase typeDatabase)
    {
        if (propertyDecl.ParentDecl is not TypeDecl parent)
            return null;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sibling in parent.Properties)
        {
            if (ReferenceEquals(sibling, propertyDecl))
                continue;
            var name = NameProvider.GetFinalMemberName(NameProvider.GetPropertyName(sibling, parent), context.PropertyRenames);
            names.Add(NameProvider.GetFinalMemberName(name, context.EnumPropertyRenames));
        }
        foreach (var nested in parent.Types)
            names.Add(NameProvider.GetEmittedNestedTypeLeafName(nested, typeDatabase));
        return names;
    }

    /// <summary>
    /// The async getter as <see cref="EmitAsyncPropertyAsMethods"/> will hand it to the method
    /// pipeline (a non-accessor method carrying the property's name), without mutating the
    /// getter: the verdict is needed before the routing decision is made.
    /// </summary>
    private static MethodDecl AsAsyncPropertyMethodProbe(MethodDecl getter, PropertyDecl propertyDecl)
    {
        var probe = getter with { IsAccessor = false };
        probe.AsyncPropertyName = propertyDecl.Name;
        return probe;
    }

    private void EmitAsyncStreamProperty(
        CSharpWriter csWriter,
        SwiftWriter swiftWriter,
        PropertyEnvironment propertyEnv,
        PropertyDecl propertyDecl,
        ModuleEmissionContext emissionContext,
        Dictionary<string, string>? propertyRenames = null)
    {
        var asyncStreamHandler = propertyEnv.AsyncStreamHandler;
        var swiftWrapperName = asyncStreamHandler.GetSwiftWrapperFunctionName(propertyDecl);
        var callbackName = $"{propertyDecl.Name}_AsyncStream";

        // Parent type as the wrapper spells it: module-qualified, so a nested parent
        // (`Outer.Inner`) resolves at top level like every other member wrapper's self type.
        var parentTypeName = propertyDecl.ParentDecl is TypeDecl typeDecl ? typeDecl.SwiftTypeName.ModuleQualifiedName : "Unknown";

        // Get library path — AsyncStream wrappers are @_cdecl in the wrapper library
        var moduleName = propertyDecl.ParentDecl is TypeDecl td ? td.SwiftTypeName.Module : "Unknown";
        var libraryPath = propertyEnv.TypeDatabase.AsyncLibraryName
            ?? propertyEnv.TypeDatabase.GetLibraryPath(moduleName);

        // The containing type, for CS0542 collision detection
        var asyncContainingType = propertyDecl.ParentDecl as TypeDecl;

        // Each pull step is a Swift task registered in the shared cancellation registry, so a
        // cancelled MoveNextAsync can cancel the next() it waits for (see
        // AsyncStreamEmitter.EmitPullInfrastructureIfNeeded and SwiftPullAsyncStream). Emit the Swift
        // registry and pull infrastructure once per module, and the C# SBW_CancelTask /
        // SBW_UnregisterTask / SBW_StreamPullNext P/Invokes once per C# type — the cancellation pair
        // shared and deduped with the async-method harness via the same ModuleEmissionContext, so a
        // type carrying both a stream and an async method emits each exactly once. AsyncStream on
        // generic parents is rejected upstream, so these emit inline (no helper-class hoisting) at
        // `private` visibility, matching the non-generic AsyncHarnessEmitter path.
        CancellationTaskEmitter.EmitIfNeeded(swiftWriter, moduleName, emissionContext);
        AsyncStreamEmitter.EmitPullInfrastructureIfNeeded(swiftWriter, moduleName, emissionContext);
        var typeKey = (propertyDecl.ParentDecl as TypeDecl)?.SwiftTypeName.ModuleQualifiedName ?? moduleName;
        if (!CancellationTaskEmitter.HasCancelPInvokeForType(typeKey, emissionContext))
        {
            CancellationTaskEmitter.MarkCancelPInvokeEmittedForType(typeKey, emissionContext);
            var cancelSymbolName = CancellationTaskEmitter.GetCancelSymbolName(moduleName);
            var unregisterSymbolName = CancellationTaskEmitter.GetUnregisterSymbolName(moduleName);
            csWriter.WriteLine();
            csWriter.WriteLines($"""
                [global::System.Runtime.InteropServices.LibraryImport("{libraryPath}", EntryPoint = "{cancelSymbolName}")]
                private static partial void SBW_CancelTask(long taskId);

                """);
            csWriter.WriteLines($"""
                [global::System.Runtime.InteropServices.LibraryImport("{libraryPath}", EntryPoint = "{unregisterSymbolName}")]
                private static partial void SBW_UnregisterTask(long taskId);

                """);
        }
        if (emissionContext.TryAddStreamPullPInvoke(typeKey))
        {
            csWriter.WriteLine();
            AsyncStreamEmitter.EmitPullNextPInvokeDeclaration(csWriter, moduleName, libraryPath);
        }

        // Emit the element callback; the end and error callbacks are the runtime's own.
        csWriter.WriteLine();
        AsyncStreamEmitter.EmitElementCallback(csWriter, propertyDecl, asyncStreamHandler, callbackName);
        csWriter.WriteLine();

        // Emit P/Invoke
        AsyncStreamEmitter.EmitPInvokeDeclaration(csWriter, swiftWrapperName, libraryPath, propertyDecl.IsStatic);
        csWriter.WriteLine();

        // Emit property with collision detection for containing type (CS0542) and nested-type renames
        AsyncStreamEmitter.EmitPropertyGetter(csWriter, propertyDecl, asyncStreamHandler, swiftWrapperName, callbackName, asyncContainingType, propertyRenames);
        csWriter.WriteLine();

        // Emit Swift wrapper
        AsyncStreamEmitter.EmitSwiftWrapper(swiftWriter, propertyDecl, swiftWrapperName, parentTypeName);
    }

    /// <summary>
    /// Translates a TypeSpec to its C# type name, including generic type arguments.
    /// This matches the logic in WrapperSignatureBuilder.TranslateTypeSpecForConversion
    /// to ensure generic types like SwiftArray&lt;T&gt; are fully qualified.
    /// </summary>
    internal static string TranslateTypeSpecWithGenerics(TypeSpec typeSpec, ITypeDatabase typeDatabase, GenericContext? genericContext = null)
    {
        // Resolve generic type parameters (τ_0_0 → T0) using GenericContext
        if (genericContext != null && typeSpec is NamedTypeSpec genSpec &&
            TypeSpecHelpers.IsGenericTypeParameter(genSpec.Name) &&
            genericContext.TryResolve(genSpec.Name, out var csName))
        {
            return csName;
        }

        if (typeSpec is NamedTypeSpec namedTypeSpec)
        {
            var typeRecord = typeDatabase.GetTypeRecordOrAnyType(namedTypeSpec);

            // If the type falls back to AnyType or IntPtr, don't append generic parameters
            if (typeRecord == TypeDatabaseExtensions.AnyType ||
                typeRecord == TypeDatabaseExtensions.IntPtrType)
            {
                return typeRecord.CSharpTypeName.FullyQualifiedName;
            }

            // A type nested in a bound generic (`Outer<Int32>.Leaf`): the arguments go on the outer
            // segment of the leaf's name, not after the leaf.
            if (BoundGenericTranslation.TryTranslateNestedInBoundGeneric(typeDatabase, namedTypeSpec,
                    p => TranslateTypeSpecWithGenerics(p, typeDatabase, genericContext), out var nestedTypeName))
            {
                return nestedTypeName;
            }

            // Recursively translate generic parameters
            if (namedTypeSpec.GenericParameters.Count > 0)
            {
                var translatedParams = namedTypeSpec.GenericParameters
                    .Select(p => TranslateTypeSpecWithGenerics(p, typeDatabase, genericContext))
                    .ToList();
                return $"{typeRecord.CSharpTypeName.FullyQualifiedName}<{string.Join(", ", translatedParams)}>";
            }

            return typeRecord.CSharpTypeName.FullyQualifiedName;
        }

        if (typeSpec is TupleTypeSpec tupleTypeSpec)
        {
            var tupleHandler = new TupleHandler(typeDatabase);
            return genericContext != null
                ? tupleHandler.GetCSharpTupleType(tupleTypeSpec, genericContext)
                : tupleHandler.GetCSharpTupleType(tupleTypeSpec);
        }

        return typeDatabase.GetTypeRecordOrAnyType(typeSpec).CSharpTypeName.FullyQualifiedName;
    }

    /// <summary>
    /// Emits a Swift @_cdecl invoke thunk for a property getter that returns a closure.
    /// This is the property analogue of the invoke thunk emission in MethodWrapperEmitter
    /// and ClosureEmitter.SwiftWrapper — needed because property getters have their own
    /// Swift wrapper emission path via PropertyWrapperEmitter.
    /// </summary>
    private static void EmitPropertyClosureInvokeThunkIfNeeded(
        SwiftWriter swiftWriter,
        PropertyDecl propertyDecl,
        string symbolName,
        MethodEnvironment env,
        ModuleEmissionContext? emissionContext = null)
    {
        var closureHandler = env.ClosureHandler;
        if (closureHandler == null) return;

        // Check if the property type is a closure (or optional closure)
        ClosureTypeSpec? closureReturnSpec = propertyDecl.SwiftTypeSpec as ClosureTypeSpec;
        if (closureReturnSpec == null && closureHandler.IsOptionalClosure(propertyDecl.SwiftTypeSpec))
        {
            if (propertyDecl.SwiftTypeSpec is NamedTypeSpec optNts && optNts.GenericParameters.Count == 1)
                closureReturnSpec = optNts.GenericParameters[0] as ClosureTypeSpec;
        }

        if (closureReturnSpec == null) return;
        if (!ClosureEmitter.ShouldEmitReturnedClosureInvokeThunk(
                closureReturnSpec, closureHandler, emissionContext ?? env.EmissionContext)) return;

        var thunkEntryPoint = ClosureEmitter.GetInvokeThunkEntryPoint(symbolName);
        var thunkFuncName = $"_sbw_inv_closure_{EmitterUtility.DeterministicHash8(thunkEntryPoint)}";
        // env.EmissionContext is freshly marshaled here and never set; rely on the
        // caller-supplied emissionContext to register the thunk with the wrapper-symbol contract.
        ClosureEmitter.EmitSwiftInvokeThunk(swiftWriter, closureReturnSpec, closureHandler,
            thunkEntryPoint, thunkFuncName, emissionContext ?? env.EmissionContext);
    }
}
