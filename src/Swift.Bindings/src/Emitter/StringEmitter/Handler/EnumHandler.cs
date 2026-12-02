// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.CodeDom.Compiler;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Swift.Runtime;

namespace BindingsGeneration
{
    /// <summary>
    /// Factory class for creating instances of EnumHandler.
    /// </summary>
    public class EnumHandlerFactory : HandlerFactory, IFactory<BaseDecl, ITypeHandler>
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="EnumHandlerFactory"/> class.
        /// </summary>
        /// <param name="loggerFactory">The logger factory instance.</param>
        public EnumHandlerFactory(ILoggerFactory loggerFactory) : base(loggerFactory.CreateLogger<EnumHandler>())
        {
        }

        /// <summary>
        /// Determines if the factory handles the specified declaration.
        /// </summary>
        /// <param name="decl">The base declaration.</param>
        public bool Handles(BaseDecl decl)
        {
            return decl is EnumDecl;
        }

        /// <summary>
        /// Constructs a new instance of EnumHandler.
        /// </summary>
        public ITypeHandler Construct()
        {
            return new EnumHandler(_handlerLogger);
        }
    }

    /// <summary>
    /// Handler class for enum declarations.
    /// </summary>
    public partial class EnumHandler : BaseHandler, ITypeHandler
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="EnumHandler"/> class.
        /// </summary>
        /// <param name="logger">The logger instance.</param>
        public EnumHandler(ILogger logger) : base(logger)
        {
        }

        /// <inheritdoc/>
        public IEnvironment Marshal(BaseDecl baseDecl, ITypeDatabase typeDatabase)
        {
            if (baseDecl is not EnumDecl enumDecl)
            {
                throw new ArgumentException("The provided decl must be an EnumDecl.", nameof(baseDecl));
            }
            return new TypeEnvironment(enumDecl, typeDatabase);
        }

        /// <summary>The nearest enclosing generic type of <paramref name="decl"/>, if any.</summary>
        private static TypeDecl? GenericAncestor(BaseDecl decl)
        {
            for (var parent = decl.ParentDecl; parent is TypeDecl type; parent = type.ParentDecl)
                if (type.IsGeneric)
                    return type;
            return null;
        }

        /// <inheritdoc/>
        public void Emit(CSharpWriter csWriter, SwiftWriter swiftWriter, IEnvironment env, Conductor conductor, TypeHandlerContext context)
        {
            var enumEnv = (TypeEnvironment)env;
            var enumDecl = (EnumDecl)enumEnv.TypeDecl;
            var parentDecl = enumDecl.ParentDecl ?? throw new ArgumentNullException(nameof(enumDecl.ParentDecl));
            var moduleDecl = enumDecl.ModuleDecl ?? throw new ArgumentNullException(nameof(enumDecl.ModuleDecl));

            // Module-internal enums: suppress Swift wrapper emission but still emit C# type stubs,
            // because other types may reference the enum in method signatures.
            // Redirecting swiftWriter to a discard writer prevents Swift wrapper emission while
            // allowing all C# code paths to proceed normally.
            //
            // The condition consults the shared "can wrapper source spell this type?" predicate
            // rather than the enum's own flag alone: an enum nested in an internal parent is just
            // as unspellable from the wrapper module, and suppressing it here keeps this decision
            // deriving from the same fact the per-case wrapper gate uses. The discard writer is
            // non-null and swallows every write, so it is invisible to a `swiftWriter != null`
            // test; every C# plane that may plan a wrapper P/Invoke for this enum must therefore
            // read `wrapperPlaneDiscarded` (or the writer's IsDiscarding flag) — not the writer's
            // nullability — or it will emit an extern for a wrapper that was thrown away.
            var wrapperPlaneDiscarded = WrapperValidation.IsTypeOrEnclosingModuleInternal(enumDecl);
            if (wrapperPlaneDiscarded)
                swiftWriter = new SwiftWriter(new System.IO.StringWriter()) { IsDiscarding = true };

            // Type-level skip conditions — evaluated via the shared list so this decision
            // can never drift from TypeSkipPrePass / SilentTombstoneRegistrar. Must happen
            // BEFORE RecordTypeEmitted: ReportCollector suppresses RecordTypeSkipped if the
            // type key is already in EmittedTypeKeys, so a skipped generic enum would
            // otherwise be silently miscounted as emitted. The returned P/Invoke helper
            // context (pre-flattened conformances for generic enums, to avoid CS7042) is
            // reused below when the type emits.
            var skipMatch = TypeSkipConditions.FirstMatch(enumDecl, env.TypeDatabase, out var ownPInvokeContext);
            if (skipMatch is not null)
            {
                TypeSkipConditions.EmitHandlerTypeSkip(csWriter, enumDecl, skipMatch, _logger);
                return;
            }

            // Which projection the enum takes, decided before it is recorded as emitted, because the
            // single-case refusal below must record its row first: ReportCollector drops a type-skip
            // row for a key already in EmittedTypeKeys, so a refusal after RecordTypeEmitted is silent
            // and the enum counts as emitted. That is the shape of a single-case enum nested in a
            // generic type (`Box<T>.Unit { case only }`), which never takes the C# enum projection.
            // The demotion check reads the TypeRecord flag (post-scan may have demoted the enum if it
            // is used as a generic type argument; C# enums can't implement ISwiftObject); with no
            // TypeRecord (test scenarios) the decl-level check decides alone.
            var wasDemotedFromSimple = enumEnv.TypeDatabase.TryGetTypeRecord(
                enumDecl.SwiftTypeName, out var enumTypeRecord) &&
                !enumTypeRecord.Flags.HasFlag(TypeRecordFlags.SimpleEnum);
            var takesSimpleEnumPath = !enumDecl.IsNamespaceEnum && !wasDemotedFromSimple &&
                ((enumDecl.IsSimpleEnum && CanSafelyEmitAsSimpleEnum(enumDecl)) ||
                (enumDecl.IsStringRawValueSimpleEnum && CanSafelyEmitAsSimpleEnum(enumDecl)));

            // Single-case enums with no payload have zero runtime size — Swift optimizes the
            // tag away since there's only one possible value. Emitting as ISwiftObject is invalid
            // because TypeMetadata.Size == 0, which breaks SafeHandle allocations. Skip emission;
            // these unit-type enums carry no information and aren't useful as bindings.
            if (!enumDecl.IsNamespaceEnum && !takesSimpleEnumPath
                && enumDecl.Cases.Count == 1 && !enumDecl.HasAssociatedValueCases)
            {
                ReportCollector.RecordTypeSkipped(enumDecl, SkipReason.UnsupportedType,
                    "Single-case enum with no payload has zero runtime size (TypeMetadata.Size == 0)"
                    + (GenericAncestor(enumDecl) is { } genericAncestor
                        ? $", and it is nested in the generic type '{genericAncestor.SwiftTypeName}', so it cannot take the C# enum projection."
                        : "."));
                return;
            }

            ReportCollector.RecordTypeEmitted(enumDecl);

            // Caseless enums (zero cases) → static class.
            // In Swift, caseless enums cannot be instantiated and are used for namespacing
            // and/or holding static members. Emitting ISwiftObject + SafeHandle is wrong.
            if (enumDecl.IsNamespaceEnum)
            {
                // Caseless as bound: any case it has is unavailable here and only reported.
                RecordInterfaceOnlyUnavailableCases(enumDecl, simpleEnum: false);

                // A caseless enum that ALSO has no static members and no nested types is a pure
                // uninhabited marker — a protocol associated-type placeholder or a phantom closure
                // parameter type, not a namespace. The static-class projection below cannot appear as
                // a type argument (Action<T>, generic positions) or be cast — using a static class as
                // a type arg is CS0718 and as an expression is CS0721. Project it as an empty
                // int-backed C# enum instead: a real value type that IS a legal type argument and whose
                // (int) cast the closure/ABI marshalling already emits for it. Namespace facades (nested
                // types) and static-member holders (CryptoKit AES.GCM, etc.) keep the static class.
                if (IsUninhabitedValueEnum(enumDecl))
                {
                    EmitUninhabitedValueEnum(csWriter, enumDecl, GenericTypeEmitter.GetTypeNameWithGenerics(enumDecl, env.TypeDatabase));
                    return;
                }

                EmitNamespaceEnum(csWriter, swiftWriter, enumDecl, moduleDecl, env.TypeDatabase, conductor, context, ownPInvokeContext);
                return;
            }

            // Simple enums (no associated values, non-generic, integral/no raw value)
            // get emitted as C# enum value types instead of unsafe classes.
            // CanSafelyEmitAsSimpleEnum checks structural constraints (nested types,
            // non-equality operators). Compatible members are emitted as extensions;
            // incompatible members are skipped with ReportCollector tracking.
            // Also check TypeRecord flag — post-scan may have demoted the enum if it's
            // used as a generic type argument (C# enums can't implement ISwiftObject).
            // If no TypeRecord exists (test scenarios), fall back to decl-level check only.
            if (takesSimpleEnumPath)
            {
                EmitSimpleEnum(csWriter, swiftWriter, enumDecl, moduleDecl, env.TypeDatabase, conductor, context);
                return;
            }

            var typeNameWithGenerics = GenericTypeEmitter.GetTypeNameWithGenerics(enumDecl, env.TypeDatabase);
            var whereClause = GenericTypeEmitter.GetWhereClause(enumDecl, env.TypeDatabase);
            var pinvokeHelperContext = ownPInvokeContext ?? context.PInvokeHelperContext;

            // Compute property renames to resolve property/nested-type name collisions
            var propertyRenames = NameProvider.ComputePropertyRenames(enumDecl, env.TypeDatabase);

            // Compute case name map for case-insensitive collision avoidance
            // (e.g., Swift M vs m → C# M vs M2)
            var caseNameMap = NameProvider.ComputeCaseNameMap(enumDecl.Cases);
            NameProvider.RecordCaseFamilyRenames(enumDecl, caseNameMap);

            // Build child context for nested handlers
            var childContext = context with {
                PInvokeHelperContext = pinvokeHelperContext,
                PropertyRenames = propertyRenames
            };

            {
                var validatorEmissionCtx = context.GetEmissionContext();
                var extensionDefaultsIndex = validatorEmissionCtx?.ExtensionDefaultsIndex;
                var conformanceValidator = new ProtocolConformanceValidator(moduleDecl, env.TypeDatabase, extensionDefaultsIndex, validatorEmissionCtx);
                var interfaces = ProtocolConformanceHelper.GetImplementedInterfaces(
                    enumDecl,
                    typeNameWithGenerics,
                    moduleDecl.Name,
                    env.TypeDatabase,
                    conformanceValidator);

                // Complex enums are projected as C# classes backed by SwiftSafeHandle — same
                // buffer-ownership model as non-frozen structs (value bytes in the buffer,
                // handle == buffer address). Mark with ISwiftStruct so runtime code that
                // distinguishes struct-like (SafeHandle wraps buffer) from class-like
                // (handle is the instance pointer) treats complex enums as buffer-backed.
                interfaces.Insert(1, nameof(ISwiftStruct));

                var (opaqueEmittable, opaqueSkipped) = MemberEmissionValidator.CountEmittableMembers(enumDecl, env.TypeDatabase);
                var isOpaque = opaqueEmittable == 0 && opaqueSkipped > 0;
                if (isOpaque)
                    context.GetEmissionContext()?.AddEmittedOpaqueType(enumDecl.SwiftTypeName.ModuleQualifiedName);
                TypeAnnotationHelper.EmitTypeDeclarationPreamble(
                    csWriter, enumDecl, isOpaque ? opaqueSkipped : null, emitDisposalRemarks: true);
                var classDeclaration = $"public partial class {typeNameWithGenerics} : {string.Join(", ", interfaces)}";
                if (!string.IsNullOrEmpty(whereClause))
                    classDeclaration += $" {whereClause}";
                csWriter.WriteLine(classDeclaration);
                csWriter.WriteLine("{");
                csWriter.Indent++;

                // Emit payload field and property - enums need this for property accessors
                var enumAvailabilityCondition = AvailabilityAttributeEmitter.BuildIsAvailableCondition(
                    AvailabilityHelpers.MergeAvailabilityFromAncestors(null, enumDecl));
                if (ownPInvokeContext != null)
                {
                    csWriter.WriteLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
                    // Generic enums: call the helper class metadata accessor directly with
                    // per-param metadata (and per-conformance witness tables for constrained
                    // generics). SwiftObjectHelper<GenericEnum<T>> in a static field
                    // initializer crashes Mono's generic sharing
                    // (mini-generic-sharing.c:2759) because the nested generic instantiation
                    // cannot be compiled without the type argument's metadata.
                    //
                    // Route through TypeMetadata.RegisterAndGetSize so RunClassConstructor →
                    // static field init populates both TypeMetadata.Cache and the
                    // NewFromPayloadDispatcher factory. Passing NewFromPayloadCore as the
                    // factory lets MarshalFromSwift resolve generic instantiations without
                    // falling back to reflection on explicit interface implementations
                    // (which NativeAOT may not enumerate via Type.GetMethods on closed
                    // generic instantiations).
                    //
                    // Note: when (num_metadata + num_pwts) > 3, TypeMetadataAccessorSkipGate
                    // already skips the type before we reach this point, so PwtEntries is
                    // always populated correctly here.
                    var metadataArgs = string.Join(", ", ownPInvokeContext.GetTypeMetadataAccessorArgumentList());
                    var registerAndGetSize = $"TypeMetadata.RegisterAndGetSize(typeof({typeNameWithGenerics}), {ownPInvokeContext.HelperClassName}.PInvoke_getMetadata(TypeMetadataRequest.Complete, {metadataArgs}), NewFromPayloadCore)";
                    if (enumAvailabilityCondition != null)
                    {
                        // OS-gated generic enum: keep the registration eager (NativeAOT relies on the
                        // cctor populating the metadata cache + NewFromPayloadDispatcher) but short-circuit
                        // the native metadata accessor below the floor — on a host OS below the type's
                        // Swift @available floor it resolves metadata that does not exist and aborts
                        // uncatchably on Mono. Below the floor the size stays 0 and is never read (every
                        // member guard throws PlatformNotSupportedException first).
                        csWriter.WriteLine($"static nuint _payloadSize = {enumAvailabilityCondition} ? {registerAndGetSize} : (nuint)0;");
                    }
                    else
                    {
                        csWriter.WriteLine($"static nuint _payloadSize = {registerAndGetSize};");
                    }
                }
                else if (enumAvailabilityCondition != null)
                {
                    // OS-gated enum: the eager `_payloadSize` field initializer would resolve metadata
                    // in the static cctor on the first reference to the type — before the member-level
                    // runtime guard — and on a host OS below the type's Swift @available floor that
                    // metadata does not exist and the cctor aborts uncatchably on Mono. Defer the
                    // resolution to a lazily-computed property so a below-floor touch instead throws a
                    // catchable PlatformNotSupportedException through the member guard.
                    csWriter.WriteLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
                    csWriter.WriteLine("static nuint? _payloadSizeCache;");
                    csWriter.WriteLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
                    csWriter.WriteLine($"static nuint _payloadSize => (nuint)(_payloadSizeCache ??= SwiftObjectHelper<{typeNameWithGenerics}>.GetTypeMetadata().Size);");
                }
                else
                {
                    csWriter.WriteLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
                    csWriter.WriteLine($"static nuint _payloadSize = SwiftObjectHelper<{typeNameWithGenerics}>.GetTypeMetadata().Size;");
                }
                csWriter.WriteLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
                csWriter.WriteLine($"SwiftSafeHandle<{typeNameWithGenerics}> _payload = SwiftSafeHandle<{typeNameWithGenerics}>.Zero;");
                csWriter.WriteLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
                csWriter.WriteLine($"public SwiftSafeHandle<{typeNameWithGenerics}> Payload => _payload;");
                csWriter.WriteLine($"IntPtr ISwiftObject.SwiftHandle => _payload.DangerousGetHandle();");
                csWriter.WriteLine(FinalizerSeamEmitter.SuppressPayloadFinalizerLine("_payload"));
                csWriter.WriteLine("#pragma warning disable CS0649");
                csWriter.WriteLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
                csWriter.WriteLine("internal bool _isCachedSingleton;");
                csWriter.WriteLine("#pragma warning restore CS0649");
                csWriter.WriteLine();
                // No wrapper finalizer: the _payload SwiftSafeHandle is itself a
                // CriticalFinalizerObject whose own finalizer releases the Swift value
                // (Cdecl VWT-destroy trampoline) — a separate ~T() would only re-do that
                // release and make every instance a second finalizable object (two-cycle
                // GC promotion). Cached singletons are kept alive forever by a static
                // Lazy<T>, so they are never finalized; the Dispose guard still blocks
                // user-disposal of the shared payload. Matches the class-wrapper pattern.
                var disposeMethods = $$"""
                /// <summary>Releases the underlying Swift object. Safe to call multiple times.</summary>
                public void Dispose()
                {
                    if (_isCachedSingleton) return;
                    _payload.Dispose();
                    GC.SuppressFinalize(this);
                }
                """;
                csWriter.WriteLines(disposeMethods);
                csWriter.WriteLine();


            // Emit case constructors for all cases
            // Cases with associated values become static methods with P/Invoke constructors
            // Simple cases (no associated values) use RawRepresentable if available
            var simpleCases = new List<EnumCaseDecl>();
            var emittedCaseConstructorNames = new HashSet<string>();
            foreach (var caseDecl in enumDecl.Cases)
            {
                // A case unavailable on the binding's platform cannot be named or built: its factory
                // (or its constant) and its reader are reported skipped, and the other cases bind.
                if (caseDecl.IsUnavailable)
                {
                    var unavailableName = NameProvider.GetFinalMemberName(
                        NameProvider.GetCaseName(caseDecl, caseNameMap), propertyRenames);
                    RecordUnavailableCaseSkipped(enumDecl, caseDecl, unavailableName,
                        caseDecl.HasAssociatedValues ? BindingItemKind.Method : BindingItemKind.Property);
                    if (caseDecl.HasAssociatedValues)
                        RecordUnavailableCaseSkipped(enumDecl, caseDecl,
                            $"TryGet{NameProvider.GetCaseName(caseDecl, caseNameMap)}", BindingItemKind.Method);
                    continue;
                }
                if (enumDecl.HasAmbiguousCaseSymbol(caseDecl))
                {
                    RefuseAmbiguousCase(csWriter, enumDecl, caseDecl, caseNameMap);
                    continue;
                }
                if (caseDecl.HasAssociatedValues)
                {
                    // Each case factory is its own recovery leaf: a compile error inside one is
                    // attributed to (and withdraws) that factory alone, never the enum's surface.
                    var factoryName = NameProvider.GetFinalMemberName(
                        NameProvider.GetCaseName(caseDecl, caseNameMap), propertyRenames);
                    var factoryId = EnumCaseMemberIds.Factory(enumDecl, factoryName);
                    if (EmitterFaultGate.IsDenied(factoryId, out var factoryFault))
                    {
                        RefuseFaultedCaseMember(csWriter, enumDecl, caseDecl, factoryName, factoryFault);
                        continue;
                    }

                    var factoryOwner = FragmentOwners.ForDeclId(factoryId);
                    using var factoryCsScope = csWriter.BeginFragment(factoryOwner);
                    using var factorySwiftScope = swiftWriter.BeginFragment(factoryOwner);
                    bool fullFactoryEmitted = EmitEnumCaseWithAssociatedValues(csWriter, enumDecl, caseDecl, moduleDecl, env.TypeDatabase, typeNameWithGenerics, pinvokeHelperContext, propertyRenames, caseNameMap, swiftWriter, context.GetEmissionContext());
                    if (fullFactoryEmitted)
                    {
                        emittedCaseConstructorNames.Add(factoryName);
                    }
                    // The shorter overloads that leave defaulted associated values to Swift share the
                    // factory's name and recovery leaf. When the full factory was refused (a defaulted
                    // value C# cannot pass, such as a closure), a shorter one that omits it still builds
                    // the case, and the refused factory's row says so.
                    foreach (var keep in CaseDefaultForms.For(caseDecl, env.TypeDatabase).ShorterArities)
                    {
                        if (!EmitEnumCaseWithAssociatedValues(csWriter, enumDecl, caseDecl, moduleDecl, env.TypeDatabase, typeNameWithGenerics, pinvokeHelperContext, propertyRenames, caseNameMap, swiftWriter, context.GetEmissionContext(), keep))
                            continue;
                        emittedCaseConstructorNames.Add(factoryName);
                        if (!fullFactoryEmitted)
                            ReportCollector.RecordMemberRecovered(caseDecl with { Name = factoryName },
                                $"{enumDecl.Name}.{factoryName}({string.Join(", ", caseDecl.AssociatedValues.Take(keep).Select((v, i) => string.IsNullOrEmpty(v.TypeLabel) ? $"_{i}" : v.TypeLabel))})");
                    }
                }
                else
                {
                    simpleCases.Add(caseDecl);
                }
            }

            // Name of the case-discriminator property. Normally "Tag", but renamed deterministically
            // when the enclosing enum's own C# type name is "Tag" (CS0542 — a member cannot share the
            // enclosing type's name). Computed once so the property, its TryGet readers, and the
            // name-reservation sets below all agree.
            var tagPropertyName = GetTagPropertyName(enumDecl, typeNameWithGenerics, caseNameMap, env.TypeDatabase, propertyRenames);

            // Recover enum INSTANCE computed properties whose projected C# name collides with an
            // emitted case-constructor name. Swift legally allows a case and a same-named computed
            // property in one enum (e.g. SharePhoto.Source's `.image` case + instance `image`
            // accessor); both project to the same C# identifier and the property was previously
            // dropped as a DuplicateSignature. Disambiguate the PROPERTY side with the existing
            // Value-suffix idiom (Image -> ImageValue). The rename rides a property-only channel
            // (TypeHandlerContext.EnumPropertyRenames): routing it through the shared `propertyRenames`
            // dict would also rename the case (which reads the same dict) and recreate the collision
            // one level down. Cosmetic only — the projected name never feeds the P/Invoke EntryPoint
            // or @_cdecl wrapper symbols.
            // Scoped to INSTANCE properties: a colliding STATIC property keeps its pre-existing
            // drop-as-DuplicateSignature handling (the reported collisions are all instance
            // accessors, and static recovery has no runtime coverage — the fail-closed skip at the
            // property loop below still fires for it because no rename is recorded here).
            var enumPropertyRenames = new Dictionary<string, string>();
            // Runs whenever the enum lowers to a class carrying members that a property can collide
            // with: emitted case constructors (the Value-suffix case recovery) OR the synthesized
            // case-discriminator property (emitted for any enum with cases — the `tag`-property
            // recovery). A no-payload class-enum has zero case constructors but still emits the
            // discriminator, so gate on cases, not on the case-constructor count.
            if (emittedCaseConstructorNames.Count > 0 || enumDecl.Cases.Any())
            {
                // Names already claimed by cases, tags, TryGet helpers, nested types, and other
                // properties — the disambiguated property name must avoid every one of them.
                var reservedNames = new HashSet<string>(emittedCaseConstructorNames);
                foreach (var nestedType in enumDecl.Types)
                    reservedNames.Add(NameProvider.GetEmittedNestedTypeLeafName(nestedType, env.TypeDatabase));
                if (enumDecl.Cases.Any())
                {
                    reservedNames.Add("CaseTag");
                    reservedNames.Add(tagPropertyName);
                }
                foreach (var assocCase in enumDecl.Cases.Where(c => c.HasAssociatedValues))
                    reservedNames.Add($"TryGet{NameProvider.GetCaseName(assocCase, caseNameMap)}");
                foreach (var simpleCase in enumDecl.Cases.Where(c => !c.HasAssociatedValues))
                    reservedNames.Add(NameProvider.GetFinalMemberName(
                        NameProvider.GetCaseName(simpleCase, caseNameMap), propertyRenames));
                foreach (var p in enumDecl.Properties)
                {
                    // Only members that will actually be EMITTED claim a C# name. An internal or
                    // @_spi property is dropped by CanEmitProperty (ModuleInternal) and never appears
                    // in the output, so reserving its name would only push a recoverable PUBLIC
                    // sibling's Value suffix higher (Image -> ImageValue2) with no real collision to
                    // avoid. (A colliding internal property still gets a rename in the scan below so
                    // its true skip reason wins over DuplicateSignature — that is intentional.)
                    if (p.IsModuleInternal || p.IsSpiProtected)
                        continue;
                    reservedNames.Add(NameProvider.GetFinalMemberName(
                        NameProvider.GetPropertyName(p, enumDecl), propertyRenames));
                }

                foreach (var propertyDecl in enumDecl.Properties)
                {
                    if (propertyDecl.IsStatic)
                        continue;
                    var collidingName = NameProvider.GetFinalMemberName(
                        NameProvider.GetPropertyName(propertyDecl, enumDecl), propertyRenames);
                    // Recover a property whose projected C# name collides with an emitted case
                    // constructor OR with the synthesized case-discriminator property. The latter is
                    // the `tag`-property-on-an-enum shape: an enum property named `tag` projects to
                    // the discriminator's name ("Tag", or "TagValue" when the enum itself is named
                    // Tag), which the discriminator claims and never yields — so the property must take
                    // the Value suffix or both emit the same member (CS0102).
                    if (!emittedCaseConstructorNames.Contains(collidingName) && collidingName != tagPropertyName)
                        continue;
                    var candidate = $"{collidingName}Value";
                    var suffix = 2;
                    while (reservedNames.Contains(candidate) || enumPropertyRenames.ContainsValue(candidate))
                    {
                        candidate = $"{collidingName}Value{suffix}";
                        suffix++;
                    }
                    enumPropertyRenames[collidingName] = candidate;
                    reservedNames.Add(candidate);
                }
            }

            // Thread the property-only rename channel to PropertyHandler. Reassign unconditionally
            // (even when empty) so any value inherited from an enclosing enum's childContext is
            // reset — a parent enum's rename must never leak onto a nested enum's property.
            childContext = childContext with { EnumPropertyRenames = enumPropertyRenames };

            // Determine if no-payload case properties can be cached as lazy singletons.
            // Only cache when the enum is effectively immutable from C# — mutating methods
            // or writable instance properties would allow a cached singleton to be globally mutated.
            bool canCacheCases =
                !enumDecl.Methods.Any(m => !m.IsConstructor && m.IsMutating) &&
                !enumDecl.Properties.Any(p => !p.IsStatic && p.Accessors.Any(a => a is SetAccessorDecl));

            RecordInterfaceOnlyUnavailableCases(enumDecl, simpleEnum: false);

            // Handle simple cases via RawRepresentable if available, otherwise via enum-tag construction.
            // Enum element symbols from ABI JSON are often not exported callable functions.
            RawValueInitializerFate? rawValueFate = null;
            if (simpleCases.Count > 0)
            {
                if (enumDecl.IsRawRepresentable && wrapperPlaneDiscarded)
                {
                    // The RawRepresentable surface is built entirely on Swift source this enum will
                    // never get: both `FromRawValue` and every case accessor route through an
                    // `SBW_…_InitWithRawValue` / `SBW_…_CaseByIndex` @_cdecl wrapper that names the
                    // enum's module-qualified path — unspellable from the wrapper module, which is
                    // why the Swift plane above is a discard writer. Planning those P/Invokes anyway
                    // ships public API that can only throw EntryPointNotFoundException, so drop the
                    // surface honestly instead.
                    //
                    // Deliberately NOT falling back to the raw-value-literal path (case i ==
                    // FromRawValue(i)): the ABI JSON does not carry real raw values, so that route
                    // exists only alongside the CaseByIndex wrapper that corrects it. Without the
                    // wrapper it would hand back the WRONG case for any enum whose raw values are
                    // not 0..n-1 — a silent data bug in place of a loud missing symbol.
                    TombstoneRawRepresentableSurface(csWriter, enumDecl, simpleCases, propertyRenames, caseNameMap);
                    rawValueFate = RawValueInitializerFate.Withheld(SkipReason.ModuleInternal, TombstonedRawValueSurfaceDetails, marked: true);
                }
                else if (enumDecl.IsRawRepresentable)
                {
                    var (bound, refusal) = EmitRawRepresentableSupport(csWriter, swiftWriter, enumDecl, simpleCases, moduleDecl, env.TypeDatabase, typeNameWithGenerics, pinvokeHelperContext, canCacheCases, propertyRenames, caseNameMap: caseNameMap, ctx: context.GetEmissionContext());
                    rawValueFate = bound != null
                        ? RawValueInitializerFate.Bound(GetRawValueHelperNames(enumDecl).From)
                        : refusal != null
                            ? RawValueInitializerFate.Withheld(SkipReason.UnsupportedSignature, refusal, marked: true)
                            : null;
                }
                else
                {
                    // No RawRepresentable - construct no-payload cases from enum tag.
                    foreach (var caseDecl in simpleCases)
                    {
                        EmitSimpleCaseFromTag(csWriter, enumDecl, caseDecl, typeNameWithGenerics, canCacheCases, propertyRenames, caseNameMap);
                    }
                }
            }
            else if (enumDecl.IsRawRepresentable)
            {
                rawValueFate = RawValueInitializerFate.NoAvailableCase;
            }

            // Emit CaseTag enum and Tag property for enums with any cases
            if (enumDecl.Cases.Any())
            {
                EmitCaseTagEnum(csWriter, enumDecl, caseNameMap);
                EmitTagProperty(csWriter, enumDecl, typeNameWithGenerics, tagPropertyName, env.TypeDatabase.GetLibraryPath(moduleDecl.Name));
            }

            // Emit TryGet methods for cases with associated values (an unavailable case's reader was
            // reported skipped with its factory above, an ambiguous case's refused with it)
            foreach (var caseDecl in enumDecl.Cases.Where(c => c.HasAssociatedValues && !c.IsUnavailable && !enumDecl.HasAmbiguousCaseSymbol(c)))
            {
                // Same leaf discipline as the case factories above: a reader that fails to
                // compile withdraws only itself.
                var tryGetName = $"TryGet{NameProvider.GetCaseName(caseDecl, caseNameMap)}";
                var tryGetId = EnumCaseMemberIds.Reader(enumDecl, tryGetName);
                if (EmitterFaultGate.IsDenied(tryGetId, out var tryGetFault))
                {
                    RefuseFaultedCaseMember(csWriter, enumDecl, caseDecl, tryGetName, tryGetFault);
                    continue;
                }

                var tryGetOwner = FragmentOwners.ForDeclId(tryGetId);
                using var tryGetCsScope = csWriter.BeginFragment(tryGetOwner);
                using var tryGetSwiftScope = swiftWriter.BeginFragment(tryGetOwner);
                EmitTryGetMethod(csWriter, enumDecl, caseDecl, env.TypeDatabase, typeNameWithGenerics, tagPropertyName, caseNameMap, context.GetEmissionContext(), swiftWriter);
            }

            // Add a blank line between cases and other members
            if (enumDecl.Cases.Any())
            {
                csWriter.WriteLine();
            }

            // Emit properties using the same pattern as other handlers
            foreach (var propertyDecl in enumDecl.Properties)
            {
                // Attribute everything this property iteration writes to the PropertyDecl.
                // `using` declarations so every `continue` path closes the scope without re-indent.
                var propOwner = FragmentOwners.ForDecl(propertyDecl);
                using var propCsScope = csWriter.BeginFragment(propOwner);
                using var propSwiftScope = swiftWriter.BeginFragment(propOwner);
                var propertyName = NameProvider.GetFinalMemberName(
                    NameProvider.GetPropertyName(propertyDecl, enumDecl), propertyRenames);
                // A property colliding with a case-constructor name is recovered (not dropped) when
                // the pre-pass assigned it a Value-suffixed rename; PropertyHandler emits it under
                // that disambiguated name via EnumPropertyRenames. Only fail closed if no rename
                // exists (defensive — the pre-pass covers every colliding property).
                if (emittedCaseConstructorNames.Contains(propertyName) && !enumPropertyRenames.ContainsKey(propertyName))
                {
                    _logger.LogInformation($"Skipping enum property '{enumDecl.Name}.{propertyName}' because a case constructor with the same C# name is already emitted.");
                    ReportCollector.RecordMemberSkipped(propertyDecl, SkipReason.DuplicateSignature, $"Enum property '{propertyName}' collides with case constructor name.");
                    continue;
                }

                if (MemberEmissionValidator.IsSynthesizedProtocolProperty(propertyDecl, enumDecl))
                {
                    ReportCollector.RecordMemberSynthesized(propertyDecl);
                    continue;
                }

                var skipReason = MemberEmissionValidator.CanEmitProperty(propertyDecl, env.TypeDatabase, out var skipDetails, out _);
                if (skipReason != null)
                {
                    // The suffix goes to the report only: the `// Unsupported:` comment below
                    // carries the same string into generated source, which is a compared
                    // artifact, so enriching it there would move the emitted C#.
                    ReportCollector.RecordMemberSkipped(
                        propertyDecl, skipReason.Value,
                        (skipDetails ?? "") + UnresolvedAppleTypes.DescribeSuffix(
                            new[] { propertyDecl.SwiftTypeSpec }, env.TypeDatabase, propertyDecl.ModuleDecl?.Name));
                    // Mirror PropertyHandler's SkipProperty: leave a `// Unsupported:` tombstone
                    // so consumers can grep the file. The outer gate skips PropertyHandler.Emit
                    // entirely, so this is the only place the omission can be made visible.
                    UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, propertyDecl.Name, BindingItemKind.Property, skipReason.Value, skipDetails, containingDecl: propertyDecl.ParentDecl);
                    continue;
                }

                if (conductor.TryGetPropertyHandler(propertyDecl, out var propertyHandler))
                {
                    // Contain one enum instance-property lowering. Escalates to the enum type
                    // when the fault is in shared enum surface rather than this leaf.
                    EmissionSeam.Guard(
                        propertyDecl,
                        RecoveryScope.LeafApi,
                        enumDecl,
                        () =>
                        {
                            var propertyEnv = propertyHandler.Marshal(propertyDecl, env.TypeDatabase);
                            propertyHandler.Emit(csWriter, swiftWriter, propertyEnv, conductor, childContext);
                        });
                }
                else
                {
                    _logger.LogWarning($"No handler found for property {propertyDecl.Name}");
                }
            }

            // Emit ISwiftObject implementation
            var iSwiftObjectWriter = new EnumISwiftObjectMethodWriter(csWriter, env.TypeDatabase, moduleDecl, enumDecl, typeNameWithGenerics, tagPropertyName, pinvokeHelperContext, swiftWriter, context.GetEmissionContext(), hasBoxable: interfaces.Contains("Swift.Runtime.IExistentialBoxable"));
            iSwiftObjectWriter.WriteEnumImplementation();

            // Collect all emitted member names for method/property collision detection.
            // Include actual property names (post-rename), case constructor names, and synthesized names.
            var propertyNames = new HashSet<string>(enumDecl.Properties.Select(p =>
                NameProvider.GetFinalMemberName(
                    NameProvider.GetFinalMemberName(
                        NameProvider.GetPropertyName(p, enumDecl), propertyRenames),
                    enumPropertyRenames)));

            // Nested type names collide with method names in C# (CS0102) — reserve the EMITTED
            // leaf so a renamed nested type (e.g. Entry → EntryInfo) forces a method projecting
            // to the renamed name to disambiguate, not one projecting to the pre-rename name.
            foreach (var nestedType in enumDecl.Types)
                propertyNames.Add(NameProvider.GetEmittedNestedTypeLeafName(nestedType, env.TypeDatabase));
            // The native-width companions the property pass just placed are properties too.
            NameProvider.AddNativeWidthCompanionNames(enumDecl, propertyNames);

            // Include case-derived names to prevent method collisions
            foreach (var caseName in emittedCaseConstructorNames)
                propertyNames.Add(caseName);
            if (enumDecl.Cases.Any())
            {
                propertyNames.Add("CaseTag");
                propertyNames.Add(tagPropertyName);
            }
            foreach (var caseDecl in enumDecl.Cases.Where(c => c.HasAssociatedValues && !c.IsUnavailable))
                propertyNames.Add($"TryGet{NameProvider.GetCaseName(caseDecl, caseNameMap)}");
            foreach (var caseDecl in enumDecl.Cases.Where(c => !c.HasAssociatedValues && !c.IsUnavailable))
                propertyNames.Add(NameProvider.GetFinalMemberName(
                    NameProvider.GetCaseName(caseDecl, caseNameMap), propertyRenames));

            // Record enum operators. Equality operators are emitted below through the
            // EnumEqualityMethodsWriter for Equatable enums-as-class; for simple raw-value enums
            // (lowered as C# enum value types) C# already provides == / != natively. Other
            // operators are unsupported on enum types.
            //
            // The EnumEqualityMethodsWriter routes both `==` and `!=` through a single
            // @_cdecl wrapper that calls Swift's own `lhs == rhs` — that is the authoritative
            // Swift dispatch whether the conformance is synthesized or user-declared. We
            // therefore never delegate to OperatorHandler for enums and we don't track
            // "explicit ==/!=" separately: OperatorHandler isn't dispatched on this path and
            // suppressing one side would produce an asymmetric pair (CS0216).
            foreach (var operatorDecl in enumDecl.Operators)
            {
                if (operatorDecl.OperatorSymbol == "==" || operatorDecl.OperatorSymbol == "!=")
                    ReportCollector.RecordMemberEmitted(operatorDecl);
                else
                    ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.UnsupportedType, $"Operator '{operatorDecl.Name}' is not supported on enum types.");
            }

            // Bridge Swift's Equatable conformance to .NET's Equals/GetHashCode/IEquatable<T>
            // for enums lowered as classes (associated-value enums, non-frozen complex enums).
            // Without this the synthesized C# class returns object reference equality and the
            // Swift `==` semantics are silently dropped.
            if (enumDecl.Conformances.Any(c => c.Protocol.Name == "Equatable"))
            {
                var enumEqualityWriter = new EnumEqualityMethodsWriter(
                    csWriter,
                    enumDecl,
                    typeNameWithGenerics,
                    swiftWriter,
                    context.GetEmissionContext(),
                    env.TypeDatabase.AsyncLibraryName,
                    env.TypeDatabase);
                enumEqualityWriter.WriteSwiftEquatableImplementation();
            }

            // The enum's own initializers take the constructor path, as a struct's do; the RawRepresentable
            // one is bound as FromRawValue instead, and the rest are reported skipped rather than claimed.
            var constructorPathInitializers = ConstructorPathInitializers(enumDecl, rawValueFate);
            RecordEnumInitializers(csWriter, enumDecl, rawValueFate, simpleEnum: false, constructorPathInitializers);

            ToStringHelper.EmitToStringIfDescriptionExists(csWriter, enumDecl, propertyRenames, enumPropertyRenames);

            SubscriptHandler.EmitSubscripts(csWriter, swiftWriter, enumDecl, env.TypeDatabase, conductor, childContext, _logger);

            // Emit nested types and methods using base handler
            var emissionCtx = context.GetEmissionContext();
            emissionCtx?.PushTypeNesting(typeNameWithGenerics);
            base.HandleBaseDecl(csWriter, swiftWriter, enumDecl.Types, conductor, env.TypeDatabase, childContext);
            emissionCtx?.PopTypeNesting();
            base.HandleBaseDecl(csWriter, swiftWriter,
                enumDecl.Methods.Where(m => !m.IsConstructor || constructorPathInitializers.Contains(m, ReferenceEqualityComparer.Instance)).ToList(),
                conductor, env.TypeDatabase, childContext, propertyNames);

            // A listed interface's method requirement whose witness this type emits under its own
            // C# name is implemented explicitly under the interface's name, forwarding to it.
            RequirementBridgeEmitter.Emit(csWriter, enumDecl, interfaces, typeNameWithGenerics, conformanceValidator, env.TypeDatabase);

            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();

                // Emit constrained-extension specialization classes (e.g.
                // `extension VerificationResult where SignedType == AppTransaction`)
                // for generic enums. Mirrors the wiring in ClassHandler /
                // FrozenStructHandler / NonFrozenStructHandler — without it,
                // properties on a generic enum's `where T == Concrete` extensions
                // are validator-suppressed at the open-generic level (correct, the
                // mangled symbol is bound to the closed instantiation) AND never
                // re-surfaced as closed-generic extension methods, so consumers
                // lose the property surface entirely. StoreKit2's
                // `VerificationResult<SignedType>.jwsRepresentation` is the canonical case.
                // A nested type cannot host these static extension classes after its own body
                // (still inside the enclosing type, CS1109); see NamespaceScopeEmission.
                NamespaceScopeEmission.EmitOrDefer(csWriter, swiftWriter, enumDecl, context, nsWriter =>
                {
                    ConstrainedExtensionEmitter.EmitConstrainedExtensions(
                        nsWriter, swiftWriter, enumDecl,
                        env.TypeDatabase, context.GetEmissionContext(), _logger);
                });

                // Emit P/Invoke helper class(es) after the main enum.
                // If this is a nested generic inside a generic parent, defer emission
                // (emitting here would still be inside the outer generic type → CS7042).
                if (ownPInvokeContext != null)
                {
                    if (context.PInvokeHelperContext != null)
                        context.DeferredPInvokeHelperContexts.Add(ownPInvokeContext);
                    else
                    {
                        ownPInvokeContext.EmitHelperClass(csWriter);
                        foreach (var deferred in context.DeferredPInvokeHelperContexts)
                            deferred.EmitHelperClass(csWriter);
                        context.DeferredPInvokeHelperContexts.Clear();
                    }
                }
                NamespaceScopeEmission.DrainAfterOutermost(csWriter, enumDecl, context);
            }
        }

        // ComputePropertyRenames is now centralized in NameProvider.

        /// <summary>
        /// Emits a caseless enum as a static class. Swift uses caseless enums both as pure namespace
        /// containers (e.g., `enum ImageProcessors { struct Resize { } }`) and as non-instantiable
        /// types with static members (e.g., `enum Constants { static let x = 1 }`).
        /// </summary>
        /// <summary>
        /// True for a caseless enum that is a pure uninhabited marker: no cases, no static
        /// properties or methods, no nested types, and non-generic. Such an enum is not a
        /// Swift "enum namespace" — it holds nothing — so it must project to an empty value
        /// type (see <see cref="EmitUninhabitedValueEnum"/>) rather than a static class, or it
        /// cannot be used as a type argument. The gate stays disjoint from namespace facades
        /// (which carry nested types) and static-member holders (which carry static members).
        /// </summary>
        /// <summary>A caseless enum with a raw type lists no case only because every case is unavailable here.</summary>
        private static RawValueInitializerFate? CaselessRawValueFate(EnumDecl enumDecl) =>
            enumDecl.IsRawRepresentable ? RawValueInitializerFate.NoAvailableCase : null;

        private static bool IsUninhabitedValueEnum(EnumDecl enumDecl) =>
            enumDecl.Cases.Count == 0
            && !enumDecl.Properties.Any(p => p.IsStatic)
            && !enumDecl.Methods.Any(m => !m.IsConstructor && m.MethodType == MethodType.Static)
            && enumDecl.Types.Count == 0
            && !enumDecl.IsGeneric;

        /// <summary>
        /// Emits an uninhabited caseless enum as an empty int-backed C# enum. It has no
        /// inhabitants at the Swift level but must exist as a real value type so it can appear
        /// as a type argument — e.g. a closure parameter <c>Action&lt;T&gt;</c>, the shape that
        /// occurs in practice — which the closure marshaller already bridges as an <c>int</c>
        /// (<c>(T)arg</c>); before this it emitted a <c>static class</c> and both the type
        /// argument and that cast failed to compile. (A genuinely uninhabited enum has no value,
        /// so it is never actually passed by value across the boundary at runtime.)
        /// </summary>
        private void EmitUninhabitedValueEnum(CSharpWriter csWriter, EnumDecl enumDecl, string enumName)
        {
            XmlDocCommentEmitter.EmitDocComment(csWriter, enumDecl);
            AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, enumDecl, emitObsolete: true);
            if (SwiftDeclSpelling.HasUnderscoreSwiftName(enumDecl))
                csWriter.WriteLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
            csWriter.WriteLine($"public enum {enumName}");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            RecordEnumInitializers(csWriter, enumDecl, CaselessRawValueFate(enumDecl), simpleEnum: true,
                noFactoryReason: "an enum with no cases is bound as an empty C# enum, with no extension class to carry a factory.");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();
        }

        private void EmitNamespaceEnum(CSharpWriter csWriter, SwiftWriter swiftWriter, EnumDecl enumDecl,
            ModuleDecl moduleDecl, ITypeDatabase typeDatabase, Conductor conductor, TypeHandlerContext context,
            PInvokeHelperContext? ownPInvokeContext)
        {
            var propertyRenames = NameProvider.ComputePropertyRenames(enumDecl, typeDatabase);
            // A generic caseless enum projects as a generic static class, which cannot host a
            // P/Invoke declaration (CS7042). Its members route their entry points through the
            // non-generic helper holder exactly as a generic struct's or class's do.
            var childContext = context with
            {
                PInvokeHelperContext = ownPInvokeContext ?? context.PInvokeHelperContext,
                PropertyRenames = propertyRenames,
            };

            var typeNameWithGenerics = GenericTypeEmitter.GetTypeNameWithGenerics(enumDecl, typeDatabase);
            var whereClause = GenericTypeEmitter.GetWhereClause(enumDecl, typeDatabase);

            XmlDocCommentEmitter.EmitDocComment(csWriter, enumDecl);
            AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, enumDecl, emitObsolete: true);
            if (SwiftDeclSpelling.HasUnderscoreSwiftName(enumDecl))
                csWriter.WriteLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
            var classDeclaration = $"public static partial class {typeNameWithGenerics}";
            if (!string.IsNullOrEmpty(whereClause))
                classDeclaration += $" {whereClause}";
            csWriter.WriteLine(classDeclaration);
            csWriter.WriteLine("{");
            csWriter.Indent++;

            // Only emit static members — instance members are invalid inside a C# static class.
            // (Swift permits instance members on caseless enums, but no real-world library uses them.)
            foreach (var propertyDecl in enumDecl.Properties.Where(p => p.IsStatic))
            {
                // Attribute everything this property iteration writes to the PropertyDecl.
                // `using` declarations so every `continue` path closes the scope without re-indent.
                var propOwner = FragmentOwners.ForDecl(propertyDecl);
                using var propCsScope = csWriter.BeginFragment(propOwner);
                using var propSwiftScope = swiftWriter.BeginFragment(propOwner);
                if (MemberEmissionValidator.IsSynthesizedProtocolProperty(propertyDecl, enumDecl))
                    continue;

                var skipReason = MemberEmissionValidator.CanEmitProperty(propertyDecl, typeDatabase, out var skipDetails, out _);
                if (skipReason != null)
                {
                    // The suffix goes to the report only: the `// Unsupported:` comment below
                    // carries the same string into generated source, which is a compared
                    // artifact, so enriching it there would move the emitted C#.
                    ReportCollector.RecordMemberSkipped(
                        propertyDecl, skipReason.Value,
                        (skipDetails ?? "") + UnresolvedAppleTypes.DescribeSuffix(
                            new[] { propertyDecl.SwiftTypeSpec }, typeDatabase, propertyDecl.ModuleDecl?.Name));
                    // Mirror PropertyHandler's SkipProperty: leave a `// Unsupported:` tombstone
                    // so consumers can grep the file. The outer gate skips PropertyHandler.Emit
                    // entirely, so this is the only place the omission can be made visible.
                    UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, propertyDecl.Name, BindingItemKind.Property, skipReason.Value, skipDetails, containingDecl: propertyDecl.ParentDecl);
                    continue;
                }

                if (conductor.TryGetPropertyHandler(propertyDecl, out var propertyHandler))
                {
                    // Contain one static-enum property emission. Escalates to the enum so a
                    // sticky property fault can withdraw the type representation.
                    EmissionSeam.Guard(
                        propertyDecl,
                        RecoveryScope.LeafApi,
                        enumDecl,
                        () =>
                        {
                            var propertyEnv = propertyHandler.Marshal(propertyDecl, typeDatabase);
                            propertyHandler.Emit(csWriter, swiftWriter, propertyEnv, conductor, childContext);
                        });
                }
            }

            // Subscripts: static subscripts are already skipped by EmitSubscripts (not valid C# indexers),
            // and instance subscripts are invalid in a static class. Nothing to emit.

            // An enum's initializers have no constructor path; each is reported skipped.
            RecordEnumInitializers(csWriter, enumDecl, CaselessRawValueFate(enumDecl), simpleEnum: false);

            // Emit nested types and static methods
            var emissionCtx2 = context.GetEmissionContext();
            emissionCtx2?.PushTypeNesting(typeNameWithGenerics);
            base.HandleBaseDecl(csWriter, swiftWriter, enumDecl.Types, conductor, typeDatabase, childContext);
            emissionCtx2?.PopTypeNesting();
            var propertyNames = new HashSet<string>(enumDecl.Properties.Where(p => p.IsStatic).Select(p =>
                NameProvider.GetFinalMemberName(
                    NameProvider.GetPropertyName(p, enumDecl), propertyRenames)));
            // A static method and a nested type of one name are CS0102 here too: reserve the
            // nested type's EMITTED leaf, as the struct, class and case-bearing enum paths do.
            foreach (var nestedType in enumDecl.Types)
                propertyNames.Add(NameProvider.GetEmittedNestedTypeLeafName(nestedType, typeDatabase));
            // The native-width companions the property pass just placed are properties too.
            NameProvider.AddNativeWidthCompanionNames(enumDecl, propertyNames);
            base.HandleBaseDecl(csWriter, swiftWriter, enumDecl.Methods.Where(m => !m.IsConstructor && m.MethodType == MethodType.Static).ToList(), conductor, typeDatabase, childContext, propertyNames);

            // Emit concrete protocol specializations (e.g., func seal<T: DataProtocol>(_ message: T, ...))
            // Namespace enums (caseless enums used as Swift "enum namespaces") host static methods
            // with method-level generic parameters just like structs do — AES.GCM, ChaChaPoly,
            // HPKE, etc. in CryptoKit are the canonical examples. Without this call, CSM never
            // runs for their Seal/Open/Unwrap APIs and consumers can't call the DataProtocol
            // overloads.
            // Null-check emissionCtx to match the PushTypeNesting/PopTypeNesting pattern above
            // (this handler's own surrounding code already treats GetEmissionContext() as
            // nullable); a null SpecializationEngine simply means CSM isn't wired, not an
            // invariant violation.
            var specEmissionCtx = context.GetEmissionContext();
            var specEngine = specEmissionCtx?.SpecializationEngine;
            if (specEngine != null)
            {
                ConcreteProtocolSpecializationEmitter.EmitConcreteSpecializations(
                    csWriter, swiftWriter, enumDecl,
                    typeDatabase, specEmissionCtx!, specEngine, _logger);
            }

            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();

            // Same placement rule as the other generic type projections: a holder nested inside
            // an outer generic type is deferred to the outermost non-generic scope.
            if (ownPInvokeContext != null)
            {
                if (context.PInvokeHelperContext != null)
                    context.DeferredPInvokeHelperContexts.Add(ownPInvokeContext);
                else
                {
                    ownPInvokeContext.EmitHelperClass(csWriter);
                    foreach (var deferred in context.DeferredPInvokeHelperContexts)
                        deferred.EmitHelperClass(csWriter);
                    context.DeferredPInvokeHelperContexts.Clear();
                }
            }
            NamespaceScopeEmission.DrainAfterOutermost(csWriter, enumDecl, context);
        }

        /// <summary>
        /// Emits a static property for a simple enum case (no associated values).
        /// </summary>
        private void EmitEnumCase(CSharpWriter csWriter, EnumDecl enumDecl, EnumCaseDecl caseDecl, ModuleDecl moduleDecl, ITypeDatabase typeDatabase)
        {
            var caseName = caseDecl.Name;
            var enumTypeName = enumDecl.Name;
            var capitalizedName = NameProvider.ToPascalCase(caseName);
            var pInvokeName = $"PInvoke_{capitalizedName}";
            var libPath = typeDatabase.GetLibraryPath(moduleDecl.Name);

            // Generate a static property for this case with backing P/Invoke
            csWriter.WriteLine($"/// <summary>");
            csWriter.WriteLine($"/// Gets the '{caseName}' case of {XmlDocCommentEmitter.XmlEscape(enumTypeName)}.");
            csWriter.WriteLine($"/// </summary>");
            csWriter.WriteLine($"public static {enumTypeName} {capitalizedName}");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine("get");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine($"var result = new {enumTypeName}(default(global::System.ValueTuple));");
            csWriter.WriteLine($"IntPtr casePtr = {pInvokeName}();");
            csWriter.WriteLine($"result._payload = new SwiftSafeHandle<{enumTypeName}>(casePtr);");
            csWriter.WriteLine("return result;");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();

            // P/Invoke declaration for the case constructor. The entry point is the raw
            // Swift-mangled symbol — PInvokeEmitHelper.SelectCallingConvention pairs $s…
            // with CallConvSwift automatically.
            PInvokeEmitHelper.EmitDeclaration(csWriter, new PInvokeEmissionInfo
            {
                LibraryPath = libPath,
                EntryPoint = caseDecl.MangledName,
                MethodName = pInvokeName,
                ReturnType = "IntPtr",
                ParametersString = string.Empty,
                CallingConvention = PInvokeCallingConvention.Swift,
                Visibility = PInvokeVisibility.Private,
            });
            csWriter.WriteLine();
        }

        /// <summary>
        /// Emits a simple enum case (no associated values) by writing the enum tag directly.
        /// This avoids relying on enum element symbols, which are not guaranteed to be exported as callable functions.
        /// When <paramref name="canCacheCases"/> is true, the case is cached as a lazy singleton to avoid
        /// repeated native memory allocation on each access.
        /// </summary>
        private void EmitSimpleCaseFromTag(CSharpWriter csWriter, EnumDecl enumDecl, EnumCaseDecl caseDecl, string enumTypeName, bool canCacheCases, Dictionary<string, string>? propertyRenames = null, EnumCaseNameMap? caseNameMap = null)
        {
            var caseName = caseDecl.Name;
            var capitalizedName = NameProvider.GetFinalMemberName(
                NameProvider.GetCaseName(caseDecl, caseNameMap), propertyRenames);
            // Strip backticks for field names (belt-and-suspenders — parser should already strip them)
            var fieldName = caseName.Replace("`", "");
            // The tag to inject: the running library's for a name-keyed enum (resolved before the
            // buffer is allocated, since a case the library lacks throws), the declaration-order tag otherwise.
            var caseTag = enumDecl.HasNameKeyedCaseIds
                ? $"{CaseTagMapField}.ToTag({enumDecl.GetCaseId(caseDecl)}u)"
                : $"(uint){enumDecl.GetCaseTag(caseDecl)}";

            if (canCacheCases)
            {
                // Lazy-cached singleton: exactly one native allocation per case, thread-safe.
                csWriter.WriteLine($"private static readonly Lazy<{enumTypeName}> _lazy_{fieldName} = new(() =>");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine("unsafe");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine($"var result = new {enumTypeName}(default(global::System.ValueTuple));");
                csWriter.WriteLine($"var metadata = SwiftObjectHelper<{enumTypeName}>.GetTypeMetadata();");
                csWriter.WriteLine($"var tag = {caseTag};");
                csWriter.WriteLine($"IntPtr buffer = (IntPtr)NativeMemory.Alloc(metadata.Size);");
                csWriter.WriteLine($"metadata.ValueWitnessTable->DestructiveInjectEnumTag((void*)buffer, tag, metadata);");
                csWriter.WriteLine($"result._payload = new SwiftSafeHandle<{enumTypeName}>(buffer);");
                csWriter.WriteLine("result._isCachedSingleton = true;");
                csWriter.WriteLine("return result;");
                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.Indent--;
                csWriter.WriteLine("});");

                csWriter.WriteLine($"/// <summary>");
                csWriter.WriteLine($"/// Gets the '{caseName}' case of {XmlDocCommentEmitter.XmlEscape(enumTypeName)}.");
                csWriter.WriteLine($"/// </summary>");
                csWriter.WriteLine($"/// <remarks>Cached singleton instance — does not require disposal.</remarks>");
                EmitCachedCaseAccessor(csWriter, caseDecl, enumDecl, enumTypeName, capitalizedName, fieldName);
                csWriter.WriteLine();
            }
            else
            {
                // Per-access construction: enum has mutating methods or writable properties,
                // so caching would allow global mutation of a shared instance.
                csWriter.WriteLine($"/// <summary>");
                csWriter.WriteLine($"/// Gets the '{caseName}' case of {XmlDocCommentEmitter.XmlEscape(enumTypeName)}.");
                csWriter.WriteLine($"/// </summary>");
                AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, caseDecl, parentDecl: enumDecl);
                csWriter.WriteLine($"public static {enumTypeName} {capitalizedName}");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine("get");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                EmitCaseAccessorGuard(csWriter, caseDecl, enumDecl, $"{enumTypeName}.{capitalizedName}");
                csWriter.WriteLine("unsafe");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine($"var result = new {enumTypeName}(default(global::System.ValueTuple));");
                csWriter.WriteLine($"var metadata = SwiftObjectHelper<{enumTypeName}>.GetTypeMetadata();");
                csWriter.WriteLine($"var tag = {caseTag};");
                csWriter.WriteLine($"IntPtr buffer = (IntPtr)NativeMemory.Alloc(metadata.Size);");
                csWriter.WriteLine($"metadata.ValueWitnessTable->DestructiveInjectEnumTag((void*)buffer, tag, metadata);");
                csWriter.WriteLine($"result._payload = new SwiftSafeHandle<{enumTypeName}>(buffer);");
                csWriter.WriteLine("return result;");
                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine();
            }
        }
    }

    public partial class EnumHandler
    {
        // A floored no-payload case (its own floor, declared or inferred from the OS symbol
        // inventory, merged with its enum's, as the payload-case factories guard) refuses a
        // below-floor read before native code builds it: an older OS may lack the case, its tag or
        // index, or the enum itself. The case advertises its own floor; the enum class carries its.
        private static bool CaseNeedsAvailabilityGuard(EnumCaseDecl caseDecl, EnumDecl enumDecl) =>
            AvailabilityAttributeEmitter.BuildIsAvailableCondition(
                AvailabilityHelpers.MergeAvailabilityFromAncestors(caseDecl.AvailabilityAnnotations, enumDecl)) is not null;

        private static void EmitCaseAccessorGuard(CSharpWriter csWriter, EnumCaseDecl caseDecl, EnumDecl enumDecl, string description)
        {
            if (CaseNeedsAvailabilityGuard(caseDecl, enumDecl))
                AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(csWriter,
                    AvailabilityHelpers.MergeAvailabilityFromAncestors(caseDecl.AvailabilityAnnotations, enumDecl), description);
        }

        /// <summary>
        /// The public accessor of a cached no-payload case: expression-bodied, or with a statement
        /// body holding <see cref="EmitCaseAccessorGuard"/> when the case is floored above its enum.
        /// <paramref name="advertised"/> replaces the case's own availability on the accessor when the
        /// accessor reaches more than the case (a factory with a floor of its own).
        /// </summary>
        private static void EmitCachedCaseAccessor(CSharpWriter csWriter, EnumCaseDecl caseDecl, EnumDecl enumDecl,
            string enumTypeName, string capitalizedName, string fieldName, IReadOnlyList<AvailabilityAnnotation>? advertised = null)
        {
            AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, advertised ?? caseDecl.AvailabilityAnnotations, parentDecl: enumDecl);
            if (!CaseNeedsAvailabilityGuard(caseDecl, enumDecl))
            {
                csWriter.WriteLine($"public static {enumTypeName} {capitalizedName} => _lazy_{fieldName}.Value;");
                return;
            }
            csWriter.WriteLine($"public static {enumTypeName} {capitalizedName}");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine("get");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            EmitCaseAccessorGuard(csWriter, caseDecl, enumDecl, $"{enumTypeName}.{capitalizedName}");
            csWriter.WriteLine($"return _lazy_{fieldName}.Value;");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.Indent--;
            csWriter.WriteLine("}");
        }
    }

    /// <summary>
    /// Emits Equals / GetHashCode / operator== / operator!= / IEquatable&lt;T&gt;.Equals
    /// for an Equatable enum that lowers to a C# class. The bridge mirrors the
    /// reference-projected struct path: a Swift @_cdecl wrapper performs the
    /// per-case Swift `==` and the C# methods route through it via the SafeHandle
    /// payload pointer (the same buffer pointer used everywhere else in the enum
    /// projection).
    /// </summary>
    /// <remarks>
    /// Without this writer, an Equatable Swift enum-as-class falls through to
    /// <see cref="object.Equals(object?)"/> reference equality and silently drops the Swift
    /// semantics — without this writer an Equatable Swift enum-as-class falls through to
    /// <see cref="object.Equals(object?)"/> reference equality and silently drops the Swift semantics.
    /// </remarks>
    public class EnumEqualityMethodsWriter
    {
        private readonly CSharpWriter _writer;
        private readonly EnumDecl _enumDecl;
        private readonly string _typeNameWithGenerics;
        private readonly bool _implementsHashable;
        private readonly SwiftWriter? _swiftWriter;
        private readonly ModuleEmissionContext? _emissionContext;
        private readonly string? _wrapperLibraryName;

        public EnumEqualityMethodsWriter(
            CSharpWriter csWriter,
            EnumDecl enumDecl,
            string typeNameWithGenerics,
            SwiftWriter? swiftWriter,
            ModuleEmissionContext? emissionContext,
            string? wrapperLibraryName,
            ITypeDatabase? typeDatabase = null)
        {
            _writer = csWriter;
            _enumDecl = enumDecl;
            _typeNameWithGenerics = typeNameWithGenerics;
            bool directlyDeclaredHashable = enumDecl.Conformances.Any(c =>
                c.Protocol.ModuleQualifiedName == "Swift.Hashable" ||
                (c.Protocol.Name == "Hashable" && string.IsNullOrEmpty(c.Protocol.Module)) ||
                c.Protocol.Name == "OptionSet" ||
                c.Protocol.Name == "RawRepresentable");
            // Swift synthesizes Hashable for enums when all associated values are Hashable
            // AND `==` is itself synthesized. The symbol graph reliably surfaces the
            // synthesized Hashable conformance for enums (more so than for structs), so we
            // require explicit Hashable here. Inferring Hashable from Equatable would risk
            // contract violations for enums with custom `==` whose payload bytes don't fully
            // determine equality.
            bool hashableUnconditional = EquatableConformanceHelper.IsTypeHashableUnconditional(enumDecl, typeDatabase);
            _implementsHashable = hashableUnconditional && directlyDeclaredHashable;
            _swiftWriter = swiftWriter;
            _emissionContext = emissionContext;
            _wrapperLibraryName = wrapperLibraryName;
        }

        public void WriteSwiftEquatableImplementation()
        {
            var eqSymbol = TryEmitSwiftEqualityWrapper();
            if (eqSymbol != null)
                EmitEqualityPInvoke(eqSymbol);

            // Reference-shaped enum-as-class: extract the buffer pointer through the
            // generated `Payload` SafeHandle (same surface as struct-projected-as-class).
            string equalsExpr(string lhs, string rhs)
            {
                if (eqSymbol == null) return $"Swift.Runtime.SwiftEquatable.Equals({lhs}, {rhs})";
                return $"_PInvoke_eq_pinned({lhs}, {rhs})";
            }

            // Equals, == and != all reach Swift's == through _PInvoke_eq_pinned, so the floor the
            // equality wrapper is exported at is refused there before the call and advertised on each.
            var equalityFloor = eqSymbol != null ? EqualityAvailability.EqualityFloor(_enumDecl) : null;
            if (eqSymbol != null)
            {
                _writer.WriteLine($"private static bool _PInvoke_eq_pinned({_typeNameWithGenerics} left, {_typeNameWithGenerics} right)");
                _writer.WriteLine("{");
                _writer.Indent++;
                AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(_writer, equalityFloor, $"{_enumDecl.Name}.==");
                _writer.Indent--;
                _writer.WriteLines($$"""
                    bool _eqAddedLeft = false;
                    bool _eqAddedRight = false;
                    try
                    {
                        left.Payload.DangerousAddRef(ref _eqAddedLeft);
                        right.Payload.DangerousAddRef(ref _eqAddedRight);
                        return PInvoke_eq(left.Payload.DangerousGetHandle(), right.Payload.DangerousGetHandle());
                    }
                    finally
                    {
                        if (_eqAddedRight) right.Payload.DangerousRelease();
                        if (_eqAddedLeft) left.Payload.DangerousRelease();
                    }
                }
                """);
                _writer.WriteLine();
            }

            var hashCodeBody = _implementsHashable
                ? "return Swift.Runtime.SwiftHashable.GetHashCode(this);"
                : "return 0;";
            EqualityAvailability.EmitMemberAttributes(_writer, equalityFloor, _enumDecl);
            _writer.WriteLines($$"""
            public override bool Equals(object? obj)
            {
                return obj is {{_typeNameWithGenerics}} other && {{equalsExpr("this", "other")}};
            }
            """);
            _writer.WriteLine();
            _writer.WriteLines($$"""
            public override int GetHashCode()
            {
                {{hashCodeBody}}
            }
            """);
            _writer.WriteLine();

            // Always emit both operators as a matched pair. The @_cdecl wrapper calls
            // Swift's `lhs == rhs`, which dispatches to either the synthesized or
            // user-declared `==` — that single source-of-truth feeds both C# operators
            // and prevents CS0216 (require matching `==`/`!=`).
            EqualityAvailability.EmitMemberAttributes(_writer, equalityFloor, _enumDecl);
            _writer.WriteLines($$"""
            public static bool operator ==({{_typeNameWithGenerics}}? left, {{_typeNameWithGenerics}}? right)
            {
                if (left is null) return right is null;
                if (right is null) return false;
                return {{equalsExpr("left", "right")}};
            }
            """);
            _writer.WriteLine();

            EqualityAvailability.EmitMemberAttributes(_writer, equalityFloor, _enumDecl);
            _writer.WriteLines($$"""
            public static bool operator !=({{_typeNameWithGenerics}}? left, {{_typeNameWithGenerics}}? right)
            {
                if (left is null) return right is not null;
                if (right is null) return true;
                return !{{equalsExpr("left", "right")}};
            }
            """);
            _writer.WriteLine();

            EqualityAvailability.EmitMemberAttributes(_writer, equalityFloor, _enumDecl);
            _writer.WriteLines($$"""
            public bool Equals({{_typeNameWithGenerics}}? other)
            {
                if (other is null) return false;
                return {{equalsExpr("this", "other")}};
            }
            """);
            _writer.WriteLine();
        }

        private static string GetEqualitySymbolName(EnumDecl enumDecl)
        {
            var moduleName = enumDecl.ModuleDecl?.Name ?? "Unknown";
            var safeTypeName = enumDecl.Name.Replace(".", "_");
            var hash = EmitterUtility.DeterministicHash8(enumDecl.MangledName ?? enumDecl.Name);
            return $"SBW_{moduleName}_{safeTypeName}_eq_{hash}";
        }

        private string? TryEmitSwiftEqualityWrapper()
        {
            if (_swiftWriter == null || _emissionContext == null || _wrapperLibraryName == null)
                return null;

            // Generic enums can't be instantiated by a non-generic @_cdecl wrapper.
            if (_enumDecl.GenericParameters.Count > 0)
                return null;

            // A module-internal enum (or one nested in an internal type) can't be named from
            // the separately-compiled wrapper module, so the @_cdecl wrapper below references
            // an unspellable qualified type, fails to compile, and is stripped — leaving the
            // C# PInvoke_eq pointing at a symbol nothing defines (SWIFTBIND108). Return null so
            // the C# equality surface falls back to SwiftEquatable.Equals instead, the same
            // guard the class equality path and the enum-case factories already apply.
            if (WrapperValidation.IsTypeOrEnclosingModuleInternal(_enumDecl))
                return null;

            var symbolName = GetEqualitySymbolName(_enumDecl);

            // equality helpers live in the shared `_equality` bucket (also written by ClassHandler and TypeHandlerHelpers). One helper per enum type; symbol name from GetEqualitySymbolName is unique per type, so cross-emitter collisions in the bucket are impossible by construction.
            if (!_emissionContext.TryAddEqualityWrapperSymbol(symbolName, DeclIdFactory.ForType(_enumDecl)))
                return symbolName;

            var swiftTypeName = _enumDecl.SwiftTypeName.ToString();

            // Enums with payloads are value types in Swift just like structs, so the
            // wrapper takes typed pointers via assumingMemoryBound — NOT
            // Unmanaged<AnyObject>.fromOpaque (that path is for ARC reference types).
            bool needsMainActor = WrapperValidation.NeedsMainActorAnnotation(_enumDecl, false);
            var availability = EqualityAvailability.EqualityFloor(_enumDecl);
            _swiftWriter.WriteLine();
            WrapperEmitterHelpers.EmitCdeclAnnotation(_swiftWriter, symbolName, needsMainActor, availability);
            _swiftWriter.WriteLines($$"""
            public func {{symbolName}}(_ lhs: Swift.UnsafeRawPointer, _ rhs: Swift.UnsafeRawPointer) -> Swift.UInt8 {
                let l = lhs.assumingMemoryBound(to: {{swiftTypeName}}.self).pointee
                let r = rhs.assumingMemoryBound(to: {{swiftTypeName}}.self).pointee
                return (l == r) ? 1 : 0
            }
            """);

            return symbolName;
        }

        private void EmitEqualityPInvoke(string symbolName)
        {
            _writer.WriteLines($$"""
            [global::System.Runtime.InteropServices.LibraryImport("{{_wrapperLibraryName}}", EntryPoint = "{{symbolName}}")]
            {{MarshallingHelpers.BoolPInvokeReturnAttribute}}
            private static partial bool PInvoke_eq(IntPtr lhs, IntPtr rhs);
            """);
            _writer.WriteLine();
        }
    }
}
