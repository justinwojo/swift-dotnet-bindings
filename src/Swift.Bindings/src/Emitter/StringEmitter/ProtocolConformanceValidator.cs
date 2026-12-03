// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Validates that a concrete type can fully implement a protocol interface.
/// Used to prevent CS0535 (missing interface members) and CS0738 (return type mismatch) errors.
/// </summary>
public class ProtocolConformanceValidator
{
    private readonly ModuleDecl _moduleDecl;
    private readonly ITypeDatabase _typeDatabase;
    private readonly ProtocolExtensionDefaultsIndex? _extensionDefaultsIndex;
    private readonly ModuleEmissionContext? _emissionContext;

    public ProtocolConformanceValidator(ModuleDecl moduleDecl, ITypeDatabase typeDatabase,
        ProtocolExtensionDefaultsIndex? extensionDefaultsIndex = null,
        ModuleEmissionContext? emissionContext = null)
    {
        _moduleDecl = moduleDecl;
        _typeDatabase = typeDatabase;
        _extensionDefaultsIndex = extensionDefaultsIndex;
        _emissionContext = emissionContext;
    }

    /// <summary>
    /// Looks up a protocol by name in the module.
    /// Supports both simple names ("ImageDecoding") and module-qualified names ("ImagePipeline.ImageDecoding").
    /// Prefers module-qualified matches to avoid ambiguity with same-name protocols. A qualified
    /// name also finds a protocol nested in one of the module's types; a simple name finds only a
    /// top-level protocol.
    /// Returns null for cross-module protocols (e.g., Swift.Equatable).
    /// </summary>
    public ProtocolDecl? FindProtocol(string protocolName)
    {
        // If input contains a dot, it's likely module-qualified - try that first for precision
        if (protocolName.Contains('.'))
        {
            // Try exact module-qualified match first (most precise). A protocol nested in a type
            // (`Module.Host.Observer`) is as much this module's as a top-level one, and only its
            // qualified name identifies it.
            var qualifiedResult = ModuleProtocols().FirstOrDefault(p =>
                p.SwiftTypeName?.ModuleQualifiedName == protocolName);
            if (qualifiedResult != null)
                return qualifiedResult;

            // The database's module/umbrella alias lookup returns the source record.
            // Compare its Swift declaration identity, including every owner, rather
            // than treating a remappable C# namespace as a Swift module identity.
            if (!SwiftTypeName.TryFromModuleQualifiedName(protocolName, out var requested) ||
                !_typeDatabase.TryGetTypeRecord(requested, out var record) ||
                record.Kind != TypeRecordKind.Protocol)
                return null;
            var candidates = ModuleProtocols().Where(p =>
                p.SwiftTypeName is { } name &&
                name.ModuleQualifiedName == record.SwiftTypeName.ModuleQualifiedName).ToList();
            if (candidates.Count == 1)
                return candidates[0];

            return null;
        }

        // Simple name lookup - only one protocol should match
        var result = _moduleDecl.Protocols.FirstOrDefault(p => p.Name == protocolName);
        return result;
    }

    private List<ProtocolDecl>? _moduleProtocols;

    // The module's top-level protocols, then the ones nested in its types at any depth.
    private List<ProtocolDecl> ModuleProtocols() =>
        _moduleProtocols ??= _moduleDecl.Protocols
            .Concat(_moduleDecl.Types.SelectMany(SuppressedProxyPrecomputer.EnumerateNestedProtocols))
            .ToList();

    /// <summary>
    /// Checks if a protocol has any members that would appear in its generated C# interface.
    /// If ALL members are filtered out (e.g., UIKit dependencies), the protocol
    /// handler won't generate the interface, and adding it to a class declaration would cause CS0246.
    /// Includes static properties and static methods (emitted as static abstract).
    /// </summary>
    public bool HasEmittableInterfaceMembers(ProtocolDecl protocolDecl)
    {
        var boundGenericsHandler = new BoundGenericsHandler(_typeDatabase);
        var evaluator = new MemberGateEvaluator(_typeDatabase);

        // Check if any property (instance or static) would be emitted in the interface
        foreach (var prop in protocolDecl.Properties)
        {
            if (MemberEmissionValidator.ReferencesUnsupportedModule(prop.SwiftTypeSpec, _typeDatabase))
                continue;
            var result = evaluator.EvaluateProperty(prop, _moduleDecl, protocolDecl);
            if (!result.IsSkipped)
                return true;  // At least one property would appear in the interface
        }

        // Check if any non-constructor method (instance or static) would be emitted
        foreach (var method in protocolDecl.Methods)
        {
            if (method.IsConstructor) continue;
            var result = evaluator.EvaluateMethod(method, _moduleDecl, protocolDecl);
            if (!result.IsSkipped)
                return true;  // At least one method would appear in the interface
        }

        // Check if any non-static subscript would be emitted in the interface
        // (static subscripts are still skipped — C# has no static indexers)
        foreach (var subscript in protocolDecl.Subscripts)
        {
            if (subscript.IsStatic) continue;
            var result = evaluator.EvaluateSubscript(subscript, _moduleDecl, protocolDecl);
            if (!result.IsSkipped)
                return true;  // At least one subscript would appear in the interface
        }

        // Protocol has no emittable interface members — it's either empty (marker) or all-filtered.
        // Empty protocols (no members at all) still get generated → return true.
        bool hasMembers = protocolDecl.Properties.Any() ||
                         protocolDecl.Methods.Any(m => !m.IsConstructor) ||
                         protocolDecl.Subscripts.Any(s => !s.IsStatic);
        return !hasMembers;  // true if empty protocol, false if all members were filtered
    }

    /// <summary>
    /// Resolves a conformer's PAT (Protocol-with-Associated-Type) bindings to fully-qualified
    /// C# type names when ALL bindings are concrete (closed PAT). Returns false for OPEN PATs
    /// where any binding depends on a conformer-side generic type parameter, an associated-type
    /// reference (<c>Self.Element</c>), or a nested generic — leaving such conformances opaque
    /// at the C# nominal-assignability layer and routed exclusively through the typeof(object)
    /// PAT box.
    ///
    /// Used by <see cref="ProtocolConformanceHelper.GetImplementedInterfaces"/> to emit the
    /// closed generic interface in a conformer's implements list (e.g.
    /// <c>StringLabel : ILabelledContainer&lt;Swift.SwiftString&gt;</c>) so that consumers can
    /// pass the conformer where a typed existential parameter is expected. Pairs with the
    /// runtime typed-PAT fallback in the per-type
    /// <c>GetProtocolConformanceDescriptor&lt;TProtocol&gt;()</c> body — together they close
    /// Constrained PAT existential Cases 1 + 2: concrete-arg `any P&lt;X&gt;` and plain `any P`.
    /// </summary>
    /// <param name="conformer">The conforming type (StructDecl/ClassDecl/EnumDecl).</param>
    /// <param name="protocolDecl">The PAT protocol whose bindings to resolve.</param>
    /// <param name="bindingCSharpNames">The fully-qualified C# names for each associated type, in declaration order. Empty when the method returns false.</param>
    /// <returns>True iff every associated type binds to a concrete TypeRecord-resolvable type.</returns>
    public bool TryResolveClosedPatBindings(
        TypeDecl conformer,
        ProtocolDecl protocolDecl,
        out List<string> bindingCSharpNames)
    {
        bindingCSharpNames = new List<string>();

        if (protocolDecl.AssociatedTypes.Count == 0)
            return false;

        if (conformer.SwiftTypeName == null || protocolDecl.SwiftTypeName == null)
            return false;

        var conformerKey = conformer.SwiftTypeName.ModuleQualifiedName;
        var protocolKey = protocolDecl.SwiftTypeName.ModuleQualifiedName;

        foreach (var at in protocolDecl.AssociatedTypes)
        {
            if (!_moduleDecl.ConformanceGraph.TryResolve(conformerKey, protocolKey, at.Name, out var resolved) ||
                resolved is null)
            {
                return false;
            }

            // Open PAT: binding is the conformer's own generic type parameter (e.g.,
            // GenericContainer<U> where Label == U). The closed interface depends on a
            // conformer-side parameter and the typeof(object) PAT box still applies.
            if (resolved is NamedTypeSpec named && TypeSpecHelpers.IsGenericTypeParameter(named.Name))
                return false;

            // Open PAT: binding is an associated-type reference (e.g., Self.Element).
            // These never resolve to a concrete C# type.
            if (resolved is AssociatedTypeReferenceSpec)
                return false;

            // Conservative: nested generics (e.g., Label == Array<Int>) require recursive lowering.
            // Mirrors the same gating ExistentialHandler.TryResolveExistentialGenericArgs uses.
            if (resolved is NamedTypeSpec n && n.GenericParameters.Count > 0)
                return false;

            // Resolve to fully-qualified C# type name via the type database.
            string? csName = null;
            if (resolved is NamedTypeSpec resolvedNamed)
            {
                try
                {
                    var argSwiftName = SwiftTypeName.FromTypeSpec(resolvedNamed);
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
            }

            if (string.IsNullOrEmpty(csName))
                return false;

            bindingCSharpNames.Add(csName!);
        }

        return bindingCSharpNames.Count == protocolDecl.AssociatedTypes.Count;
    }

    /// <summary>
    /// Checks if a CONCRETE TYPE can fully implement a protocol interface.
    /// Validates the TYPE'S MEMBERS (not protocol requirements) against interface.
    /// </summary>
    /// <param name="concreteType">The actual type (e.g., ImageDecoders.Empty)</param>
    /// <param name="protocolDecl">The protocol it claims to implement</param>
    /// <param name="visited">Cycle protection - tracks visited protocols</param>
    /// <returns>True if the type can fully implement the protocol</returns>
    public bool CanFullyImplementProtocol(
        TypeDecl concreteType,
        ProtocolDecl protocolDecl,
        HashSet<string>? visited = null) =>
        Validate(concreteType, protocolDecl, visited).Satisfied;

    /// <summary>
    /// Same decision as <see cref="CanFullyImplementProtocol(TypeDecl, ProtocolDecl, HashSet{string})"/>,
    /// additionally reporting WHICH requirement blocked it. The validator short-circuits on the first
    /// unsatisfiable requirement, so <paramref name="gap"/> names that one — fixing it reveals the next
    /// blocker rather than guaranteeing the conformance emits.
    /// </summary>
    /// <remarks>
    /// Kept as a separate entry point, and kept side-effect-free, on purpose: callers that ask the
    /// question speculatively (name precomputation, lockstep re-checks) must not be able to put a row
    /// in the report. Recording belongs to the one caller that acts on the answer by actually dropping
    /// the conformance from the emitted base list.
    /// </remarks>
    public bool CanFullyImplementProtocol(
        TypeDecl concreteType,
        ProtocolDecl protocolDecl,
        out ConformanceGap? gap,
        HashSet<string>? visited = null)
    {
        var result = Validate(concreteType, protocolDecl, visited);
        gap = result.Gap;
        return result.Satisfied;
    }

    /// <summary>
    /// The requirements of <paramref name="protocolDecl"/> (and of the same-module protocols it
    /// inherits) whose Swift witness the conforming type emits under a C# name other than the one
    /// the interface declares, each with the explicit interface implementation that bridges it.
    /// Empty when the conformance is not implementable at all.
    /// </summary>
    /// <remarks>
    /// The interface and the conforming type name their members on separate paths: the protocol's
    /// overload disambiguation, the type's own (a collision with a property, a member named like its
    /// type, a sibling overload), and the async suffix when a synchronous Swift method witnesses an
    /// async requirement. Rather than bend either name toward the other, the conforming type keeps its
    /// public name and implements the interface member explicitly under the interface's name,
    /// forwarding to that public member. This runs the same decision
    /// <see cref="CanFullyImplementProtocol(TypeDecl, ProtocolDecl, out ConformanceGap?, HashSet{string})"/>
    /// makes, so a conformance kept on the strength of a bridge always gets that bridge.
    /// </remarks>
    public IReadOnlyList<RequirementBridge> GetRequirementBridges(TypeDecl concreteType, ProtocolDecl protocolDecl)
    {
        var bridges = new List<RequirementBridge>();
        return Validate(concreteType, protocolDecl, visited: null, bridges).Satisfied
            ? bridges
            : Array.Empty<RequirementBridge>();
    }

    private ConformanceValidation Validate(
        TypeDecl concreteType,
        ProtocolDecl protocolDecl,
        HashSet<string>? visited,
        List<RequirementBridge>? bridges = null)
    {
        // Records the requirement that blocked the conformance as the validator bails out of it. Every
        // `return false` in this method goes through here so a drop can never become silent again by
        // someone adding one more early exit.
        static ConformanceValidation Fail(BindingItemKind kind, string requirementName, string explanation) =>
            new(false, new ConformanceGap(kind, requirementName, explanation));

        // Cycle protection with module-qualified name
        visited ??= new HashSet<string>();
        var qualifiedName = protocolDecl.SwiftTypeName?.ModuleQualifiedName
                         ?? $"{protocolDecl.ModuleDecl?.Name ?? "Unknown"}.{protocolDecl.Name}";
        if (!visited.Add(qualifiedName))
            return ConformanceValidation.Ok;

        // Resolve the concrete type's C# name for Self-typed position matching.
        // Always resolve — protocols may use Self (τ_0_0) in method signatures without
        // HasSelfRequirement being explicitly set (e.g., AnyInterpolatable._interpolate
        // returns Self but the interface emits AnyType). Without conformingTypeName,
        // AreTypesCompatible rejects AnyType vs the concrete type name.
        string? conformingTypeName = null;
        if (concreteType.SwiftTypeName != null &&
            _typeDatabase.TryGetTypeRecord(concreteType.SwiftTypeName, out var concreteRecord))
        {
            conformingTypeName = concreteRecord.CSharpTypeName.FullyQualifiedName;
        }

        // The per-member conformance-keep checks below use the static CanEmit* helpers, which carry
        // FEWER skip gates than the actual member-emission pipeline (ValidateMethodEmission /
        // ValidatePropertyEmission). When a witness passes CanEmit* but the emitter would Skip it —
        // or route it to a sibling static extension class (RoutedElsewhere), which cannot satisfy a
        // C# instance interface — keeping the conformance emits `: IFoo` with no satisfying member
        // (CS0535 at consumer compile). Re-running the emitter's own pipeline keeps the two decisions
        // in lockstep. The pipeline is a side-effect-free decision function (recording happens in the
        // caller, not here), so it is safe to invoke during conformance-list selection. The context
        // mirrors HandleBaseDecl's (per-type PInvokeHelperContext + emission context); when no
        // emission context is available (legacy/test paths) we pass null and the pipeline's
        // context-free gates still apply.
        var emissionPipeline = new MemberValidationPipeline(_typeDatabase);
        var emissionValidationCtx = _emissionContext == null
            ? null
            : new ValidationContext(
                _typeDatabase,
                PInvokeHelperContext.CreateIfGeneric(concreteType, _typeDatabase),
                _emissionContext,
                parentType: null,
                moduleDecl: null,
                siblingPropertyNames: null,
                conductor: null);

        // Track interface requirements (mirrors ProtocolHandler dedup)
        var requiredProperties = new HashSet<string>();
        var requiredSubscripts = new HashSet<string>();
        var requiredMethods = new HashSet<string>();

        // Lazy-init conformance names for extension default checks (reused for properties + methods)
        HashSet<string>? conformanceNames = null;

        // For each INTERFACE PROPERTY requirement (instance + static):
        // Static properties are emitted as static virtual (with throw body default) to
        // avoid CS8920 when the interface is used as a type argument. If a conforming type
        // has a matching static member, we validate type compatibility. If it doesn't, the
        // static virtual default satisfies the C# interface contract, so we don't drop the
        // conformance. This is conservative-safe: Swift guarantees the member exists (via
        // the type or extension default), and the C# interface is satisfied by the default.
        var boundGenericsHandler = new BoundGenericsHandler(_typeDatabase);
        foreach (var protoProperty in protocolDecl.Properties)
        {
            if (protoProperty.IsStatic) continue; // Static: validated below with lenient matching
            // Keyed as the interface emitter keys it: a static requirement sharing this Swift name
            // is a separate interface member, validated in the static pass below.
            var propertyKey = InterfacePropertyNamePrecomputer.PropertyKey(protoProperty);
            if (!requiredProperties.Add(propertyKey)) continue;

            // Skip properties that won't appear in the interface (mirrors ProtocolHandler gates)
            if (IsPropertySkippedFromInterface(protoProperty, boundGenericsHandler, protocolDecl))
                continue;

            // A static member cannot implement an instance interface requirement, so the whole
            // conformance is unavailable before any witness question is even asked.
            if (EmitsStaticPropertyUnderRequirementName(concreteType, protoProperty))
                return Fail(BindingItemKind.Property, protoProperty.Name, "the conforming type emits this name as a static property, and a static member cannot implement an instance interface requirement");

            // Find matching property in CONCRETE TYPE
            var concreteProperty = FindMatchingProperty(concreteType, protoProperty);
            if (concreteProperty == null)
            {
                // Check if a protocol extension provides a default implementation
                if (_extensionDefaultsIndex != null)
                {
                    conformanceNames ??= GetQualifiedConformanceNames(concreteType);
                    var protoRequiresSetter = protoProperty.Accessors.OfType<SetAccessorDecl>().Any();
                    if (_extensionDefaultsIndex.HasPropertyDefault(qualifiedName, protoProperty.Name,
                        conformanceNames, protoRequiresSetter))
                        continue; // Satisfied by extension default
                }
                return Fail(BindingItemKind.Property, protoProperty.Name, "no matching property on the conforming type and no protocol-extension default provides one");
            }

            // Validate accessor contract: protocol { get set } requires concrete { get set }
            var protoHasGetter = protoProperty.Accessors.OfType<GetAccessorDecl>().Any();
            var protoHasSetter = protoProperty.Accessors.OfType<SetAccessorDecl>().Any();
            var concreteHasGetter = concreteProperty.Accessors.OfType<GetAccessorDecl>().Any();
            var concreteHasSetter = concreteProperty.Accessors.OfType<SetAccessorDecl>().Any();
            if ((protoHasGetter && !concreteHasGetter) || (protoHasSetter && !concreteHasSetter))
                return Fail(BindingItemKind.Property, protoProperty.Name, "the conforming type's property is missing a required accessor");
            // An actor-isolated property is read with an await from outside its actor, so the
            // conforming type emits it only as the Get{Name}Async method, never as the synchronous
            // property the interface declares.
            if (protoHasGetter && concreteProperty.Accessors.OfType<GetAccessorDecl>().Any(g => g.Method.IsAsyncByIsolation))
                return Fail(BindingItemKind.Property, protoProperty.Name, "the conforming type's property is isolated to an actor, so it emits only an async getter method and not the synchronous property the interface declares");
            // Setter-only closure: PropertyHandler strips the getter from a closure property whose
            // closure has no invoke thunk. If protocol requires getter, conformance can't be satisfied.
            if (protoHasGetter && MemberEmissionValidator.IsSetterOnlyClosureProperty(concreteProperty, _typeDatabase))
                return Fail(BindingItemKind.Property, protoProperty.Name, "the conforming type's property is closure-typed and emits setter-only, so the required getter is absent");
            // Getter-only closure: PropertyHandler drops a setter the direct closure lane refuses. If
            // the protocol requires a setter, conformance can't be satisfied.
            if (protoHasSetter && MemberEmissionValidator.IsGetterOnlyClosureProperty(concreteProperty, _typeDatabase, out _))
                return Fail(BindingItemKind.Property, protoProperty.Name, "the conforming type's property is closure-typed and emits getter-only, so the required setter is absent");

            // Validate CONCRETE property can be emitted
            var skipReason = MemberEmissionValidator.CanEmitProperty(
                concreteProperty, _typeDatabase, out _, out var concreteTypeProjected);
            if (skipReason != null)
            {
                // The concrete type has the property but can't emit it (e.g., AnyType fallback).
                // If the protocol interface will emit this as a DIM, the concrete type doesn't need
                // to provide it — the DIM satisfies the C# interface contract. Use the SAME predicate
                // the interface emitter uses for DIM emission — direct OR inherited sub-protocol
                // default — so the validator and emitter agree.
                if (_extensionDefaultsIndex != null)
                {
                    var protoRequiresSetter = protoProperty.Accessors.OfType<SetAccessorDecl>().Any();
                    if (_extensionDefaultsIndex.HasPropertyDefault(qualifiedName, protoProperty.Name,
                        requiresSetter: protoRequiresSetter))
                        continue; // Satisfied by DIM in interface
                }
                return Fail(BindingItemKind.Property, protoProperty.Name, $"the conforming type's property cannot be emitted ({skipReason}) and no default interface member covers it");
            }

            // Agreement gate: ValidatePropertyEmission carries constrained-extension and dependent-
            // member gates CanEmitProperty lacks. If the emitter would skip the accessor, a DIM
            // default can still satisfy the interface; otherwise the conformance must drop (CS0535).
            var propertyEmission = emissionPipeline.ValidatePropertyEmission(concreteProperty, emissionValidationCtx);
            if (!propertyEmission.ShouldEmit && !propertyEmission.IsSynthesized)
            {
                if (_extensionDefaultsIndex != null)
                {
                    // Same predicate the interface emitter uses for DIM emission (direct OR inherited
                    // sub-protocol default), so the validator and emitter agree.
                    var protoRequiresSetter = protoProperty.Accessors.OfType<SetAccessorDecl>().Any();
                    if (_extensionDefaultsIndex.HasPropertyDefault(qualifiedName, protoProperty.Name,
                        requiresSetter: protoRequiresSetter))
                        continue; // Satisfied by DIM in interface
                }
                return Fail(BindingItemKind.Property, protoProperty.Name, "the conforming type's property accessor is skipped at emission and no default interface member covers it");
            }

            // Check type compatibility (CS0738)
            var interfaceType = GetInterfacePropertyType(protoProperty, protocolDecl, boundGenericsHandler);
            if (!AreTypesCompatible(interfaceType, concreteTypeProjected, conformingTypeName))
                return Fail(BindingItemKind.Property, protoProperty.Name, $"property type mismatch: the interface declares '{interfaceType}', the conforming type emits '{concreteTypeProjected}'");
        }

        // Static properties: lenient validation. If the concrete type HAS the static member,
        // validate accessor parity and type compatibility (same checks as instance properties).
        // If it doesn't, the static virtual default satisfies the interface — we don't drop
        // conformances for missing statics because the C# compiler won't flag them (static
        // virtual has a default body). This is a deliberate compromise: Swift guarantees the
        // member exists (on the type or via extension default), so missing means our extension
        // default index has a coverage gap, not that the conformance is wrong.
        foreach (var protoProperty in protocolDecl.Properties)
        {
            if (!protoProperty.IsStatic) continue;
            if (!requiredProperties.Add(InterfacePropertyNamePrecomputer.PropertyKey(protoProperty))) continue;
            if (IsPropertySkippedFromInterface(protoProperty, boundGenericsHandler, protocolDecl))
                continue;

            if (StaticRequirementNameHeldByAnotherProperty(concreteType, protoProperty))
                return Fail(BindingItemKind.Property, protoProperty.Name, "another static property of the conforming type takes the requirement's C# name, so the interface would bind to it");

            var concreteProperty = FindMatchingProperty(concreteType, protoProperty, isStatic: true);
            if (concreteProperty == null)
                continue; // Static virtual default satisfies the interface

            // Validate accessor contract: protocol { get set } requires concrete { get set }
            var protoHasGetter = protoProperty.Accessors.OfType<GetAccessorDecl>().Any();
            var protoHasSetter = protoProperty.Accessors.OfType<SetAccessorDecl>().Any();
            var concreteHasGetter = concreteProperty.Accessors.OfType<GetAccessorDecl>().Any();
            var concreteHasSetter = concreteProperty.Accessors.OfType<SetAccessorDecl>().Any();
            if ((protoHasGetter && !concreteHasGetter) || (protoHasSetter && !concreteHasSetter))
                return Fail(BindingItemKind.Property, protoProperty.Name, "the conforming type's static property is missing a required accessor");
            // Setter-only closure: PropertyHandler strips the getter from a closure property whose
            // closure has no invoke thunk. If protocol requires getter, conformance can't be satisfied.
            if (protoHasGetter && MemberEmissionValidator.IsSetterOnlyClosureProperty(concreteProperty, _typeDatabase))
                return Fail(BindingItemKind.Property, protoProperty.Name, "the conforming type's static property is closure-typed and emits setter-only, so the required getter is absent");
            // Getter-only closure: PropertyHandler drops a setter the direct closure lane refuses. If
            // the protocol requires a setter, conformance can't be satisfied.
            if (protoHasSetter && MemberEmissionValidator.IsGetterOnlyClosureProperty(concreteProperty, _typeDatabase, out _))
                return Fail(BindingItemKind.Property, protoProperty.Name, "the conforming type's static property is closure-typed and emits getter-only, so the required setter is absent");

            // Validate CONCRETE property can be emitted
            var skipReason = MemberEmissionValidator.CanEmitProperty(
                concreteProperty, _typeDatabase, out _, out var concreteTypeProjected);
            if (skipReason != null)
                return Fail(BindingItemKind.Property, protoProperty.Name, $"the conforming type's static property cannot be emitted ({skipReason})");

            // Agreement gate (same rationale as the instance-property path). Static members have no
            // DIM fallback here, mirroring the CanEmitProperty branch directly above.
            var staticPropertyEmission = emissionPipeline.ValidatePropertyEmission(concreteProperty, emissionValidationCtx);
            if (!staticPropertyEmission.ShouldEmit && !staticPropertyEmission.IsSynthesized)
                return Fail(BindingItemKind.Property, protoProperty.Name, "the conforming type's static property accessor is skipped at emission");

            // Check type compatibility (CS0738)
            var staticInterfaceType = GetInterfacePropertyType(protoProperty, protocolDecl, boundGenericsHandler);
            if (!AreTypesCompatible(staticInterfaceType, concreteTypeProjected, conformingTypeName))
            {
                // A static requirement whose Swift type references Self (`static var shared: Self`)
                // cannot be spelled in a non-Self-requirement interface — it degrades to AnyType
                // there, while the concrete type's member uses its real type. That mismatch is
                // compile-benign: statics emit as `static virtual` with a throwing default body,
                // so the mismatched concrete member simply doesn't override (through-interface
                // dispatch throws loudly; direct access on the concrete type works). Rejecting
                // the WHOLE conformance here instead breaks every generic constraint on the
                // protocol (CS0311: the conforming type never appears to implement it).
                var mismatchIsUnspellableSelf = !protocolDecl.HasSelfRequirement
                    && EveryProtocolEmitter.ContainsSelfTypeParam(protoProperty.SwiftTypeSpec);
                if (!mismatchIsUnspellableSelf)
                    return Fail(BindingItemKind.Property, protoProperty.Name, $"static property type mismatch: the interface declares '{staticInterfaceType}', the conforming type emits '{concreteTypeProjected}'");
            }
        }

        // For each INTERFACE SUBSCRIPT requirement:
        foreach (var protoSubscript in protocolDecl.Subscripts)
        {
            if (protoSubscript.IsStatic) continue;
            var subscriptKey = ProtocolSignatureHelper.GetSubscriptSignatureKey(protoSubscript, _typeDatabase, protocolDecl);
            if (!requiredSubscripts.Add(subscriptKey)) continue;

            // Skip subscripts that won't appear in the interface (mirrors ProtocolHandler gates /
            // the property + method loops above). A dropped requirement is not a live `: IFoo` member.
            if (IsSubscriptSkippedFromInterface(protoSubscript, protocolDecl))
                continue;

            // Find matching subscript in CONCRETE TYPE
            var concreteSubscript = FindMatchingSubscript(concreteType, protoSubscript, protocolDecl, out var witnessIsNamedAccessor);
            if (witnessIsNamedAccessor)
                return Fail(BindingItemKind.Subscript, subscriptKey, "the conforming type's witness binds as named accessors, and the indexer the interface calls belongs to a sibling subscript that differs only by argument labels");
            if (concreteSubscript == null)
                return Fail(BindingItemKind.Subscript, subscriptKey, "no matching subscript on the conforming type");

            // Validate accessor contract for subscript
            var protoHasGetter = protoSubscript.HasGetter;
            var protoHasSetter = protoSubscript.HasSetter;
            var concreteHasGetter = concreteSubscript.HasGetter;
            var concreteHasSetter = concreteSubscript.HasSetter;
            if ((protoHasGetter && !concreteHasGetter) || (protoHasSetter && !concreteHasSetter))
                return Fail(BindingItemKind.Subscript, subscriptKey, "the conforming type's subscript is missing a required accessor");

            var skipReason = MemberEmissionValidator.CanEmitSubscript(
                concreteSubscript, _typeDatabase, out _, out var concreteReturnType);
            if (skipReason != null)
                return Fail(BindingItemKind.Subscript, subscriptKey, $"the conforming type's subscript cannot be emitted ({skipReason})");

            // Check return type compatibility (CS0738)
            var interfaceReturnType = GetInterfaceSubscriptReturnType(protoSubscript, protocolDecl, boundGenericsHandler);
            if (!AreTypesCompatible(interfaceReturnType, concreteReturnType, conformingTypeName))
                return Fail(BindingItemKind.Subscript, subscriptKey, $"subscript return type mismatch: the interface declares '{interfaceReturnType}', the conforming type emits '{concreteReturnType}'");
        }

        // For each INTERFACE METHOD requirement (instance only):
        var emittedCSharpKeys = new HashSet<string>();
        var emittedResolvedSignatures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var protoMethod in protocolDecl.Methods)
        {
            if (protoMethod.IsConstructor || protoMethod.MethodType == MethodType.Static) continue;
            // Effective* keys keep the validator's emitted-set iteration in lockstep with the emitter:
            // a label-only-overload pair iterates as two distinct requirements (distinct slot/projected
            // keys), so each is matched against its own concrete counterpart instead of collapsing to one.
            var methodKey = ProtocolMethodDisambiguator.EffectiveRawKey(protoMethod, protocolDecl, _typeDatabase);
            if (!requiredMethods.Add(methodKey)) continue;

            // Skip methods that won't appear in the interface (mirrors ProtocolHandler gates)
            if (IsMethodSkippedFromInterface(protoMethod, boundGenericsHandler, protocolDecl))
                continue;

            var projectedKey = ProtocolMethodDisambiguator.EffectiveProjectedKey(protoMethod, protocolDecl, _typeDatabase, propertyNames: null);
            if (!emittedCSharpKeys.Add(projectedKey))
                continue;

            var resolvedSignature = BuildInterfaceMethodSignature(protoMethod, protocolDecl);
            if (!emittedResolvedSignatures.Add(resolvedSignature))
                continue;

            // Find matching method in CONCRETE TYPE
            var concreteMethod = FindMatchingMethod(concreteType, protoMethod, protocolDecl, out var witnessIsAmbiguous);
            if (concreteMethod == null)
            {
                // Check if a protocol extension provides a default implementation
                if (_extensionDefaultsIndex != null)
                {
                    conformanceNames ??= GetQualifiedConformanceNames(concreteType);
                    if (_extensionDefaultsIndex.HasMethodDefault(qualifiedName, protoMethod, conformanceNames))
                        continue; // Satisfied by extension default
                }
                return Fail(BindingItemKind.Method, protoMethod.Name, "no matching method on the conforming type and no protocol-extension default provides one");
            }

            var skipReason = MemberEmissionValidator.CanEmitMethod(
                concreteMethod, _typeDatabase, out _, out var concreteReturnType);
            if (skipReason != null)
            {
                // The concrete type has the method but can't emit it. If the interface will carry a
                // DIM for this requirement, the conformer leans on it instead of providing a witness
                // (mirrors the instance-property CanEmit rescue below). Use the SAME predicate the
                // interface emitter uses to decide DIM emission — direct OR inherited sub-protocol
                // default — so the validator and emitter agree; otherwise drop the conformance (CS0535).
                if (_extensionDefaultsIndex != null &&
                    _extensionDefaultsIndex.HasMethodDefault(qualifiedName, protoMethod))
                    continue; // Satisfied by DIM in interface
                return Fail(BindingItemKind.Method, protoMethod.Name, $"the conforming type's method cannot be emitted ({skipReason}) and no default interface member covers it");
            }

            // Agreement gate: the witness passes the lightweight CanEmitMethod, but the real emitter
            // applies additional gates (async on an unspecialized generic parent, parent-internal
            // async/closure, variadic generic pack, tuple-element marshalling, constrained-extension
            // and CSM routing). A genuine Skip means the member won't be emitted; RoutedElsewhere
            // means it's emitted only as a sibling extension method (which doesn't implement the
            // instance interface). Either way the conformance must drop. Synthesized members ARE
            // emitted, so they still satisfy the requirement.
            var methodEmission = emissionPipeline.ValidateMethodEmission(concreteMethod, emissionValidationCtx);
            if (!methodEmission.ShouldEmit && !methodEmission.IsSynthesized)
            {
                // Agreement gate: the emitter would skip this witness. If the interface will carry a
                // DIM for this requirement, the conformer leans on it (mirrors the instance-property
                // agreement-gate rescue). Use the SAME predicate the interface emitter uses — direct
                // OR inherited sub-protocol default — so validator and emitter agree; else drop (CS0535).
                if (_extensionDefaultsIndex != null &&
                    _extensionDefaultsIndex.HasMethodDefault(qualifiedName, protoMethod))
                    continue; // Satisfied by DIM in interface
                return Fail(BindingItemKind.Method, protoMethod.Name, "the conforming type's method is skipped or routed to a sibling extension class at emission, and no default interface member covers it");
            }

            // Handler-layer agreement: the async closure bridge gate deliberately does NOT live in
            // ValidateMethodEmission. The closure shape itself is supported — what decides whether
            // the (context, startFunc) bridge has a Swift adapter is the CONTAINING member's wrapper
            // flavor, which only the emitter handlers know. So the pipeline above says "emit" while
            // the handler skips, the interface keeps the requirement, and the conformer omits its
            // witness (CS0535). Mirror the handler gate here so the conformance list tracks what the
            // class body will actually contain.
            if (HasUnbridgeableAsyncClosure(concreteMethod))
            {
                if (_extensionDefaultsIndex != null &&
                    _extensionDefaultsIndex.HasMethodDefault(qualifiedName, protoMethod))
                    continue; // Satisfied by DIM in interface
                return Fail(BindingItemKind.Method, protoMethod.Name, "the conforming type's method takes an async closure with no Swift bridge adapter, and no default interface member covers it");
            }

            // Handler-layer agreement for a witness lifted to async by its isolation: the class body
            // withholds it when the call its wrapper awaits would reach a same-named declared-async
            // sibling instead (BaseHandler.HandleBaseDecl), so the interface member would have no witness.
            if (SwiftOverloadCallPinning.LiftedCallWinner(concreteMethod, _typeDatabase) is { } liftedRival)
            {
                if (_extensionDefaultsIndex != null &&
                    _extensionDefaultsIndex.HasMethodDefault(qualifiedName, protoMethod))
                    continue; // Satisfied by DIM in interface
                return Fail(BindingItemKind.Method, protoMethod.Name, $"the conforming type's method is withheld because the call its wrapper awaits would reach '{SwiftOverloadCallPinning.DescribeRival(liftedRival)}' instead, and no default interface member covers it");
            }

            // Check C# name parity: the concrete type's method is emitted via GetPublicMethodName
            // with the concrete type's property names. If a property collision causes a "Method"
            // suffix, the emitted name won't match the interface member name → CS0535.
            // GetPublicMethodName accounts for Get prefix (noun-only + return value), Async suffix,
            // and property collision — so we must use it, not just ToPascalCase.
            // The witness is named in the body of the type that declares it, which for an inherited
            // witness is the ancestor, against that ancestor's properties rather than the conformer's.
            var witnessOwner = concreteMethod.ParentDecl as TypeDecl ?? concreteType;
            var concretePropertyNames = new HashSet<string>(
                DeclaredProperties(witnessOwner).Select(p => NameProvider.GetPropertyName(p)));
            // The emitter shapes this method's name against the NSObject properties an ObjC-rooted
            // class inherits, not just the type's own declared ones. Predicting the name from the
            // declared properties alone reads `handle(url:)` as `Handle`, matches the interface
            // slot, and keeps a conformance the emitter then contradicts by emitting `HandleMethod`
            // — the class ends up declaring an interface member it never defines (CS0535). Seed
            // from the same fact the emitter seeds from so the prediction tracks the emission.
            NameProvider.SeedObjCRootedInheritedPropertyNames(concretePropertyNames, witnessOwner);
            // Likewise the members the generator adds to the type's C# projection (the Payload
            // handle, a Buffer-backed struct's PayloadBuffer and Buffer): a witness projecting onto
            // one is emitted with the method rename, so the prediction must see them too.
            NameProvider.AddSynthesizedMemberNames(witnessOwner, _typeDatabase, concretePropertyNames);
            // Predict via ForMethod — the SAME context builder the emitted name
            // (MethodEnvironment.CSharpMethodName) derives from — so the prediction can never
            // silently drop a collision-shaping axis (e.g. ParentGenericParameterNames: a witness
            // `t(duration:)` on a generic `Container<T>` emits as `TMethod`; a hand-rolled
            // positional call here would predict `T`, keep the conformance, and strand the
            // interface member unimplemented — CS0535).
            var concreteNameCtx = PublicMethodNameContext.ForMethod(concreteMethod, concretePropertyNames);
            // …and fold in the overload disambiguation the class body will apply. This validator runs
            // BEFORE HandleBaseDecl emits the same body, so it cannot read the emitted name off the decl;
            // it resolves the SAME memoized per-type map the emission loop will read, which is why that
            // map is a pure function of the type's members rather than loop-local state. A witness that
            // shares a projected key with a sibling emits as e.g. `ConfigureZebra`, and predicting the
            // bare `Configure` here would keep a conformance the class never satisfies (CS0535).
            var concreteOverloadName = OverloadNameDisambiguator.ForMethod(concreteMethod, _typeDatabase);
            if (concreteOverloadName.IsRefused)
                return Fail(BindingItemKind.Method, protoMethod.Name, "the conforming type's method is dropped as a duplicate C# signature at emission");
            // A witness whose Swift-level signature key an earlier sibling already holds never emits:
            // the C# method its name resolves to belongs to that sibling, a different Swift function
            // (two existential parameters of different protocols both key as `AnyType`). Binding the
            // requirement to that name — directly or through a bridge — would dispatch to the wrong
            // witness, so the requirement has no C# witness at all.
            if (IsShadowedByEarlierSibling(concreteMethod, emissionPipeline, emissionValidationCtx))
            {
                if (_extensionDefaultsIndex != null &&
                    _extensionDefaultsIndex.HasMethodDefault(qualifiedName, protoMethod))
                    continue; // Satisfied by DIM in interface
                return Fail(BindingItemKind.Method, protoMethod.Name, "the conforming type's method is dropped at emission because an earlier method has the same Swift signature key, so its C# name belongs to a different Swift function, and no default interface member covers it");
            }
            if (concreteOverloadName.NameInput != null)
                concreteNameCtx = concreteNameCtx with { MethodName = concreteOverloadName.NameInput };
            // Once the witness is emitted its stamped name is the truth: the emission loop can still
            // move it off the predicted name (a sibling already holding `ReadingMethod` escalates the
            // collision-renamed witness to `ReadingScaledBy`), and a bridge forwarding to the
            // predicted name would then call that sibling. The bridges are collected again after the
            // type's methods are emitted, so they forward to the name the witness actually took.
            var concreteEmittedName = EmittedName(concreteMethod) ?? NameProvider.GetPublicMethodName(concreteNameCtx);

            // The interface method's name, shaped exactly as ProtocolHandler shapes it — including the
            // interface's own emitted property names, which rename a colliding method `Foo` to
            // `FooMethod` on the interface just as they do on a type.
            var interfaceMethodName = GetInterfaceMethodName(protoMethod, protocolDecl, qualifiedName);

            // A synchronous Swift method can witness an async requirement. The interface then declares
            // the Task-returning `…Async` form while the type emits the plain synchronous method, so the
            // two can only meet through a bridge that completes the task with the synchronous result.
            var witnessIsSyncForAsync = protoMethod.IsAsync && !concreteMethod.IsAsync;
            var witnessReturnAsRequired = witnessIsSyncForAsync
                ? (concreteReturnType == "void" ? "Task" : $"Task<{concreteReturnType}>")
                : concreteReturnType;

            // Return type compatibility (CS0738). For an @objc protocol, Swift accepts a method returning
            // a non-optional reference as the witness of a requirement returning it optional, and C#
            // accepts `string` implementing `string?`. A pure-Swift protocol does not: there the
            // non-optional method is an overload, not the witness (see IsNullableReferenceWidening).
            var interfaceReturnType = GetInterfaceMethodReturnType(protoMethod, protocolDecl, boundGenericsHandler);
            var returnCompatible = AreTypesCompatible(interfaceReturnType, witnessReturnAsRequired, conformingTypeName)
                || (protocolDecl.IsObjC && !witnessIsSyncForAsync
                    && IsNullableReferenceWidening(interfaceReturnType, witnessReturnAsRequired,
                        concreteMethod.CSSignature.FirstOrDefault()?.SwiftTypeSpec, conformingTypeName));

            // Parameter type compatibility (CS0535/CS0738). The interface emits projected types for
            // protocol params (e.g., τ_0_0 → AnyType), but the concrete type uses its actual types
            // (e.g., AnyDifferentiable). If these don't match, C# will reject the conformance.
            var paramsCompatible = AreMethodParamsCompatible(protoMethod, concreteMethod, protocolDecl, conformingTypeName);

            // Swift takes a method as a requirement's witness only under the requirement's full name:
            // the same argument labels, and inout in the same places. The lookup's key is label-blind,
            // so a lone same-typed method with other labels (`scale(times:)` against `scale(by:)`) can
            // come back; in Swift it is an overload, and the requirement is witnessed by its
            // protocol-extension default. Without a default there is no witness on this type at all.
            if (!HasRequirementFullName(protoMethod, concreteMethod))
            {
                if (_extensionDefaultsIndex == null
                    || !_extensionDefaultsIndex.HasMethodDefault(qualifiedName, ProtocolExtensionEmitter.BuildMethodKey(protoMethod), conformanceNames ??= GetQualifiedConformanceNames(concreteType)))
                    return Fail(BindingItemKind.Method, protoMethod.Name, $"no witness: the conforming type's '{ProtocolExtensionEmitter.AbiLabelKey(concreteMethod)}' differs from the requirement's '{ProtocolExtensionEmitter.AbiLabelKey(protoMethod)}' by its argument labels, so in Swift it is an overload, and no protocol-extension default provides the requirement");
                // The default interface member covers the requirement unless the overload, emitted
                // under the interface member's name and signature, would implement it implicitly. Then
                // the type implements the member explicitly and reaches Swift's default itself.
                if (concreteEmittedName != interfaceMethodName || witnessIsSyncForAsync || !returnCompatible || !paramsCompatible)
                    continue;
                if (TryBuildRequirementBridge(protoMethod, concreteMethod, concreteType, protocolDecl,
                        interfaceMethodName, interfaceReturnType, concreteEmittedName, witnessIsSyncForAsync, out var forward,
                        forwardToSwiftWitness: true))
                {
                    bridges?.Add(forward);
                    continue;
                }
                return Fail(BindingItemKind.Method, protoMethod.Name, $"the conforming type's '{ProtocolExtensionEmitter.AbiLabelKey(concreteMethod)}' is an overload of the requirement '{ProtocolExtensionEmitter.AbiLabelKey(protoMethod)}' (its argument labels differ), its C# member '{concreteEmittedName}' would implement the interface member in place of the requirement's protocol-extension default, and the default cannot be reached through the protocol's existential to implement the member explicitly");
            }

            if (concreteEmittedName == interfaceMethodName && !witnessIsSyncForAsync)
            {
                if (!returnCompatible)
                    return Fail(BindingItemKind.Method, protoMethod.Name, DescribeReturnMismatch(interfaceReturnType, concreteReturnType, concreteMethod, conformingTypeName));
                if (!paramsCompatible)
                    return Fail(BindingItemKind.Method, protoMethod.Name, "parameter type mismatch between the interface requirement and the conforming type's method");
                continue;
            }

            // The names diverge. The interface's name is the protocol's resolved name and the type's
            // public name is its own; neither is renamed toward the other. When the type's method is
            // the requirement's real Swift witness, the type implements the interface member
            // explicitly under the interface's name and forwards to its public method — by name, so
            // only when the lookup singled out that method (two same-labelled methods whose types
            // both project to AnyType leave the witness undetermined, and forwarding to the first
            // would send the other requirement to the wrong Swift function).
            // An inherited witness is named by its declaring class's emission, which may or may not have
            // run yet. When a sibling there predicts the same C# name with the same arity, that emission
            // moves the witness off the name or drops it, and a bridge to the predicted name could reach
            // the sibling. The bridge is refused, so the decision does not depend on emission order.
            var inheritedWitnessNameContested = !ReferenceEquals(witnessOwner, concreteType)
                && IsPredictedNameContested(concreteMethod, witnessOwner, concretePropertyNames,
                    NameProvider.GetPublicMethodName(concreteNameCtx));
            if (returnCompatible && paramsCompatible && !witnessIsAmbiguous && !inheritedWitnessNameContested
                && TryBuildRequirementBridge(protoMethod, concreteMethod, concreteType, protocolDecl,
                    interfaceMethodName, interfaceReturnType, concreteEmittedName, witnessIsSyncForAsync, out var bridge))
            {
                bridges?.Add(bridge);
                continue;
            }

            // No bridge (the type's method is not the requirement's own witness, or the interface's
            // signature cannot be restated): a default interface member, when the interface carries
            // one, satisfies the requirement as it does for every other unmatched witness above.
            // The type's own method keeps its distinct C# name, so the two cannot collide.
            if (_extensionDefaultsIndex != null &&
                _extensionDefaultsIndex.HasMethodDefault(qualifiedName, protoMethod))
                continue; // Satisfied by DIM in interface

            if (witnessIsAmbiguous)
                return Fail(BindingItemKind.Method, protoMethod.Name, $"emitted-name divergence: the interface declares '{interfaceMethodName}', and the conforming type has several same-labelled '{protoMethod.Name}' methods whose types project alike, so which one witnesses the requirement cannot be told apart to forward to it");
            return Fail(BindingItemKind.Method, protoMethod.Name, $"emitted-name divergence: the interface declares '{interfaceMethodName}' but the conforming type emits '{concreteEmittedName}', and the method cannot be bridged under the interface's name");
        }

        // Static methods: lenient validation. If the concrete type HAS a matching static method,
        // validate emitted name parity, return type, and parameter compatibility (same checks
        // as instance methods). If it doesn't, the static virtual default satisfies the
        // interface. Same rationale as static property validation above.
        foreach (var protoMethod in protocolDecl.Methods)
        {
            if (protoMethod.IsConstructor || protoMethod.MethodType != MethodType.Static) continue;
            var methodKey = ProtocolSignatureHelper.GetMethodSignatureKey(protoMethod, _typeDatabase, protocolDecl);
            if (!requiredMethods.Add(methodKey)) continue;
            if (IsMethodSkippedFromInterface(protoMethod, boundGenericsHandler, protocolDecl))
                continue;

            var concreteMethod = FindMatchingStaticMethod(concreteType, protoMethod, protocolDecl);
            if (concreteMethod == null)
                continue; // Static virtual default satisfies the interface

            var skipReason = MemberEmissionValidator.CanEmitMethod(
                concreteMethod, _typeDatabase, out _, out var concreteReturnType);
            if (skipReason != null)
                return Fail(BindingItemKind.Method, protoMethod.Name, $"the conforming type's static method cannot be emitted ({skipReason})");

            // Agreement gate (same rationale as the instance-method path): drop the conformance if
            // the emitter would Skip or route the witness elsewhere.
            var staticMethodEmission = emissionPipeline.ValidateMethodEmission(concreteMethod, emissionValidationCtx);
            if (!staticMethodEmission.ShouldEmit && !staticMethodEmission.IsSynthesized)
                return Fail(BindingItemKind.Method, protoMethod.Name, "the conforming type's static method is skipped or routed to a sibling extension class at emission");

            // Handler-layer agreement — see the instance-method path for the rationale, including
            // its DIM rescue: a requirement the interface satisfies with a default interface member
            // does not need this witness at all, so an unbridgeable witness is no reason to drop the
            // conformance. Static requirements reach the interface through the same protocol-
            // extension default path (C# 11 static abstract members can carry a default body), so
            // the rescue applies identically here; omitting it made the static path drop
            // conformances the instance path would have kept for the same shape.
            if (HasUnbridgeableAsyncClosure(concreteMethod))
            {
                if (_extensionDefaultsIndex != null &&
                    _extensionDefaultsIndex.HasMethodDefault(qualifiedName, protoMethod))
                    continue; // Satisfied by DIM in interface
                return Fail(BindingItemKind.Method, protoMethod.Name, "the conforming type's static method takes an async closure with no Swift bridge adapter, and no default interface member covers it");
            }

            if (SwiftOverloadCallPinning.LiftedCallWinner(concreteMethod, _typeDatabase) is { } liftedStaticRival)
            {
                if (_extensionDefaultsIndex != null &&
                    _extensionDefaultsIndex.HasMethodDefault(qualifiedName, protoMethod))
                    continue; // Satisfied by DIM in interface
                return Fail(BindingItemKind.Method, protoMethod.Name, $"the conforming type's static method is withheld because the call its wrapper awaits would reach '{SwiftOverloadCallPinning.DescribeRival(liftedStaticRival)}' instead, and no default interface member covers it");
            }

            // Check C# name parity (same logic as instance methods)
            var witnessOwner = concreteMethod.ParentDecl as TypeDecl ?? concreteType;
            var concretePropertyNames = new HashSet<string>(
                DeclaredProperties(witnessOwner).Select(p => NameProvider.GetPropertyName(p)));
            // The emitter shapes this method's name against the NSObject properties an ObjC-rooted
            // class inherits, not just the type's own declared ones. Predicting the name from the
            // declared properties alone reads `handle(url:)` as `Handle`, matches the interface
            // slot, and keeps a conformance the emitter then contradicts by emitting `HandleMethod`
            // — the class ends up declaring an interface member it never defines (CS0535). Seed
            // from the same fact the emitter seeds from so the prediction tracks the emission.
            NameProvider.SeedObjCRootedInheritedPropertyNames(concretePropertyNames, witnessOwner);
            // Same ForMethod parity rationale as the instance-method path above: the prediction
            // must fold in every axis the emission folds in (ParentGenericParameterNames included).
            var concreteEmittedName = NameProvider.GetPublicMethodName(
                PublicMethodNameContext.ForMethod(concreteMethod, concretePropertyNames));

            var protoReturnTypeSpec = protoMethod.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
            bool protoHasReturn = protoReturnTypeSpec != null && !protoReturnTypeSpec.IsEmptyTuple;
            var protoIsSelfReturning = MethodEnvironment.IsSelfReturningMethod(protoMethod);
            var interfaceMethodName = NameProvider.GetPublicMethodName(
                protoMethod.Name, protoMethod.IsAsync,
                hasReturnValue: protoHasReturn,
                isSelfReturning: protoIsSelfReturning,
                parameterCount: protoMethod.CSSignature.Skip(1).Count(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !a.SwiftTypeSpec.IsEmptyTuple),
                isMutating: protoMethod.IsMutating);

            // A diverged static name is compile-benign, unlike the instance path: the interface
            // member is a `static virtual` with a throwing default body, so a concrete member
            // emitted under a different C# name (e.g. `TMethod` after a generic-parameter
            // collision rename) simply leaves the default in place — the same shape as the
            // member-absent case above. Dropping the whole conformance here would trade a
            // compile-safe kept conformance for CS0311 on every generic constraint.
            if (concreteEmittedName != interfaceMethodName)
                continue;

            // The names agree, so C# binds the `static virtual` member to whatever public static
            // method the type emits under that name. When this witness is a primary-signature
            // duplicate it never emits and that method is a sibling's — a different Swift function —
            // so keeping the conformance would dispatch the requirement to the wrong witness (see the
            // instance-method path). The default body cannot help: the sibling still binds over it.
            if (IsShadowedByEarlierSibling(concreteMethod, emissionPipeline, emissionValidationCtx))
                return Fail(BindingItemKind.Method, protoMethod.Name, "the conforming type's static method is dropped at emission because an earlier method has the same Swift signature key, and the method that takes its C# name is a different Swift function");

            // Same unspellable-Self leniency as the static property path: a static requirement
            // that references Self degrades to AnyType in a non-Self-requirement interface, but
            // the `static virtual` throwing default makes the signature mismatch compile-benign,
            // so it must not sink the whole conformance (CS0311 on every generic constraint).
            var staticMismatchIsUnspellableSelf = !protocolDecl.HasSelfRequirement
                && protoMethod.CSSignature.Any(a => EveryProtocolEmitter.ContainsSelfTypeParam(a.SwiftTypeSpec));

            // Check return type compatibility (CS0738)
            var interfaceReturnType = GetInterfaceMethodReturnType(protoMethod, protocolDecl, boundGenericsHandler);
            // An @objc static requirement returning an optional reference takes a non-optional witness
            // as the instance path's does (see IsNullableReferenceWidening).
            if (!AreTypesCompatible(interfaceReturnType, concreteReturnType, conformingTypeName)
                && !(protocolDecl.IsObjC && IsNullableReferenceWidening(interfaceReturnType, concreteReturnType,
                    concreteMethod.CSSignature.FirstOrDefault()?.SwiftTypeSpec, conformingTypeName))
                && !staticMismatchIsUnspellableSelf)
                return Fail(BindingItemKind.Method, protoMethod.Name, $"static return type mismatch: the interface declares '{interfaceReturnType}', the conforming type emits '{concreteReturnType}'");

            // Check parameter type compatibility (CS0535/CS0738)
            if (!AreMethodParamsCompatible(protoMethod, concreteMethod, protocolDecl, conformingTypeName)
                && !staticMismatchIsUnspellableSelf)
                return Fail(BindingItemKind.Method, protoMethod.Name, "static parameter type mismatch between the interface requirement and the conforming type's method");
        }

        // Recursively validate inherited protocol requirements.
        // When C# interface uses inheritance (IDrawable : IDescribable), the concrete type
        // must satisfy all inherited interface members too.
        foreach (var inheritedProtoSpec in protocolDecl.InheritedProtocols)
        {
            if (inheritedProtoSpec.Name is "Swift.AnyObject" or "AnyObject")
                continue;
            if (inheritedProtoSpec.NameWithoutModule is "Sendable" or "Escapable" or "Copyable" or "SendableMetatype")
                continue;

            // Skip cross-module protocols — must match ProtocolHandler.GetInheritedInterfaceList
            var inheritedModule = inheritedProtoSpec.Module;
            var currentModule = protocolDecl.ModuleDecl?.Name;
            if (!string.IsNullOrEmpty(inheritedModule) && !string.IsNullOrEmpty(currentModule) &&
                inheritedModule != currentModule)
                continue;

            // Only validate same-module protocols (cross-module ones are resolved at link time)
            var inheritedDecl = FindProtocol(inheritedProtoSpec.NameWithoutModule)
                             ?? FindProtocol(inheritedProtoSpec.Name);
            if (inheritedDecl == null)
                continue;

            // Skip protocols with PAT/Self — their interfaces are generic and aren't
            // included in the C# interface inheritance list
            var swiftTypeName = SwiftTypeName.FromTypeSpec(inheritedProtoSpec);
            if (_typeDatabase.TryGetTypeRecord(swiftTypeName, out var inheritedRecord))
            {
                if (inheritedRecord.Flags.HasFlag(TypeRecordFlags.HasAssociatedTypes) ||
                    inheritedRecord.Flags.HasFlag(TypeRecordFlags.HasSelfRequirement))
                    continue;
            }

            // Skip underscore-suppressed protocols — their interfaces aren't emitted
            if (_emissionContext != null && swiftTypeName != null &&
                _emissionContext.IsUnderscoreSuppressed(swiftTypeName.ToString()))
                continue;

            var inherited = Validate(concreteType, inheritedDecl, visited, bridges);
            if (!inherited.Satisfied)
            {
                // Carry the inherited protocol's own gap up rather than restating it as "an inherited
                // protocol failed" — the actionable requirement is the one deep in the chain, and the
                // recorded row already names the protocol the conformance was declared on.
                return inherited.Gap is { } inheritedGap
                    ? new ConformanceValidation(false, inheritedGap)
                    : Fail(BindingItemKind.Type, inheritedDecl.Name, "inherited protocol requirements are not fully implementable");
            }
        }

        return ConformanceValidation.Ok;
    }

    /// <summary>
    /// The outcome of a conformance check: whether the type can fully implement the protocol and, when
    /// it cannot, the first requirement that blocked it.
    /// </summary>
    private readonly record struct ConformanceValidation(bool Satisfied, ConformanceGap? Gap)
    {
        /// <summary>The conformance is fully implementable — no gap.</summary>
        public static ConformanceValidation Ok => new(true, null);
    }

    /// <summary>
    /// Gets interface property type using SAME projection as ProtocolHandler.EmitInterfaceProperty.
    /// </summary>
    private string GetInterfacePropertyType(PropertyDecl protoProperty, ProtocolDecl protocolContext, BoundGenericsHandler boundGenericsHandler)
    {
        if (protoProperty.SwiftTypeSpec is AssociatedTypeReferenceSpec)
            return "?";  // PAT - should have been filtered earlier

        // Use factory with GenericContext for all types including bound generics
        // For Self-requirement protocols, map τ_0_0 → TSelf
        var genericContext = protocolContext.HasSelfRequirement
            ? GenericContext.ForProtocolSelf()
            : GenericContext.Empty;

        var factory = new TypeProjectionFactory();
        var projection = factory.Project(protoProperty.SwiftTypeSpec, new ProjectionContext
        {
            TypeDatabase = _typeDatabase,
            IsParameter = false,
            GenericContext = genericContext
        });
        if (projection != null)
            return projection.PublicType;

        // Bound generic fallback: produce full type name with generic args
        if (protoProperty.SwiftTypeSpec is NamedTypeSpec propBoundGeneric && propBoundGeneric.ContainsGenericParameters)
        {
            return boundGenericsHandler.TranslateBoundGenericTypeToCSharp(protoProperty.SwiftTypeSpec, genericContext);
        }

        return _typeDatabase.GetTypeRecordOrAnyType(protoProperty.SwiftTypeSpec).CSharpTypeName.FullyQualifiedName;
    }

    /// <summary>
    /// Gets interface method return type using SAME projection as ProtocolHandler.EmitInterfaceMethod.
    /// </summary>
    private string GetInterfaceMethodReturnType(MethodDecl protoMethod, ProtocolDecl protocolContext, BoundGenericsHandler boundGenericsHandler)
    {
        var returnType = "void";

        if (protoMethod.CSSignature.Count > 0)
        {
            var returnArg = protoMethod.CSSignature[0];
            if (returnArg.SwiftTypeSpec is not TupleTypeSpec tuple || !tuple.IsEmptyTuple)
            {
                // Try factory-based projection with GenericContext
                // For Self-requirement protocols, map τ_0_0 → TSelf
                var genericContext = protocolContext.HasSelfRequirement
                    ? GenericContext.ForProtocolSelf()
                    : GenericContext.Empty;

                var methodFactory = new TypeProjectionFactory();
                var methodProjection = methodFactory.Project(returnArg.SwiftTypeSpec, new ProjectionContext
                {
                    TypeDatabase = _typeDatabase,
                    IsParameter = false,
                    GenericContext = genericContext
                });
                if (methodProjection != null)
                {
                    returnType = methodProjection.PublicType;
                }
                else if (returnArg.SwiftTypeSpec is AssociatedTypeReferenceSpec assocRef)
                {
                    returnType = ProtocolSignatureHelper.MapAssociatedTypeToGenericParam(assocRef, protocolContext);
                }
                else if (returnArg.SwiftTypeSpec is NamedTypeSpec retBoundGeneric && retBoundGeneric.ContainsGenericParameters)
                {
                    returnType = boundGenericsHandler.TranslateBoundGenericTypeToCSharp(returnArg.SwiftTypeSpec, genericContext);
                }
                else
                {
                    returnType = _typeDatabase.GetTypeRecordOrAnyType(returnArg.SwiftTypeSpec).CSharpTypeName.FullyQualifiedName;
                }
            }
        }

        // Handle async methods
        if (protoMethod.IsAsync)
        {
            if (returnType == "void")
                returnType = "Task";
            else
                returnType = $"Task<{returnType}>";
        }

        return returnType;
    }

    private string BuildInterfaceMethodSignature(MethodDecl protoMethod, ProtocolDecl protocolContext)
    {
        var returnTypeSpec = protoMethod.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
        bool hasReturnValue = returnTypeSpec != null && !returnTypeSpec.IsEmptyTuple;
        var isSelfReturning = MethodEnvironment.IsSelfReturningMethod(protoMethod);
        var methodName = NameProvider.GetPublicMethodName(ProtocolMethodDisambiguator.EffectiveNameInput(protoMethod, protocolContext, _typeDatabase), protoMethod.IsAsync, hasReturnValue: hasReturnValue, isSelfReturning: isSelfReturning,
            parameterCount: protoMethod.CSSignature.Skip(1).Count(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !a.SwiftTypeSpec.IsEmptyTuple),
            isMutating: protoMethod.IsMutating);

        var visibleGenericNames = BaseHandler.CollectVisibleGenericParamNames(protoMethod);
        var parameterTypes = new List<string>();
        for (int i = 1; i < protoMethod.CSSignature.Count; i++)
        {
            var arg = protoMethod.CSSignature[i];
            // Skip debug params and empty tuple () params (zero-sized Void) — must match ProtocolHandler emission
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg))
                continue;
            if (arg.SwiftTypeSpec.IsEmptyTuple)
                continue;
            var typeSpecForKey = ProtocolSignatureHelper.StripOptionalClassLikeForOverloadIdentity(
                arg.SwiftTypeSpec, _typeDatabase, visibleGenericNames);
            var projected = ResolveInterfaceMethodTypeName(typeSpecForKey, isParameter: true, protocolContext);
            parameterTypes.Add(ProtocolSignatureHelper.NormalizeParamTypeForOverloadIdentity(projected, arg.SwiftTypeSpec, _typeDatabase));
        }

        // Add CancellationToken to async method signatures (matches ProtocolHandler interface emission)
        if (protoMethod.IsAsync)
        {
            parameterTypes.Add("System.Threading.CancellationToken");
        }

        return $"{methodName}({string.Join(",", parameterTypes)})";
    }

    private string ResolveInterfaceMethodTypeName(TypeSpec swiftTypeSpec, bool isParameter, ProtocolDecl protocolContext)
    {
        return ProtocolSignatureHelper.ProjectTypeToCSharp(swiftTypeSpec, _typeDatabase, protocolContext, isParameter);
    }

    /// <summary>
    /// Gets interface subscript return type using SAME projection as ProtocolHandler.EmitInterfaceSubscript.
    /// </summary>
    private string GetInterfaceSubscriptReturnType(SubscriptDecl protoSubscript, ProtocolDecl protocolContext, BoundGenericsHandler boundGenericsHandler)
    {
        // Factory-based projection with GenericContext
        // For Self-requirement protocols, map τ_0_0 → TSelf
        var genericContext = protocolContext.HasSelfRequirement
            ? GenericContext.ForProtocolSelf()
            : GenericContext.Empty;

        var subscriptFactory = new TypeProjectionFactory();
        var subscriptProjection = subscriptFactory.Project(protoSubscript.ReturnTypeSpec, new ProjectionContext
        {
            TypeDatabase = _typeDatabase,
            IsParameter = false,
            GenericContext = genericContext
        });
        if (subscriptProjection != null)
            return subscriptProjection.PublicType;

        if (protoSubscript.ReturnTypeSpec is AssociatedTypeReferenceSpec assocRef)
            return ProtocolSignatureHelper.MapAssociatedTypeToGenericParam(assocRef, protocolContext);

        // Bound generic fallback
        if (protoSubscript.ReturnTypeSpec is NamedTypeSpec subBoundGeneric && subBoundGeneric.ContainsGenericParameters)
        {
            return boundGenericsHandler.TranslateBoundGenericTypeToCSharp(protoSubscript.ReturnTypeSpec, genericContext);
        }

        return _typeDatabase.GetTypeRecordOrAnyType(protoSubscript.ReturnTypeSpec).CSharpTypeName.FullyQualifiedName;
    }

    /// <summary>
    /// Yields the type itself, then walks the ResolvedSuperclass chain for class types.
    /// Stops at the first non-emittable ancestor (one with unsupported generic constraints),
    /// because flat emission means there is no valid C# inheritance chain beyond that point.
    /// For non-class types (structs, enums), yields only the type itself.
    /// </summary>
    internal static IEnumerable<TypeDecl> GetEmittableAncestors(TypeDecl type)
    {
        yield return type;

        if (type is not ClassDecl classDecl)
            yield break;

        var current = classDecl;
        while (current.HasResolvedSuperclass)
        {
            var ancestor = current.ResolvedSuperclass!;
            if (TypeSkipConditions.ClassAncestorWillBeSkipped(ancestor))
                yield break; // Stop — can't see past a non-emittable ancestor
            yield return ancestor;
            current = ancestor;
        }
    }

    /// <summary>
    /// Finds matching property in concrete type or its emittable ancestors by name.
    /// </summary>
    private static PropertyDecl? FindMatchingProperty(TypeDecl type, PropertyDecl protoProperty, bool isStatic = false)
    {
        foreach (var ancestor in GetEmittableAncestors(type))
        {
            var match = ancestor.Properties.FirstOrDefault(p => p.Name == protoProperty.Name && p.IsStatic == isStatic);
            if (match != null)
                return match;
        }
        return null;
    }

    /// <summary>
    /// True when a static requirement renamed beside its instance twin (<c>StaticMode</c> for
    /// <c>static var mode</c>) would be implemented by a DIFFERENT static property of the conforming
    /// type. C# implements a static interface member implicitly, by name, so a conformer's own
    /// <c>static var staticMode</c> claiming <c>StaticMode</c> first would compile and silently answer
    /// for <c>mode</c> through the interface. Mirrors the type emitters' first-claimant rule, as
    /// <see cref="EmitsStaticPropertyUnderRequirementName"/> does. This is a soundness gate: the wrong
    /// binding compiles, so the compile-and-recover loop cannot see it.
    /// </summary>
    private bool StaticRequirementNameHeldByAnotherProperty(TypeDecl type, PropertyDecl protoProperty)
    {
        if (protoProperty.StaticRequirementDisambiguatedName is null)
            return false;
        var requirementName = NameProvider.GetPropertyBaseName(protoProperty);
        foreach (var ancestor in GetEmittableAncestors(type))
        {
            foreach (var candidate in ancestor.Properties)
            {
                if (PropertyHandler.PropertyNameClaim(candidate, NameProvider.GetPropertyBaseName(candidate)) != requirementName
                    || MemberEmissionValidator.CanEmitProperty(candidate, _typeDatabase, out _, out _) != null)
                    continue;
                return candidate.IsStatic && candidate.Name != protoProperty.Name;
            }
        }
        return false;
    }

    /// <summary>
    /// True when the member the conforming type actually emits under <paramref name="protoProperty"/>'s
    /// name is STATIC. Swift lets one type declare `static let keySize` alongside `var keySize`; C#
    /// does not, so the type emitters keep whichever is declared first and drop the other. When the
    /// survivor is the static one, nothing can implement an instance interface requirement of that
    /// name — not the dropped instance sibling, and not a default interface member either, because
    /// the static member is still what C# finds while resolving the implementation (CS0736).
    ///
    /// This is a compile-error predictor, which normally belongs to the verify-recover loop rather
    /// than to emission. It is kept here because the loop demonstrably cannot recover this shape: the
    /// C# probe does report the CS0736, but the diagnostic lands on the base list of the class
    /// declaration, so the interval map attributes it to the conforming type's whole type surface.
    /// That scope is not leaf-recoverable, coarse withdrawal is unauthorized, and the run ends in
    /// non-convergence — the ENTIRE module fails closed instead of shipping a partial binding.
    /// Removing this predicate therefore trades one dropped conformance for a dropped library. The
    /// standing fix is to make the static/instance name arbitration conformance-aware in the type
    /// emitters (or to let the loop withdraw a conformance edge), after which this predicate can go.
    /// </summary>
    private bool EmitsStaticPropertyUnderRequirementName(TypeDecl type, PropertyDecl protoProperty)
    {
        // Compared by the C# name each property claims, not by Swift name, as the emitters compare:
        // a conformer's static that adopted a protocol's static-requirement rename
        // (StaticRequirementCollisionPass) shares the Swift name but no longer contends for the
        // instance requirement's C# name, and one that took `StaticMode` contends with an instance
        // `staticMode` another protocol requires.
        var requirementName = NameProvider.GetPropertyBaseName(protoProperty);
        foreach (var ancestor in GetEmittableAncestors(type))
        {
            foreach (var candidate in ancestor.Properties)
            {
                if (PropertyHandler.PropertyNameClaim(candidate, NameProvider.GetPropertyBaseName(candidate)) != requirementName)
                    continue;
                // Mirrors the type emitters' first-claimant rule: declaration order decides which
                // sibling keeps the C# name, and a property that cannot be emitted at all never
                // claims it — the emitters reserve the name only after every skip decision.
                if (MemberEmissionValidator.CanEmitProperty(candidate, _typeDatabase, out _, out _) != null)
                    continue;
                return candidate.IsStatic;
            }
        }
        return false;
    }

    /// <summary>
    /// The subscript whose C# indexer implements the interface indexer for <paramref name="protoSubscript"/>.
    /// The key is label-blind, as an indexer is, so among subscripts of one C# index signature it is
    /// the one <see cref="SubscriptHandler"/> gives the indexer: the unlabeled subscript, else the first
    /// declared; its siblings bind as named accessors. When the Swift witness (the sibling with the
    /// requirement's labels) is one of those, the interface indexer would call another subscript's
    /// body: <paramref name="witnessIsNamedAccessor"/> is set and null returned. The contenders are
    /// grouped by the indexer signature the emitter keys them by, not by the requirement key, which
    /// reads types the projection tells apart (two tuples) as one.
    /// </summary>
    private SubscriptDecl? FindMatchingSubscript(TypeDecl type, SubscriptDecl protoSubscript, ProtocolDecl protocolContext, out bool witnessIsNamedAccessor)
    {
        witnessIsNamedAccessor = false;
        var protoKey = ProtocolSignatureHelper.GetSubscriptSignatureKey(protoSubscript, _typeDatabase, protocolContext);
        var protoLabels = NameProvider.GetSubscriptLabelToken(protoSubscript);

        foreach (var ancestor in GetEmittableAncestors(type))
        {
            var matches = ancestor.Subscripts
                .Where(s => !s.IsStatic && ProtocolSignatureHelper.GetSubscriptSignatureKey(s, _typeDatabase, null) == protoKey)
                .ToList();
            if (matches.Count == 0)
                continue;
            if (matches.Count == 1)
                return matches[0];
            bool Emits(SubscriptDecl s) => MemberEmissionValidator.CanEmitSubscript(s, _typeDatabase, out _, out _) == null;
            bool HasRequirementLabels(SubscriptDecl s) => string.Equals(NameProvider.GetSubscriptLabelToken(s), protoLabels, StringComparison.Ordinal);
            var witness = matches.FirstOrDefault(s => HasRequirementLabels(s) && Emits(s));
            var witnessKey = witness == null ? null : SubscriptHandler.GetIndexerSignatureKey(witness, ancestor, _typeDatabase);
            if (witnessKey == null)
                return matches.FirstOrDefault(s => NameProvider.GetSubscriptLabelToken(s).Length == 0 && Emits(s))
                    ?? matches.FirstOrDefault(Emits)
                    ?? matches[0];
            var contenders = matches
                .Where(s => Emits(s) && SubscriptHandler.GetIndexerSignatureKey(s, ancestor, _typeDatabase) == witnessKey)
                .ToList();
            var indexer = contenders.FirstOrDefault(s => NameProvider.GetSubscriptLabelToken(s).Length == 0) ?? contenders[0];
            if (!HasRequirementLabels(indexer))
            {
                witnessIsNamedAccessor = true;
                return null;
            }
            return witness;
        }
        return null;
    }

    /// <summary>
    /// Finds matching method in concrete type or its emittable ancestors by signature.
    /// Falls back to position-aware Self matching for Self-requirement protocols where
    /// τ_0_0 in the protocol resolves to AnyType but the concrete type uses its actual name.
    /// </summary>
    private MethodDecl? FindMatchingMethod(TypeDecl type, MethodDecl protoMethod, ProtocolDecl protocolContext, out bool ambiguous)
    {
        ambiguous = false;
        // Concrete-conformance matching stays async-agnostic (includeAsyncEffect: false) to preserve
        // the existing lenient witness matching — both sides of the comparison must opt out so a
        // requirement and its witness key alike regardless of the async effect.
        var protoKey = ProtocolSignatureHelper.GetMethodSignatureKey(protoMethod, _typeDatabase, protocolContext, includeAsyncEffect: false);

        // This key is label-blind, but the requirement loop iterates a label-only overload family as
        // DISTINCT requirements (Effective* keys). Taking the first keyed match would hand every member
        // of the family the SAME witness, so the second requirement is compared against the first
        // witness's emitted name and reads as a name divergence that drops the whole conformance.
        // Break the tie on the label-derived spelling — a genuine witness carries the requirement's
        // argument labels, so that spelling is the Swift full name on both sides. Ambiguity is the only
        // trigger: a single keyed match, or a family whose labels the parser did not preserve, still
        // resolves exactly as before.
        //
        // The key is also type-coarse: it reads each type through its C# projection, so `any A` and
        // `any B` (both projecting to AnyType) key alike, and the return type is not in it at all.
        // Among the label matches, the one whose Swift types are the requirement's own spelling is the
        // witness. When neither labels nor types single one out, which Swift function witnesses the
        // requirement is not determinable here; the first is still returned (a same-named interface
        // member binds by C# signature, not by this choice), and `ambiguous` tells a caller that would
        // otherwise call the returned method BY NAME on the requirement's behalf not to.
        //
        // Across the class chain the nearest ancestor's pick wins, except that an async requirement takes
        // an inherited async method with its labels over a nearer synchronous one: Swift ranks the
        // matching effect above the nearer declaration (its witness thunk calls the ancestor's method).
        //
        // A nearer pick without the requirement's full name (`scale(times:)` against `scale(by:)`) is an
        // overload in Swift, not the witness: the witness is an ancestor's method that carries the full
        // name, so the walk keeps looking and returns the nearer overload only when no ancestor has one
        // (the caller then looks for a protocol-extension default).
        var protoLabelInput = OverloadNameDisambiguator.BuildLabelDerivedNameInput(protoMethod);
        MethodDecl? synchronousPick = null;
        var synchronousPickIsAmbiguous = false;
        MethodDecl? overloadPick = null;
        var overloadPickIsAmbiguous = false;
        foreach (var ancestor in GetEmittableAncestors(type))
        {
            var pick = PickWitnessIn(ancestor, out var pickIsAmbiguous);
            if (pick == null)
                continue;
            if (!HasRequirementFullName(protoMethod, pick))
            {
                if (overloadPick == null)
                    (overloadPick, overloadPickIsAmbiguous) = (pick, pickIsAmbiguous);
                continue;
            }
            if (protoMethod.IsAsync && !pick.IsAsync)
            {
                if (synchronousPick == null)
                    (synchronousPick, synchronousPickIsAmbiguous) = (pick, pickIsAmbiguous);
                continue;
            }
            // Over a nearer synchronous pick, only an inherited async method Swift could take as the
            // witness wins: the requirement's labels in place, and no `throws` a nonthrowing
            // requirement cannot carry.
            if (synchronousPick != null && (!string.Equals(ProtocolExtensionEmitter.AbiLabelKey(pick),
                    ProtocolExtensionEmitter.AbiLabelKey(protoMethod), StringComparison.Ordinal)
                    || (pick.Throws && !protoMethod.Throws)))
                continue;
            ambiguous = pickIsAmbiguous;
            return pick;
        }
        if (synchronousPick != null)
        {
            ambiguous = synchronousPickIsAmbiguous;
            return synchronousPick;
        }
        if (overloadPick != null)
        {
            ambiguous = overloadPickIsAmbiguous;
            return overloadPick;
        }

        MethodDecl? PickWitnessIn(TypeDecl ancestor, out bool pickAmbiguous)
        {
            pickAmbiguous = false;
            var candidates = ancestor.Methods.Where(m =>
                !m.IsConstructor && m.MethodType != MethodType.Static && IsInterfacePublic(m) &&
                ProtocolSignatureHelper.GetMethodSignatureKey(m, _typeDatabase, null, includeAsyncEffect: false) == protoKey).ToList();
            if (candidates.Count == 0)
                return null;
            if (candidates.Count > 1)
            {
                var labelMatches = candidates.Where(m => string.Equals(
                    OverloadNameDisambiguator.BuildLabelDerivedNameInput(m), protoLabelInput, StringComparison.Ordinal)).ToList();
                var pool = labelMatches.Count > 0 ? labelMatches : candidates;
                if (pool.Count > 1)
                {
                    var exactTypes = pool.Where(m => HasSameSwiftTypes(m, protoMethod)).ToList();
                    // A synchronous and an async overload with the same types: Swift takes the one
                    // whose effect matches the requirement (an async witness cannot satisfy a
                    // synchronous requirement, and an async requirement prefers its async overload).
                    if (exactTypes.Count > 1)
                    {
                        var sameEffect = exactTypes.Where(m => m.IsAsync == protoMethod.IsAsync).ToList();
                        if (sameEffect.Count == 1)
                            return sameEffect[0];
                    }
                    if (exactTypes.Count == 1)
                        return exactTypes[0];
                    pickAmbiguous = true;
                    return exactTypes.Count > 1 ? exactTypes[0] : pool[0];
                }
                if (labelMatches.Count == 1)
                    return labelMatches[0];
            }
            return candidates[0];
        }

        // Fallback: position-aware matching with name normalization.
        // Handles two cases:
        // 1. Self-requirement protocols: τ_0_0 in protocol params resolves to AnyType, but the
        //    concrete type uses its actual type name. Self positions must equal conforming type's C# name.
        // 2. Non-Self protocols: method names differ (e.g., _interpolate vs interpolate) and
        //    name normalization via ToPascalCase resolves the mismatch.
        {
            var conformingRecord = _typeDatabase.GetTypeRecordOrAnyType(
                new NamedTypeSpec(type.SwiftTypeName?.ToString() ?? ""));
            var conformingFqn = conformingRecord.CSharpTypeName.FullyQualifiedName;

            // Only proceed if conforming type resolved (not AnyType)
            if (conformingFqn != "Swift.AnyType")
            {
                foreach (var ancestor in GetEmittableAncestors(type))
                {
                    var match = ancestor.Methods.FirstOrDefault(m =>
                        !m.IsConstructor && m.MethodType != MethodType.Static && IsInterfacePublic(m) &&
                        MatchesWithSelfSubstitution(m, protoMethod, protocolContext, conformingFqn));
                    if (match != null)
                        return match;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// A member that is not public in the module's public Swift interface (an internal member a
    /// testing-enabled build exports, or an SPI member) cannot witness a public requirement and is
    /// never emitted, so it must not win the witness lookup over a public one.
    /// </summary>
    private static bool IsInterfacePublic(MethodDecl method) => !method.IsModuleInternal && !method.IsSpiProtected;

    /// <summary>
    /// Whether <paramref name="candidate"/> spells every Swift type of <paramref name="requirement"/>
    /// — return and parameters — exactly as the requirement does: the witness of a requirement whose
    /// types name no Self or associated type.
    /// </summary>
    private static bool HasSameSwiftTypes(MethodDecl candidate, MethodDecl requirement)
    {
        if (candidate.CSSignature.Count != requirement.CSSignature.Count)
            return false;
        for (var i = 0; i < candidate.CSSignature.Count; i++)
        {
            if (!string.Equals(candidate.CSSignature[i].SwiftTypeSpec?.ToString(),
                    requirement.CSSignature[i].SwiftTypeSpec?.ToString(), StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Whether the type body drops <paramref name="witness"/> as a primary-signature duplicate: an
    /// earlier sibling that itself emits has the same Swift signature key
    /// (<see cref="BaseHandler.GetMethodSignatureKey"/>, which reads types through their C#
    /// projection and leaves the return type out), so the C# method the witness's name resolves to
    /// is that sibling — a different Swift function. Replays the emission loop's order: validation
    /// first (a sibling the loop skips reserves nothing), then the first-wins key reservation.
    /// </summary>
    private static IEnumerable<PropertyDecl> DeclaredProperties(TypeDecl type) => type switch
    {
        ClassDecl cd => cd.Properties,
        StructDecl sd => sd.Properties,
        EnumDecl ed => ed.Properties,
        _ => Enumerable.Empty<PropertyDecl>()
    };

    /// <summary>The C# name the emission loop stamped on <paramref name="method"/>, or null while it is not emitted.</summary>
    private static string? EmittedName(MethodDecl method) => method.WasEmitted ? method.EmittedCSharpName : null;

    private static bool HasGenericEnclosingType(TypeDecl type)
    {
        for (var parent = type.ParentDecl as TypeDecl; parent != null; parent = parent.ParentDecl as TypeDecl)
        {
            if (parent.IsGeneric)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Whether another method of <paramref name="owner"/> with the witness's arity predicts the same
    /// public C# name, so the owner's emission could place the witness elsewhere or drop it. A static
    /// sibling counts: the owner's static and instance methods reserve their C# signatures in one set.
    /// </summary>
    private bool IsPredictedNameContested(MethodDecl witness, TypeDecl owner, HashSet<string> ownerPropertyNames, string predictedName)
    {
        foreach (var sibling in owner.Methods)
        {
            if (ReferenceEquals(sibling, witness) || sibling.IsConstructor
                || sibling.CSSignature.Count != witness.CSSignature.Count)
                continue;
            var siblingOverloadName = OverloadNameDisambiguator.ForMethod(sibling, _typeDatabase);
            if (siblingOverloadName.IsRefused)
                continue;
            var siblingNameCtx = PublicMethodNameContext.ForMethod(sibling, ownerPropertyNames);
            if (siblingOverloadName.NameInput != null)
                siblingNameCtx = siblingNameCtx with { MethodName = siblingOverloadName.NameInput };
            if (string.Equals(NameProvider.GetPublicMethodName(siblingNameCtx), predictedName, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private bool IsShadowedByEarlierSibling(MethodDecl witness, MemberValidationPipeline emissionPipeline,
        ValidationContext? emissionValidationCtx)
    {
        if (witness.ParentDecl is not TypeDecl parent)
            return false;
        string? witnessKey = null;
        foreach (var sibling in parent.Methods)
        {
            if (ReferenceEquals(sibling, witness))
                return false;
            if (sibling.IsConstructor || sibling.IsAccessor || sibling.IsSubscriptAccessor
                || sibling.Name != witness.Name || !IsInterfacePublic(sibling))
                continue;
            witnessKey ??= BaseHandler.GetMethodSignatureKey(witness, _typeDatabase, null);
            if (BaseHandler.GetMethodSignatureKey(sibling, _typeDatabase, null) != witnessKey)
                continue;
            if (MemberEmissionValidator.CanEmitMethod(sibling, _typeDatabase, out _, out _) != null)
                continue;
            var siblingEmission = emissionPipeline.ValidateMethodEmission(sibling, emissionValidationCtx);
            if (siblingEmission.ShouldEmit || siblingEmission.IsSynthesized)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Finds matching static method in concrete type or its emittable ancestors by signature.
    /// </summary>
    private MethodDecl? FindMatchingStaticMethod(TypeDecl type, MethodDecl protoMethod, ProtocolDecl protocolContext)
    {
        // Async-agnostic concrete matching, same rationale as FindMatchingMethod — both sides opt out.
        var protoKey = ProtocolSignatureHelper.GetMethodSignatureKey(protoMethod, _typeDatabase, protocolContext, includeAsyncEffect: false);

        // The key is type-coarse and leaves the return type out, so among same-keyed statics the one
        // spelling the requirement's own Swift types is the witness (an earlier `String` overload of a
        // `String?` requirement is not); the caller's shadow check then sees the earlier sibling.
        foreach (var ancestor in GetEmittableAncestors(type))
        {
            var matches = ancestor.Methods.Where(m =>
                !m.IsConstructor && m.MethodType == MethodType.Static && IsInterfacePublic(m) &&
                ProtocolSignatureHelper.GetMethodSignatureKey(m, _typeDatabase, null, includeAsyncEffect: false) == protoKey).ToList();
            if (matches.Count > 0)
                return matches.FirstOrDefault(m => HasSameSwiftTypes(m, protoMethod)) ?? matches[0];
        }

        return null;
    }

    /// <summary>
    /// Position-aware method matching for Self-requirement protocols.
    /// Self-typed params (τ_0_0) must equal conformingTypeFqn; non-Self must match exactly.
    /// </summary>
    private bool MatchesWithSelfSubstitution(
        MethodDecl concrete, MethodDecl proto, ProtocolDecl protocolContext, string conformingTypeFqn)
    {
        if (NameProvider.ToPascalCase(concrete.Name.TrimStart('_')) != NameProvider.ToPascalCase(proto.Name.TrimStart('_'))) return false;
        if (concrete.CSSignature.Count != proto.CSSignature.Count) return false;

        for (int i = 1; i < proto.CSSignature.Count; i++)
        {
            var protoArg = proto.CSSignature[i];
            var concreteArg = concrete.CSSignature[i];

            // τ_0_0 is the Self type parameter (depth 0, index 0).
            // Concrete param at this position MUST be the conforming type.
            if (protoArg.SwiftTypeSpec is NamedTypeSpec named && named.Name == "τ_0_0")
            {
                try
                {
                    var concreteType = _typeDatabase.GetTypeRecordOrAnyType(concreteArg.SwiftTypeSpec)
                        .CSharpTypeName.FullyQualifiedName;
                    if (concreteType != conformingTypeFqn)
                        return false;
                }
                catch { return false; }
                continue;
            }

            // Non-Self position: both must resolve to the same C# type
            try
            {
                var protoType = ResolveParamType(protoArg, protocolContext);
                var concreteType = ResolveParamType(concreteArg, null);
                if (protoType != concreteType)
                    return false;
            }
            catch { return false; }
        }
        return true;
    }

    private string ResolveParamType(ArgumentDecl arg, ProtocolDecl? protocolContext)
    {
        if (arg.SwiftTypeSpec is AssociatedTypeReferenceSpec assocRef)
            return ProtocolSignatureHelper.MapAssociatedTypeToGenericParam(assocRef, protocolContext);
        return _typeDatabase.GetTypeRecordOrAnyType(arg.SwiftTypeSpec).CSharpTypeName.FullyQualifiedName;
    }

    /// <summary>
    /// Checks if interface and implementation types are compatible.
    /// </summary>
    private static bool AreTypesCompatible(string? interfaceType, string? implType)
    {
        if (interfaceType == null || implType == null) return false;
        // String comparison with normalization for now
        return NormalizeTypeName(interfaceType) == NormalizeTypeName(implType);
    }

    /// <summary>
    /// Checks if interface and implementation types are compatible, with TSelf awareness.
    /// TSelf anywhere in the interface type is substituted with the conforming type's C# name
    /// before comparison. This handles plain TSelf, TSelf?, Task&lt;TSelf&gt;,
    /// IReadOnlyList&lt;TSelf&gt;, Func&lt;TSelf, int&gt;, etc.
    /// </summary>
    private static bool AreTypesCompatible(string? interfaceType, string? implType, string? conformingTypeName)
    {
        if (interfaceType == null || implType == null) return false;
        var ni = NormalizeTypeName(interfaceType);
        var np = NormalizeTypeName(implType);
        // Substitute TSelf with the conforming type's projected name
        if (conformingTypeName != null && ni.Contains("TSelf"))
            ni = ni.Replace("TSelf", NormalizeTypeName(conformingTypeName));
        if (ni == np) return true;
        // Note: AnyType in the interface (from unresolved Self/generic param) is NOT
        // compatible with the concrete type's name. C# interface methods require exact
        // type match — a method signature with AnyType does NOT implement
        // the interface method with the concrete type. The conformance must be suppressed.
        return false;
    }

    private static string NormalizeTypeName(string typeName)
        => typeName.Replace(" ", "").Trim();

    /// <summary>
    /// True when the interface declares a nullable reference type (<c>string?</c>, <c>Foo?</c>) where
    /// the conforming type's method returns the same type without the annotation, and that type is a
    /// CLR reference type. C# accepts the non-nullable return as the implementation (the two are one
    /// CLR type), so the mismatch is annotation-only. A value type is excluded: there <c>int?</c> is
    /// <c>Nullable&lt;int&gt;</c>, a different type from <c>int</c>.
    /// </summary>
    /// <remarks>
    /// Sound only where Swift itself takes the non-optional method as the witness, which is a method
    /// result in an <c>@objc</c> protocol (accepted with a warning). A pure-Swift protocol requires
    /// the witness's optionality to match, for methods, properties and subscripts alike, so there a
    /// same-named non-optional method is an overload and the requirement is witnessed by something
    /// else — typically a protocol-extension default. Accepting the widening there would bind the
    /// overload to the interface member and run a function Swift never dispatches to.
    /// </remarks>
    private bool IsNullableReferenceWidening(string? interfaceType, string? implType, TypeSpec? witnessSwiftType, string? conformingTypeName)
    {
        if (!IsOptionalityOnlyMismatch(interfaceType, implType, conformingTypeName) || witnessSwiftType == null)
            return false;
        // The witness's own Swift type decides reference-ness: it is the type the C# member returns.
        if (witnessSwiftType is NamedTypeSpec { Name: "Swift.Optional" })
            return false;
        return ProtocolSignatureHelper.IsReferenceLikeForOverloadIdentity(witnessSwiftType, _typeDatabase, genericParamNamesInScope: null);
    }

    /// <summary>
    /// True when <paramref name="interfaceType"/> is <paramref name="implType"/> with a trailing <c>?</c>,
    /// directly or as the result of an async member (<c>Task&lt;string?&gt;</c> against <c>Task&lt;string&gt;</c>).
    /// </summary>
    private bool IsOptionalityOnlyMismatch(string? interfaceType, string? implType, string? conformingTypeName)
    {
        if (interfaceType == null || implType == null)
            return false;
        if (TryGetTaskResult(interfaceType, out var interfaceResult) && TryGetTaskResult(implType, out var implResult))
            return IsOptionalityOnlyMismatch(interfaceResult, implResult, conformingTypeName);
        var normalizedInterface = NormalizeTypeName(interfaceType);
        return normalizedInterface.EndsWith('?')
            && AreTypesCompatible(normalizedInterface.Substring(0, normalizedInterface.Length - 1), implType, conformingTypeName);
    }

    private static bool TryGetTaskResult(string type, out string result)
    {
        result = string.Empty;
        var normalized = NormalizeTypeName(type);
        foreach (var prefix in new[] { "global::System.Threading.Tasks.Task<", "System.Threading.Tasks.Task<", "Task<" })
        {
            if (normalized.StartsWith(prefix, StringComparison.Ordinal) && normalized.EndsWith('>'))
            {
                result = normalized.Substring(prefix.Length, normalized.Length - prefix.Length - 1);
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The gap text for a same-named method whose return type does not match the requirement's. When
    /// the two differ only by optionality the method is not the requirement's witness at all (a
    /// pure-Swift witness must match the requirement's optionality), and the text says so: keeping
    /// the conformance would bind that overload to the interface member under the same C# signature.
    /// </summary>
    private string DescribeReturnMismatch(string? interfaceReturnType, string? concreteReturnType, MethodDecl concreteMethod, string? conformingTypeName)
    {
        var mismatch = $"return type mismatch: the interface declares '{interfaceReturnType}', the conforming type emits '{concreteReturnType}'";
        if (!IsOptionalityOnlyMismatch(interfaceReturnType, concreteReturnType, conformingTypeName))
            return mismatch;
        return mismatch + $" — the type's '{concreteMethod.Name}' returns a non-optional value, so in Swift it is an "
            + "overload rather than the requirement's witness (Swift dispatches the requirement elsewhere, typically to a "
            + "protocol-extension default), and declaring the interface would bind that overload to the interface member";
    }

    /// <summary>
    /// The C# name <c>ProtocolHandler.EmitInterfaceMethod</c> gives <paramref name="protoMethod"/>:
    /// the protocol's disambiguated name input, shaped against the interface's own emitted property
    /// names (the precomputed set, or the protocol's declared properties when it is absent — the same
    /// fallback the interface emitter uses).
    /// </summary>
    private string GetInterfaceMethodName(MethodDecl protoMethod, ProtocolDecl protocolDecl, string qualifiedName)
    {
        IReadOnlySet<string> interfacePropertyNames = _emissionContext?.GetInterfacePropertyNames(qualifiedName)
            ?? new HashSet<string>(protocolDecl.Properties.Select(p => NameProvider.GetPropertyName(p)));
        var protoReturnTypeSpec = protoMethod.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
        return NameProvider.GetPublicMethodName(
            ProtocolMethodDisambiguator.EffectiveNameInput(protoMethod, protocolDecl, _typeDatabase), protoMethod.IsAsync,
            hasReturnValue: protoReturnTypeSpec != null && !protoReturnTypeSpec.IsEmptyTuple,
            propertyNames: interfacePropertyNames,
            isSelfReturning: MethodEnvironment.IsSelfReturningMethod(protoMethod),
            parameterCount: protoMethod.CSSignature.Skip(1).Count(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !a.SwiftTypeSpec.IsEmptyTuple),
            isMutating: protoMethod.IsMutating);
    }

    /// <summary>
    /// Whether <paramref name="method"/> carries <paramref name="requirement"/>'s full Swift name — its
    /// argument labels in their positions — and inout in the same places, which Swift requires of a
    /// witness. A same-typed method that differs is an overload.
    /// </summary>
    private static bool HasRequirementFullName(MethodDecl requirement, MethodDecl method)
        => string.Equals(ProtocolExtensionEmitter.AbiLabelKey(requirement), ProtocolExtensionEmitter.AbiLabelKey(method), StringComparison.Ordinal)
            && requirement.CSSignature.Skip(1).Select(a => a.IsInOut).SequenceEqual(method.CSSignature.Skip(1).Select(a => a.IsInOut));

    /// <summary>
    /// Builds the explicit interface implementation that lets <paramref name="witness"/>, emitted under
    /// <paramref name="witnessEmittedName"/>, implement <paramref name="requirement"/> under the
    /// interface's <paramref name="interfaceMethodName"/>. Declines — leaving the requirement to the
    /// interface's default member or the conformance to drop — whenever the bridge could not be
    /// written exactly:
    /// <list type="bullet">
    /// <item><description>the method is not the requirement's own Swift witness (a different base
    /// name or argument labels, or a match found only by the underscore/Self heuristic), so
    /// forwarding to it could run a different function from the one Swift dispatches to;</description></item>
    /// <item><description>the interface is generic (Self or associated-type requirements) or the
    /// signature names a type parameter, which an explicit implementation would have to restate
    /// through the conformance's bindings;</description></item>
    /// <item><description>an interface type does not project through the type-projection factory
    /// (the interface then spells it through a fallback this does not reproduce) or projects to
    /// <c>AnyType</c>.</description></item>
    /// </list>
    /// A synchronous witness for an async requirement is bridged even when a protocol extension
    /// also provides an async default: Swift takes the conforming type's own method as the witness
    /// over the extension's.
    /// </summary>
    private bool TryBuildRequirementBridge(
        MethodDecl requirement, MethodDecl witness, TypeDecl conformingType, ProtocolDecl protocolDecl,
        string interfaceMethodName, string interfaceReturnType, string witnessEmittedName,
        bool witnessIsSyncForAsync, out RequirementBridge bridge, bool forwardToSwiftWitness = false)
    {
        bridge = default!;

        // A Swift witness carries the requirement's full name — every argument label in its position —
        // and its parameters' inout-ness. The lookup's key is label-blind and keeps a lone same-keyed
        // method even when either differs, and that method is an overload: the requirement is
        // witnessed elsewhere (an extension default). A bridge that forwards to Swift's witness instead
        // of to the overload is built exactly for that case.
        if (forwardToSwiftWitness)
        {
            if (!SwiftWitnessForwarding.CanForwardMethod(requirement)
                || !SwiftWitnessForwarding.CanForward(protocolDecl, _typeDatabase, _emissionContext))
                return false;
        }
        else if (!HasRequirementFullName(requirement, witness))
            return false;
        var requirementKey = ProtocolSignatureHelper.GetMethodSignatureKey(requirement, _typeDatabase, protocolDecl, includeAsyncEffect: false);
        var witnessKey = ProtocolSignatureHelper.GetMethodSignatureKey(witness, _typeDatabase, null, includeAsyncEffect: false);
        if (!string.Equals(requirementKey, witnessKey, StringComparison.Ordinal))
            return false;

        if (protocolDecl.HasSelfRequirement || protocolDecl.AssociatedTypes.Count > 0)
            return false;
        if (protocolDecl.SwiftTypeName is null
            || !_typeDatabase.TryGetTypeRecord(protocolDecl.SwiftTypeName, out var protocolRecord)
            || protocolRecord.Kind != TypeRecordKind.Protocol)
            return false;
        // A protocol's record names its interface by the protocol's own name alone, but a protocol
        // nested in a type is emitted inside that type's C# declaration, so its interface is named
        // through the enclosing type's record.
        var interfaceTypeName = protocolRecord.CSharpTypeName.FullyQualifiedName;
        if (protocolDecl.ParentDecl is TypeDecl protocolParent)
        {
            if (protocolParent.SwiftTypeName is null
                || !_typeDatabase.TryGetTypeRecord(protocolParent.SwiftTypeName, out var protocolParentRecord))
                return false;
            interfaceTypeName = $"{protocolParentRecord.CSharpTypeName.FullyQualifiedName}.{protocolRecord.CSharpTypeName.Name}";
        }

        var visibleSignature = requirement.CSSignature.Skip(1)
            .Where(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !a.SwiftTypeSpec.IsEmptyTuple)
            .ToList();
        var returnSpec = requirement.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
        if ((returnSpec != null && NamesTypeParameter(returnSpec)) || visibleSignature.Any(a => NamesTypeParameter(a.SwiftTypeSpec)))
            return false;

        var currentModuleName = protocolDecl.ModuleDecl?.Name;
        var parameters = new List<RequirementBridgeParameter>(visibleSignature.Count);
        foreach (var arg in visibleSignature)
        {
            if (!TryProjectInterfaceType(arg.SwiftTypeSpec, isParameter: true, currentModuleName, out var parameterType))
                return false;
            parameters.Add(new RequirementBridgeParameter(parameterType, arg.IsInOut));
        }

        // The return type as the interface spells it, re-projected with the interface emitter's module
        // context; it must agree with the type the validator compared, or the bridge would restate a
        // different signature from the one it was checked against.
        string resultType = "void";
        if (returnSpec != null && !returnSpec.IsEmptyTuple)
        {
            if (!TryProjectInterfaceType(returnSpec, isParameter: false, currentModuleName, out resultType))
                return false;
        }
        var declaredReturnType = requirement.IsAsync
            ? (resultType == "void" ? "Task" : $"Task<{resultType}>")
            : resultType;
        if (NormalizeTypeName(declaredReturnType) != NormalizeTypeName(interfaceReturnType))
            return false;

        // A bridge to Swift's witness never calls the overload, so where it is declared does not matter.
        if (forwardToSwiftWitness)
        {
            bridge = new RequirementBridge(
                InterfaceTypeName: $"global::{protocolRecord.CSharpTypeName.FullyQualifiedName}",
                InterfaceMethodName: interfaceMethodName,
                ResultType: resultType,
                IsAsync: false,
                WitnessIsSynchronous: false,
                Parameters: parameters,
                WitnessMethodName: interfaceMethodName)
            {
                SwiftWitnessProxy = SwiftWitnessForwarding.ProxyClassName(protocolDecl),
            };
            return true;
        }

        // An inherited witness is called through its declaring class: a member of the conforming type
        // (or a class between the two) emitted under the same C# name and signature hides it from
        // `this.`, and would take the call. A declaring class that is generic, or nested in a generic
        // type, has no closed name to cast to, so its witness is not bridged.
        string? witnessReceiver = null;
        if (witness.ParentDecl is TypeDecl witnessOwner && !ReferenceEquals(witnessOwner, conformingType))
        {
            if (witnessOwner is not ClassDecl { GenericParameters.Count: 0 } ownerClass
                || HasGenericEnclosingType(ownerClass)
                || ownerClass.SwiftTypeName is null
                || !_typeDatabase.TryGetTypeRecord(ownerClass.SwiftTypeName, out var ownerRecord))
                return false;
            witnessReceiver = $"global::{ownerRecord.CSharpTypeName.FullyQualifiedName}";
        }

        bridge = new RequirementBridge(
            InterfaceTypeName: $"global::{interfaceTypeName}",
            InterfaceMethodName: interfaceMethodName,
            ResultType: resultType,
            IsAsync: requirement.IsAsync,
            WitnessIsSynchronous: witnessIsSyncForAsync,
            Parameters: parameters,
            WitnessMethodName: witnessEmittedName)
        {
            Witness = witness,
            WitnessReceiver = witnessReceiver,
        };
        return true;
    }

    /// <summary>
    /// Projects an interface member type exactly as <c>ProtocolHandler</c>'s factory-first path does for
    /// a non-generic interface. False when the factory declines or yields <c>AnyType</c>.
    /// </summary>
    private bool TryProjectInterfaceType(TypeSpec typeSpec, bool isParameter, string? currentModuleName, out string csharpType)
    {
        csharpType = string.Empty;
        if (typeSpec is AssociatedTypeReferenceSpec)
            return false;
        var projection = new TypeProjectionFactory().Project(typeSpec, new ProjectionContext
        {
            TypeDatabase = _typeDatabase,
            IsParameter = isParameter,
            GenericContext = GenericContext.Empty,
            CurrentModuleName = currentModuleName,
        });
        if (projection == null || projection.PublicType.Contains("AnyType", StringComparison.Ordinal))
            return false;
        csharpType = projection.PublicType;
        return true;
    }

    /// <summary>True when <paramref name="spec"/> names a generic type parameter (Self included) or an associated type anywhere inside it.</summary>
    private static bool NamesTypeParameter(TypeSpec spec) => spec switch
    {
        AssociatedTypeReferenceSpec => true,
        NamedTypeSpec named => TypeSpecHelpers.IsGenericTypeParameter(named.Name)
            || named.GenericParameters.Any(NamesTypeParameter),
        TupleTypeSpec tuple => tuple.Elements.Any(NamesTypeParameter),
        ClosureTypeSpec closure => closure.EachArgument().Any(NamesTypeParameter) || NamesTypeParameter(closure.ReturnType),
        _ => false,
    };

    /// <summary>
    /// Validates that the projected parameter types in the interface method match
    /// the concrete method's parameter types. This catches cases where the interface
    /// emits AnyType (from unresolved Self/τ_0_0) but the concrete type uses its actual type.
    /// </summary>
    private bool AreMethodParamsCompatible(
        MethodDecl protoMethod, MethodDecl concreteMethod,
        ProtocolDecl protocolDecl, string? conformingTypeName)
    {
        var genericContext = protocolDecl.HasSelfRequirement
            ? GenericContext.ForProtocolSelf()
            : GenericContext.Empty;

        // Skip return (index 0), compare parameter types
        for (int i = 1; i < protoMethod.CSSignature.Count && i < concreteMethod.CSSignature.Count; i++)
        {
            var protoArg = protoMethod.CSSignature[i];
            var concreteArg = concreteMethod.CSSignature[i];

            string interfaceParamType;
            string concreteParamType;

            try
            {
                var factory = new TypeProjectionFactory();
                var protoProjection = factory.Project(protoArg.SwiftTypeSpec, new ProjectionContext
                {
                    TypeDatabase = _typeDatabase,
                    IsParameter = true,
                    GenericContext = genericContext
                });
                interfaceParamType = protoProjection?.PublicType
                    ?? _typeDatabase.GetTypeRecordOrAnyType(protoArg.SwiftTypeSpec).CSharpTypeName.FullyQualifiedName;

                var concreteProjection = factory.Project(concreteArg.SwiftTypeSpec, new ProjectionContext
                {
                    TypeDatabase = _typeDatabase,
                    IsParameter = true,
                    GenericContext = GenericContext.Empty
                });
                concreteParamType = concreteProjection?.PublicType
                    ?? _typeDatabase.GetTypeRecordOrAnyType(concreteArg.SwiftTypeSpec).CSharpTypeName.FullyQualifiedName;
            }
            catch
            {
                continue; // Can't project — skip this param check
            }

            if (!AreTypesCompatible(interfaceParamType, concreteParamType, conformingTypeName))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Gets the set of module-qualified protocol names that a concrete type conforms to.
    /// </summary>
    private static HashSet<string> GetQualifiedConformanceNames(TypeDecl type)
    {
        IEnumerable<TypeConformance> conformances = type switch
        {
            ClassDecl cd => cd.Conformances,
            StructDecl sd => sd.Conformances,
            EnumDecl ed => ed.Conformances,
            _ => Enumerable.Empty<TypeConformance>()
        };
        return new HashSet<string>(conformances.Select(c => c.Protocol.ModuleQualifiedName));
    }

    /// <summary>
    /// Checks if a protocol property would be skipped from the interface.
    /// Delegates to MemberGateEvaluator for unified gate logic.
    /// </summary>
    private bool IsPropertySkippedFromInterface(PropertyDecl property, BoundGenericsHandler boundGenericsHandler, ProtocolDecl protocolDecl)
    {
        var evaluator = new MemberGateEvaluator(_typeDatabase);
        var result = evaluator.EvaluateProperty(property, _moduleDecl, protocolDecl);
        // InterfaceOnly (closure properties) → NOT skipped from interface (they ARE in the interface)
        return result.IsSkipped;
    }

    /// <summary>
    /// Mirrors the emitter handlers' async-closure bridge gate for a candidate witness. The
    /// gate is handler-layer by design (the closure shape is supported; only the containing
    /// member's wrapper flavor decides whether a Swift adapter exists for the
    /// <c>(context, startFunc)</c> pair), so the member-validation pipeline does not carry it
    /// and this validator has to ask the same question directly.
    /// <para>Asked through the BEFORE-EMISSION entry point, because that is when this validator
    /// runs. The plain overload reads <c>UsesCdeclMethodWrapper</c>, which is still false here for
    /// every method emission is going to promote — so it would answer "unbridgeable" for a witness
    /// that binds cleanly, and this validator would drop an entire conformance the type satisfies.
    /// The pre-emission entry point predicts the promotion so the two layers agree.</para>
    /// </summary>
    private bool HasUnbridgeableAsyncClosure(MethodDecl method) =>
        WrapperValidation.HasUnbridgeableAsyncThrowingClosureBeforeEmission(
            new MethodEnvironment(method, _typeDatabase));

    /// <summary>
    /// Checks if a protocol method would be skipped from the interface.
    /// Delegates to MemberGateEvaluator for unified gate logic.
    /// Does NOT skip closure methods (they are emitted in the interface with stubs).
    /// Does NOT skip existential methods (they are emitted in the interface with stubs).
    /// </summary>
    private bool IsMethodSkippedFromInterface(MethodDecl method, BoundGenericsHandler boundGenericsHandler, ProtocolDecl protocolDecl)
    {
        var evaluator = new MemberGateEvaluator(_typeDatabase);
        var result = evaluator.EvaluateMethod(method, _moduleDecl, protocolDecl);
        // InterfaceOnly (closure/existential methods) → NOT skipped from interface (they ARE in the interface)
        return result.IsSkipped;
    }

    /// <summary>
    /// Checks if a protocol subscript would be skipped from the interface.
    /// Delegates to MemberGateEvaluator for unified gate logic — mirrors the property/method helpers so a
    /// requirement the interface dropped (e.g. an @objc-existential nested position) is not re-validated as
    /// a live `: IFoo` member here, which would spuriously drop the whole conformance (CS0535).
    /// </summary>
    private bool IsSubscriptSkippedFromInterface(SubscriptDecl subscript, ProtocolDecl protocolDecl)
    {
        var evaluator = new MemberGateEvaluator(_typeDatabase);
        var result = evaluator.EvaluateSubscript(subscript, _moduleDecl, protocolDecl);
        return result.IsSkipped;
    }
}

/// <summary>
/// An explicit interface implementation that lets a conforming type satisfy a protocol method
/// requirement whose Swift witness it emits under a different public C# name: the interface member is
/// implemented under the interface's name and forwards to the type's public method. Produced by
/// <see cref="ProtocolConformanceValidator.GetRequirementBridges"/> and written by
/// <see cref="RequirementBridgeEmitter"/>.
/// </summary>
/// <param name="InterfaceTypeName">The declaring interface, <c>global::</c>-qualified.</param>
/// <param name="InterfaceMethodName">The member name the interface declares.</param>
/// <param name="ResultType">The requirement's result type before any Task wrapping (<c>void</c> for none).</param>
/// <param name="IsAsync">The requirement is async: the member returns a Task and takes a trailing CancellationToken.</param>
/// <param name="WitnessIsSynchronous">The witness is a synchronous method standing in for the async requirement.</param>
/// <param name="Parameters">The interface member's parameters, in order, excluding the CancellationToken.</param>
/// <param name="WitnessMethodName">The conforming type's public method the bridge calls.</param>
public sealed record RequirementBridge(
    string InterfaceTypeName,
    string InterfaceMethodName,
    string ResultType,
    bool IsAsync,
    bool WitnessIsSynchronous,
    IReadOnlyList<RequirementBridgeParameter> Parameters,
    string WitnessMethodName)
{
    /// <summary>The Swift method the bridge forwards to (null for a bridge built outside the validator).</summary>
    public MethodDecl? Witness { get; init; }

    /// <summary>
    /// For an inherited witness, the declaring class (<c>global::</c>-qualified) the call is made
    /// through; null to call it on <c>this</c>.
    /// </summary>
    public string? WitnessReceiver { get; init; }

    /// <summary>
    /// Set when the type's same-named method is not the requirement's Swift witness (its argument
    /// labels differ, so in Swift it is an overload) and would otherwise implement the interface
    /// member implicitly: the bridge then reaches the requirement's real Swift witness through this
    /// protocol proxy class (<see cref="SwiftWitnessForwarding"/>) instead of calling
    /// <see cref="WitnessMethodName"/>.
    /// </summary>
    public string? SwiftWitnessProxy { get; init; }

    /// <summary>
    /// The C# member identity the bridge implements, CancellationToken included; two bridges with the
    /// same key are one member.
    /// </summary>
    public string MemberKey =>
        $"{InterfaceTypeName}.{InterfaceMethodName}({string.Join(",", Parameters.Select(p => (p.IsRef ? "ref " : "") + p.Type).Concat(IsAsync ? new[] { "global::System.Threading.CancellationToken" } : Array.Empty<string>()))})";
}

/// <summary>One parameter of a <see cref="RequirementBridge"/>: its C# type and whether it is passed by <c>ref</c> (Swift <c>inout</c>).</summary>
public readonly record struct RequirementBridgeParameter(string Type, bool IsRef);

/// <summary>
/// The single protocol requirement that blocked a conformance, as reported by
/// <see cref="ProtocolConformanceValidator.CanFullyImplementProtocol(TypeDecl, ProtocolDecl, out ConformanceGap?, HashSet{string})"/>.
/// The validator stops at the first unsatisfiable requirement, so this is the first blocker, not
/// necessarily the only one.
/// </summary>
/// <param name="Kind">Whether the blocking requirement is a property, subscript, method, or (for an
/// inherited protocol that could not be resolved at all) the protocol type itself.</param>
/// <param name="RequirementName">The requirement's Swift name — for subscripts, the signature key,
/// since every subscript shares the name <c>subscript</c>.</param>
/// <param name="Explanation">Why the conforming type cannot satisfy it, in consumer terms.</param>
public readonly record struct ConformanceGap(BindingItemKind Kind, string RequirementName, string Explanation)
{
    /// <summary>
    /// One-line rendering for a report detail string: kind, requirement name, and cause.
    /// </summary>
    public override string ToString() =>
        $"{Kind.ToString().ToLowerInvariant()} '{RequirementName}' — {Explanation}";
}
