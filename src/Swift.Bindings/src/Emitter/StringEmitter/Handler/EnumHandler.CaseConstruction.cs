// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using Swift.Runtime;

namespace BindingsGeneration
{
    public partial class EnumHandler
    {
        /// <summary>
        /// Recovery identities for the members an enum case projects to. A case is not a
        /// <see cref="BaseDecl"/> the id factory can name on its own, so each projected member is
        /// named by its emitted C# name under the enum: the factory (<c>MaybePair</c>) and the
        /// reader (<c>TryGetMaybePair</c>) are distinct leaves, and either can be withdrawn
        /// without taking the enum's surface or the other member with it.
        /// </summary>
        internal static class EnumCaseMemberIds
        {
            public static DeclId Factory(EnumDecl enumDecl, string factoryName) =>
                DeclIdFactory.ForMember(BindingItemKind.Method, factoryName, enumDecl);

            public static DeclId Reader(EnumDecl enumDecl, string readerName) =>
                DeclIdFactory.ForMember(BindingItemKind.Method, readerName, enumDecl);
        }

        /// <summary>
        /// Refuses a case member a previous attempt withdrew: records the skip under the member's
        /// own name and leaves the usual tombstone comment in its place.
        /// </summary>
        /// <summary>
        /// Declines a case whose "enum case" global a sibling shares (<see cref="EnumDecl.HasAmbiguousCaseSymbol"/>):
        /// no factory, reader or <c>CaseTag</c> constant, recorded once under the factory's name.
        /// </summary>
        private static void RefuseAmbiguousCase(CSharpWriter csWriter, EnumDecl enumDecl, EnumCaseDecl caseDecl, EnumCaseNameMap? caseNameMap)
        {
            var memberName = NameProvider.GetCaseName(caseDecl, caseNameMap);
            var details = $"Case '{caseDecl.FullSwiftName}' shares the mangled name {caseDecl.MangledName} with another case of the non-frozen enum {enumDecl.Name}; "
                + "Swift does not mangle case labels, so the library exports one case symbol for both and no client outside it can build or recognise either.";
            ReportCollector.RecordMemberSkipped(BindingItemKind.Method, memberName, enumDecl, SkipReason.AmbiguousEnumCaseSymbol, details);
            UnsupportedCommentEmitter.EmitMemberSkipped(
                csWriter, memberName, BindingItemKind.Method, SkipReason.AmbiguousEnumCaseSymbol, details,
                containingDecl: caseDecl.ParentDecl);
        }

        private static void RefuseFaultedCaseMember(CSharpWriter csWriter, EnumDecl enumDecl, EnumCaseDecl caseDecl, string memberName, string details)
        {
            ReportCollector.RecordMemberSkipped(BindingItemKind.Method, memberName, enumDecl, SkipReason.EmitterFault, details);
            UnsupportedCommentEmitter.EmitMemberSkipped(
                csWriter, memberName, BindingItemKind.Method, SkipReason.EmitterFault, details,
                containingDecl: caseDecl.ParentDecl);
        }

        /// <summary>
        /// Records the skip of a member that would stand for a case unavailable on the binding's
        /// platform (<see cref="EnumCaseDecl.Unavailability"/>): the case's constant, factory or
        /// reader. Reported as <see cref="SkipReason.ModuleInternal"/>, the reason every other
        /// unavailable member reports (an unavailable declaration is not usable public surface), with
        /// the availability form and any rename in the detail.
        /// </summary>
        internal static void RecordUnavailableCaseSkipped(EnumDecl enumDecl, EnumCaseDecl caseDecl, string memberName, BindingItemKind kind)
            => RecordUnavailableCaseSkipped(enumDecl, caseDecl.Name, caseDecl.Unavailability, memberName, kind);

        private static void RecordUnavailableCaseSkipped(EnumDecl enumDecl, string caseName, string? unavailability, string memberName, BindingItemKind kind)
        {
            ReportCollector.RecordMemberSkipped(kind, memberName, enumDecl, SkipReason.ModuleInternal,
                $"Swift case '{caseName}' {unavailability}; Swift refuses to name it, so the binding leaves it out and keeps the enum's other cases.");
        }

        /// <summary>
        /// Reports the members each case the ABI omits as unavailable
        /// (<see cref="EnumDecl.InterfaceOnlyUnavailableCases"/>) would have had: a payload case's
        /// factory and reader, a payload-free case's constant. An enum bound as a C# enum has only
        /// constants. Such a case has no declaration in the enum, so it is named by its Swift name
        /// alone (the case name map covers only declared cases).
        /// </summary>
        private static void RecordInterfaceOnlyUnavailableCases(EnumDecl enumDecl, bool simpleEnum)
        {
            foreach (var omitted in enumDecl.InterfaceOnlyUnavailableCases)
            {
                var caseName = NameProvider.ToPascalCase(omitted.Name);
                if (simpleEnum || !omitted.HasPayload)
                {
                    RecordUnavailableCaseSkipped(enumDecl, omitted.Name, omitted.Unavailability, caseName, BindingItemKind.Property);
                    continue;
                }
                RecordUnavailableCaseSkipped(enumDecl, omitted.Name, omitted.Unavailability, caseName, BindingItemKind.Method);
                RecordUnavailableCaseSkipped(enumDecl, omitted.Name, omitted.Unavailability, $"TryGet{caseName}", BindingItemKind.Method);
            }
        }

        /// <summary>
        /// How an enum's RawRepresentable <c>init(rawValue:)</c> reached C#: through the raw-value
        /// conversion named <paramref name="BoundAs"/>, or not at all because that conversion was
        /// withheld for <paramref name="Reason"/> (<paramref name="Details"/>);
        /// <paramref name="Marked"/> says the withheld conversion already left its own marker.
        /// </summary>
        internal sealed record RawValueInitializerFate(string? BoundAs, SkipReason Reason = SkipReason.UnsupportedSignature, string? Details = null, bool Marked = false)
        {
            public static RawValueInitializerFate Bound(string name) => new(name);
            public static RawValueInitializerFate Withheld(SkipReason reason, string details, bool marked) => new(null, reason, details, marked);

            /// <summary>No payload-free case of the enum is available here, so no raw-value conversion is emitted.</summary>
            public static RawValueInitializerFate NoAvailableCase { get; } = Withheld(SkipReason.ModuleInternal,
                "every payload-free case of the enum is unavailable on this platform, so no raw value converts to a case the binding can name.",
                marked: false);
        }

        /// <summary>
        /// Records what became of each of the enum's own initializers, so the report claims only what
        /// a consumer can call. The RawRepresentable <c>init(rawValue:)</c> (<see cref="FindRawValueInitializer"/>)
        /// is covered by the enum's raw-value conversion when <paramref name="rawValueFate"/> says one
        /// was emitted (FromRawValue for an enum bound as a class; a C# enum's own conversions), and is
        /// reported withheld with it otherwise. The initializers in <paramref name="boundElsewhere"/> are
        /// bound by their own emitter (<see cref="ConstructorPathInitializers"/> for an enum bound as a
        /// class), which reports them. Any other initializer is reported skipped and leaves a marker in
        /// the enum's binding.
        /// </summary>
        private static void RecordEnumInitializers(CSharpWriter csWriter, EnumDecl enumDecl,
            RawValueInitializerFate? rawValueFate, bool simpleEnum, IReadOnlyCollection<MethodDecl>? boundElsewhere = null,
            string? noFactoryReason = null)
        {
            var rawValueInitializer = FindRawValueInitializer(enumDecl);
            foreach (var init in enumDecl.Methods.Where(m => m.IsConstructor))
            {
                if (boundElsewhere != null && boundElsewhere.Contains(init, ReferenceEqualityComparer.Instance))
                    continue;
                var swiftName = SwiftInitializerName(init);
                if (ReferenceEquals(init, rawValueInitializer) && rawValueFate != null)
                {
                    if (rawValueFate.BoundAs is { } boundAs)
                    {
                        if (simpleEnum)
                            ReportCollector.RecordMemberSynthesized(init);
                        else
                            ReportCollector.RecordMemberWrapped(
                                BindingItemKind.Method, init.Name, init.MangledName, enumDecl, "RawValueFactory",
                                "RawRepresentable initializer bound as the enum's raw-value factory.",
                                emittedName: boundAs);
                        continue;
                    }
                    var withheld = $"Swift initializer '{swiftName}' reaches C# only through the enum's raw-value conversion, which is withheld: {rawValueFate.Details}";
                    ReportCollector.RecordMemberSkipped(init, rawValueFate.Reason, withheld);
                    if (!rawValueFate.Marked)
                        UnsupportedCommentEmitter.EmitMemberSkipped(
                            csWriter, swiftName, BindingItemKind.Method, rawValueFate.Reason, withheld, containingDecl: enumDecl);
                    continue;
                }
                if (init.IsModuleInternal || init.IsSpiProtected)
                {
                    ReportCollector.RecordMemberSkipped(init, SkipReason.ModuleInternal,
                        init.IsSpiProtected ? "@_spi initializer suppressed from bindings." : "Internal initializer suppressed from bindings.");
                    continue;
                }

                var details = simpleEnum
                    ? noFactoryReason != null
                        ? $"Swift initializer '{swiftName}' is not bound: the enum is bound as a C# enum, and {noFactoryReason}"
                    : init.Throws
                        ? $"Swift initializer '{swiftName}' is not bound: the enum is bound as a C# enum, and its extension class has no route for a Swift error."
                        : init.IsAsync
                            ? $"Swift initializer '{swiftName}' is not bound: the enum is bound as a C# enum, and its extension class carries no async factory."
                            : $"Swift initializer '{swiftName}' is not bound: the enum is bound as a C# enum, and a parameter has a type its extension-class factory cannot pass."
                    : init.IsAsync
                        ? $"Swift initializer '{swiftName}' is not bound: it is async, and the CreateAsync factory path serves struct and class parents, not an enum."
                        : $"Swift initializer '{swiftName}' is not bound: the enum is generic, and its constructor wrapper has no static-factory form for an enum.";
                ReportCollector.RecordMemberSkipped(init, SkipReason.MissingHandler, details);
                UnsupportedCommentEmitter.EmitMemberSkipped(
                    csWriter, swiftName, BindingItemKind.Method, SkipReason.MissingHandler, details, containingDecl: enumDecl);
            }
        }

        /// <summary>
        /// The initializers of an enum bound as a class that take the constructor path, as a struct's
        /// do: a constructor, a <c>TryCreate</c> factory for a failable one. Left out are the
        /// RawRepresentable <c>init(rawValue:)</c> when the enum's raw-value conversion stands for it
        /// (<paramref name="rawValueFate"/>), module-internal and @_spi initializers, async ones,
        /// whose <c>CreateAsync</c> factory path serves struct and class parents only, and every
        /// initializer of a generic enum, whose constructor wrapper has no static-factory form for an enum.
        /// </summary>
        internal static List<MethodDecl> ConstructorPathInitializers(EnumDecl enumDecl, RawValueInitializerFate? rawValueFate)
        {
            if (enumDecl.IsGeneric)
                return new List<MethodDecl>();
            var rawValueInitializer = rawValueFate != null ? FindRawValueInitializer(enumDecl) : null;
            return enumDecl.Methods
                .Where(m => m.IsConstructor && !m.IsAsync && !m.IsModuleInternal && !m.IsSpiProtected
                    && !ReferenceEquals(m, rawValueInitializer))
                .ToList();
        }

        /// <summary>The Swift name of an initializer as it is written at a call: <c>init(rawValue:)</c>, <c>init?(_:)</c>.</summary>
        internal static string SwiftInitializerName(MethodDecl init)
        {
            var labels = init.CSSignature.Skip(1)
                .Select(a => a.OriginalSwiftName is { Length: > 0 } original
                    ? $"{original}:"
                    // The parser names an unlabeled parameter argN and records no Swift label.
                    : string.IsNullOrEmpty(a.Name) || a.Name == "_" || SwiftBuilder.IsAutoGeneratedArgName(a.Name)
                        ? "_:"
                        : $"{a.Name}:");
            return $"init{(init.IsFailable ? "?" : "")}({string.Concat(labels)})";
        }

        /// <summary>
        /// What a Swift trap arm says of a case index the wrapper cannot name
        /// (<see cref="EnumCaseDecl.IsNameable"/>).
        /// </summary>
        private static string UnnameableCaseNote(EnumCaseDecl caseDecl)
            => caseDecl.IsSpiProtected ? "is @_spi protected" : "names a case unavailable on this platform";

        /// <summary>
        /// True when an associated value, or an element of a tuple payload, is a collection Swift
        /// bridges to Objective-C that the C# side cannot bridge to match
        /// (<see cref="ObjCContainerBridgeAgreement"/>). <paramref name="detail"/> then says why.
        /// </summary>
        private static bool BridgedContainerDisagrees(TypeSpec typeSpec, ITypeDatabase typeDatabase, EnumDecl enumDecl, bool isParameter, out string detail)
        {
            detail = "";
            var values = typeSpec is TupleTypeSpec tuple ? tuple.Elements : new List<TypeSpec> { typeSpec };
            foreach (var value in values)
            {
                if (ObjCContainerBridgeAgreement.Disagrees(value, typeDatabase, enumDecl, isParameter, out detail))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// How a case factory reaches the defaults Swift declares on the case's associated values
        /// (<see cref="EnumCaseDecl.AssociatedValueDefaults"/>), the way a method reaches its
        /// parameter defaults: the longest trailing run of defaults C# can spell becomes optional
        /// parameters of the full factory (<see cref="InlineDefaults"/>), and each default before that
        /// run that C# cannot spell gets a shorter overload instead (<see cref="ShorterArities"/>, the
        /// number of values each keeps, fullest first), whose @_cdecl case factory leaves the omitted
        /// values to Swift. Only a trailing run of defaults is reachable, as for a method.
        /// </summary>
        internal sealed record CaseDefaultForms(string?[] InlineDefaults, IReadOnlyList<int> ShorterArities)
        {
            /// <summary>The cap on shorter overloads per case, as for a method's default overloads.</summary>
            private const int MaxShorterForms = 4;

            public static CaseDefaultForms For(EnumCaseDecl caseDecl, ITypeDatabase typeDatabase)
            {
                var count = caseDecl.AssociatedValues.Count;
                var inline = new string?[count];
                var defaults = caseDecl.AssociatedValueDefaults;
                // A generic enum's case factory has no @_cdecl route and names its payloads through
                // generic parameters the default mapper is not told about, so it keeps no defaults.
                if (defaults.Count != count || caseDecl.ParentDecl is EnumDecl { IsGeneric: true })
                    return new(inline, Array.Empty<int>());

                var trailingStart = count;
                while (trailingStart > 0 && defaults[trailingStart - 1] != null)
                    trailingStart--;

                var inlineStart = count;
                while (inlineStart > trailingStart &&
                       SwiftDefaultValueMapper.TryMapToCSharpDefault(
                           defaults[inlineStart - 1]!, caseDecl.AssociatedValues[inlineStart - 1], typeDatabase) is { } mapped)
                {
                    inline[inlineStart - 1] = mapped;
                    inlineStart--;
                }

                // A shorter call to a case whose name another case shares is resolved by Swift
                // across both cases' labels, types and defaults, so it could build the other case or
                // fail to resolve, and its C# factory could collide with the other case's. Such a
                // case keeps only its full factory.
                var shorter = new List<int>();
                if (!HasSameNamedSibling(caseDecl))
                {
                    for (var keep = inlineStart - 1; keep >= trailingStart && shorter.Count < MaxShorterForms; keep--)
                        shorter.Add(keep);
                }
                return new(inline, shorter);
            }

            /// <summary>Whether another case of the enum has the same name.</summary>
            private static bool HasSameNamedSibling(EnumCaseDecl caseDecl) =>
                caseDecl.ParentDecl is EnumDecl parent
                && parent.Cases.Any(other => !ReferenceEquals(other, caseDecl) && other.Name == caseDecl.Name);
        }

        /// <summary>
        /// Emits a static method for an enum case with associated values.
        /// </summary>
        /// <param name="keepValues">
        /// Builds a shorter overload of the factory that takes only the case's first
        /// <paramref name="keepValues"/> associated values and lets Swift supply the defaults of
        /// the rest (<see cref="CaseDefaultForms"/>). Such an overload exists only through its own
        /// @_cdecl case factory, since the case constructor symbol takes every value.
        /// </param>
        private bool EmitEnumCaseWithAssociatedValues(CSharpWriter csWriter, EnumDecl enumDecl, EnumCaseDecl caseDecl, ModuleDecl moduleDecl, ITypeDatabase typeDatabase, string enumTypeName, PInvokeHelperContext? pinvokeHelperContext, Dictionary<string, string>? propertyRenames = null, EnumCaseNameMap? caseNameMap = null, SwiftWriter? swiftWriter = null, ModuleEmissionContext? emissionCtx = null, int? keepValues = null)
        {
            var caseName = caseDecl.Name;
            var capitalizedName = NameProvider.GetFinalMemberName(
                NameProvider.GetCaseName(caseDecl, caseNameMap), propertyRenames);
            var pInvokeName = $"PInvoke_{capitalizedName}";
            // The inline C# defaults of the full factory; a shorter overload carries none, so a call
            // that omits a value always reaches exactly one overload.
            string?[] inlineDefaults = keepValues == null
                ? CaseDefaultForms.For(caseDecl, typeDatabase).InlineDefaults
                : new string?[caseDecl.AssociatedValues.Count];
            if (keepValues is int keep)
            {
                // The trimmed case names the same Swift case with fewer arguments. Its factory symbol
                // is derived from the case's symbol identity (which tells apart cases Swift mangles
                // alike) and the kept count, so it never meets the full factory's or a sibling's.
                caseDecl = caseDecl with
                {
                    AssociatedValues = caseDecl.AssociatedValues.Take(keep).ToList(),
                    AssociatedValueDefaults = new List<string?>(),
                    MangledName = $"{EnumCaseWrapperEmitter.GetCaseSymbolIdentity(enumDecl, caseDecl)}#{keep}",
                };
                pInvokeName = $"PInvoke_{capitalizedName}_{keep}";
                inlineDefaults = new string?[keep];
            }
            var libPath = typeDatabase.GetLibraryPath(moduleDecl.Name);
            // Module context so an existential reached through this handler's closure arm names
            // the module owning its protocol; a bare interface name in the emitted factory
            // signature resolves to nothing in the consuming assembly.
            var boundGenericsHandler = new BoundGenericsHandler(typeDatabase, conformanceGraph: null,
                currentModuleName: moduleDecl.Name);

            // Build parameter list from associated values
            // Track both internal type (for validation/P/Invoke) and public type (for method signatures)
            var parameters = new List<(string type, string publicType, string name, TypeSpec typeSpec)>();
            for (int i = 0; i < caseDecl.AssociatedValues.Count; i++)
            {
                var typeSpec = caseDecl.AssociatedValues[i];
                var enumGenericParams = enumDecl.IsGeneric ? enumDecl.GenericParameters : null;
                var csharpType = GetCSharpTypeNameForEnumCase(typeSpec, typeDatabase, boundGenericsHandler, enumGenericParams, moduleDecl);

                // Check if type is unsupported.
                // Direct AnyType fallback (whole payload resolves to AnyType) — bail for the
                // single-payload case, and for any tuple element that is itself a generic-bound
                // NamedTypeSpec whose resolved name has AnyType embedded in its generic args
                // (the StoreKit2 nested-type bug: "VerificationResult.VerificationError<Swift.AnyType>" —
                // outer-generic-args mis-placed onto inner nested type, a pre-existing emitter bug).
                // Plain tuple elements that resolve directly to AnyType (e.g. "(Int, UnknownType)") are still emittable: the per-element factory body uses
                // value0.ItemN.Payload.DangerousGetHandle(), which compiles since Swift.AnyType has a Payload.
                if (HasUnsupportedAnyTypeInPayload(typeSpec, csharpType, typeDatabase, boundGenericsHandler, enumGenericParams, moduleDecl))
                {
                    _logger.LogWarning($"Enum case '{enumDecl.Name}.{caseName}' has unsupported associated value type at index {i}. Skipping case.");
                    ReportCollector.RecordMemberSkipped(
                        BindingItemKind.Method, capitalizedName, enumDecl,
                        SkipReason.AnyTypeFallback,
                        $"Associated value {i} ('{typeSpec}') resolves to AnyType, so the case cannot be constructed.");
                    return false;
                }

                // An Apple-framework associated value whose real shape cannot be projected — a bridged
                // NSError struct, or a value/static/absent type the fabricated Handle-bearing class
                // can't stand in for — is marked during type resolution. The @_cdecl case factory
                // would reconstruct it from a raw payload it has no valid initializer for, so the
                // wrapper wouldn't compile; skip the case with a precise reason instead.
                if (ValidationRuleSet.ClassifyUnsupportedReference(typeSpec, typeDatabase, out var absentType)
                        == ValidationRuleSet.UnsupportedReferenceKind.AbsentBridgedValueType)
                {
                    _logger.LogWarning($"Enum case '{enumDecl.Name}.{caseName}' has associated value '{absentType}', an Apple-framework type with no reconstructable representation. Skipping case.");
                    ReportCollector.RecordMemberSkipped(
                        BindingItemKind.Method, capitalizedName, enumDecl,
                        SkipReason.AbsentFrameworkType,
                        $"Associated value '{absentType}' is an Apple-framework type absent from the .NET binding surface; the case cannot be reconstructed.");
                    return false;
                }

                // A collection Swift bridges to Objective-C that C# cannot bridge to match: the factory
                // would hand Swift a native collection, or an element C# cannot build, where the case
                // factory reads an Objective-C collection (ObjCContainerBridgeAgreement).
                if (BridgedContainerDisagrees(typeSpec, typeDatabase, enumDecl, isParameter: true, out var bridgeDetail))
                {
                    _logger.LogWarning($"Enum case '{enumDecl.Name}.{caseName}' has associated value '{typeSpec}', a collection Swift bridges to Objective-C that C# cannot bridge to match. Skipping case.");
                    ReportCollector.RecordMemberSkipped(
                        BindingItemKind.Method, capitalizedName, enumDecl, SkipReason.UnsupportedSignature, bridgeDetail);
                    return false;
                }

                var publicType = GetPublicCSharpTypeNameForEnumCase(typeSpec, typeDatabase, boundGenericsHandler, enumGenericParams, moduleDecl);

                // Use type label if available, otherwise derive from type
                var paramName = typeSpec.TypeLabel;
                if (string.IsNullOrEmpty(paramName))
                {
                    paramName = NameProvider.DeriveParameterNameFromType(typeSpec) ?? $"value{i}";
                    // For multi-payload cases, append the index when the derived name
                    // collapses to "value" — multiple unlabeled payloads would otherwise
                    // collide. Single-payload `(_: T)` keeps the bare "value" so the
                    // factory parameter doesn't surface as a positional placeholder.
                    if (paramName == "value" && caseDecl.AssociatedValues.Count > 1)
                        paramName = $"value{i}";
                }
                // Sanitize parameter name (remove invalid characters, ensure starts with letter)
                paramName = SanitizeParameterName(paramName);
                // Skip enum cases with tuple parameters containing unresolved existential elements.
                // When a tuple element is an existential that can't be projected to an interface
                // (e.g., Any → ExistentialContainer0), the public type leaks ABI types that are
                // invalid as C# tuple elements. The method body would also pass @object.object
                // to P/Invoke expecting ExistentialContainer0, with no runtime conversion available.
                if (typeSpec is TupleTypeSpec && publicType.Contains("ExistentialContainer"))
                {
                    _logger.LogWarning($"Enum case '{enumDecl.Name}.{caseName}' has tuple with unresolved existential element. Skipping case.");
                    return false;
                }

                // Skip enum cases with associated values that don't support parameter-direction
                // marshalling (e.g., Result<T,E>). The projection exists for return direction
                // but GetParameterPlan throws because C#-created instances lack native payloads.
                // Emitting the factory would produce code that compiles but throws at runtime.
                if (typeSpec is NamedTypeSpec projCheckSpec && projCheckSpec.ContainsGenericParameters)
                {
                    var projCheck = new TypeProjectionFactory().Project(typeSpec, new ProjectionContext
                    {
                        TypeDatabase = typeDatabase, IsParameter = true,
                        GenericContext = enumDecl.IsGeneric
                            ? BuildGenericContextFromEnumParams(enumDecl.GenericParameters)
                            : GenericContext.Empty
                    });
                    if (projCheck is ResultProjection)
                    {
                        _logger.LogWarning($"Enum case '{enumDecl.Name}.{caseName}' has Result<T,E> associated value which does not support parameter-direction marshalling. Skipping case factory.");
                        return false;
                    }
                }

                // Skip enum cases whose bound-generic payload has ObjC-bridged type remap
                // in a generic argument position (e.g., Trend<UnitTemperature> → Trend<NSUnitTemperature>).
                // The outer generic type is emitted with `where T : ISwiftObject`, but the remapped
                // NSObject-rooted type does not implement ISwiftObject — the factory would produce CS0311.
                // The case remains constructable from native code (pattern matching still works in C#),
                // we just can't emit a C#-side factory that passes the constraint check.
                if (ContainsRemappedObjCTypeInGenericArgs(typeSpec))
                {
                    _logger.LogWarning($"Enum case '{enumDecl.Name}.{caseName}' has a bound generic payload with an ObjC-bridged type remap as a generic argument. Skipping case factory to avoid ISwiftObject constraint violation.");
                    return false;
                }

                // Skip enum cases whose bound-generic payload references a concrete type
                // that doesn't satisfy a user-protocol constraint on the outer generic
                // (e.g., RichTextInsertion<T> where T : IRichTextInsertable, but the case
                // binds T = Swift.SwiftString, which cannot retroactively conform to the
                // user protocol). Without this gate the static factory's parameter type
                // produces CS0311 at compile time. Mirrors the same check applied to
                // methods/properties in MemberEmissionValidator.
                if (boundGenericsHandler.TryGetFirstUnsatisfiedConstraint(typeSpec, caseDecl, out var constraintDetails))
                {
                    _logger.LogWarning($"Enum case '{enumDecl.Name}.{caseName}' associated value violates generic constraint: {constraintDetails}. Skipping case factory.");
                    return false;
                }

                parameters.Add((csharpType, publicType, paramName, typeSpec));
            }

            // Deduplicate derived parameter names using a usedNames set
            // (same collision-safe pattern as NameProvider.DeduplicateParameterNamesCore)
            var usedNames = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < parameters.Count; i++)
            {
                var (type, publicType, name, typeSpec) = parameters[i];
                if (usedNames.Add(name))
                    continue;

                int suffix = 2;
                while (!usedNames.Add($"{name}{suffix}"))
                    suffix++;
                parameters[i] = (type, publicType, $"{name}{suffix}", typeSpec);
            }

            // Determine early whether this case can route through a @_cdecl wrapper (C calling
            // convention). Hoisted above all emission so the Defect A fail-closed guard can run
            // before anything is written to csWriter.
            var useCdeclWrapper = swiftWriter != null && emissionCtx != null &&
                EnumCaseWrapperEmitter.ShouldEmitCaseFactoryWrapper(enumDecl, caseDecl, typeDatabase);

            // A shorter overload leaves values to Swift, which only a Swift call can do: with no
            // @_cdecl case factory there is nothing to call, and the full factory stands alone.
            if (keepValues != null && !useCdeclWrapper)
                return false;

            // Defect A — fail closed for enum payload-case constructors that need generic
            // type-metadata routing we don't yet support. Two shapes reach here:
            //   (1) the enum is itself generic (enum E<T>): its case constructor is never
            //       exported as a plain function symbol — `nm -gU` of the built framework shows
            //       only the `…mlFWC` case-descriptor DATA, not an `…mlF` function — and the
            //       @_cdecl wrapper path declines generic enums, so useCdeclWrapper is false and
            //       the only remaining path imports caseDecl.MangledName directly via
            //       CallConvSwift: a dangling P/Invoke that throws EntryPointNotFoundException.
            //   (2) the enum is nested in a generic parent (struct Outer<T> { enum E }): E is
            //       still parameterized by the parent's T, so constructing Outer<T>.E needs T's
            //       metadata. The parser normally stamps the outer signature onto E so
            //       IsGeneric is already true (case 1 covers it); IsInheritedGenericContext also
            //       fail-closes the edge where E's own generic signature is absent from the ABI.
            //       With the @_cdecl wrapper now declined for both, the remaining direct path is
            //       likewise unexported — skip rather than ship a trap.
            // Emitting either would compile but crash at runtime. Pattern-matching these cases
            // from natively-constructed values still works; only the C#-side factory is
            // unavailable. Correct metadata-aware case-factory routing is Session 8 territory.
            if ((enumDecl.IsGeneric || WrapperValidation.IsInheritedGenericContext(enumDecl)) && !useCdeclWrapper)
            {
                _logger.LogWarning(
                    "Enum case '{Enum}.{Case}' belongs to a generic enum; its case constructor is not an exported function symbol and cannot be reached through a @_cdecl wrapper. Skipping the C# factory to avoid a dangling P/Invoke (EntryPointNotFoundException at runtime).",
                    enumDecl.Name, caseName);
                UnsupportedCommentEmitter.EmitMemberSkipped(
                    csWriter, capitalizedName, BindingItemKind.Method, SkipReason.GenericEnumCaseConstructor,
                    "generic-enum payload-case constructor has no exported function symbol and no @_cdecl wrapper route; a direct mangled-symbol P/Invoke would throw EntryPointNotFoundException on first use.",
                    containingDecl: caseDecl.ParentDecl);
                return false;
            }

            // Same fail-closed shape, different unspellable-type cause: the enum — or a type
            // enclosing it — is module-internal, so the wrapper module cannot name the case's
            // module-qualified path and the @_cdecl route is declined above. Skip rather than
            // fall through to the direct-CallConvSwift path: an enum case constructor is never
            // exported as a callable function (the built framework exports only the `…mlFWC`
            // case-descriptor DATA), so that path would ship an EntryPointNotFoundException.
            // This kind belongs to the no-clean-fallback class — like async, closure-bearing,
            // and operator members on an internal parent — where rejecting only the wrapper and
            // keeping the member is not an option, so the member itself is dropped.
            if (WrapperValidation.IsXCFrameworkMode(typeDatabase) && !useCdeclWrapper &&
                WrapperValidation.IsTypeOrEnclosingModuleInternal(enumDecl))
            {
                _logger.LogWarning(
                    "Enum case '{Enum}.{Case}' belongs to a module-internal enum (or one nested in an internal type); the wrapper module cannot name its qualified path, and the case constructor is not an exported function symbol. Skipping the C# factory to avoid a dangling wrapper-symbol reference.",
                    enumDecl.Name, caseName);
                UnsupportedCommentEmitter.EmitMemberSkipped(
                    csWriter, capitalizedName, BindingItemKind.Method, SkipReason.ModuleInternal,
                    "module-internal enum payload-case constructor cannot be named by the wrapper module and has no exported function symbol to import directly.",
                    containingDecl: caseDecl.ParentDecl);
                return false;
            }

            // The direct path passes its arguments inline (GetPInvokeArgument), with no statement to
            // hold a borrowed existential's owner across the call or to undo a minted +1 when a later
            // argument throws, while the case takes its payload owned. Existential payloads are
            // prepared only by the @_cdecl case factory, which owns that lifetime.
            if (!useCdeclWrapper && parameters.Any(p => DirectPathPreparesExistential(p.typeSpec, typeDatabase)))
            {
                _logger.LogWarning(
                    "Enum case '{Enum}.{Case}' has an existential payload and no @_cdecl case factory; the direct path cannot keep the payload alive or roll back its count. Skipping the C# factory.",
                    enumDecl.Name, caseName);
                UnsupportedCommentEmitter.EmitMemberSkipped(
                    csWriter, capitalizedName, BindingItemKind.Method, SkipReason.UnsupportedExistential,
                    "existential payload-case constructor has no @_cdecl case factory; the direct call would pass the payload with no keep-alive across the call and no rollback of its +1.",
                    containingDecl: caseDecl.ParentDecl);
                return false;
            }

            // A library marker that changes the existential's layout (class-bound, or beside Error
            // alone) leaves no container either factory can build at Swift's size, held directly or
            // inside an optional, a collection or a tuple.
            var layoutCheck = new ExistentialHandler(typeDatabase);
            if (parameters.Any(p => layoutCheck.ContainsLayoutChangingMarker(p.typeSpec)))
            {
                _logger.LogWarning(
                    "Enum case '{Enum}.{Case}' has an existential payload whose library marker changes its layout. Skipping the C# factory.",
                    enumDecl.Name, caseName);
                UnsupportedCommentEmitter.EmitMemberSkipped(
                    csWriter, capitalizedName, BindingItemKind.Method, SkipReason.UnsupportedExistential,
                    "existential payload has a library marker protocol that changes its layout (class-bound, or beside Error alone), which no carrier mirrors.",
                    containingDecl: caseDecl.ParentDecl);
                return false;
            }

            // Generate the static method for this case — prefer symbol graph doc over synthetic
            if (caseDecl.Documentation != null && !caseDecl.Documentation.IsEmpty)
            {
                XmlDocCommentEmitter.EmitDocComment(csWriter, caseDecl);
            }
            else
            {
                csWriter.WriteLine($"/// <summary>");
                csWriter.WriteLine($"/// Creates the '{caseName}' case of {XmlDocCommentEmitter.XmlEscape(enumTypeName)}.");
                csWriter.WriteLine($"/// </summary>");
            }
            if (keepValues != null)
                csWriter.WriteLine("/// <remarks>Swift supplies the default of every associated value this overload omits.</remarks>");

            // Mirror Swift @available on the case onto the C# factory method —
            // matches SimpleEnum's per-case emission. Without this, deprecated /
            // platform-restricted enum cases lower to factory methods
            // with no [Obsolete] / [SupportedOSPlatform] guard.
            AvailabilityAttributeEmitter.EmitAvailabilityAttributes(
                csWriter, caseDecl, parentDecl: enumDecl, emitObsolete: true);

            // Side-effect-free handler for BOTH the compile-marker pre-scan here and the per-payload
            // report walk below. Built with a null composition collector and CurrentModuleName so it
            // resolves cross-module proxy qualification (matching the projection sites) without recording
            // any dependency or composition.
            var consumeDegradeHandler = new ExistentialHandler(typeDatabase) { CurrentModuleName = moduleDecl.Name };
            // Compile-time signal for a CONSUME-degraded enum payload: if any associated value carries an
            // existential whose {Protocol}Proxy (its EveryProtocol reverse-dispatch conformance) was
            // suppressed, a C#-authored conformer handed to this factory silently never fires from Swift.
            // Mark the factory with the warning-level SB0008 [Obsolete] so the decline is visible in-source,
            // not only in the skip report. Warning, not error: the factory still round-trips a Swift-vended
            // payload. Skipped when the case is already unconditionally deprecated ([Obsolete] is
            // AllowMultiple=false and the deprecation attribute subsumes the signal) — the per-payload report
            // rows below still record the degrade in either case. Emitted after the availability attributes
            // so the attribute list stays grouped ahead of the signature.
            bool anyConsumeDegraded = parameters.Any(p =>
                SuppressedProxyTypeSpecWalk.CollectSuppressedProxyNames(p.typeSpec, consumeDegradeHandler, emissionCtx).Any());
            if (anyConsumeDegraded && AvailabilityAttributeEmitter.GetDeprecationMessage(caseDecl) == null)
                WrapperEmitter.EmitConsumeDegradedWarning(csWriter);

            var parameterString = string.Join(", ", parameters.Select((p, i) =>
                inlineDefaults[i] is { } inlineDefault ? $"{p.publicType} {p.name} = {inlineDefault}" : $"{p.publicType} {p.name}"));
            // The factory's parameters are named from the case's own associated-value labels, and
            // every local the body declares lands in the same scope as them. Minting the locals
            // through one scope seeded with those names moves a generated local aside when a label
            // is spelled like it; nothing moves when nothing collides.
            var bodyScope = new SyntheticNameScope(parameters.Select(p => p.name));
            var resultVarName = bodyScope.Mint("result");
            // The marshalling plan of a projected associated value names its scratch locals by
            // suffixing that value's own label, so a sibling label spelled like one of them already
            // occupies the identifier. Resolving each label against its siblings gives the base
            // those locals are derived from; it differs from the label only when a sibling shadows
            // one, and then the body binds it to the parameter with a ref alias.
            var labelNames = parameters.Select(p => NameProvider.StripVerbatimPrefix(p.name)).ToList();
            csWriter.WriteLine($"public static unsafe {enumTypeName} {capitalizedName}({parameterString})");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(
                csWriter,
                WrapperEmitterHelpers.MergeAvailabilityFromAncestors(caseDecl.AvailabilityAnnotations, enumDecl),
                $"{enumDecl.Name}.{capitalizedName}");
            csWriter.WriteLine($"var {resultVarName} = new {enumTypeName}(default(global::System.ValueTuple));");

            // (useCdeclWrapper computed above, before any emission, for the Defect A fail-closed guard.)

            // Emit conversions for parameters that differ between public and internal types
            var typeConversionHandler = new TypeConversionHandler(typeDatabase);
            var projectedArgs = new Dictionary<int, MarshalPlan>();
            // Track tuple params with per-element conversion (maps param index → converted tuple expression)
            var tuplePInvokeExprs = new Dictionary<int, string>();
            // Wrappers whose native pointers the case constructor's arguments read (GetPInvokeArgument):
            // held until the call has returned, as the existential arguments are.
            var heldOwners = new List<string>();
            for (int i = 0; i < parameters.Count; i++)
            {
                var (type, publicType, name, typeSpec) = parameters[i];
                // Persist the per-member CONSUME degrade for any suppressed EveryProtocol proxy in this
                // associated value. Each payload marshalling arm below — the scalar existential container,
                // the bound-generic [any P]/Optional<any P> projection, and the per-element tuple
                // projections — silently DROPS the C#-conformer `static __v => new {Proxy}(__v)` wrap
                // fallback when the proxy was suppressed, leaving the decline unrecorded. Re-query the
                // suppression predicate at the TypeSpec level (NOT via a fresh projection: projecting a
                // Foundation.Data payload would record an Apple-supplement dependency and change emission),
                // and record one classified KnownLimitation row per distinct suppressed proxy, attributed
                // to the (enum, case) member. Pure read: emits no C#, so the body stays byte-identical.
                foreach (var suppressedProxy in SuppressedProxyTypeSpecWalk.CollectSuppressedProxyNames(
                    typeSpec, consumeDegradeHandler, emissionCtx))
                {
                    SuppressedProxyReporting.Record(BindingItemKind.Method, caseName, enumDecl,
                        SuppressedProxyReporting.Site.ConsumeDegraded, suppressedProxy);
                }
                // Strip @ verbatim prefix for compound variable names (e.g., @in → in).
                // The @ prefix is valid at the START of a C# identifier but invalid mid-identifier.
                // Compound names like __{bareName} produce @__in (valid), not __@in (invalid).
                var bareName = NameProvider.StripVerbatimPrefix(name);
                if (typeConversionHandler.IsSwiftString(typeSpec))
                {
                    if (useCdeclWrapper)
                    {
                        // @_cdecl: encode string to UTF-8 bytes, pass pointer + length
                        csWriter.WriteLine($"var __{bareName}Utf8 = global::System.Text.Encoding.UTF8.GetBytes({name});");
                    }
                    else
                    {
                        csWriter.WriteLine($"using var __{bareName} = new SwiftString({name});");
                    }
                }
                else if (typeSpec is NamedTypeSpec dataSpec && dataSpec.Name == "Foundation.Data")
                {
                    // Enum-case construction maps Foundation.Data straight to byte[] (public
                    // signature) and builds the Swift.Foundation.Data here, bypassing the
                    // projection path that records the supplement reference. Record it so a
                    // module whose ONLY Foundation.Data use is an enum payload still emits the
                    // SwiftBindings.Apple PackageReference; otherwise the generated factory
                    // references Swift.Foundation.Data with no project ref and the binding's
                    // own C# verify build fails on the missing namespace.
                    AppleSupplementReferences.Record("Foundation.Data", "EnumHandler.CaseConstruction:FoundationData");
                    csWriter.WriteLine($"var __{bareName} = Swift.Foundation.Data.FromByteArray({name});");
                }
                else if (typeSpec is NamedTypeSpec dateSpec && dateSpec.Name == "Foundation.Date")
                {
                    csWriter.WriteLine($"var __{bareName} = ({name} - {DateProjection.SwiftEpoch}).TotalSeconds;");
                }
                else if (typeSpec is TupleTypeSpec tupleSpec && publicType != type)
                {
                    // Tuple with projected elements — emit per-element conversion.
                    // Build a converted tuple expression for the P/Invoke call.
                    var genericContext = enumDecl.IsGeneric
                        ? BuildGenericContextFromEnumParams(enumDecl.GenericParameters)
                        : GenericContext.Empty;
                    // Emit per-element marshalling from public types → ABI types.
                    // The public signature uses factory-projected types (string, int?, etc.)
                    // but the P/Invoke tuple uses lowered types (IntPtr, nint, etc.).
                    // We marshal each element from public → ABI, then use GetPInvokeArgument
                    // to get the correct lowered expression for the tuple P/Invoke call.
                    var factory = new TypeProjectionFactory();
                    var elementExprs = new List<string>();
                    for (int j = 0; j < tupleSpec.Elements.Count; j++)
                    {
                        var element = tupleSpec.Elements[j];
                        var elementAccess = !string.IsNullOrEmpty(element.TypeLabel)
                            ? $"{name}.{element.TypeLabel}"
                            : $"{name}.Item{j + 1}";

                        var proj = factory.Project(element, new ProjectionContext
                        {
                            TypeDatabase = typeDatabase, IsParameter = true, GenericContext = genericContext,
                            // Module name qualifies an existential element whose protocol lives in a
                            // sibling module — without it the emitted interface and proxy names are bare
                            // and unresolvable in the consuming assembly.
                            CurrentModuleName = moduleDecl.Name,
                            // CONSUME gate: thread EmissionContext so a suppressed existential-element proxy
                            // drops its `static __v => new {Proxy}(__v)` wrap fallback (else the bound-generic
                            // tuple projection emits a reference to the unemitted proxy).
                            EmissionContext = emissionCtx
                        });
                        if (proj is StringProjection)
                        {
                            // String: public is `string`, P/Invoke tuple element is IntPtr.
                            // Convert string → SwiftString, then extract IntPtr handle.
                            var elemVarName = $"__{bareName}_e{j}";
                            csWriter.WriteLine($"using var {elemVarName} = new SwiftString({elementAccess});");
                            elementExprs.Add(GetPInvokeArgument(elemVarName, element, typeDatabase, emissionCtx, moduleDecl, heldOwners));
                        }
                        else if (proj is DataProjection)
                        {
                            // Data: convert byte[] → Swift.Foundation.Data for P/Invoke tuple element.
                            var elemVarName = $"__{bareName}_e{j}";
                            csWriter.WriteLine($"var {elemVarName} = Swift.Foundation.Data.FromByteArray({elementAccess});");
                            elementExprs.Add(elemVarName);
                        }
                        else if (proj is DateProjection)
                        {
                            // Date: convert DateTimeOffset → double (seconds since 2001 epoch).
                            var elemVarName = $"__{bareName}_e{j}";
                            csWriter.WriteLine($"var {elemVarName} = ({elementAccess} - {DateProjection.SwiftEpoch}).TotalSeconds;");
                            elementExprs.Add(elemVarName);
                        }
                        else if (proj is NativeRemappedProjection nrp)
                        {
                            // NativeRemapped (URL, etc.): factory creates wrapper, but P/Invoke tuple
                            // element is IntPtr. Use factory setup, then extract IntPtr from the wrapper.
                            var elemVarName = $"__{bareName}_e{j}";
                            csWriter.WriteLine($"var {elemVarName} = {elementAccess};");
                            var elemPlan = nrp.GetParameterPlan(elemVarName);
                            MarshalPlanRenderer.RenderStatements(csWriter, elemPlan.SetupStatements);
                            // For non-frozen NativeRemapped (URL): plan gives "{name}Swift.Payload" (SwiftSafeHandle).
                            // Need to add .DangerousGetHandle() for IntPtr.
                            var pinvokeExpr = elemPlan.PInvokeExpression;
                            if (pinvokeExpr.EndsWith(".Payload"))
                                pinvokeExpr += ".DangerousGetHandle()";
                            elementExprs.Add(pinvokeExpr);
                        }
                        else if (proj is OptionalProjection or ArrayProjection or DictionaryProjection
                            or SetProjection or ExistentialProjection)
                        {
                            // These projections produce PInvokeExpression that already matches
                            // the tuple P/Invoke type (IntPtr for Optional/Array/Dict, ExistentialContainer for existentials).
                            var elemVarName = $"__{bareName}_e{j}";
                            csWriter.WriteLine($"var {elemVarName} = {elementAccess};");
                            var elemPlan = proj.GetParameterPlan(elemVarName);

                            // @_cdecl wrapper: collection and non-reference optional tuple elements
                            // pass pointer via UnsafeRawPointer. Use shared helper to skip
                            // PayloadBuffer and emit DangerousGetHandle instead.
                            if (useCdeclWrapper && CdeclMarshallingHelper.NeedsCdeclPointerOverride(proj))
                            {
                                CdeclMarshallingHelper.RenderWithHandleOverride(csWriter, elemPlan, elemVarName);
                                elementExprs.Add(NameProvider.GetBoundGenericBufferName(elemVarName));
                            }
                            else
                            {
                                MarshalPlanRenderer.RenderStatements(csWriter, elemPlan.SetupStatements);
                                elementExprs.Add(elemPlan.PInvokeExpression);
                            }
                        }
                        else
                        {
                            // No projection or unsupported — use direct P/Invoke argument lowering
                            elementExprs.Add(GetPInvokeArgument(elementAccess, element, typeDatabase, emissionCtx, moduleDecl, heldOwners));
                        }
                    }
                    tuplePInvokeExprs[i] = $"({string.Join(", ", elementExprs)})";
                }
                else if (publicType != type && typeSpec is NamedTypeSpec ns && ns.ContainsGenericParameters)
                {
                    // Bound generic with factory projection — emit conversion via MarshalPlan
                    var genericContext = enumDecl.IsGeneric
                        ? BuildGenericContextFromEnumParams(enumDecl.GenericParameters)
                        : GenericContext.Empty;
                    var projection = new TypeProjectionFactory().Project(typeSpec, new ProjectionContext
                    {
                        TypeDatabase = typeDatabase, IsParameter = true, GenericContext = genericContext,
                        // Module name qualifies an existential element whose protocol lives in a sibling
                        // module ([any Foo] / Optional<any Foo>), so the emitted proxy construction names
                        // the class the dependency's binding actually defines.
                        CurrentModuleName = moduleDecl.Name,
                        // CONSUME gate: thread EmissionContext so a suppressed existential proxy in the
                        // bound-generic payload (e.g. [any Foo] / Optional<any Foo>) drops its wrap fallback.
                        EmissionContext = emissionCtx
                    });
                    if (projection != null)
                    {
                        // Marshal under the resolved base rather than the label itself. A ref alias
                        // — not a copy — so the plan reads the very storage the caller passed. Only
                        // a label a sibling shadows moves, so a case whose labels do not collide
                        // emits no alias and marshals exactly as before.
                        var planBase = NameProvider.ResolveMarshallingBaseName(name, labelNames);
                        if (!string.Equals(planBase, name, StringComparison.Ordinal))
                        {
                            planBase = bodyScope.Mint(planBase);
                            csWriter.WriteLine($"ref var {planBase} = ref {name};");
                        }

                        var plan = projection.GetParameterPlan(planBase);
                        // An optional object or payload argument crosses as the pointer its wrapper
                        // owns: held until the case constructor returns, as GetPInvokeArgument's are.
                        if (LiveHandleExpressions.PassesBorrowedObjectPointer(projection))
                            heldOwners.Add(name);

                        // @_cdecl wrapper: collections and non-reference optionals pass pointer
                        // via UnsafeRawPointer. Use shared helper to skip PayloadBuffer and
                        // emit DangerousGetHandle instead.
                        if (useCdeclWrapper && CdeclMarshallingHelper.NeedsCdeclPointerOverride(projection))
                        {
                            CdeclMarshallingHelper.RenderWithHandleOverride(csWriter, plan, planBase);
                            projectedArgs[i] = plan;
                        }
                        else
                        {
                            MarshalPlanRenderer.RenderStatements(csWriter, plan.SetupStatements);
                            projectedArgs[i] = plan;
                        }
                    }
                }
            }

            string? cdeclSymbol = null;
            if (useCdeclWrapper)
            {
                var enumSwiftName = enumDecl.SwiftTypeName?.Name ?? enumDecl.Name;
                cdeclSymbol = EnumCaseWrapperEmitter.GetCaseFactorySymbolName(
                    moduleDecl.Name, enumSwiftName, caseName, EnumCaseWrapperEmitter.GetCaseSymbolIdentity(enumDecl, caseDecl));

                // Create a minimal MethodEnvironment for GetCdeclParamMapping
                var dummyMethod = new MethodDecl
                {
                    Name = caseName,
                    MangledName = caseDecl.MangledName,
                    MethodType = MethodType.Static,
                    IsConstructor = false,
                    CSSignature = new List<ArgumentDecl>(),
                    GenericParameters = new List<GenericArgumentDecl>(),
                    ParentDecl = enumDecl,
                    ModuleDecl = moduleDecl,
                    Throws = false,
                    IsAsync = false,
                    IsSynthesizedAccessor = false
                };
                var wrapperEnv = new MethodEnvironment(dummyMethod, typeDatabase);

                EnumCaseWrapperEmitter.EmitSwiftCaseFactoryWrapper(
                    swiftWriter!, enumDecl, caseDecl, cdeclSymbol, wrapperEnv, emissionCtx);
            }

            // Pre-scan for existential params: declare heap pointers (and, for owning EC1
            // candidates, the owns-bit) before the try so they're accessible in finally for
            // cleanup (same pattern as WrapperEmitter). The owning condition must match the
            // marshalling loop's GetOrCreate gate exactly so the owns-bit only exists when a
            // value conformer may have been boxed at +1.
            var existentialHeaps = new List<(string HeapName, string? OwnsVar, int WitnessTableCount, string? KeepAliveVar)>();
            if (useCdeclWrapper)
            {
                var preScanHandler = new ExistentialHandler(typeDatabase);
                for (int i = 0; i < parameters.Count; i++)
                {
                    var (_, _, name, typeSpec) = parameters[i];
                    var bareName = NameProvider.StripVerbatimPrefix(name);
                    if (preScanHandler.IsExistential(typeSpec))
                    {
                        var protocolList = preScanHandler.ToProtocolListTypeSpec(typeSpec);
                        if (protocolList != null)
                        {
                            var heapName = bodyScope.Mint($"{bareName}Heap");
                            var containerType = preScanHandler.GetCSharpExistentialType(protocolList);
                            bool hasTypeRecords = preScanHandler.AllProtocolsHaveTypeRecords(protocolList);
                            // A zero-witness existential (bare Any, `any Sendable`) is boxed by
                            // ExistentialContainer0.Box, which always yields an owned +1 container.
                            bool zeroWitness = ExistentialHandler.IsZeroWitnessExistential(protocolList, typeDatabase);
                            bool owningCandidate =
                                !zeroWitness &&
                                hasTypeRecords &&
                                containerType == "Swift.Runtime.ExistentialContainer1" &&
                                !preScanHandler.TryGetWellKnownProtocolType(protocolList, out _);
                            string? ownsVar = owningCandidate || zeroWitness ? bodyScope.Mint($"{bareName}Owns") : null;
                            // Change 4 (B2): an auto-wrapped proxy is registered WEAKLY now, so
                            // nothing strong roots it across the native call. Capture it here and
                            // GC.KeepAlive it in the finally so the proxy (and its construction-time
                            // R0) survives until the @_cdecl factory has consumed the container.
                            //  - EC1 owning candidate: capture the (possibly auto-wrapped) proxy via the
                            //    GetOrCreate out-keepAlive into a dedicated `object?` local.
                            //  - EC2+/well-known borrowed proxy (records present, not owning): the param
                            //    itself IS the proxy (no auto-wrap), so pin the param directly — no backing
                            //    local. (Unknown protocols with no records pass a raw blittable container
                            //    with no R0 to protect, so no pin.)
                            //  - Zero-witness: Box copies the value into the container, so there is no
                            //    managed peer whose lifetime the native call depends on.
                            string? keepAliveVar =
                                owningCandidate ? bodyScope.Mint($"{bareName}KeepAlive")
                                : hasTypeRecords && !zeroWitness ? name
                                : null;
                            // The destroy runs with the container's layout metadata, and marker protocols
                            // contribute no witness table to that layout.
                            existentialHeaps.Add((heapName, ownsVar, ExistentialHandler.GetNonMarkerProtocols(protocolList, typeDatabase).Count, keepAliveVar));
                            csWriter.WriteLine($"void* {heapName} = null;");
                            if (ownsVar != null)
                                csWriter.WriteLine($"bool {ownsVar} = false;");
                            if (owningCandidate)
                                csWriter.WriteLine($"object? {bodyScope.Mint($"{bareName}KeepAlive")} = null;");
                        }
                    }
                }
            }

            bool hasExistentialHeap = existentialHeaps.Count > 0;
            if (hasExistentialHeap)
            {
                csWriter.WriteLine("try");
                csWriter.WriteLine("{");
                csWriter.Indent++;
            }

            // @_cdecl wrappers need additional setup for existential and tuple params:
            // - Strings: handled above (UTF-8 encoding), no extra setup needed
            // - Existentials: extract container into local, heap-allocate for pass-by-pointer (UnsafeRawPointer in Swift)
            int existentialIndex = 0;
            if (useCdeclWrapper)
            {
                // Thread CurrentModuleName so the container-construction body qualifies a
                // cross-module sibling protocol as `NetKit.IParameterEncoding` in the emitted
                // `GetOrCreate<...>` type argument (below). Without it the factory BODY emits a bare
                // `GetOrCreate<IParameterEncoding>` in the consuming module's namespace — CS0246,
                // the same failure the public-signature qualification prevents.
                var existentialHandler = new ExistentialHandler(typeDatabase) { CurrentModuleName = moduleDecl.Name };
                for (int i = 0; i < parameters.Count; i++)
                {
                    var (_, _, name, typeSpec) = parameters[i];
                    var bareName = NameProvider.StripVerbatimPrefix(name);
                    if (existentialHandler.IsExistential(typeSpec))
                    {
                        var protocolList = existentialHandler.ToProtocolListTypeSpec(typeSpec);
                        if (protocolList != null)
                        {
                            var containerType = existentialHandler.GetCSharpExistentialType(protocolList);
                            bool boxesZeroWitness = ExistentialHandler.IsZeroWitnessExistential(protocolList, typeDatabase);
                            if (boxesZeroWitness)
                            {
                                // Zero-witness existential (bare Any, `any Sendable`): the public type is
                                // `object`, boxed into an owned ExistentialContainer0 — the same arm a
                                // method parameter of that type takes.
                                csWriter.WriteLine($"var {bodyScope.Mint($"{bareName}Container")} = Swift.Runtime.ExistentialContainer0.Box({name});");
                            }
                            else if (existentialHandler.AllProtocolsHaveTypeRecords(protocolList))
                            {
                                // GetOrCreate only works for single-protocol (EC1) interfaces.
                                if (containerType == "Swift.Runtime.ExistentialContainer1" && !existentialHandler.TryGetWellKnownProtocolType(protocolList, out _))
                                {
                                    var publicType = existentialHandler.GetPublicExistentialType(protocolList);
                                    // Auto-wrap fallback only when a proxy class is actually emitted
                                    // (skips Swift stdlib protocols like Encodable that project to "object").
                                    string? proxyClassName = null;
                                    if (publicType != "object" &&
                                        existentialHandler.TryGetFilteredProxyClassName(protocolList, out var filteredProxy))
                                    {
                                        var qualifiedProxy = existentialHandler.QualifyProxyClassName(filteredProxy, protocolList);
                                        // CONSUME gate: drop the wrap fallback when the proxy class is not
                                        // present in the output — name-suppressed (EveryProtocol conformance
                                        // not emitted) OR structurally never emitted (a Self/AT protocol,
                                        // reachable here as a CONSTRAINED `any P<X>` whose public type stays
                                        // the generic interface, not `object`). The case factory keeps
                                        // working for Swift-vended conformers. Replaces the retired
                                        // generate-then-strip wrap-fallback downgrade post-pass.
                                        if (!existentialHandler.IsProxyNameSuppressed(filteredProxy, qualifiedProxy, emissionCtx) &&
                                            !existentialHandler.IsProxyStructurallyNeverEmitted(protocolList))
                                            proxyClassName = qualifiedProxy;
                                    }
                                    // Thread the runtime owns-bit so the finally can run
                                    // the existential value-witness destroy only when a value
                                    // conformer was boxed at +1 (borrowed proxy/class containers
                                    // report owns=false and must not be over-released).
                                    var expr = proxyClassName != null
                                        ? $"Swift.Runtime.ExistentialContainerFactory.GetOrCreate<{publicType}>({name}, static __v => new {proxyClassName}(__v), out {bodyScope.Mint($"{bareName}Owns")}, out {bodyScope.Mint($"{bareName}KeepAlive")})"
                                        : $"Swift.Runtime.ExistentialContainerFactory.GetOrCreate<{publicType}>({name}, out {bodyScope.Mint($"{bareName}Owns")}, out {bodyScope.Mint($"{bareName}KeepAlive")})";
                                    csWriter.WriteLine($"var {bodyScope.Mint($"{bareName}Container")} = {expr};");
                                }
                                else
                                    csWriter.WriteLine($"var {bodyScope.Mint($"{bareName}Container")} = ((Swift.Runtime.ISwiftExistentialConvertible<{containerType}>){name}).GetExistentialContainer();");
                            }
                            else
                            {
                                // Unknown protocol: container is already the right type
                                csWriter.WriteLine($"var {bodyScope.Mint($"{bareName}Container")} = {name};");
                            }
                            // Heap-allocate the container to avoid NativeAOT stack reuse issues
                            // (same fix as WrapperEmitter.EmitExistentialContainerMarshalling)
                            var heapInfo = existentialHeaps[existentialIndex++];
                            var heapName = heapInfo.HeapName;
                            csWriter.WriteLine($"{heapName} = NativeMemory.Alloc((nuint)Unsafe.SizeOf<{containerType}>());");
                            csWriter.WriteLine($"Unsafe.Copy({heapName}, ref {bodyScope.Mint($"{bareName}Container")});");
                            // The heap now holds the boxed +1; the finally releases it after the call.
                            if (boxesZeroWitness)
                                csWriter.WriteLine($"{heapInfo.OwnsVar} = true;");
                        }
                    }
                    else if (typeSpec is TupleTypeSpec)
                    {
                        // @_cdecl: tuples are passed as UnsafeRawPointer in Swift.
                        // Store the tuple value in a local so we can take its address.
                        // Tuples with projected elements (string, existential, container) are
                        // gated out by ShouldEmitCaseFactoryWrapper → IsTupleElementAbiCompatible,
                        // so only ABI-identical tuples (primitives, frozen structs, etc.) reach here.
                        csWriter.WriteLine($"var {bodyScope.Mint($"{bareName}Tuple")} = {name};");
                    }
                }
            }

            // Swift enum case constructors use indirect return - allocate buffer and pass it.
            // Use the type-metadata-accessor argument list (which includes PWTs for any
            // protocol-constrained generic params) since this calls the metadata accessor
            // PInvoke that carries both metadata and witness-table arguments.
            var getMetadataCall = pinvokeHelperContext != null
                ? $"{pinvokeHelperContext.HelperClassName}.PInvoke_getMetadata(TypeMetadataRequest.Complete, {string.Join(", ", pinvokeHelperContext.GetTypeMetadataAccessorArgumentList())})"
                : "PInvoke_getMetadata()";
            var metadataVarName = bodyScope.Mint("metadata");
            var bufferVarName = bodyScope.Mint("buffer");
            csWriter.WriteLine($"var {metadataVarName} = {getMetadataCall};");
            csWriter.WriteLine($"IntPtr {bufferVarName} = (IntPtr)NativeMemory.Alloc({metadataVarName}.Size);");

            var indirectResultVarName = bodyScope.Mint("indirectResult");
            if (!useCdeclWrapper)
            {
                csWriter.WriteLine($"var {indirectResultVarName} = new SwiftIndirectResult((void*){bufferVarName});");
            }

            // Build the P/Invoke call with arguments
            // For @_cdecl wrappers: associated value args first, resultPtr (buffer) last
            // For direct P/Invoke: indirectResult first, then associated value args
            var argList = new List<string>();
            if (!useCdeclWrapper)
            {
                argList.Add(indirectResultVarName);
            }

            var enumGenericParamsForArgs = enumDecl.IsGeneric ? enumDecl.GenericParameters : null;
            for (int i = 0; i < parameters.Count; i++)
            {
                var (type, _, name, typeSpec) = parameters[i];
                var bareName = NameProvider.StripVerbatimPrefix(name);
                // Recognize generic-T params via the same helper used by GetCSharpTypeNameForEnumCase
                // so Apple-shape sugared names ("SignedType") take this path. Otherwise the
                // factory body falls through to GetPInvokeArgument and produces
                // ".Payload.DangerousGetHandle()" on a bare TSignedType, which doesn't compile.
                if (typeSpec is NamedTypeSpec genericParamType &&
                    TryGetGenericTypeParameterName(genericParamType.Name, out _, enumGenericParamsForArgs))
                {
                    var swiftMetadataName = bodyScope.Mint($"{bareName}Metadata");
                    var swiftBufferName = bodyScope.Mint($"{bareName}SwiftBuffer");
                    var swiftSpanName = bodyScope.Mint($"{bareName}SwiftSpan");
                    csWriter.WriteLine($"var {swiftMetadataName} = TypeMetadata.GetTypeMetadataOrThrow<{type}>();");
                    csWriter.WriteLine($"byte* {swiftBufferName} = stackalloc byte[(int){swiftMetadataName}.Size];");
                    csWriter.WriteLine($"var {swiftSpanName} = new Span<byte>({swiftBufferName}, (int){swiftMetadataName}.Size);");
                    csWriter.WriteLine($"SwiftMarshal.MarshalToSwift({name}, ref {swiftSpanName});");
                    argList.Add($"(IntPtr){swiftBufferName}");
                }
                else if (projectedArgs.TryGetValue(i, out var projPlan))
                {
                    argList.Add(projPlan.PInvokeExpression);
                }
                else if (useCdeclWrapper && typeSpec is TupleTypeSpec)
                {
                    // @_cdecl: pass tuple by pointer (matches Swift's UnsafeRawPointer param)
                    argList.Add($"(IntPtr)(&{bodyScope.Mint($"{bareName}Tuple")})");
                }
                else if (tuplePInvokeExprs.TryGetValue(i, out var tupleExpr))
                {
                    argList.Add(tupleExpr);
                }
                else if (useCdeclWrapper && typeConversionHandler.IsSwiftString(typeSpec))
                {
                    // @_cdecl: pass UTF-8 pointer + length (wrapped in fixed block below)
                    argList.Add($"(IntPtr)__{bareName}Ptr");
                    argList.Add($"__{bareName}Utf8.Length");
                }
                else if (useCdeclWrapper && new ExistentialHandler(typeDatabase).IsExistential(typeSpec))
                {
                    // @_cdecl: pass heap-allocated pointer to container (matches Swift's UnsafeRawPointer param)
                    argList.Add($"(IntPtr){bodyScope.Mint($"{bareName}Heap")}");
                }
                else if (useCdeclWrapper && IsCustomFrozenStructParam(typeSpec, typeDatabase))
                {
                    // @_cdecl: custom frozen structs are passed as UnsafeRawPointer on the Swift side.
                    // Marshal to a stack buffer and pass the pointer. This is required because
                    // C calling convention passes float/double struct fields in FPR, but
                    // UnsafeRawPointer expects a pointer in GPR — ABI mismatch.
                    var frozenMetadataName = bodyScope.Mint($"{bareName}Metadata");
                    var frozenBufferName = bodyScope.Mint($"{bareName}Buffer");
                    var frozenSpanName = bodyScope.Mint($"{bareName}Span");
                    csWriter.WriteLine($"var {frozenMetadataName} = TypeMetadata.GetTypeMetadataOrThrow<{type}>();");
                    csWriter.WriteLine($"byte* {frozenBufferName} = stackalloc byte[(int){frozenMetadataName}.Size];");
                    csWriter.WriteLine($"var {frozenSpanName} = new Span<byte>({frozenBufferName}, (int){frozenMetadataName}.Size);");
                    csWriter.WriteLine($"SwiftMarshal.MarshalToSwift({name}, ref {frozenSpanName});");
                    argList.Add($"(IntPtr){frozenBufferName}");
                }
                else
                {
                    var isConvertedToLocal = typeConversionHandler.IsSwiftString(typeSpec) ||
                        (typeSpec is NamedTypeSpec ds && ds.Name == "Foundation.Data") ||
                        (typeSpec is NamedTypeSpec dts && dts.Name == "Foundation.Date");
                    var argName = isConvertedToLocal ? $"__{bareName}" : name;
                    argList.Add(GetPInvokeArgument(argName, typeSpec, typeDatabase, emissionCtx, moduleDecl, heldOwners));
                }
            }

            if (useCdeclWrapper)
            {
                argList.Add(bufferVarName); // resultPtr as last arg for @_cdecl
            }

            var invokeArgList = string.Join(", ", argList);

            // Collect string params that need fixed blocks for UTF-8 byte pinning
            var stringFixedParams = new List<string>();
            if (useCdeclWrapper)
            {
                for (int i = 0; i < parameters.Count; i++)
                {
                    var (_, _, name, typeSpec) = parameters[i];
                    if (typeConversionHandler.IsSwiftString(typeSpec))
                        stringFixedParams.Add(NameProvider.StripVerbatimPrefix(name));
                }
            }

            // Wrap P/Invoke call in fixed blocks for string UTF-8 byte arrays
            if (stringFixedParams.Count > 0)
            {
                csWriter.WriteLine("unsafe {");
                csWriter.Indent++;
                foreach (var bareName in stringFixedParams)
                {
                    csWriter.WriteLine($"fixed (byte* __{bareName}Ptr = __{bareName}Utf8) {{");
                    csWriter.Indent++;
                }
            }

            if (pinvokeHelperContext != null)
            {
                var metadataArgs = string.Join(", ", pinvokeHelperContext.GetMetadataArgumentList());
                invokeArgList = string.IsNullOrEmpty(invokeArgList) ? metadataArgs : $"{invokeArgList}, {metadataArgs}";
                csWriter.WriteLine($"{pinvokeHelperContext.HelperClassName}.{pInvokeName}({invokeArgList});");
            }
            else
            {
                csWriter.WriteLine($"{pInvokeName}({invokeArgList});");
            }
            LiveHandleExpressions.WriteArgumentKeepAlives(csWriter, heldOwners);

            // Close fixed blocks
            if (stringFixedParams.Count > 0)
            {
                for (int i = 0; i < stringFixedParams.Count; i++)
                {
                    csWriter.Indent--;
                    csWriter.WriteLine("}");
                }
                csWriter.Indent--;
                csWriter.WriteLine("}");
            }

            csWriter.WriteLine($"{resultVarName}._payload = new SwiftSafeHandle<{enumTypeName}>({bufferVarName});");
            csWriter.WriteLine($"return {resultVarName};");

            // Close try/finally for existential heap cleanup
            if (hasExistentialHeap)
            {
                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine("finally");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                foreach (var (heapName, ownsVar, witnessCount, keepAliveVar) in existentialHeaps)
                {
                    // Route through the centralized helper — it null-checks the heap,
                    // runs the existential value-witness destroy only when owns==true (the
                    // enum-case factory borrows the @in_guaranteed buffer like every other
                    // existential-param site), and frees the buffer.
                    csWriter.WriteLine($"Swift.Runtime.ExistentialContainerFactory.DestroyAndFreeExistential({heapName}, {witnessCount}, {ownsVar ?? "false"});");
                    // Change 4 (B2): pin the borrowed proxy until the native consumer is done.
                    if (keepAliveVar != null)
                        csWriter.WriteLine($"global::System.GC.KeepAlive({keepAliveVar});");
                }
                csWriter.Indent--;
                csWriter.WriteLine("}");
            }

            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();

            // A payload-case factory surfaces native-int associated values as nint/nuint (the
            // ABI-accurate Swift.Int/Swift.UInt projection). C# callers idiomatically pass a plain
            // int/uint, so emit an additive convenience forwarder that narrows those params and
            // delegates to the primary factory. The (nint)/(nuint) casts force binding to the
            // native-int factory — a bare call would re-bind to this forwarder and recurse. Every
            // other native-int API gets this overload from NativeIntOverloadEmitter, but the
            // enum-case factory bypasses it (that runs only through the IMethodPostProcessor method
            // path), so without this the int overload is missing here. Skipped for CONSUME-degraded
            // or deprecated cases so the convenience surface never rides an [Obsolete] the primary
            // factory already carries, and skipped when nothing narrows (no net-new overload).
            if (!anyConsumeDegraded && AvailabilityAttributeEmitter.GetDeprecationMessage(caseDecl) == null)
            {
                var narrowedParams = new List<string>();
                var forwardArgs = new List<string>();
                bool anyNarrowed = false;
                foreach (var (_, publicType, name, _) in parameters)
                {
                    var narrowed = NativeIntOverloadEmitter.NarrowNativeIntType(publicType);
                    if (narrowed != publicType)
                    {
                        anyNarrowed = true;
                        narrowedParams.Add($"{narrowed} {name}");
                        // Explicit cast back to the native-int type steers overload resolution to
                        // the primary factory instead of recursively selecting this forwarder.
                        forwardArgs.Add($"({publicType}){name}");
                    }
                    else
                    {
                        narrowedParams.Add($"{publicType} {name}");
                        forwardArgs.Add(name);
                    }
                }
                if (anyNarrowed)
                {
                    AvailabilityAttributeEmitter.EmitAvailabilityAttributes(
                        csWriter, caseDecl, parentDecl: enumDecl, emitObsolete: true);
                    csWriter.WriteLine(
                        $"public static {enumTypeName} {capitalizedName}({string.Join(", ", narrowedParams)}) => {capitalizedName}({string.Join(", ", forwardArgs)});");
                    csWriter.WriteLine();
                }
            }

            // P/Invoke declaration
            if (useCdeclWrapper)
            {
                // @_cdecl wrapper: C calling convention, associated value params + IntPtr resultPtr
                // Types must match the Swift wrapper ABI from GetCdeclParamMapping:
                // - Strings: IntPtr + int (UTF-8 pointer + length, NativeAOT-safe)
                // - Existentials: IntPtr (pointer to ExistentialContainer, matches Unsafe.AsPointer at call site)
                // - Everything else: same as legacy GetPInvokeType
                var pInvokeParams = new List<string>();
                // The extern's own parameter list mixes the case's associated-value names with names
                // this emitter appends — the per-string pair and the trailing result pointer. They all
                // share one declaration scope, and a duplicate there is a declaration error that stops
                // the whole compilation from binding any method body. Minting the appended names
                // against the associated-value names keeps them apart; P/Invoke binding is positional,
                // so a moved extern parameter name changes nothing about the call.
                var pInvokeScope = new SyntheticNameScope(parameters.Select(p => p.name));
                var cdeclExistentialHandler = new ExistentialHandler(typeDatabase);
                for (int i = 0; i < parameters.Count; i++)
                {
                    var (_, _, name, typeSpec) = parameters[i];
                    if (typeConversionHandler.IsSwiftString(typeSpec))
                    {
                        pInvokeParams.Add($"IntPtr {pInvokeScope.MintComposed($"{name}Utf8Ptr")}");
                        pInvokeParams.Add($"nint {pInvokeScope.MintComposed($"{name}Utf8Len")}");
                    }
                    else if (cdeclExistentialHandler.IsExistential(typeSpec))
                    {
                        // Pass as IntPtr — call site uses heap-allocated container pointer
                        pInvokeParams.Add($"IntPtr {name}");
                    }
                    else if (typeSpec is TupleTypeSpec)
                    {
                        // @_cdecl: tuples pass as UnsafeRawPointer in Swift, IntPtr in C#
                        pInvokeParams.Add($"IntPtr {name}");
                    }
                    else if (IsCustomFrozenStructParam(typeSpec, typeDatabase))
                    {
                        // @_cdecl: custom frozen structs pass as UnsafeRawPointer in Swift, IntPtr in C#
                        pInvokeParams.Add($"IntPtr {name}");
                    }
                    else
                    {
                        var pInvokeType = GetPInvokeType(typeSpec, typeDatabase, enumGenericParamsForArgs);
                        var marshalPrefix = MarshallingHelpers.IsBoolType(pInvokeType) ? MarshallingHelpers.BoolPInvokeParamAttribute + " " : "";
                        pInvokeParams.Add($"{marshalPrefix}{pInvokeType} {name}");
                    }
                }
                pInvokeParams.Add($"IntPtr {pInvokeScope.Mint("resultPtr")}"); // Result pointer as last param

                // @_cdecl case factory symbols live in the wrapper library, not the original
                var caseFactoryLibPath = typeDatabase.AsyncLibraryName ?? libPath;

                if (pinvokeHelperContext != null)
                {
                    pinvokeHelperContext.AddDeclaration(new PInvokeDeclaration
                    {
                        LibraryPath = caseFactoryLibPath,
                        EntryPoint = cdeclSymbol!,
                        MethodName = pInvokeName,
                        ReturnType = "void",
                        ParametersString = string.Join(", ", pInvokeParams),
                        IsAsync = false,
                        MetadataParameters = pinvokeHelperContext.GetMetadataParameterDeclarations()
                    });
                }
                else
                {
                    PInvokeEmitHelper.EmitDeclaration(csWriter, new PInvokeEmissionInfo
                    {
                        LibraryPath = caseFactoryLibPath,
                        EntryPoint = cdeclSymbol!,
                        MethodName = pInvokeName,
                        ReturnType = "void",
                        ParametersString = string.Join(", ", pInvokeParams),
                        CallingConvention = PInvokeCallingConvention.Cdecl
                    });
                    csWriter.WriteLine();
                }
            }
            else
            {
                // Direct P/Invoke path with SwiftIndirectResult
                // C5: Use unique name for indirect result param to avoid CS0100 if an associated value
                // is also named "result"
                var indirectResultParamName = new SyntheticNameScope(parameters.Select(p => p.name)).Mint("result");
                var pInvokeParams = new List<string> { $"SwiftIndirectResult {indirectResultParamName}" };
                for (int i = 0; i < parameters.Count; i++)
                {
                    var (_, _, name, typeSpec) = parameters[i];
                    var pInvokeType = GetPInvokeType(typeSpec, typeDatabase, enumGenericParamsForArgs);
                    var marshalPrefix = MarshallingHelpers.IsBoolType(pInvokeType) ? MarshallingHelpers.BoolPInvokeParamAttribute + " " : "";
                    pInvokeParams.Add($"{marshalPrefix}{pInvokeType} {name}");
                }

                if (pinvokeHelperContext != null)
                {
                    pinvokeHelperContext.AddDeclaration(new PInvokeDeclaration
                    {
                        LibraryPath = libPath,
                        EntryPoint = caseDecl.MangledName,
                        MethodName = pInvokeName,
                        ReturnType = "void",
                        ParametersString = string.Join(", ", pInvokeParams),
                        IsAsync = false,
                        MetadataParameters = pinvokeHelperContext.GetMetadataParameterDeclarations(),
                        CallingConvention = PInvokeCallingConvention.Swift,
                        EmissionContext = emissionCtx
                    });
                }
                else
                {
                    PInvokeEmitHelper.EmitDeclaration(csWriter, new PInvokeEmissionInfo
                    {
                        LibraryPath = libPath,
                        EntryPoint = caseDecl.MangledName,
                        MethodName = pInvokeName,
                        ReturnType = "void",
                        ParametersString = string.Join(", ", pInvokeParams),
                        CallingConvention = PInvokeCallingConvention.Swift,
                        EmissionContext = emissionCtx
                    });
                    csWriter.WriteLine();
                }
            }
            return true;
        }

        /// <summary>
        /// Gets the C# type name for an enum case associated value type.
        /// </summary>
        private static string GetCSharpTypeNameForEnumCase(TypeSpec typeSpec, ITypeDatabase typeDatabase, BoundGenericsHandler boundGenericsHandler,
            IReadOnlyList<GenericArgumentDecl>? genericParams = null, ModuleDecl? moduleDecl = null)
        {
            // TryGetGenericTypeParameterName handles τ_X_Y, T+digit, AND multi-character
            // sugared declarator names (e.g. "SignedType" for VerificationResult<SignedType>
            // from Apple framework ABI JSON). It returns false for non-generic-param names,
            // so calling it unconditionally is safe — non-matches fall through to the typedb
            // lookup below. Pre-gating with IsGenericTypeParameter (single-letter shortlist)
            // would re-introduce the regression that hides Apple-shape sugared names from
            // both TryGet emission AND case-factory emission.
            if (typeSpec is NamedTypeSpec genericParamType &&
                TryGetGenericTypeParameterName(genericParamType.Name, out var typeParameterName, genericParams))
            {
                return typeParameterName;
            }

            // Handle existential types (any Protocol) - return ExistentialContainer
            var existentialHandler = new ExistentialHandler(typeDatabase);
            if (existentialHandler.IsExistential(typeSpec))
            {
                var protocolList = existentialHandler.ToProtocolListTypeSpec(typeSpec);
                if (protocolList != null)
                {
                    return existentialHandler.GetCSharpExistentialType(protocolList);
                }
            }

            // Handle protocol list types (protocol composition)
            if (typeSpec is ProtocolListTypeSpec protocolListSpec)
            {
                return existentialHandler.GetCSharpExistentialType(protocolListSpec);
            }

            // Handle bound generics (e.g., Optional<T>, Array<T>)
            // Use TranslateBoundGenericTypeToCSharp (NOT factory) to produce raw ABI type names
            // (e.g., SwiftArray<string>, SwiftOptional<SwiftResult<...>>). The factory produces
            // public types (IReadOnlyList<string>) which don't have .Payload for P/Invoke access.
            if (typeSpec is NamedTypeSpec namedTypeSpec && namedTypeSpec.ContainsGenericParameters)
            {
                var genericContext = genericParams != null
                    ? BuildGenericContextFromEnumParams(genericParams)
                    : GenericContext.Empty;
                return boundGenericsHandler.TranslateBoundGenericTypeToCSharp(typeSpec, genericContext, moduleDecl);
            }

            // Handle tuple types
            if (typeSpec is TupleTypeSpec tupleType)
            {
                var tupleHandler = new TupleHandler(typeDatabase);
                // Use a recursive translator that handles bound generics for each element
                return tupleHandler.GetCSharpTupleType(tupleType, elementTypeSpec =>
                    GetCSharpTypeNameForEnumCase(elementTypeSpec, typeDatabase, boundGenericsHandler, genericParams, moduleDecl));
            }

            // For non-generic types, use the standard lookup
            return typeDatabase.GetTypeRecordOrAnyType(typeSpec).CSharpTypeName.FullyQualifiedName;
        }

        /// <summary>
        /// Gets the public C# type name for an enum case associated value type.
        /// For existentials where all protocols have TypeRecords, returns the interface type (e.g., "IImageProcessing").
        /// For existentials with unknown/unregistered protocols, falls back to the container type (ExistentialContainer{N}).
        /// For tuples, recurses per element.
        /// For everything else, delegates to GetCSharpTypeNameForEnumCase.
        /// </summary>
        private static string GetPublicCSharpTypeNameForEnumCase(TypeSpec typeSpec, ITypeDatabase typeDatabase, BoundGenericsHandler boundGenericsHandler,
            IReadOnlyList<GenericArgumentDecl>? genericParams = null, ModuleDecl? moduleDecl = null)
        {
            // Thread CurrentModuleName so GetPublicExistentialType qualifies a cross-module
            // sibling protocol (e.g. a networking module NetKit's `any ParameterEncoding` referenced from an
            // API-client module's enum case) as `NetKit.IParameterEncoding` rather than the bare
            // `IParameterEncoding` — the bare name is unresolvable in the consuming package
            // and fails CS0246 in the enum-case factory method / TryGet out-param signatures.
            var existentialHandler = new ExistentialHandler(typeDatabase) { CurrentModuleName = moduleDecl?.Name };
            var typeConversionHandler = new TypeConversionHandler(typeDatabase);

            // Handle existential types (any Protocol) - return interface if all protocols are known
            if (existentialHandler.IsExistential(typeSpec))
            {
                var protocolList = existentialHandler.ToProtocolListTypeSpec(typeSpec);
                // Zero-witness existentials (bare Any, `any Sendable`) project to `object` through
                // ExistentialContainer0.Box/Unbox, as they do in every other member position.
                if (protocolList != null && ExistentialHandler.IsZeroWitnessExistential(protocolList, typeDatabase))
                    return "object";
                if (protocolList != null && existentialHandler.AllProtocolsHaveTypeRecords(protocolList))
                {
                    return existentialHandler.GetPublicExistentialType(protocolList);
                }
            }

            // Handle protocol list types (protocol composition)
            if (typeSpec is ProtocolListTypeSpec protocolListSpec)
            {
                if (ExistentialHandler.IsZeroWitnessExistential(protocolListSpec, typeDatabase))
                    return "object";
                if (existentialHandler.AllProtocolsHaveTypeRecords(protocolListSpec))
                {
                    return existentialHandler.GetPublicExistentialType(protocolListSpec);
                }
            }

            // Handle tuple types - recurse per element using idiomatic projection.
            // TupleProjection.GetParameterPlan() handles per-element conversion in the body.
            if (typeSpec is TupleTypeSpec tupleType)
            {
                var tupleHandler = new TupleHandler(typeDatabase);
                return tupleHandler.GetCSharpTupleType(tupleType, elementTypeSpec =>
                    GetPublicCSharpTypeNameForEnumCase(elementTypeSpec, typeDatabase, boundGenericsHandler, genericParams, moduleDecl));
            }

            // Handle SwiftString → string for public API
            if (typeConversionHandler.IsSwiftString(typeSpec))
                return "string";

            // Handle Foundation.Data → byte[] for public API
            if (typeSpec is NamedTypeSpec dataType && dataType.Name == "Foundation.Data")
                return "byte[]";

            // Handle Foundation.Date → DateTimeOffset for public API
            if (typeSpec is NamedTypeSpec dateType && dateType.Name == "Foundation.Date")
                return "System.DateTimeOffset";

            // Handle bound generics (Optional<T>, Array<T>, Dictionary<K,V>) via factory
            // The factory produces idiomatic public types (string?, IReadOnlyList<T>, IReadOnlyDictionary<K,V>).
            // Always use IsParameter=false so types are consistent between construction (factory methods)
            // and deconstruction (TryGet out parameters). IReadOnlyList/IReadOnlyDictionary work for both
            // since construction uses IEnumerable-based conversion and TryGet uses AsProjected.
            // Skip closure types — delegate* can't be used as generic type arguments in MarshalFromSwift<T>.
            // Use recursive check to catch nested closures like Optional<Array<Closure>>.
            if (typeSpec is NamedTypeSpec namedBoundGeneric && namedBoundGeneric.ContainsGenericParameters
                && !ContainsClosureTypeSpec(namedBoundGeneric))
            {
                var genericContext = genericParams != null
                    ? BuildGenericContextFromEnumParams(genericParams)
                    : GenericContext.Empty;
                var projection = new TypeProjectionFactory().Project(typeSpec, new ProjectionContext
                {
                    TypeDatabase = typeDatabase,
                    IsParameter = false,
                    GenericContext = genericContext,
                    // A bound generic over a sibling module's existential ([any Foo]) must render the
                    // module-qualified interface here too — this is the public signature the factory
                    // method and the TryGet out-parameter both take.
                    CurrentModuleName = moduleDecl?.Name
                });
                if (projection != null)
                    return projection.PublicType;
            }

            // ObjC-bridgeable and native-remapped types: use the public native type (e.g., NSUrl, NSUrlRequest)
            if (typeSpec is NamedTypeSpec namedForNative)
            {
                var nativeRecord = typeDatabase.GetTypeRecordOrAnyType(namedForNative);
                if (nativeRecord.NativeTypeName != null)
                    return nativeRecord.NativeTypeName.FullyQualifiedName;
            }

            // Everything else: delegate to the internal type
            return GetCSharpTypeNameForEnumCase(typeSpec, typeDatabase, boundGenericsHandler, genericParams, moduleDecl);
        }

        /// <summary>
        /// True when <see cref="GetPInvokeArgument"/> would prepare an existential (a payload, or a
        /// tuple element of one) for the direct case path, which has no lifetime statements.
        /// </summary>
        private static bool DirectPathPreparesExistential(TypeSpec typeSpec, ITypeDatabase typeDatabase)
        {
            if (typeSpec is NamedTypeSpec named && TypeSpecHelpers.IsGenericTypeParameter(named.Name))
                return false;
            if (new ExistentialHandler(typeDatabase).IsExistential(typeSpec))
                return true;
            return typeSpec is TupleTypeSpec tuple
                && tuple.Elements.Any(e => DirectPathPreparesExistential(e, typeDatabase));
        }

        /// <summary>
        /// Gets the P/Invoke argument expression for a parameter. Each wrapper whose native pointer
        /// the expression reads is added to <paramref name="heldOwners"/>, for the caller to hold
        /// until the native call has returned.
        /// </summary>
        private static string GetPInvokeArgument(string paramName, TypeSpec typeSpec, ITypeDatabase typeDatabase, ModuleEmissionContext? emissionCtx = null, ModuleDecl? moduleDecl = null, List<string>? heldOwners = null)
        {
            // An object pointer read off a wrapper the caller owns: the wrapper is held until the
            // case constructor returns (see the call site).
            string Borrowed(string pointer)
            {
                heldOwners?.Add(paramName);
                return pointer;
            }

            if (typeSpec is NamedTypeSpec genericParamType &&
                TypeSpecHelpers.IsGenericTypeParameter(genericParamType.Name))
            {
                return Borrowed($"{paramName}.Payload.DangerousGetHandle()");
            }

            // Handle existential types.
            // Thread CurrentModuleName so a cross-module sibling protocol is qualified as
            // `NetKit.IParameterEncoding` in the emitted `GetOrCreate<...>` type argument
            // (below); a bare `GetOrCreate<IParameterEncoding>` in the consuming module's
            // namespace fails CS0246 — the same shape the public-signature qualification fixes.
            var existentialHandler = new ExistentialHandler(typeDatabase) { CurrentModuleName = moduleDecl?.Name };
            if (existentialHandler.IsExistential(typeSpec))
            {
                var protocolList = existentialHandler.ToProtocolListTypeSpec(typeSpec);
                // Zero-witness existential (bare Any, `any Sendable`): the `object` argument is boxed.
                // The case constructor takes its payload owned, so the call consumes the box's +1.
                if (protocolList != null && ExistentialHandler.IsZeroWitnessExistential(protocolList, typeDatabase))
                    return $"Swift.Runtime.ExistentialContainer0.Box({paramName})";
                if (protocolList != null && existentialHandler.AllProtocolsHaveTypeRecords(protocolList))
                {
                    var containerType = existentialHandler.GetCSharpExistentialType(protocolList);
                    // GetOrCreate only works for single-protocol (EC1) interfaces
                    if (containerType == "Swift.Runtime.ExistentialContainer1" && !existentialHandler.TryGetWellKnownProtocolType(protocolList, out _))
                    {
                        var publicType = existentialHandler.GetPublicExistentialType(protocolList);
                        // Auto-wrap fallback only when a proxy class is actually emitted
                        // (skips Swift stdlib protocols like Encodable that project to "object").
                        string? proxyClassName = null;
                        if (publicType != "object" &&
                            existentialHandler.TryGetFilteredProxyClassName(protocolList, out var filteredProxy))
                        {
                            var qualifiedProxy = existentialHandler.QualifyProxyClassName(filteredProxy, protocolList);
                            // CONSUME gate: drop the wrap fallback when the proxy class is not present in
                            // the output — name-suppressed (EveryProtocol conformance not emitted) OR
                            // structurally never emitted (a Self/AT protocol, reachable here as a
                            // CONSTRAINED `any P<X>` whose public type stays the generic interface, not
                            // `object`). Replaces the retired generate-then-strip wrap-fallback downgrade
                            // post-pass.
                            if (!existentialHandler.IsProxyNameSuppressed(filteredProxy, qualifiedProxy, emissionCtx) &&
                                !existentialHandler.IsProxyStructurallyNeverEmitted(protocolList))
                                proxyClassName = qualifiedProxy;
                        }
                        return proxyClassName != null
                            ? $"Swift.Runtime.ExistentialContainerFactory.GetOrCreate<{publicType}>({paramName}, static __v => new {proxyClassName}(__v))"
                            : $"Swift.Runtime.ExistentialContainerFactory.GetOrCreate<{publicType}>({paramName})";
                    }
                    return $"((Swift.Runtime.ISwiftExistentialConvertible<{containerType}>){paramName}).GetExistentialContainer()";
                }
                // Unknown protocol: pass the container directly (it's a blittable struct)
                return paramName;
            }

            // Handle tuple types - need to construct a ValueTuple with extracted payloads
            if (typeSpec is TupleTypeSpec tupleType)
            {
                var elementArgs = new List<string>();
                for (int i = 0; i < tupleType.Elements.Count; i++)
                {
                    var element = tupleType.Elements[i];
                    // Access tuple element by name if it has a label, otherwise by Item1, Item2, etc.
                    var elementAccess = !string.IsNullOrEmpty(element.TypeLabel)
                        ? $"{paramName}.{element.TypeLabel}"
                        : $"{paramName}.Item{i + 1}";

                    // Recursively get the P/Invoke argument for this element
                    elementArgs.Add(GetPInvokeArgument(elementAccess, element, typeDatabase, emissionCtx, moduleDecl, heldOwners));
                }
                return $"({string.Join(", ", elementArgs)})";
            }

            var typeRecord = typeDatabase.GetTypeRecordOrAnyType(typeSpec);

            // ObjC bridged/rooted/bridgeable types use .Handle to get the native pointer
            if (MarshallingHelpers.UsesHandleAccessor(typeRecord))
            {
                return Borrowed($"{paramName}.Handle");
            }

            // Enum values are projected as managed wrappers with SafeHandle payload.
            // Extract the raw pointer for P/Invoke.
            if (typeRecord.Kind == TypeRecordKind.Enum)
            {
                if (typeRecord.Flags.HasFlag(TypeRecordFlags.SimpleEnum))
                {
                    var underlyingType = EnumHandler.GetCSharpEnumUnderlyingType(typeRecord.RawValueTypeName);
                    return SimpleEnumCaseFloors.ToNative(typeRecord, underlyingType, paramName);
                }
                return Borrowed($"{paramName}.Payload.DangerousGetHandle()");
            }

            // For types that have payloads (non-frozen structs, classes), access the Payload.DangerousGetHandle()
            if (MarshallingHelpers.RequiresMemoryManagement(typeRecord))
            {
                return Borrowed($"{paramName}.Payload.DangerousGetHandle()");
            }

            // Non-frozen structs (ClassWithOpaquePayload) — extract SafeHandle payload
            if (typeRecord.Kind == TypeRecordKind.Struct && !MarshallingHelpers.IsTypeFrozen(typeRecord))
            {
                return Borrowed($"{paramName}.Payload.DangerousGetHandle()");
            }

            // Swift classes — extract SafeHandle payload
            if (typeRecord.Kind == TypeRecordKind.Class)
            {
                return Borrowed($"{paramName}.Payload.DangerousGetHandle()");
            }

            // AnyType fallback — extract SafeHandle payload. Reached when an unknown type
            // appears inside a tuple (GetPInvokeArgument recurses per element; the unknown
            // element resolves to AnyType which has Kind=Protocol). Direct AnyType associated
            // values are caught earlier (line 32 skip). Protocol existentials use
            // ProtocolListTypeSpec handled by the existential path above.
            if (typeRecord == TypeDatabaseExtensions.AnyType)
            {
                return Borrowed($"{paramName}.Payload.DangerousGetHandle()");
            }

            return paramName;
        }

        /// <summary>
        /// Returns true if a type is a custom frozen struct that needs pointer passing
        /// in @_cdecl wrappers. The Swift wrapper receives these as UnsafeRawPointer
        /// (not by-value) because custom structs are not C-representable in @_cdecl.
        /// System framework frozen structs (CGRect, etc.) are C-representable and pass by-value.
        /// </summary>
        private static bool IsCustomFrozenStructParam(TypeSpec typeSpec, ITypeDatabase typeDatabase)
        {
            if (typeSpec is not NamedTypeSpec named) return false;
            if (!typeDatabase.TryGetTypeRecord(named, out var record)) return false;
            if (record.Kind != TypeRecordKind.Struct) return false;
            if (!MarshallingHelpers.IsTypeFrozen(record)) return false;
            if (MarshallingHelpers.RequiresMemoryManagement(record)) return false;
            // System structs pass by-value — only custom structs need pointer
            if (CdeclParamMapper.IsSystemFrozenStruct(named)) return false;
            return true;
        }

        /// <summary>
        /// Gets the P/Invoke parameter type for an associated value.
        /// </summary>
        private static string GetPInvokeType(TypeSpec typeSpec, ITypeDatabase typeDatabase,
            IReadOnlyList<GenericArgumentDecl>? genericParams = null)
        {
            // Recognize generic-T params via TryGetGenericTypeParameterName so Apple-shape
            // sugared names ("SignedType") project to IntPtr like τ_X_Y / T+digit.
            if (typeSpec is NamedTypeSpec genericParamType &&
                TryGetGenericTypeParameterName(genericParamType.Name, out _, genericParams))
            {
                return "IntPtr";
            }

            // Handle existential types - use the ExistentialContainer struct directly
            var existentialHandler = new ExistentialHandler(typeDatabase);
            if (existentialHandler.IsExistential(typeSpec))
            {
                var protocolList = existentialHandler.ToProtocolListTypeSpec(typeSpec);
                if (protocolList != null)
                {
                    return existentialHandler.GetPInvokeExistentialType(protocolList);
                }
            }

            // Handle tuple types
            if (typeSpec is TupleTypeSpec tupleType)
            {
                var tupleHandler = new TupleHandler(typeDatabase);
                // Use recursive type translation for P/Invoke tuple elements
                return tupleHandler.GetPInvokeTupleType(tupleType, elementTypeSpec =>
                    GetPInvokeType(elementTypeSpec, typeDatabase, genericParams));
            }

            var typeRecord = typeDatabase.GetTypeRecordOrAnyType(typeSpec);

            // Enum values are projected as managed wrappers (C# classes with SafeHandle payload),
            // which are non-blittable for Swift calling convention P/Invoke.
            // Always use IntPtr for enum parameters.
            if (typeRecord.Kind == TypeRecordKind.Enum)
            {
                if (typeRecord.Flags.HasFlag(TypeRecordFlags.SimpleEnum))
                    return EnumHandler.GetCSharpEnumUnderlyingType(typeRecord.RawValueTypeName);
                return "IntPtr";
            }

            // For types that require memory management, use IntPtr in P/Invoke
            if (MarshallingHelpers.RequiresMemoryManagement(typeRecord))
            {
                return "IntPtr";
            }

            // Non-frozen structs (ClassWithOpaquePayload) are C# classes — non-blittable.
            if (typeRecord.Kind == TypeRecordKind.Struct && !MarshallingHelpers.IsTypeFrozen(typeRecord))
            {
                return "IntPtr";
            }

            // Swift classes are also non-blittable C# classes.
            if (typeRecord.Kind == TypeRecordKind.Class)
            {
                return "IntPtr";
            }

            // Frozen blittable structs — use the C# type directly
            if (typeRecord.Kind == TypeRecordKind.Struct && MarshallingHelpers.IsTypeFrozen(typeRecord))
            {
                return typeRecord.CSharpTypeName.FullyQualifiedName;
            }

            // Fallback — IntPtr is safe for any unknown type (Protocol/AnyType, etc.)
            return "IntPtr";
        }

        /// <summary>
        /// Determines whether the case's payload type would emit AnyType in a position
        /// that does not compile. Two patterns count as unsupported:
        /// (1) the whole single payload resolves directly to <c>Swift.AnyType</c>
        ///     (opaque value has no marshallable factory shape), and
        /// (2) a tuple element is a bound generic whose resolved name has AnyType
        ///     embedded in a generic-arg position.
        /// Plain tuple elements that resolve directly to AnyType (e.g. <c>(Int, UnknownType)</c>) stay emittable — <c>Swift.AnyType</c> has a
        /// <c>.Payload</c> property and the per-element factory body compiles.
        /// </summary>
        private static bool HasUnsupportedAnyTypeInPayload(TypeSpec typeSpec, string csharpType,
            ITypeDatabase typeDatabase, BoundGenericsHandler boundGenericsHandler,
            IReadOnlyList<GenericArgumentDecl>? enumGenericParams, ModuleDecl? moduleDecl = null)
        {
            var anyTypeName = TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName;
            if (typeSpec is TupleTypeSpec tuple)
            {
                foreach (var element in tuple.Elements)
                {
                    if (element is NamedTypeSpec elNamed && elNamed.ContainsGenericParameters)
                    {
                        var elName = GetCSharpTypeNameForEnumCase(element, typeDatabase, boundGenericsHandler, enumGenericParams, moduleDecl);
                        if (elName != anyTypeName && elName.Contains(anyTypeName))
                            return true;
                    }
                }
                return false;
            }

            return csharpType == anyTypeName;
        }

        /// <summary>
        /// Recursively checks whether a TypeSpec contains any ClosureTypeSpec.
        /// Closure function pointers (delegate*) cannot be used as C# generic type arguments,
        /// so containers with nested closures must skip factory projection.
        /// </summary>
        private static bool ContainsClosureTypeSpec(TypeSpec typeSpec)
        {
            if (typeSpec is ClosureTypeSpec)
                return true;
            if (typeSpec is NamedTypeSpec named)
                return named.GenericParameters.Any(ContainsClosureTypeSpec);
            if (typeSpec is TupleTypeSpec tuple)
                return tuple.Elements.Any(ContainsClosureTypeSpec);
            return false;
        }

        /// <summary>
        /// Builds a GenericContext from enum generic parameters for use with TypeProjectionFactory.
        /// Maps τ_0_0 → T0/T/TKey etc. based on the enum's GenericArgumentDecl list.
        /// </summary>
        private static GenericContext BuildGenericContextFromEnumParams(IReadOnlyList<GenericArgumentDecl> genericParams)
        {
            var mapping = new Dictionary<string, GenericParameterCSName>();
            for (int i = 0; i < genericParams.Count; i++)
            {
                var param = genericParams[i];
                var csName = NameProvider.GetCSharpGenericParameterName(param, i);
                mapping[param.TypeName] = new GenericParameterCSName(csName);
            }
            return new GenericContext(mapping);
        }

        private static bool TryGetGenericTypeParameterName(string swiftTypeName, out string typeParameterName,
            IReadOnlyList<GenericArgumentDecl>? genericParams = null)
        {
            typeParameterName = string.Empty;
            if (string.IsNullOrWhiteSpace(swiftTypeName))
                return false;

            if (swiftTypeName.StartsWith("τ_", StringComparison.Ordinal))
            {
                var parts = swiftTypeName.Split('_');
                if (parts.Length > 0 && int.TryParse(parts[^1], out var index))
                {
                    if (genericParams != null && index < genericParams.Count)
                        typeParameterName = NameProvider.GetCSharpGenericParameterName(genericParams[index], index);
                    else
                        typeParameterName = $"T{index}";
                    return true;
                }
            }

            if (swiftTypeName.Length > 1 &&
                swiftTypeName[0] == 'T' &&
                int.TryParse(swiftTypeName.Substring(1), out _))
            {
                typeParameterName = swiftTypeName;
                return true;
            }

            // Apple framework ABI JSON encodes generic-parameter payloads as the SUGARED
            // declarator name (e.g. "SignedType" for VerificationResult<SignedType>),
            // not the τ_X_Y form swift-api-digester emits for source-compiled libraries.
            // The branches above catch the τ_ form and the synthetic "T0/T1" form;
            // this lookup matches the Apple shape against the enum's own generic
            // parameter list (both sugared and raw) and resolves to the C# parameter
            // name. Without it, GetCSharpTypeNameForEnumCase returns AnyType for
            // payload typespecs like NamedTypeSpec("SignedType") and TryGet emission
            // bails — leaving generic enums imported from Apple frameworks
            // (StoreKit2.VerificationResult<T>) without payload extractors.
            if (genericParams != null)
            {
                for (int i = 0; i < genericParams.Count; i++)
                {
                    var p = genericParams[i];
                    if (swiftTypeName == p.SugaredTypeName || swiftTypeName == p.TypeName)
                    {
                        typeParameterName = NameProvider.GetCSharpGenericParameterName(p, i);
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Sanitizes a parameter name to be a valid C# identifier.
        /// </summary>
        private static string SanitizeParameterName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return "value";

            // Replace invalid characters with underscores
            var sanitized = new System.Text.StringBuilder();
            foreach (var c in name)
            {
                if (char.IsLetterOrDigit(c) || c == '_')
                    sanitized.Append(c);
                else
                    sanitized.Append('_');
            }

            var result = sanitized.ToString();

            // Ensure starts with letter or underscore
            if (result.Length > 0 && char.IsDigit(result[0]))
                result = "_" + result;

            // Handle C# reserved keywords — delegate to NameProvider's canonical keyword list
            // to avoid divergence between the two keyword sets.
            result = NameProvider.EscapeForCSharpSignature(result);

            return string.IsNullOrEmpty(result) ? "value" : result;
        }

        /// <summary>
        /// Walks a TypeSpec and returns true if any generic argument (at any nesting level)
        /// names an ObjC-bridged type — either an explicit remap in AppleFrameworkRegistry
        /// (e.g. Foundation.UnitTemperature → Foundation.NSUnitTemperature) or an auto-bridged
        /// type matching a known ObjC class prefix (e.g. Security.SecPolicy) — AND the
        /// immediate container enforces a <c>where T : ISwiftObject</c> constraint that the
        /// ObjC-bridged arg would violate.
        ///
        /// Generator-emitted generic types always emit <c>where T : ISwiftObject</c>
        /// (<see cref="GenericTypeEmitter"/>). Stdlib containers hand-rolled in Swift.Runtime
        /// (<c>SwiftOptional&lt;T&gt;</c>, <c>SwiftArray&lt;Element&gt;</c>,
        /// <c>SwiftDictionary&lt;TKey,TValue&gt;</c>, <c>SwiftSet&lt;Element&gt;</c>,
        /// <c>SwiftResult&lt;TSuccess,TFailure&gt;</c>) intentionally omit it so that ObjC-bridged
        /// element types (<c>UIImage?</c>, <c>[NSURL]</c>) bind cleanly — the container marshals
        /// elements via IntPtr, no ISwiftObject conformance is required.
        ///
        /// Kept in sync with <see cref="IsObjCBridgedTypeSpec"/>.
        /// </summary>
        private static bool ContainsRemappedObjCTypeInGenericArgs(TypeSpec typeSpec)
        {
            if (typeSpec is not NamedTypeSpec named)
                return false;

            // The direct check fires only when this container actually imposes
            // `where T : ISwiftObject` on its type parameters. For hand-rolled stdlib
            // containers (Optional, Array, Dictionary, Set, Result) we still recurse into
            // nested generic args — an inner generic that IS constrained (e.g.
            // Optional<Trend<UIImage>>) must still be caught.
            bool directCheckFires = !IsStdlibContainerWithoutISwiftObjectConstraint(named.Name);

            foreach (var genericArg in named.GenericParameters)
            {
                if (directCheckFires && genericArg is NamedTypeSpec argNamed)
                {
                    if (AppleFrameworkRegistry.TryGetNetTypeName(argNamed.Name, out _))
                        return true;
                    if (AppleFrameworkRegistry.HasObjCClassPrefix(argNamed.Name))
                        return true;
                }
                // Recurse into nested generics — an inner container re-evaluates its own
                // constraint signal on its own args.
                if (ContainsRemappedObjCTypeInGenericArgs(genericArg))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Returns true for Swift stdlib container types whose hand-rolled counterparts in
        /// Swift.Runtime do NOT declare <c>where T : ISwiftObject</c>. ObjC-bridged element
        /// types used as generic args of these containers do not produce CS0311.
        /// </summary>
        private static bool IsStdlibContainerWithoutISwiftObjectConstraint(string typeName) =>
            typeName is "Swift.Optional" or "Swift.Array" or "Swift.Dictionary"
                      or "Swift.Set" or "Swift.Result" or "Swift.ClosedRange";

        /// <summary>
        /// Returns true when the TypeSpec itself names an NSObject-rooted ObjC-bridged type
        /// (either an explicit remap in AppleFrameworkRegistry or an auto-bridged type matching
        /// a known ObjC class prefix like `Sec` for Security.SecPolicy). Such types do not
        /// implement ISwiftObject, so using them in positions that require `T : ISwiftObject`
        /// (like tuple element metadata accessors) produces CS0311. Complements
        /// <see cref="ContainsRemappedObjCTypeInGenericArgs"/>, which walks generic arguments
        /// rather than the top-level type.
        /// </summary>
        private static bool IsObjCBridgedTypeSpec(TypeSpec typeSpec)
        {
            if (typeSpec is not NamedTypeSpec named)
                return false;

            if (AppleFrameworkRegistry.TryGetNetTypeName(named.Name, out _))
                return true;

            return AppleFrameworkRegistry.HasObjCClassPrefix(named.Name);
        }

        /// <summary>
        /// Mirrors the branch selection in <see cref="EmitGetTypeMetadataForElement"/>: returns
        /// true when emission would fall through to the <c>SwiftObjectHelper&lt;T&gt;.GetTypeMetadata()</c>
        /// branch (which requires <c>T : ISwiftObject</c>). Simple enums, primitives, known Apple value
        /// types, and frozen structs take safe paths via <c>TypeMetadata.GetTypeMetadataOrThrow</c>
        /// and are not affected.
        /// </summary>
        private bool WouldEmitSwiftObjectHelper(TypeSpec typeSpec, ITypeDatabase typeDatabase)
        {
            var existentialHandler = new ExistentialHandler(typeDatabase);
            if (existentialHandler.IsExistential(typeSpec))
                return false;

            var boundGenericsHandler = new BoundGenericsHandler(typeDatabase);
            var csharpType = GetCSharpTypeNameForEnumCase(typeSpec, typeDatabase, boundGenericsHandler, null);

            if (IsPrimitiveTypeWithKnownMetadata(csharpType))
                return false;

            if (TryGetSimpleEnumMetadataType(typeSpec, typeDatabase, out _))
                return false;

            if (typeSpec is NamedTypeSpec appleSpec && TypeDatabaseExtensions.IsKnownAppleValueType(appleSpec))
                return false;

            if (typeSpec is NamedTypeSpec frozenSpec && frozenSpec.HasModule() &&
                typeDatabase.TryGetTypeRecord(frozenSpec, out var frozenRecord) &&
                frozenRecord.Kind == TypeRecordKind.Struct &&
                MarshallingHelpers.IsTypeFrozen(frozenRecord) &&
                !MarshallingHelpers.IsFrozenStructProjectedAsClass(frozenRecord))
            {
                return false;
            }

            return true;
        }
    }
}
