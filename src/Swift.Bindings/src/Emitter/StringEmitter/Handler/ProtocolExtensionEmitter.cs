// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;

namespace BindingsGeneration;

/// <summary>
/// Emits protocol extension methods by:
/// 1. Mapping protocol extension methods (from swiftinterface) to conforming types (from ABI)
/// 2. Creating synthetic MethodDecl entries on each conforming type
/// 3. Generating @_silgen_name Swift wrappers that specialize Self to the concrete type
///
/// Protocol extension methods use static dispatch and do NOT appear in ABI JSON.
/// The C# side is handled by the existing MethodHandler → PInvokeEmitter pipeline
/// via UsesWrapperLibrary + UsesFreeFunctionWrapper flags.
/// </summary>
public static class ProtocolExtensionEmitter
{
    /// <summary>
    /// Scans the module's conforming types, matches them to parsed protocol extension methods,
    /// and injects synthetic MethodDecl entries with corresponding Swift wrapper code.
    /// <paramref name="availabilityAnnotations"/> is the interface's availability fact: a member
    /// unavailable on the binding's platform is declined, since Swift refuses to name it.
    /// </summary>
    public static void InjectExtensionMethods(
        ModuleDecl moduleDecl,
        Dictionary<string, List<ProtocolExtensionMethodDecl>> protocolExtensionMethods,
        ITypeDatabase typeDatabase,
        ILogger logger,
        ModuleEmissionContext? ctx = null,
        IReadOnlyDictionary<string, List<AvailabilityAnnotation>>? availabilityAnnotations = null)
    {
        ctx ??= ModuleEmissionContext.CreateImplicitFallback();
        ReportUnextractedMembers(moduleDecl, protocolExtensionMethods, typeDatabase, logger, ctx);
        if (protocolExtensionMethods.Count == 0)
            return;

        // Build protocol name → list of conforming TypeDecl map (ClassDecl + non-frozen StructDecl)
        var conformanceMap = BuildConformanceMap(moduleDecl);
        var unboundConformers = BuildUnboundConformerMap(moduleDecl);

        foreach (var (protocolQualifiedName, extensionMethods) in protocolExtensionMethods)
        {
            // Extract unqualified protocol name for conformance lookup
            var dotIdx = protocolQualifiedName.LastIndexOf('.');
            var unqualifiedProtocolName = dotIdx >= 0
                ? protocolQualifiedName.Substring(dotIdx + 1)
                : protocolQualifiedName;

            var conformingTypes = conformanceMap.TryGetValue(unqualifiedProtocolName, out var found)
                ? found
                : (IReadOnlyList<TypeDecl>)Array.Empty<TypeDecl>();
            var unbound = unboundConformers.TryGetValue(InModule(moduleDecl, protocolQualifiedName), out var unboundFound)
                ? unboundFound
                : (IReadOnlyList<(TypeDecl Type, string Kind)>)Array.Empty<(TypeDecl, string)>();

            foreach (var extMethod in extensionMethods)
            {
                // A member that supplies the default for one of the protocol's own requirements is
                // not separate surface: the requirement is what a consumer sees, on the protocol's
                // interface and on every conformer, and it is accounted for wherever it is bound.
                // It still goes through injection below, exactly as before; only its row is moot.
                var isRequirementDefault = IsRequirementDefault(moduleDecl, protocolQualifiedName, extMethod, extensionMethods, typeDatabase, logger);

                // A shape this path declines for every conformer alike is reported once, on the
                // protocol that declares it.
                var memberDecline = MemberLevelDecline(extMethod, protocolQualifiedName, availabilityAnnotations);
                if (memberDecline is { } declined)
                {
                    if (!isRequirementDefault)
                        RecordDecline(ctx, moduleDecl, protocolQualifiedName, extMethod, declined.Reason,
                            $"Extension member of protocol '{protocolQualifiedName}': {declined.Details}, "
                            + "so it is bound on no conforming type.");
                    continue;
                }

                // A member of an extension constrained `where Self == X` belongs to X alone.
                var memberConformers = conformingTypes;
                var memberUnbound = unbound;
                var sameTypeTarget = SelfSameTypeTarget(extMethod);
                if (sameTypeTarget != null)
                {
                    var targetName = InModule(moduleDecl, sameTypeTarget);
                    memberConformers = conformingTypes.Where(t => QualifiedName(t) == targetName).ToList();
                    memberUnbound = unbound.Where(u => QualifiedName(u.Type) == targetName).ToList();
                }

                var carried = false;
                List<(TypeDecl Type, InjectOutcome Outcome)>? declines = null;
                foreach (var conformingType in memberConformers)
                {
                    var outcome = TryInjectMethod(moduleDecl, conformingType, extMethod, typeDatabase, logger, ctx);
                    if (outcome.IsCarried)
                    {
                        carried = true;
                        // A settable property's setter is its own member on the conformer.
                        if (extMethod.IsProperty && extMethod.HasSetter
                            && TryInjectPropertySetter(moduleDecl, conformingType, extMethod, typeDatabase, logger, ctx) is { IsCarried: false } setter)
                            RecordSetterDecline(ctx, moduleDecl, conformingType, extMethod, setter);
                    }
                    else
                        (declines ??= new()).Add((conformingType, outcome));
                }

                if (isRequirementDefault)
                    continue;

                if (!carried)
                {
                    // Nothing surfaces the member: with no conformer it has no C# home at all (the
                    // protocol's C# interface carries requirements, not extension members), and with
                    // conformers every one of them declined it.
                    if (sameTypeTarget != null && declines is not { Count: > 0 } && memberUnbound.Count == 0)
                    {
                        RecordDecline(ctx, moduleDecl, protocolQualifiedName, extMethod, SkipReason.ProtocolExtensionUncarried,
                            $"Extension member of protocol '{protocolQualifiedName}': it is declared in an extension constrained "
                            + $"to Self == {sameTypeTarget}, which is not a type of this module the extension path binds "
                            + "extension members onto, so it has no C# surface.");
                    }
                    else if (declines is { Count: > 0 })
                    {
                        var first = declines[0].Outcome;
                        RecordDecline(ctx, moduleDecl, protocolQualifiedName, extMethod, first.Reason,
                            $"Extension member of protocol '{protocolQualifiedName}': no conforming type binds it; "
                            + $"on {QualifiedName(declines[0].Type)} {first.Details}"
                            + (declines.Count > 1 ? $" ({declines.Count - 1} other conformer(s) declined it too)." : "."));
                    }
                    else if (memberUnbound.Count > 0)
                    {
                        RecordDecline(ctx, moduleDecl, protocolQualifiedName, extMethod, SkipReason.ProtocolExtensionUncarried,
                            $"Extension member of protocol '{protocolQualifiedName}': no conforming type binds it; "
                            + $"{QualifiedName(memberUnbound[0].Type)} is {memberUnbound[0].Kind}, which the extension path does not bind "
                            + "extension members onto"
                            + (memberUnbound.Count > 1 ? $" ({memberUnbound.Count - 1} other conformer(s) likewise)." : "."));
                    }
                    else
                    {
                        RecordDecline(ctx, moduleDecl, protocolQualifiedName, extMethod, SkipReason.ProtocolExtensionUncarried,
                            $"Extension member of protocol '{protocolQualifiedName}': no type in this module conforms to the "
                            + "protocol, and the protocol's C# interface carries its requirements only, so the member has "
                            + "no C# surface.");
                    }
                    continue;
                }

                // Conformers the extension path never binds onto lose the member too.
                foreach (var (type, kind) in memberUnbound)
                    RecordDecline(ctx, moduleDecl, QualifiedName(type), extMethod, SkipReason.ProtocolExtensionUncarried,
                        $"Extension member of protocol '{protocolQualifiedName}', inherited by {QualifiedName(type)}: "
                        + $"it is {kind}, which the extension path does not bind extension members onto.");

                // Some conformers carry it: the ones that declined lose it.
                if (declines != null)
                {
                    foreach (var (type, outcome) in declines)
                        RecordDecline(ctx, moduleDecl, QualifiedName(type), extMethod, outcome.Reason,
                            $"Extension member of protocol '{protocolQualifiedName}', inherited by {QualifiedName(type)}: "
                            + $"{outcome.Details}.");
                }
            }
        }

        if (ctx.ProtocolExtInjectedCount > 0)
        {
            logger.LogInformation("Injected {Count} protocol extension methods across conforming types", ctx.ProtocolExtInjectedCount);
        }
    }

    /// <summary>
    /// What became of one extension member on one conforming type: bound there (injected, or
    /// already bound by the type itself or an ancestor), or declined for a reason the report names.
    /// </summary>
    private readonly record struct InjectOutcome(bool IsCarried, SkipReason Reason, string Details)
    {
        public static InjectOutcome Carried => new(true, default, string.Empty);

        public static InjectOutcome Declined(SkipReason reason, string details) => new(false, reason, details);
    }

    /// <summary>
    /// The shapes this path declines before looking at any conformer, with the reason each is
    /// reported under. Null when the member goes on to per-conformer injection.
    /// </summary>
    private static (SkipReason Reason, string Details)? MemberLevelDecline(
        ProtocolExtensionMethodDecl extMethod,
        string protocolQualifiedName,
        IReadOnlyDictionary<string, List<AvailabilityAnnotation>>? availabilityAnnotations)
    {
        // An unavailable member (`@available(*, unavailable, renamed: …)`, or unavailable on the
        // binding's platform) is reported like every other unavailable member: Swift refuses to name
        // it, so a wrapper reaching it on a conformer fails to compile.
        if (DescribeUnavailability(extMethod, protocolQualifiedName, availabilityAnnotations) is { } unavailability)
            return (SkipReason.ModuleInternal, $"it {unavailability}; Swift refuses to name it");

        // Constrained extensions are injected only when the constraint names the one type the
        // member belongs to (`where Self == X`): that needs no type-system resolution, since the
        // member is X's alone. Any other constraint cannot be checked against a conformer without
        // full type-system resolution.
        if (extMethod.WhereConstraints.Count > 0 && SelfSameTypeTarget(extMethod) is null)
            return (SkipReason.ProtocolExtensionUncarried,
                $"it is declared in a constrained extension (where {string.Join(", ", extMethod.WhereConstraints)}), "
                + "and the extension path binds only an extension constrained to `Self ==` one type");

        if (IsAsyncSignature(extMethod.RawSignature))
            return (SkipReason.ProtocolExtensionUncarried, "it is async, and the extension wrapper is synchronous");

        if (IsTypedThrowsSignature(extMethod.RawSignature))
            return (SkipReason.ProtocolExtensionUncarried, "it uses typed throws, which the extension wrapper does not bridge");

        return null;
    }

    /// <summary>
    /// Why the extension member <paramref name="extMethod"/> of <paramref name="extendedQualifiedName"/>
    /// is unavailable on the binding's platform, read from the interface's availability fact (keyed
    /// by the extended type's path below its module), or null when it is available there.
    /// </summary>
    internal static string? DescribeUnavailability(
        ProtocolExtensionMethodDecl extMethod,
        string extendedQualifiedName,
        IReadOnlyDictionary<string, List<AvailabilityAnnotation>>? availabilityAnnotations)
    {
        if (availabilityAnnotations is not { Count: > 0 })
            return null;
        var firstDot = extendedQualifiedName.IndexOf('.');
        var extendedPath = firstDot >= 0 ? extendedQualifiedName[(firstDot + 1)..] : extendedQualifiedName;
        var annotations = ForeignTypeExtensionEmitter.LookupMemberAvailability(availabilityAnnotations, extendedPath, extMethod);
        return AvailabilityHelpers.DescribeUnavailability(annotations, AppleTypeSurfaceIndex.AmbientPlatform ?? ApplePlatform.iOS);
    }

    /// <summary>
    /// The type an extension constrained <c>where Self == X</c> belongs to (<c>X</c>, as the interface
    /// spells it), or null when the member's extension carries no constraint, another kind of
    /// constraint, or same-type constraints naming more than one type. Swift admits such a member on
    /// <c>X</c> alone, so it is bound there and nowhere else.
    /// </summary>
    internal static string? SelfSameTypeTarget(ProtocolExtensionMethodDecl extMethod)
    {
        string? target = null;
        foreach (var constraint in extMethod.WhereConstraints)
        {
            var trimmed = constraint.Trim();
            var equals = trimmed.IndexOf("==", StringComparison.Ordinal);
            if (equals <= 0 || trimmed[..equals].Trim() != "Self")
                return null;
            var named = trimmed[(equals + 2)..].Trim();
            // A generic type (`Self == Box<Int>`) is a specialization the extension path does not
            // bind onto; a composition or existential is not a nominal type at all.
            if (named.Length == 0 || named.IndexOfAny(new[] { '<', '&', ' ', '(', '[' }) >= 0)
                return null;
            if (target != null && target != named)
                return null;
            target = named;
        }
        return target;
    }

    /// <summary>
    /// Whether <paramref name="extMethod"/> is the default implementation of a requirement of the
    /// protocol it extends, of a protocol that protocol inherits, or of a protocol a <c>Self :</c>
    /// constraint on its extension names. Only protocols this module declares can be inspected.
    /// </summary>
    private static bool IsRequirementDefault(
        ModuleDecl moduleDecl,
        string protocolQualifiedName,
        ProtocolExtensionMethodDecl extMethod,
        IReadOnlyList<ProtocolExtensionMethodDecl> siblings,
        ITypeDatabase typeDatabase,
        ILogger logger)
    {
        var overloadKey = ExtensionOverloadKey(extMethod, logger);
        List<string>? siblingKeys = null;
        IReadOnlyList<string> SiblingKeys() => siblingKeys ??= siblings
            .Where(s => !s.IsProperty && s.PrintedName == extMethod.PrintedName)
            .Select(s => ExtensionOverloadKey(s, logger))
            .OfType<string>()
            .ToList();
        bool IsDefaultFor(MethodDecl requirement, ProtocolDecl protocol)
            => IsExtensionDefaultFor(extMethod, overloadKey, SiblingKeys, requirement, protocol.Methods);

        var byName = new Dictionary<string, ProtocolDecl>(StringComparer.Ordinal);
        foreach (var protocol in ModuleProtocols(moduleDecl))
            byName.TryAdd(QualifiedName(protocol), protocol);

        var pending = new Stack<string>();
        pending.Push(protocolQualifiedName);
        foreach (var constraint in extMethod.WhereConstraints)
        {
            var trimmed = constraint.Trim();
            if (!trimmed.StartsWith("Self", StringComparison.Ordinal))
                continue;
            var colon = trimmed.IndexOf(':');
            if (colon > 0 && trimmed[..colon].Trim() == "Self")
                foreach (var part in trimmed[(colon + 1)..].Split('&'))
                    pending.Push(part.Trim());
        }

        var visited = new HashSet<ProtocolDecl>();
        while (pending.Count > 0)
        {
            var name = pending.Pop();
            if (!byName.TryGetValue(InModule(moduleDecl, name), out var protocol))
            {
                // A protocol of another module: the member is the default of one of its requirements
                // when that module declares a requirement of its name and labels, and may be when
                // its requirements cannot be read (a row could then be false).
                if (name != protocolQualifiedName
                    && (ForeignProtocolRequirements.Of(moduleDecl, name) is not { } known
                        || known.DeclaresMember(extMethod)))
                    return true;
                continue;
            }
            if (!visited.Add(protocol))
                continue;

            if (extMethod.IsProperty
                ? protocol.Properties.Any(p => p.GetSwiftName() == extMethod.MethodName && p.IsStatic == extMethod.IsStatic)
                : protocol.Methods.Any(m => !m.IsAccessor && IsDefaultFor(m, protocol)))
                return true;

            foreach (var inherited in protocol.InheritedProtocols)
                pending.Push(inherited.Name);
        }
        return false;
    }

    /// <summary>
    /// Whether the extension method <paramref name="extMethod"/> supplies the default of
    /// <paramref name="requirement"/>, one of <paramref name="requirementSiblings"/> (the methods its
    /// protocol declares). Matched by name, labels and parameter types, so an extension overload that
    /// shares a requirement's labels is still its own member. Types are compared only where both sides
    /// print them the same way: a requirement whose parameters and return are all concrete
    /// module-qualified types. Otherwise (a generic, associated or Self type, or a signature that does
    /// not parse: <paramref name="overloadKey"/> null) name and labels decide.
    /// <paramref name="siblingKeys"/> yields the overload keys of the extension methods spelling the
    /// same name and labels, <paramref name="extMethod"/>'s own included. The one rule both the
    /// injection pass and <see cref="ProtocolExtensionDefaultsIndex"/> match a default by.
    /// </summary>
    internal static bool IsExtensionDefaultFor(
        ProtocolExtensionMethodDecl extMethod,
        string? overloadKey,
        Func<IReadOnlyList<string>> siblingKeys,
        MethodDecl requirement,
        IEnumerable<MethodDecl> requirementSiblings)
    {
        if (AbiLabelKey(requirement) != extMethod.PrintedName)
            return false;
        // Swift overloads on async-ness: a sync requirement never takes an async extension member
        // for its default, while a sync member does witness an async requirement.
        var extensionIsAsync = IsAsyncSignature(extMethod.RawSignature);
        if (!requirement.IsAsync && extensionIsAsync)
            return false;
        if ((requirement.MethodType == MethodType.Static) != extMethod.IsStatic)
            return false;
        if (overloadKey == null || !HasOnlyConcreteSignatureTypes(requirement))
            return true;
        string RequirementKey(MethodDecl candidate)
        {
            var key = AbiOverloadKey(candidate);
            return candidate.IsAsync && !extensionIsAsync
                ? key.Replace(" async -> ", " -> ", StringComparison.Ordinal)
                : key;
        }
        // Module qualifiers decide unless only they differ and that reading is unique on both
        // sides: the ABI names a moved type by the module that first defined it
        // (`@_originallyDefinedIn`: RealityKit.Entity) where the interface names its current module
        // (RealityFoundation.Entity), and that is the same parameter type (ModuleQualifiedKeys).
        var requirementKeys = requirementSiblings
            .Where(m => !m.IsAccessor && AbiLabelKey(m) == extMethod.PrintedName)
            .Select(RequirementKey);
        return ModuleQualifiedKeys.Match(overloadKey, siblingKeys(), RequirementKey(requirement), requirementKeys);
    }

    private static string QualifiedName(TypeDecl type) => type.SwiftTypeName.ModuleQualifiedName;

    /// <summary>
    /// A signature key with the module dropped from each qualified type name (<c>M.T.U</c> becomes
    /// <c>T.U</c>), so nested types of different parents stay apart.
    /// </summary>
    internal static string WithoutModuleQualifiers(string key) => Qualifier.Replace(key, string.Empty);

    private static readonly System.Text.RegularExpressions.Regex Qualifier =
        new(@"(?<![\w.])[A-Za-z_]\w*\.(?=[A-Za-z_])", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// A type name as this module qualifies its own types: module selectors (<c>M::</c>) dropped, and
    /// a name with no module of its own taken to be this module's. A name another module qualifies
    /// keeps that module, so it never resolves to a local type with the same short name.
    /// </summary>
    internal static string InModule(ModuleDecl moduleDecl, string name)
    {
        var plain = ModuleSelector.Replace(name.Trim(), string.Empty);
        if (plain.StartsWith(moduleDecl.Name + ".", StringComparison.Ordinal))
            return plain;
        var firstDot = plain.IndexOf('.');
        var head = firstDot < 0 ? plain : plain[..firstDot];
        return firstDot < 0 || moduleDecl.Types.Any(t => t.Name == head) || moduleDecl.Protocols.Any(p => p.Name == head)
            ? $"{moduleDecl.Name}.{plain}"
            : plain;
    }

    /// <summary>
    /// The protocol named <paramref name="qualifiedName"/> whose extension members
    /// <see cref="ReportUnextractedMembers"/> reports, or null when it reports none of that name.
    /// </summary>
    internal static ProtocolDecl? ReportedForeignProtocol(ModuleDecl moduleDecl, string qualifiedName)
        => ModuleProtocols(moduleDecl).FirstOrDefault(p =>
            string.Equals(QualifiedName(p), qualifiedName, StringComparison.Ordinal)
            && p.ExtensionMembers.Count > 0 && !p.IsModuleInternal
            && ForeignParentRequirements(moduleDecl, p) is not null);

    /// <summary>
    /// The requirement names of the other modules' protocols this protocol inherits (through its own
    /// module's protocols), read from those modules' declarations (<see cref="ForeignProtocolRequirements"/>),
    /// or null when one of them is a protocol whose requirements cannot be read. An extension member of such a protocol may supply the default for one of them, so
    /// it is not reported as unextracted.
    /// </summary>
    private static ForeignProtocolRequirements.Requirements? ForeignParentRequirements(ModuleDecl moduleDecl, ProtocolDecl protocol)
    {
        var local = ModuleProtocols(moduleDecl).Select(QualifiedName).ToHashSet(StringComparer.Ordinal);
        var names = new ForeignProtocolRequirements.Requirements();
        foreach (var inherited in ProtocolAndInheritedInModule(moduleDecl, protocol).SelectMany(p => p.InheritedProtocols))
        {
            if (local.Contains(InModule(moduleDecl, inherited.Name)))
                continue;
            if (ForeignProtocolRequirements.Of(moduleDecl, inherited.Name) is not { } known)
                return null;
            names.UnionWith(known);
        }
        return names;
    }

    /// <summary>
    /// The requirement key (<see cref="ForeignProtocolRequirements.Requirements"/>) of an ABI member of a
    /// protocol or a protocol extension: a method's or initializer's name, labels and effects, a
    /// property's name, a subscript's types (<see cref="ForeignProtocolRequirements.SubscriptKey"/>,
    /// with the protocol's <c>Self</c>, which the ABI spells <c>τ_0_0</c>, spelled as the interface
    /// does); null for another member, or a subscript whose types do not compare (one generic of its own).
    /// </summary>
    internal static string? RequirementKeyOf(BaseDecl member) => member switch
    {
        MethodDecl method => ForeignProtocolRequirements.MethodKey(
            method.IsConstructor ? "init" : method.GetSwiftName(), method.CSSignature.Skip(1).Select(SwiftLabel),
            isStatic: !method.IsConstructor && method.MethodType == MethodType.Static, method.IsAsync),
        PropertyDecl property => ForeignProtocolRequirements.PropertyKey(property.GetSwiftName(), property.IsStatic),
        SubscriptDecl subscript => ForeignProtocolRequirements.SubscriptKey(
            ForeignOverloadPairing.ListedSignature(null,
                subscript.IndexParameters.Select(a => WithProtocolSelf(a.SwiftTypeSpec?.ToString())),
                WithProtocolSelf(subscript.ReturnTypeSpec?.ToString())),
            subscript.IsStatic),
        _ => null,
    };

    // A protocol's Self is the first generic parameter of its members' ABI signatures.
    private static string? WithProtocolSelf(string? type)
        => type is null ? null : ProtocolSelfParameter.Replace(type, "Self");

    private static readonly System.Text.RegularExpressions.Regex ProtocolSelfParameter =
        new(@"τ_0_0(?!\d)", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// The parameter and return types (<see cref="ForeignProtocolRequirements.MethodTypesKey"/>) of an ABI
    /// method or initializer, or null when they are not concrete or the member is not one.
    /// </summary>
    internal static string? RequirementTypesKeyOf(BaseDecl member) => member is MethodDecl method
        ? ForeignProtocolRequirements.MethodTypesKey(ForeignOverloadPairing.ListedSignature(null,
            method.CSSignature.Skip(1).Select(a => a.SwiftTypeSpec?.ToString()),
            method.IsConstructor || method.CSSignature.Count == 0 ? null : method.CSSignature[0].SwiftTypeSpec?.ToString()))
        : null;

    /// <summary>Whether a foreign requirement is the ABI member <paramref name="member"/> (by key, then types).</summary>
    private static bool DeclaredBy(ForeignProtocolRequirements.Requirements requirements, BaseDecl member)
        => RequirementKeyOf(member) is { } key
            && (member is MethodDecl ? requirements.DeclaresMethod(key, RequirementTypesKeyOf(member)) : requirements.Declares(key));

    private static readonly System.Text.RegularExpressions.Regex ModuleSelector = new(@"\b\w+::", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Every protocol this module declares, nested ones (<c>enum S { protocol P }</c>) included.</summary>
    private static IEnumerable<ProtocolDecl> ModuleProtocols(ModuleDecl moduleDecl)
    {
        var seen = new HashSet<ProtocolDecl>();
        var pending = new Stack<TypeDecl>();
        foreach (var type in moduleDecl.Types.Concat(moduleDecl.Protocols).Reverse())
            pending.Push(type);
        while (pending.Count > 0)
        {
            var type = pending.Pop();
            if (type is ProtocolDecl protocol && seen.Add(protocol))
                yield return protocol;
            for (var i = type.Types.Count - 1; i >= 0; i--)
                pending.Push(type.Types[i]);
        }
    }

    /// <summary>
    /// Another declaration already owns the wrapper symbol this member renders to (the symbol carries
    /// the name, labels and parameter types, not the return type), so this member gets no wrapper.
    /// </summary>
    private static InjectOutcome WrapperSymbolTaken(string symbolName)
        => InjectOutcome.Declined(SkipReason.DuplicateSignature,
            $"its wrapper symbol {symbolName} is already taken by another member with the same name, labels and parameter types");

    /// <summary>
    /// Whether every parameter and the return type is a concrete module-qualified type (or the return
    /// is void), the shapes the ABI and the interface reader print alike.
    /// </summary>
    private static bool HasOnlyConcreteSignatureTypes(MethodDecl method)
        => method.CSSignature.Select((arg, index) => (arg, index)).All(e =>
            (e.index == 0 && e.arg.SwiftTypeSpec is { IsEmptyTuple: true })
            || IsConcreteType(e.arg.SwiftTypeSpec));

    /// <summary>
    /// A module-qualified nominal type whose generic arguments are concrete too (an optional, array or
    /// dictionary of such types is <c>Swift.Optional&lt;…&gt;</c>, <c>Swift.Array&lt;…&gt;</c>, … on
    /// both sides), or a tuple of them. A generic parameter, an associated or <c>Self</c> type, a
    /// function type or an attributed type is not.
    /// </summary>
    private static bool IsConcreteType(TypeSpec? spec) => spec switch
    {
        { HasAttributes: true } => false,
        NamedTypeSpec named => named.Name.Contains('.')
            && !named.Name.StartsWith("Self", StringComparison.Ordinal)
            && named.GenericParameters.All(IsConcreteType),
        TupleTypeSpec tuple => tuple.Elements.Count > 0 && tuple.Elements.All(IsConcreteType),
        _ => false,
    };

    /// <summary>
    /// Reports the protocol-extension members the ABI declares that never reach injection: the
    /// interface reader extracts plain <c>func</c> and <c>var</c> members of an extension it can read,
    /// so an initializer, a subscript, a member with another modifier (<c>final</c>,
    /// <c>nonisolated</c>, …) or a member of an extension it cannot parse has no injection candidate
    /// and, without this, no row. A member is left alone when the reader extracted it (injection owns
    /// its row then), or when it supplies the default for a requirement with the same signature (the
    /// requirement is the surface). Members are matched by overload: name, labels and parameter types,
    /// and an ABI method only a declaration the reader dropped stands for in the receiver's pairing
    /// (<see cref="ForeignReceiverPairing"/>) is one it did not extract.
    /// </summary>
    internal static void ReportUnextractedMembers(
        ModuleDecl moduleDecl,
        Dictionary<string, List<ProtocolExtensionMethodDecl>> protocolExtensionMethods,
        ITypeDatabase typeDatabase,
        ILogger logger,
        ModuleEmissionContext ctx)
    {
        Dictionary<string, ExtractedMembers>? extracted = null;
        ForeignReceiverPairing? pairing = null;
        foreach (var protocol in ModuleProtocols(moduleDecl))
        {
            if (protocol.ExtensionMembers.Count == 0 || protocol.IsModuleInternal)
                continue;
            if (ForeignParentRequirements(moduleDecl, protocol) is not { } foreignRequirements)
                continue;
            extracted ??= IndexExtractedMembers(moduleDecl, protocolExtensionMethods, typeDatabase, logger);
            extracted.TryGetValue(QualifiedName(protocol), out var reader);
            // A caller that reports without the module's pairing pairs the extracted methods alone.
            pairing ??= ctx.ForeignReceiverPairing ??= ForeignReceiverPairing.Compute(
                moduleDecl, new Dictionary<string, List<ProtocolExtensionMethodDecl>>(),
                Array.Empty<DroppedExtensionCandidate>(), protocolExtensionMethods, typeDatabase);
            var protocolName = QualifiedName(protocol);
            // An ABI method no extracted method matches may still be one whose types print differently
            // on the two sides, so the reader's count for its name and labels caps how many of them are
            // known to be unextracted.
            var abiMethodCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            // By name and labels: the ABI methods only a declaration the reader dropped stands for, which
            // are unextracted, and the others it did not extract, which may be.
            var methodGroups = new Dictionary<string, (List<MethodDecl> Dropped, List<MethodDecl> Unpaired)>(StringComparer.Ordinal);

            List<string>? abiOverloadKeys = null;
            var candidates = new List<(BaseDecl Member, string Shape)>();
            foreach (var member in protocol.ExtensionMembers)
            {
                switch (member)
                {
                    case MethodDecl { IsConstructor: true } init when !init.IsModuleInternal:
                        if (!IsRequirementSignature(moduleDecl, protocol, init))
                            candidates.Add((init, "an initializer"));
                        break;
                    case MethodDecl method when !method.IsModuleInternal && method.Name.Length > 0:
                        // Counted before the requirement check: the extracted count for the group
                        // includes the requirement defaults the reader extracted, so the ABI count must too.
                        var labelKey = AbiLabelKey(method);
                        abiMethodCounts[labelKey] = abiMethodCounts.GetValueOrDefault(labelKey) + 1;
                        if (IsRequirementSignature(moduleDecl, protocol, method))
                            break;
                        // A method the reader extracted is injection's. A method the pairing gave to a
                        // declaration the reader dropped is reported here, whatever an extracted
                        // declaration's labels match: the dropped pass leaves its row to this one.
                        var origin = pairing.PairedWith(method)?.Origin ?? ForeignReceiverPairing.Origins.None;
                        if (origin.HasFlag(ForeignReceiverPairing.Origins.Extracted)
                            || (origin != ForeignReceiverPairing.Origins.Dropped && reader?.Matches(method, abiOverloadKeys ??= AbiOverloadKeysOf(protocol)) == true))
                            break;
                        if (!methodGroups.TryGetValue(labelKey, out var group))
                            methodGroups[labelKey] = group = (new List<MethodDecl>(), new List<MethodDecl>());
                        (origin == ForeignReceiverPairing.Origins.Dropped ? group.Dropped : group.Unpaired).Add(method);
                        break;
                    case PropertyDecl property when !property.IsModuleInternal && property.Name.Length > 0:
                        if (reader?.PropertyNames.Contains(property.GetSwiftName()) != true
                            && !IsRequirementSignature(moduleDecl, protocol, property))
                            candidates.Add((property, "a property"));
                        break;
                    case SubscriptDecl subscript when !subscript.IsModuleInternal:
                        if (!IsRequirementSignature(moduleDecl, protocol, subscript))
                            candidates.Add((subscript, "a subscript"));
                        break;
                }
            }

            foreach (var (labelKey, (dropped, unpaired)) in methodGroups)
            {
                foreach (var method in dropped)
                    candidates.Add((method, "a method"));
                if (unpaired.Count == 0)
                    continue;
                var excess = abiMethodCounts[labelKey] - (reader?.CountByLabels.GetValueOrDefault(labelKey) ?? 0) - dropped.Count;
                if (unpaired.Count > excess)
                {
                    logger.LogDebug("Protocol {Protocol}: cannot tell which of {Count} overloads of {Key} the interface reader missed",
                        protocol.Name, unpaired.Count, labelKey);
                    continue;
                }
                foreach (var method in unpaired)
                    candidates.Add((method, "a method"));
            }

            foreach (var (member, shape) in candidates)
            {
                if (DeclaredBy(foreignRequirements, member))
                    continue;
                if (DeclIdFactory.ForDecl(member) is not { } memberId)
                    continue;
                var details = $"Extension member of protocol '{protocolName}': {shape} the interface reader does not "
                    + "extract (it reads plain func and var members of extensions it can parse), so no conforming "
                    + "type binds it and the protocol's C# interface carries requirements only.";
                ReportCollector.RecordMemberSkipped(memberId, moduleDecl, SkipReason.ProtocolExtensionUncarried, details);
                ctx.AddProtocolExtDecline(new ProtocolExtensionDecline(memberId, SkipReason.ProtocolExtensionUncarried, details));
            }
        }
    }


    /// <summary>The overload keys of the methods the ABI lists in a protocol's extensions.</summary>
    private static List<string> AbiOverloadKeysOf(ProtocolDecl protocol)
        => protocol.ExtensionMembers
            .OfType<MethodDecl>()
            .Where(m => !m.IsModuleInternal && !m.IsConstructor && m.Name.Length > 0)
            .Select(AbiOverloadKey)
            .ToList();

    /// <summary>What the interface reader extracted for one protocol, keyed for overload matching.</summary>
    private sealed class ExtractedMembers
    {
        /// <summary>
        /// Name, labels and parameter types of each method whose signature parsed, module-qualified;
        /// matched to the ABI by <see cref="ModuleQualifiedKeys"/> (the ABI names a type moved by
        /// <c>@_originallyDefinedIn</c> by its first module).
        /// </summary>
        public HashSet<string> OverloadKeys { get; } = new(StringComparer.Ordinal);

        /// <summary>Name and labels of each method whose signature did not parse; matched by labels alone.</summary>
        public HashSet<string> UnparsedLabelKeys { get; } = new(StringComparer.Ordinal);

        /// <summary>How many methods the reader extracted per name and labels.</summary>
        public Dictionary<string, int> CountByLabels { get; } = new(StringComparer.Ordinal);

        public HashSet<string> PropertyNames { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Whether the reader extracted <paramref name="method"/>, one of the methods whose overload
        /// keys are <paramref name="abiOverloadKeys"/>.
        /// </summary>
        public bool Matches(MethodDecl method, IReadOnlyCollection<string> abiOverloadKeys)
        {
            var key = AbiOverloadKey(method);
            return OverloadKeys.Any(extracted => ModuleQualifiedKeys.Match(extracted, OverloadKeys, key, abiOverloadKeys))
                || UnparsedLabelKeys.Contains(AbiLabelKey(method));
        }
    }

    private static Dictionary<string, ExtractedMembers> IndexExtractedMembers(
        ModuleDecl moduleDecl,
        Dictionary<string, List<ProtocolExtensionMethodDecl>> protocolExtensionMethods,
        ITypeDatabase typeDatabase,
        ILogger logger)
    {
        var index = new Dictionary<string, ExtractedMembers>(StringComparer.Ordinal);
        foreach (var (rawReceiver, members) in protocolExtensionMethods)
        {
            var receiver = InModule(moduleDecl, rawReceiver);
            if (!index.TryGetValue(receiver, out var entry))
                index[receiver] = entry = new ExtractedMembers();
            foreach (var member in members)
            {
                if (member.IsProperty)
                {
                    entry.PropertyNames.Add(member.MethodName);
                    continue;
                }
                entry.CountByLabels[member.PrintedName] = entry.CountByLabels.GetValueOrDefault(member.PrintedName) + 1;
                if (ExtensionOverloadKey(member, logger) is { } overloadKey)
                    entry.OverloadKeys.Add(overloadKey);
                else
                    entry.UnparsedLabelKeys.Add(member.PrintedName);
            }
        }
        return index;
    }

    /// <summary>
    /// The full overload key of an extracted method: name, labels and parameter types in the shape
    /// <see cref="BuildOverloadAwareMethodKey"/> gives an ABI method, then async-ness and the return
    /// type, which Swift also overloads on (see <see cref="AbiOverloadKey"/>). Null when its signature
    /// does not parse.
    /// </summary>
    internal static string? ExtensionOverloadKey(ProtocolExtensionMethodDecl member, ILogger logger)
    {
        if (member.IsProperty)
            return null;
        if (ParseFunctionSignature(member.RawSignature, member.MethodName, member.ReturnsSelf, logger) is not { } parsed)
            return null;
        var returnType = member.ReturnsSelf ? "Self" : parsed.returnTypeSpec?.ToString() ?? TupleTypeSpec.Empty.ToString();
        return OverloadKeyTail(BuildOverloadAwareExtensionKey(member.MethodName, parsed.parameters),
            IsAsyncSignature(member.RawSignature), returnType);
    }

    /// <summary>
    /// The parameter types of an extension method as the interface spells them, then its return type
    /// (<c>Self</c> when it returns its receiver, <c>()</c> when it returns nothing), or null when the
    /// signature cannot be read.
    /// </summary>
    internal static List<TypeSpec>? ExtensionTypeSlots(ProtocolExtensionMethodDecl member, ITypeDatabase typeDatabase, ILogger logger)
    {
        if (member.IsProperty || ParseExtensionSignature(member, typeDatabase, logger) is not { } parsed)
            return null;
        var slots = parsed.parameters.Select(p => p.typeSpec).ToList();
        slots.Add(member.ReturnsSelf ? new NamedTypeSpec("Self") : parsed.returnTypeSpec ?? TupleTypeSpec.Empty);
        return slots;
    }

    /// <summary>
    /// The ABI counterpart of <see cref="ExtensionOverloadKey"/>, spelled as Swift spells it: the ABI
    /// parser escapes a C# keyword in a method name or a label (<c>default</c> becomes
    /// <c>_default</c>), and the interface reader keeps the Swift spelling.
    /// </summary>
    internal static string AbiOverloadKey(MethodDecl method)
    {
        var parameters = method.CSSignature.Skip(1).ToList();
        var key = parameters.Count == 0
            ? $"{method.GetSwiftName()}()"
            : $"{method.GetSwiftName()}({string.Join(",", parameters.Select(a => $"{SwiftLabel(a)}:{a.SwiftTypeSpec}"))})";
        return OverloadKeyTail(key, method.IsAsync,
            method.CSSignature.Count > 0 ? method.CSSignature[0].SwiftTypeSpec?.ToString() ?? string.Empty : string.Empty);
    }

    /// <summary>
    /// The name-and-labels key of an ABI method in the interface reader's printed-name shape
    /// (<c>name(label:_:)</c>), spelled as Swift spells it.
    /// </summary>
    internal static string AbiLabelKey(MethodDecl method)
        => $"{method.GetSwiftName()}({string.Concat(method.CSSignature.Skip(1).Select(a => $"{SwiftLabel(a)}:"))})";

    private static string SwiftLabel(ArgumentDecl arg)
        => string.IsNullOrEmpty(arg.OriginalSwiftName) ? GetExternalLabel(arg) : arg.OriginalSwiftName;

    private static string OverloadKeyTail(string key, bool isAsync, string returnType)
        => $"{key}{(isAsync ? " async" : string.Empty)} -> {returnType}";


    /// <summary>
    /// Whether the protocol, or a protocol it inherits in this module, declares a requirement this
    /// extension member is the default for: a method or initializer with the same name, labels and
    /// parameter types, a property of the same name, or a subscript with the same parameter types.
    /// </summary>
    private static bool IsRequirementSignature(ModuleDecl moduleDecl, ProtocolDecl protocol, BaseDecl member)
    {
        var methodKey = member is MethodDecl m ? $"{m.MethodType} {AbiOverloadKey(m)}" : null;
        var subscriptKey = member is SubscriptDecl s ? SubscriptKey(s) : null;
        foreach (var current in ProtocolAndInheritedInModule(moduleDecl, protocol))
        {
            var declares = member switch
            {
                MethodDecl => current.Methods.Any(r => !r.IsAccessor && $"{r.MethodType} {AbiOverloadKey(r)}" == methodKey),
                PropertyDecl p => current.Properties.Any(r => r.Name == p.Name && r.IsStatic == p.IsStatic),
                SubscriptDecl => current.Subscripts.Any(r => SubscriptKey(r) == subscriptKey),
                _ => false,
            };
            if (declares)
                return true;
        }
        return false;
    }

    private static string SubscriptKey(SubscriptDecl subscript)
        => $"{(subscript.IsStatic ? "static " : string.Empty)}"
            + string.Join(",", subscript.IndexParameters.Select(a => $"{GetExternalLabel(a)}:{a.SwiftTypeSpec}"))
            + $" -> {subscript.ReturnTypeSpec}";

    private static IEnumerable<ProtocolDecl> ProtocolAndInheritedInModule(ModuleDecl moduleDecl, ProtocolDecl protocol)
    {
        var visited = new HashSet<ProtocolDecl>();
        var pending = new Stack<ProtocolDecl>();
        pending.Push(protocol);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!visited.Add(current))
                continue;
            yield return current;
            foreach (var inherited in current.InheritedProtocols)
            {
                var name = InModule(moduleDecl, inherited.Name);
                var next = ModuleProtocols(moduleDecl).FirstOrDefault(p => QualifiedName(p) == name);
                if (next != null)
                    pending.Push(next);
            }
        }
    }

    /// <summary>
    /// Keeps one declined extension member for <see cref="PublishDeclines"/>. The member is keyed by
    /// the receiver it was declined on and its own signature, so overloads keep separate rows and a
    /// decline never shares an identity with a member the receiver binds.
    /// </summary>
    private static void RecordDecline(
        ModuleEmissionContext ctx,
        ModuleDecl moduleDecl,
        string receiverQualifiedName,
        ProtocolExtensionMethodDecl extMethod,
        SkipReason reason,
        string details)
    {
        var memberId = DeclIdFactory.ForForeignExtensionMember(receiverQualifiedName, extMethod, includeConstraints: true,
            declaringProtocol: receiverQualifiedName == extMethod.ProtocolQualifiedName ? null : extMethod.ProtocolQualifiedName);
        ReportCollector.RecordMemberSkipped(memberId, moduleDecl, reason, details);
        ctx.AddProtocolExtDecline(new ProtocolExtensionDecline(memberId, reason, details));
    }

    /// <summary>
    /// Publishes every member <see cref="InjectExtensionMethods"/> declined into the report session
    /// that is live now. Injection runs once, before the containment loop, and the loop starts a
    /// fresh report session for every attempt, so the rows written during injection do not survive
    /// to the settled report on their own. Idempotent: the report dedups by member identity.
    /// </summary>
    public static void PublishDeclines(ModuleDecl moduleDecl, ModuleEmissionContext ctx)
    {
        ArgumentNullException.ThrowIfNull(moduleDecl);
        ArgumentNullException.ThrowIfNull(ctx);
        foreach (var decline in ctx.ProtocolExtDeclines)
            ReportCollector.RecordMemberSkipped(decline.MemberId, moduleDecl, decline.Reason, decline.Details);
    }

    /// <summary>
    /// Emits accumulated Swift wrapper functions to the SwiftWriter.
    /// Called from ModuleHandler.Emit() after all types have been processed.
    /// </summary>
    public static void EmitSwiftWrappers(SwiftWriter swiftWriter, ModuleEmissionContext? ctx = null)
    {
        ctx ??= ModuleEmissionContext.CreateImplicitFallback();
        if (ctx.ProtocolExtSwiftWrapperLines.Count == 0)
            return;

        // Emit `_sbWrapClosureContext` and its dlsym-cached factory before the
        // buffered wrapper bodies are flushed — they reference the helper by name.
        // Idempotent across paths (NCB / MCB may have already emitted it earlier).
        if (ctx.ProtocolExtUsesClosureContextHelper)
        {
            ClosureContextHelperEmitter.EmitIfNeeded(swiftWriter, ctx);
        }

        swiftWriter.WriteLine();
        swiftWriter.WriteLine("// --- Protocol extension method wrappers ---");
        foreach (var line in ctx.ProtocolExtSwiftWrapperLines)
        {
            swiftWriter.WriteLine(line);
        }
    }

    /// <summary>
    /// Builds a map from unqualified protocol name → list of conforming TypeDecls.
    /// Includes ClassDecl types and non-frozen StructDecl types.
    /// </summary>
    /// <summary>
    /// Public conformers <see cref="BuildConformanceMap"/> leaves out because the extension path does
    /// not bind onto their kind (frozen structs and enums), keyed by module-qualified protocol, so the report can name
    /// them. Types a wrapper cannot reach are not public surface and stay out here too.
    /// </summary>
    private static Dictionary<string, List<(TypeDecl Type, string Kind)>> BuildUnboundConformerMap(ModuleDecl moduleDecl)
    {
        var map = new Dictionary<string, List<(TypeDecl, string)>>();
        void Walk(IEnumerable<TypeDecl> types)
        {
            foreach (var type in types)
            {
                var kind = type switch
                {
                    StructDecl { IsFrozen: true } => "a frozen struct",
                    EnumDecl => "an enum",
                    _ => null,
                };
                if (kind != null && !WrapperValidation.IsTypeOrEnclosingUnavailableToWrapper(type, moduleDecl.Name))
                {
                    var conformances = type switch
                    {
                        StructDecl structDecl => structDecl.Conformances,
                        EnumDecl enumDecl => enumDecl.Conformances,
                        _ => null,
                    };
                    foreach (var conformance in conformances ?? new List<TypeConformance>())
                    {
                        // Module-qualified: a same-named protocol of another module is not this one.
                        var protocolKey = conformance.Protocol.ModuleQualifiedName;
                        if (!map.TryGetValue(protocolKey, out var list))
                            map[protocolKey] = list = new List<(TypeDecl, string)>();
                        if (!list.Any(e => ReferenceEquals(e.Item1, type)))
                            list.Add((type, kind));
                    }
                }
                if (type.Types.Any())
                    Walk(type.Types);
            }
        }
        Walk(moduleDecl.Types);
        return map;
    }

    private static Dictionary<string, List<TypeDecl>> BuildConformanceMap(ModuleDecl moduleDecl)
    {
        var map = new Dictionary<string, List<TypeDecl>>();
        CollectConformances(moduleDecl.Types, moduleDecl.Name, map);
        return map;
    }

    /// <summary>
    /// Recursively collects conformances from types and their nested types.
    /// Includes ClassDecl and non-frozen StructDecl types.
    /// </summary>
    private static void CollectConformances(
        IEnumerable<TypeDecl> types,
        string moduleName,
        Dictionary<string, List<TypeDecl>> map)
    {
        foreach (var type in types)
        {
            List<TypeConformance>? conformances = null;

            // Extension-default wrappers name the concrete conformer from a separately
            // compiled client module. ABI-only and SPI types (including nested types under
            // such a parent) therefore cannot participate, even though their conformances
            // remain present in ABI JSON.
            var wrapperInaccessible =
                WrapperValidation.IsTypeOrEnclosingUnavailableToWrapper(type, moduleName);

            if (!wrapperInaccessible && type is ClassDecl classDecl)
            {
                conformances = classDecl.Conformances;
            }
            else if (!wrapperInaccessible && type is StructDecl structDecl && !structDecl.IsFrozen)
            {
                conformances = structDecl.Conformances;
            }

            if (conformances != null)
            {
                foreach (var conformance in conformances)
                {
                    var protocolName = conformance.Protocol.Name;
                    if (!map.ContainsKey(protocolName))
                        map[protocolName] = new List<TypeDecl>();
                    if (!map[protocolName].Contains(type))
                        map[protocolName].Add(type);
                }
            }

            // Recurse into nested types
            if (type.Types.Any())
            {
                CollectConformances(type.Types, moduleName, map);
            }
        }
    }

    /// <summary>
    /// Attempts to inject a single protocol extension method onto a conforming type (class or non-frozen struct).
    /// Applies conservative gates and generates the Swift wrapper + synthetic MethodDecl.
    /// </summary>
    private static InjectOutcome TryInjectMethod(
        ModuleDecl moduleDecl,
        TypeDecl conformingType,
        ProtocolExtensionMethodDecl extMethod,
        ITypeDatabase typeDatabase,
        ILogger logger,
        ModuleEmissionContext ctx)
    {
        var typeName = conformingType.SwiftTypeName.ModuleQualifiedName;
        var flatTypeName = FlattenTypeName(conformingType.SwiftTypeName);

        // Parse the raw signature to extract parameter types and return type.
        // Properties have no parameter list, so the `func {name}(` anchor never matches —
        // they parse through a property-specific arm that yields a zero-parameter result.
        var parseResult = extMethod.IsProperty
            ? ParsePropertyReturn(extMethod, typeDatabase, logger)
            : ParseExtensionSignature(extMethod, typeDatabase, logger);
        if (parseResult == null)
            return InjectOutcome.Declined(SkipReason.UnsupportedSignature,
                "its swiftinterface signature could not be parsed into parameter and return types");

        var (parameters, returnTypeSpec, returnTypeName) = parseResult.Value;

        // The extension spells its associated types through Self (`Self.Element`); on this conformer
        // each is the type its witness names. Substituted before any gate, so the gates and the
        // wrapper see the conformer's types. A reference the conformer cannot pin (a generic
        // conformer's parameter, a witness the ABI does not record) stays as it is and the
        // generic/associated-type gates below decline it.
        parameters = parameters
            .Select(p => SubstituteAssociatedTypes(p, moduleDecl, conformingType, extMethod))
            .ToList();
        if (returnTypeSpec != null)
            returnTypeSpec = ResolveConformerAssociatedTypes(returnTypeSpec, moduleDecl, conformingType, extMethod.ProtocolQualifiedName);

        // A member returning the conformer itself (`-> Self`, a `Self` property, or the conformer's
        // own type, as a `where Self == X` preset spells it) hands back a new instance of the
        // conformer, which the Self-return path of the wrapper and the synthetic member carry.
        if (!extMethod.ReturnsSelf && (returnTypeName == "Self" || IsConformerType(returnTypeSpec, conformingType)))
        {
            // A generic conformer's property getters are specialized per type argument, a path
            // that reads a property's declared type and has no Self-return arm.
            if (extMethod.IsProperty && conformingType.IsGeneric)
                return InjectOutcome.Declined(SkipReason.GenericProtocolConstraint,
                    "it is a property of type Self, which a generic conformer's specialized getters do not return");
            extMethod = WithSelfReturn(extMethod);
        }

        if (extMethod.IsStatic && StaticMemberDecline(conformingType, parameters) is { } staticDecline)
        {
            logger.LogDebug("Skipping static extension member {Type}.{Method}: {Details}",
                typeName, extMethod.MethodName, staticDecline.Details);
            return staticDecline;
        }

        // EC-8: Gate: conforming type must not be a protocol in the TypeDatabase.
        // Protocol metatypes are invalid in Swift wrapper
        // contexts like assumingMemoryBound(to:) and Unmanaged<T>.fromOpaque().
        if (typeDatabase.TryGetTypeRecord(conformingType.SwiftTypeName, out var conformingTypeRecord) &&
            conformingTypeRecord.Kind == TypeRecordKind.Protocol)
        {
            logger.LogDebug("Skipping extension method {Type}.{Method}: conforming type is a protocol (metatype invalid)",
                typeName, extMethod.MethodName);
            return InjectOutcome.Declined(SkipReason.UnsupportedType,
                "the conforming type is itself a protocol, whose metatype a wrapper cannot name");
        }

        var parameterModifiers = ParseParameterModifiers(extMethod);

        // Which wrapper carries the member. A non-generic conformer's member whose types C can
        // name rides the ordinary @_cdecl method wrapper: the same per-parameter lowering, closure
        // adapters, result hand-off and error slot an ordinary method of the conformer gets, so the
        // shapes it binds are the shapes an ordinary method binds. A member taking a bare closure
        // keeps the protocol-extension closure bridge; a generic conformer, a method-level generic,
        // an existential or Foundation.Data keeps the @_silgen_name wrapper and its narrower
        // allowlist (IsCdeclCompatibleType).
        bool isThrowsEarly = IsThrowingSignature(extMethod.RawSignature);
        bool hasClosureEarly = parameters.Any(p => p.typeSpec is ClosureTypeSpec);
        var methodLevelGenericsEarly = hasClosureEarly
            ? ExtractMethodLevelGenerics(extMethod.RawSignature, extMethod.MethodName)
            : new List<string>();
        var existentialHandlerEarly = new ExistentialHandler(typeDatabase);
        bool hasNonCRepresentableParam = parameters.Any(p =>
            ContainsNonCRepresentable(p.typeSpec, existentialHandlerEarly));
        bool hasNonCRepresentableReturn = returnTypeSpec != null &&
            !returnTypeSpec.IsEmptyTuple &&
            ContainsNonCRepresentable(returnTypeSpec, existentialHandlerEarly);
        bool ordinaryCdeclLane = !conformingType.IsGeneric &&
                                 !hasClosureEarly &&
                                 !hasNonCRepresentableParam &&
                                 !hasNonCRepresentableReturn &&
                                 (extMethod.IsProperty
                                     || ExtractMethodLevelGenerics(extMethod.RawSignature, extMethod.MethodName).Count == 0);

        // The protocol's `Self` nested in a signature (`-> Self?`, `_ other: Self`) names the
        // conformer, which a free-function wrapper has to spell out. A result converts to the
        // conformer on any conformer; an argument does only where the conformer is exactly Self — a
        // value type or a final class — since a non-final class conformer's member expects its
        // dynamic type, which a conformer-typed argument does not satisfy.
        if (ordinaryCdeclLane)
        {
            var selfDecline = SubstituteNestedSelf(conformingType, ref parameters, ref returnTypeSpec);
            if (selfDecline != null)
            {
                logger.LogDebug("Skipping extension method {Type}.{Method}: {Details}",
                    typeName, extMethod.MethodName, selfDecline);
                return InjectOutcome.Declined(SkipReason.UnsupportedType, selfDecline);
            }
        }

        // Only the ordinary lane's wrapper takes part in the default-value mapping an ordinary
        // method gets: it leaves an omitted argument out of its call, as the managed side leaves it
        // out of the P/Invoke. The other lanes' wrappers declare and forward every parameter, so a
        // default there stays a required argument.
        if (!ordinaryCdeclLane)
            parameterModifiers = parameterModifiers.Select(m => m with { DefaultExpression = null }).ToList();

        // The other lanes pass every argument by value and write nothing back.
        if (!ordinaryCdeclLane && parameterModifiers.Any(m => m.IsInOut))
        {
            logger.LogDebug("Skipping extension method {Type}.{Method}: inout parameter outside the @_cdecl lane",
                typeName, extMethod.MethodName);
            return InjectOutcome.Declined(SkipReason.UnsupportedType,
                "it takes an inout parameter, which its wrapper lane has no write-back for");
        }

        // No lane spreads an array into a variadic parameter of the extension member it calls.
        if (parameterModifiers.Any(m => m.IsVariadic))
        {
            logger.LogDebug("Skipping extension method {Type}.{Method}: variadic parameter",
                typeName, extMethod.MethodName);
            return InjectOutcome.Declined(SkipReason.UnsupportedType,
                "it takes a variadic parameter, which the protocol-extension wrapper does not spread into its call");
        }

        // Gate: all parameter types must be resolvable and cdecl-compatible
        if (!ordinaryCdeclLane)
        {
            foreach (var (_, paramTypeSpec, _) in parameters)
            {
                if (!IsCdeclCompatibleType(paramTypeSpec, typeDatabase))
                {
                    logger.LogDebug("Skipping extension method {Type}.{Method}: parameter type not cdecl-compatible",
                        typeName, extMethod.MethodName);
                    return InjectOutcome.Declined(SkipReason.UnsupportedType,
                        "a parameter type has no C-compatible wrapper projection");
                }
            }
        }

        // EC-17: Gate: parameter and return types must not contain raw generic type parameters
        // or AssociatedTypeReferenceSpec instances (e.g., τ_0_0, τ_0_0.Element).
        // Protocol extension wrappers that reference these produce Swift compilation errors
        // because the generic context is lost outside the protocol extension.
        foreach (var (_, paramTypeSpec, _) in parameters)
        {
            if (WrapperValidation.ContainsRawGenericTypeParam(paramTypeSpec) ||
                ContainsAssociatedTypeReference(paramTypeSpec))
            {
                logger.LogDebug("Skipping extension method {Type}.{Method}: unresolved generic/associated type in parameter",
                    typeName, extMethod.MethodName);
                return InjectOutcome.Declined(SkipReason.GenericProtocolConstraint,
                    "a parameter names a generic parameter or associated type the wrapper cannot resolve");
            }
        }
        if (!extMethod.ReturnsSelf && returnTypeSpec != null && !returnTypeSpec.IsEmptyTuple &&
            (WrapperValidation.ContainsRawGenericTypeParam(returnTypeSpec) ||
             ContainsAssociatedTypeReference(returnTypeSpec)))
        {
            logger.LogDebug("Skipping extension method {Type}.{Method}: unresolved generic/associated type in return",
                typeName, extMethod.MethodName);
            return InjectOutcome.Declined(SkipReason.GenericProtocolConstraint,
                "the return type names a generic parameter or associated type the wrapper cannot resolve");
        }

        // Gate: return type must be Self, Void, a primitive, a class type, or a supported existential
        if (!ordinaryCdeclLane && !extMethod.ReturnsSelf && returnTypeSpec != null && !returnTypeSpec.IsEmptyTuple)
        {
            if (!IsPrimitiveReturn(returnTypeSpec) &&
                !IsClassType(returnTypeSpec, typeDatabase) &&
                !IsSupportedExistentialReturn(returnTypeSpec, typeDatabase))
            {
                logger.LogDebug("Skipping extension method {Type}.{Method}: return type not class/Self/Void/primitive/existential",
                    typeName, extMethod.MethodName);
                return InjectOutcome.Declined(SkipReason.UnsupportedType,
                    "the return type is not Self, Void, a primitive, a class or a supported existential");
            }
        }

        // Compute @_cdecl eligibility BEFORE BuildSymbolName so the prefix encodes the calling
        // convention: SBW_ ↔ @_cdecl (Cdecl), SBSW_ ↔ @_silgen_name (Swift CC).
        // @_cdecl is illegal on generic functions, so generic conforming types and method-level
        // generics force the @_silgen_name path. Throwing methods are kept on @_silgen_name to
        // avoid changing the working Cdecl+throws bridging for protocol-ext wrappers in this pass.
        // Existential and Foundation.Data params/returns are also not C-representable: the Swift
        // wrapper would emit `any Protocol` / `Foundation.Data` in the @_cdecl signature and
        // swiftc refuses ("type is not representable in C"). Those methods stay on @_silgen_name
        // where the wrapper-side renders existentials by value through the Swift CC ABI.
        // A throwing member on the ordinary lane reports its error through the wrapper's error slot,
        // as an ordinary throwing method does.
        bool useCdecl = ordinaryCdeclLane ||
                        (!conformingType.IsGeneric &&
                         methodLevelGenericsEarly.Count == 0 &&
                         !isThrowsEarly &&
                         !hasNonCRepresentableParam &&
                         !hasNonCRepresentableReturn);

        // Build symbol name with overload disambiguation
        // A static member is named apart from an instance member of the same name and parameters.
        var symbolName = BuildSymbolName(flatTypeName,
            extMethod.IsStatic ? $"static_{extMethod.MethodName}" : extMethod.MethodName, parameters, useCdecl);
        // The symbol names each parameter type by its outermost name, so same-label overloads that
        // differ only inside a generic argument (`((Int32) -> Void)?` and `((String) -> Void)?`)
        // render the same one. A declaration other than the one holding it, whose parameters no
        // member of the conformer already has, takes a symbol of its own keyed on its full
        // signature. One with the same parameters (an overload on the result alone) keeps the
        // shared symbol and is reported as the duplicate it is.
        if (ctx.IsWrapperSymbolRegistered(symbolName) &&
            !ctx.IsWrapperStructuralIdentityClaimed(typeName, extMethod.MethodName, BuildSourceKey(extMethod)))
        {
            var parameterKey = BuildOverloadAwareExtensionKey(extMethod.MethodName, parameters);
            if (!conformingType.Methods.Any(m => (m.MethodType == MethodType.Static) == extMethod.IsStatic
                                                 && BuildOverloadAwareMethodKey(m) == parameterKey))
                symbolName = $"{symbolName}_{EmitterUtility.DeterministicHash8(BuildSourceKey(extMethod))}";
        }

        // Gate (ordinary lane): the @_cdecl method wrapper must carry the signature, asked of the
        // member the conformer will declare, exactly as an ordinary method of it is asked.
        if (ordinaryCdeclLane)
        {
            var probe = BuildSyntheticMethodDecl(
                moduleDecl, conformingType, extMethod, parameters, returnTypeSpec, returnTypeName,
                symbolName, isThrowsEarly, useCdecl: true, parameterModifiers);
            MarkOrdinaryCdeclLane(probe, extMethod, typeDatabase);
            var verdict = MethodWrapperEmitter.EvaluateSignatureEligibility(new MethodEnvironment(probe, typeDatabase));
            if (!verdict.IsWrappable)
            {
                logger.LogDebug("Skipping extension method {Type}.{Method}: the @_cdecl method wrapper refuses its signature ({Reason})",
                    typeName, extMethod.MethodName, verdict.Reason);
                return InjectOutcome.Declined(SkipReason.UnsupportedType,
                    $"the @_cdecl method wrapper an ordinary method of this shape takes refuses its signature ({verdict.Reason})");
            }

            // The member gates an ordinary method of the conformer passes judge the injected one
            // too. Asked here, before the wrapper is written, a member they refuse is declined with
            // their reason rather than leaving behind a wrapper no binding calls.
            var memberRefusal = MemberEmissionValidator.CanEmitMethod(probe, typeDatabase, out var memberRefusalDetails, out _);
            if (memberRefusal != null)
            {
                logger.LogDebug("Skipping extension method {Type}.{Method}: the member gates refuse it ({Reason})",
                    typeName, extMethod.MethodName, memberRefusal);
                return InjectOutcome.Declined(memberRefusal.Value,
                    memberRefusalDetails ?? "the member gates an ordinary method of this shape passes refuse it");
            }
            var emission = new MemberValidationPipeline(typeDatabase).ValidateMethodEmission(probe,
                new ValidationContext(typeDatabase, null, ctx, conformingType, moduleDecl, null, null));
            if (!emission.ShouldEmit)
            {
                logger.LogDebug("Skipping extension method {Type}.{Method}: the member gates refuse it ({Reason})",
                    typeName, extMethod.MethodName, emission.Reason);
                return InjectOutcome.Declined(emission.Reason ?? SkipReason.UnsupportedType,
                    emission.Details ?? "the member gates an ordinary method of this shape passes refuse it");
            }

            // The wrapper's call leaves caller-location arguments (#line, …) to Swift; when no
            // spelled-out default keeps that call on this member, a same-named sibling would take it.
            if (DefaultParameterOverloadEmitter.DebugParamCallWinner(probe, typeDatabase) is { } debugCallWinner)
            {
                logger.LogDebug("Skipping extension method {Type}.{Method}: its wrapper's call would reach, or be ambiguous with, '{Sibling}'",
                    typeName, extMethod.MethodName, debugCallWinner);
                return InjectOutcome.Declined(SkipReason.AmbiguousSwiftOverloadCall,
                    $"without its caller-location arguments the call resolves to, or is ambiguous with, '{debugCallWinner}'");
            }
        }

        // Early skip if any wrapper kind already claimed this symbol (e.g., a parent class
        // conformance already emitted it, or MethodWrapperEmitter beat us to it). Read-only
        // here — we only *claim* the symbol after every other gate passes, otherwise a
        // failed gate would permanently reserve the name and block a legitimate later
        // emitter from registering it.
        if (ctx.IsWrapperSymbolRegistered(symbolName))
            return ctx.IsWrapperStructuralIdentityClaimed(typeName, extMethod.MethodName, BuildSourceKey(extMethod))
                ? InjectOutcome.Carried
                : WrapperSymbolTaken(symbolName);

        // Check for duplicate methods using a Swift-overload-aware key that pairs the
        // method name with each parameter's printed Swift type name. Labels-only keys
        // (e.g. "step(_:)") collapse legitimate Swift overloads that share labels but
        // differ on parameter type (`step(_:Bool)` vs `step(_:Int32)`), so the second
        // overload would silently drop here before reaching the structural-identity
        // claim. Including the Swift type names keeps the fast-path collision check
        // while letting genuine overloads through; the projected C# signature collision
        // gate immediately below still catches cases where two Swift overloads project
        // onto the same C# signature.
        // Only a member of the same kind carries it: an instance method does not stand in for a
        // static one of the same name and parameters, nor the other way round.
        var existingMethodKeys = new HashSet<string>(
            conformingType.Methods
                .Where(m => (m.MethodType == MethodType.Static) == extMethod.IsStatic)
                .Select(m => BuildOverloadAwareMethodKey(m)));
        var extensionKey = BuildOverloadAwareExtensionKey(extMethod.MethodName, parameters);
        if (existingMethodKeys.Contains(extensionKey))
        {
            logger.LogDebug("Skipping extension method {Type}.{Method}: collision with ABI method (key: {Key})",
                typeName, extMethod.MethodName, extensionKey);
            // The conforming type declares this exact member itself, so it is bound from there.
            return InjectOutcome.Carried;
        }

        // Check projected C# signature collision — Swift overloads with different labels
        // (e.g., verify(_:expectedData:) vs verify(_:for:)) may produce identical C# signatures.
        // Route BOTH sides through the canonical projected-key builder
        // (IHandler.GetProjectedCSharpMethodKey) so the extension default's key applies the
        // SAME Optional<class-like> identity strip, param-type normalization, and
        // sibling-property/Self-returning/parent-name renames that the conforming type's own
        // methods get during the main dedup loop. A hand-rolled key here diverged:
        // OptionalProjection.PublicType keeps the trailing '?' on an Optional<class> param while
        // the canonical key strips it for reference types — so an extension default with an
        // Optional<class> param keyed as `Attach(Other?)`
        // never matched an existing `Attach(Other)` method, slipped past this gate, and B15
        // disambiguation emitted a spurious second member (Attach2).
        {
            // The synthetic MethodDecl isn't built until after all gates pass; build a
            // side-effect-free keying decl now (NOT added to conformingType.Methods) so the
            // extension's key is computed exactly like the conforming type's methods.
            //
            // We deliberately key with BuildSyntheticMethodDecl even though the closure-only path
            // INJECTS via BuildClosureSyntheticMethodDecl. The two builders differ in just two ways,
            // NEITHER of which changes the projected key for any method that reaches this gate:
            //   1. Param resolution: BuildClosureSyntheticMethodDecl runs ResolveSelfElement over the
            //      closure's params (Self.Element → τ_0_0); BuildSyntheticMethodDecl leaves them raw.
            //      But every `Self.X` the conformer pins was substituted at the top of this method,
            //      and the EC-17 gate above (ContainsAssociatedTypeReference / ContainsRawGenericTypeParam,
            //      which recurse INTO closure args) rejected every param still containing `Self.X`,
            //      an associated-type ref, or a raw τ generic — so ResolveSelfElement is a no-op on
            //      every param that survives to here, and both builders produce identical param specs.
            //   2. Method-level generics: BuildClosureSyntheticMethodDecl adds the method's τ_1_X
            //      generics to GenericParameters. But GetProjectedCSharpMethodKey projects closure
            //      args via TypeProjectionFactory WITHOUT a generic context (ProjectionContext carries
            //      only TypeDatabase + IsParameter), so GenericParameters never influences the key.
            // Net: the canonical key is identical under either builder for reachable methods, pinned by
            // ProtocolExtensionEmitterTests.ClosureParamReferencingSelfElement_RejectedBeforeInjection_*.
            // If EC-17 is ever taught to resolve (not reject) Self.X params, switch this to
            // BuildClosureSyntheticMethodDecl so the key stays faithful to the emitted signature.
            var keyingDecl = BuildSyntheticMethodDecl(
                moduleDecl, conformingType, extMethod, parameters, returnTypeSpec, returnTypeName,
                symbolName, isThrowsEarly, useCdecl, parameterModifiers);

            // Thread the SAME sibling-property set the main dedup loop uses (ClassHandler /
            // StructHandler build it and pass it into GetProjectedCSharpMethodKey) to BOTH gate
            // sides — the Foo→FooMethod property-collision rename is part of the projected name,
            // so a builder that drops it produces a key that won't line up with the emitted name.
            var siblingPropertyNames = BuildSiblingPropertyNames(conformingType, typeDatabase);

            string projectedKey;
            try
            {
                projectedKey = BaseHandler.GetProjectedCSharpMethodKey(
                    keyingDecl, typeDatabase, logger, siblingPropertyNames);
            }
            catch
            {
                // Unresolvable extension key — don't reject; let emission proceed and rely on
                // the main loop's B15 dedup as a backstop.
                projectedKey = string.Empty;
            }

            if (!string.IsNullOrEmpty(projectedKey))
            {
                var existingProjectedKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var m in conformingType.Methods)
                {
                    if (m.IsAccessor || m.IsConstructor) continue;
                    try
                    {
                        existingProjectedKeys.Add(BaseHandler.GetProjectedCSharpMethodKey(
                            m, typeDatabase, logger, siblingPropertyNames));
                    }
                    catch { /* skip unresolvable methods */ }
                }
                if (existingProjectedKeys.Contains(projectedKey))
                {
                    logger.LogDebug("Skipping extension method {Type}.{Method}: projected C# signature collision ({Key})",
                        typeName, extMethod.MethodName, projectedKey);
                    return InjectOutcome.Declined(SkipReason.DuplicateSignature,
                        $"its C# projection collides with another member of the conforming type ({projectedKey})");
                }
            }
        }

        // --- All gates passed: emit Swift wrapper and synthetic MethodDecl ---

        // Determine if method throws (untyped "throws" only — rethrows treated as non-throwing)
        bool isThrows = IsThrowingSignature(extMethod.RawSignature);

        // Detect closure parameters
        int closureCount = 0;
        ClosureTypeSpec? closureTypeSpec = null;
        int closureParamIndex = -1;
        for (int i = 0; i < parameters.Count; i++)
        {
            if (parameters[i].typeSpec is ClosureTypeSpec cts)
            {
                closureCount++;
                closureTypeSpec = cts;
                closureParamIndex = i;
            }
        }

        // Only one closure param supported initially
        if (closureCount > 1)
        {
            logger.LogDebug("Skipping extension method {Type}.{Method}: multiple closure params not supported",
                typeName, extMethod.MethodName);
            return InjectOutcome.Declined(SkipReason.UnsupportedClosure,
                "it takes more than one closure parameter");
        }

        if (closureCount == 1)
        {
            // Only closure-only methods are supported (no additional non-closure params).
            // The C# bridge public method signature only emits the closure delegate param;
            // non-closure params would produce undeclared variable references in the P/Invoke call.
            if (parameters.Count > 1)
            {
                logger.LogDebug("Skipping extension method {Type}.{Method}: closure + additional params not supported",
                    typeName, extMethod.MethodName);
                return InjectOutcome.Declined(SkipReason.UnsupportedClosure,
                    "it takes a closure alongside other parameters");
            }

            // Skip methods with where constraints on method-level generics (e.g., flatMap<Source> where Source : ObservableConvertibleType)
            // These have associated types (Source.Element) we can't represent in C#
            if (HasMethodLevelWhereClause(extMethod.RawSignature))
            {
                logger.LogDebug("Skipping extension method {Type}.{Method}: method-level where constraints not supported",
                    typeName, extMethod.MethodName);
                return InjectOutcome.Declined(SkipReason.UnsatisfiedGenericConstraint,
                    "it carries a method-level where clause");
            }

            // Detect method-level generic params (e.g., <Result> in map<Result>)
            var methodLevelGenerics = ExtractMethodLevelGenerics(extMethod.RawSignature, extMethod.MethodName);

            // Reject methods with inline generic constraints (e.g., <T: Protocol>)
            // ExtractMethodLevelGenerics would parse "T: Protocol" as a generic name,
            // producing invalid Swift/C# code.
            if (methodLevelGenerics.Any(g => g.Contains(':')))
            {
                logger.LogDebug("Skipping extension method {Type}.{Method}: inline generic constraints not supported",
                    typeName, extMethod.MethodName);
                return InjectOutcome.Declined(SkipReason.UnsatisfiedGenericConstraint,
                    "it constrains a method-level generic parameter inline");
            }

            // Lift the wrapper's @available floor to also satisfy the protocol-extension's
            // own @available — protocol-extension methods inherited from a protocol introduced
            // in a newer SDK (e.g., iOS 18 EntityCollection.insert(_:beforeIndex:) on an iOS 13
            // ChildCollection) need that floor or wrapper compile fails.
            // The ABI extension member the wrapper calls adds its own floor.
            var protocolAvailability = ExtensionMemberAvailability(moduleDecl, conformingType, extMethod, typeDatabase, logger, out var memberFloor);

            // Claim the wrapper symbol via structural identity so a later
            // MethodHandler -> MethodWrapperEmitter pass on the synthetic MethodDecl
            // collapses into the same identity and skips a redundant @_cdecl emission
            // even if its rendered symbol string would have diverged.
            // Build synthetic MethodDecl preserving ClosureTypeSpec. Built (side-effect free) before
            // the claim so the wrapper's result shape is read off the member the managed side calls.
            var syntheticMethod = BuildClosureSyntheticMethodDecl(
                moduleDecl, conformingType, extMethod, parameters, returnTypeSpec, returnTypeName,
                symbolName, closureTypeSpec!, methodLevelGenerics, isThrows, useCdecl);
            var resultHandoff = ClassifyResultHandoff(conformingType, extMethod, syntheticMethod, returnTypeSpec, useCdecl, typeDatabase,
                closureBridged: ProtocolExtensionClosureBridge.Takes(syntheticMethod.Throws, closureTypeSpec!));
            if (resultHandoff == ResultHandoff.Unsupported)
                return StructSelfReturnDeclined(typeName, extMethod, logger);

            var sourceKey = BuildSourceKey(extMethod);
            if (!ctx.TryClaimWrapperSymbol(typeName, extMethod.MethodName, sourceKey, symbolName, out var sameDeclaration))
                return sameDeclaration ? InjectOutcome.Carried : WrapperSymbolTaken(symbolName);

            // Closure-bearing method: emit Swift wrapper with closure bridging
            EmitClosureSwiftWrapper(conformingType, extMethod, parameters, returnTypeSpec,
                symbolName, closureTypeSpec!, closureParamIndex, methodLevelGenerics, isThrows, useCdecl,
                resultHandoff, typeDatabase, ctx, protocolAvailability);
            syntheticMethod.StructuralIdentityKey = sourceKey;
            ApplyMemberFloor(syntheticMethod, memberFloor);

            conformingType.Methods.Add(syntheticMethod);
            ctx.ProtocolExtInjectedCount++;
            return InjectOutcome.Carried;
        }
        else
        {
            // Lift the wrapper's @available floor to also satisfy the protocol-extension's
            // own @available, and the ABI extension member's — see closure path comment above.
            var protocolAvailability = ExtensionMemberAvailability(moduleDecl, conformingType, extMethod, typeDatabase, logger, out var memberFloor);

            // Claim the wrapper symbol via structural identity — see closure path
            // comment above for the rationale.
            var syntheticMethod = BuildSyntheticMethodDecl(
                moduleDecl, conformingType, extMethod, parameters, returnTypeSpec, returnTypeName, symbolName, isThrows, useCdecl,
                parameterModifiers);
            // The ordinary lane hands every result back as an ordinary method's wrapper does, so only
            // the other lanes classify a hand-off of their own.
            var resultHandoff = ordinaryCdeclLane
                ? ResultHandoff.NotApplicable
                : ClassifyResultHandoff(conformingType, extMethod, syntheticMethod, returnTypeSpec, useCdecl, typeDatabase);
            if (resultHandoff == ResultHandoff.Unsupported)
                return StructSelfReturnDeclined(typeName, extMethod, logger);
            if (ordinaryCdeclLane)
                MarkOrdinaryCdeclLane(syntheticMethod, extMethod, typeDatabase);

            var sourceKey = BuildSourceKey(extMethod);
            if (!ctx.TryClaimWrapperSymbol(typeName, extMethod.MethodName, sourceKey, symbolName, out var sameDeclaration))
                return sameDeclaration ? InjectOutcome.Carried : WrapperSymbolTaken(symbolName);
            syntheticMethod.StructuralIdentityKey = sourceKey;
            ApplyMemberFloor(syntheticMethod, memberFloor);

            conformingType.Methods.Add(syntheticMethod);
            ctx.ProtocolExtInjectedCount++;

            // Emit the Swift free-function wrapper UNLESS this member will be routed through the
            // concrete-specialization (CSM) generic-parent path. When CSM routes it,
            // ConcreteProtocolSpecializationEmitter emits a per-concrete-argument
            // `@_cdecl("SBW_CSM_…")` wrapper that a C# extension method on the closed generic type
            // P/Invokes, AND MemberValidationPipeline withholds the open-generic member emission
            // (RoutedElsewhere; a synthetic member is never an open form that keeps its own
            // wrapper) — so nothing ever P/Invokes the generic `@_silgen_name("SBSW_…")`
            // wrapper this method would produce, leaving a dead exported symbol (the parity gate's
            // `symbol-reverse` divergence; a real dead symbol RealityFoundation shipped). Gating on
            // the SAME predicate the pipeline uses (not a blanket `IsGeneric`) keeps the wrapper for
            // generic conformers CSM does NOT route — e.g. a NESTED generic parent, which
            // EmitConcreteSpecializationsForGenericParent excludes — where the open-generic
            // MethodGenericBridge P/Invoke is the wrapper's live caller. The synthetic MethodDecl
            // is added above first so FindSpecializableMethods (which reads Methods live) can match
            // it by reference; the symbol stays claimed either way so no later pass re-emits it.
            bool routedToCsm = conformingType.IsGeneric &&
                ctx.SpecializationEngine is { } specEngine &&
                ConcreteProtocolSpecializationEmitter.WithholdsOpenGenericForGenericParent(
                    syntheticMethod, conformingType, typeDatabase, specEngine);
            if (ordinaryCdeclLane)
            {
                EmitOrdinaryCdeclWrapper(conformingType, extMethod, syntheticMethod, symbolName,
                    typeDatabase, ctx, protocolAvailability);
            }
            else if (!routedToCsm)
            {
                EmitSwiftWrapper(conformingType, extMethod, parameters, returnTypeSpec, symbolName, isThrows, useCdecl,
                    resultHandoff, typeDatabase, ctx, protocolAvailability);
            }
            return InjectOutcome.Carried;
        }
    }

    /// <summary>
    /// Why a static extension member is not bound on <paramref name="conformingType"/>, or null when
    /// it is. The static wrapper calls the member on the conformer's type with the wrapper's own
    /// arguments, so it needs a type it can name without type arguments and parameters it passes
    /// as they come.
    /// </summary>
    private static InjectOutcome? StaticMemberDecline(
        TypeDecl conformingType, List<(string label, TypeSpec typeSpec, string swiftType)> parameters)
    {
        if (conformingType.IsGeneric)
            return InjectOutcome.Declined(SkipReason.GenericProtocolConstraint,
                "it is static, and on a generic conformer it needs the conformer's type arguments, which the static wrapper does not take");
        if (parameters.Any(p => p.typeSpec is ClosureTypeSpec))
            return InjectOutcome.Declined(SkipReason.UnsupportedClosure,
                "it is static and takes a closure, which the static wrapper does not bridge");
        return null;
    }

    /// <summary>
    /// <paramref name="parameter"/> with its type's associated-type references
    /// (<see cref="ResolveConformerAssociatedTypes"/>) substituted for <paramref name="conformingType"/>.
    /// </summary>
    private static (string label, TypeSpec typeSpec, string swiftType) SubstituteAssociatedTypes(
        (string label, TypeSpec typeSpec, string swiftType) parameter,
        ModuleDecl moduleDecl, TypeDecl conformingType, ProtocolExtensionMethodDecl extMethod)
    {
        var resolved = ResolveConformerAssociatedTypes(parameter.typeSpec, moduleDecl, conformingType, extMethod.ProtocolQualifiedName);
        return ReferenceEquals(resolved, parameter.typeSpec)
            ? parameter
            : (parameter.label, resolved, resolved.ToString());
    }

    /// <summary>
    /// <paramref name="typeSpec"/> with each <c>Self.X</c> reference replaced by what
    /// <paramref name="conformingType"/> witnesses <c>X</c> with (<see cref="ResolveSelfElement"/>).
    /// </summary>
    private static TypeSpec ResolveConformerAssociatedTypes(
        TypeSpec typeSpec, ModuleDecl moduleDecl, TypeDecl conformingType, string protocolQualifiedName)
        => ResolveSelfElement(typeSpec, conformingType, moduleDecl.ConformanceGraph, protocolQualifiedName);

    /// <summary>Whether <paramref name="typeSpec"/> names <paramref name="conformingType"/> itself.</summary>
    private static bool IsConformerType(TypeSpec? typeSpec, TypeDecl conformingType)
        => !conformingType.IsGeneric
            && typeSpec is NamedTypeSpec { GenericParameters.Count: 0 } named
            && named.Name == conformingType.SwiftTypeName.ModuleQualifiedName;

    /// <summary>A copy of <paramref name="extMethod"/> that returns its receiver.</summary>
    private static ProtocolExtensionMethodDecl WithSelfReturn(ProtocolExtensionMethodDecl extMethod)
        => new()
        {
            ProtocolQualifiedName = extMethod.ProtocolQualifiedName,
            MethodName = extMethod.MethodName,
            RawSignature = extMethod.RawSignature,
            ReturnsSelf = true,
            IsMainActorIsolated = extMethod.IsMainActorIsolated,
            IsStatic = extMethod.IsStatic,
            IsProperty = extMethod.IsProperty,
            PrintedName = extMethod.PrintedName,
            HasSetter = extMethod.HasSetter,
            IsDeprecated = extMethod.IsDeprecated,
            IsMutating = extMethod.IsMutating,
            WhereConstraints = extMethod.WhereConstraints,
        };

    /// <summary>The conformer, then each superclass of this module it inherits from.</summary>
    private static IEnumerable<TypeDecl> ConformerAndSuperclasses(TypeDecl conformingType)
    {
        yield return conformingType;
        for (var ancestor = (conformingType as ClassDecl)?.ResolvedSuperclass; ancestor != null; ancestor = ancestor.ResolvedSuperclass)
            yield return ancestor;
    }

    /// <summary>
    /// Binds the setter of the settable extension property <paramref name="extMethod"/>, whose getter
    /// <paramref name="conformingType"/> carries, as a <c>SetX(value)</c> method beside the getter's
    /// <c>GetX()</c>. The wrapper assigns the property on the receiver (or, for a static property, on
    /// the conformer's type); a struct receiver is loaded from and written back to the buffer the
    /// C# value owns, as a mutating method's is, since the setter of a protocol extension property
    /// is mutating unless the protocol is class-bound.
    /// </summary>
    private static InjectOutcome TryInjectPropertySetter(
        ModuleDecl moduleDecl,
        TypeDecl conformingType,
        ProtocolExtensionMethodDecl extMethod,
        ITypeDatabase typeDatabase,
        ILogger logger,
        ModuleEmissionContext ctx)
    {
        var typeName = conformingType.SwiftTypeName.ModuleQualifiedName;
        var flatTypeName = FlattenTypeName(conformingType.SwiftTypeName);

        // The conformer's own settable property of that name shadows the extension's setter. Of the
        // same type it binds both accessors itself. Of another type, an assignment on the conformer
        // reaches whichever setter Swift ranks first, which is the conformer's whenever the value
        // converts to its type (a subclass, an Optional, a bridged number), so the setter would not
        // be the extension's: it is reported rather than bound. A read-only one shadows only the
        // getter, and the extension's setter, the only one an assignment can reach, is bound below.
        // A property a superclass declares is the conformer's as much as one it declares itself.
        var settableShadow = ConformerAndSuperclasses(conformingType)
            .SelectMany(t => t.Properties)
            .FirstOrDefault(p => p.GetSwiftName() == extMethod.MethodName
                && p.IsStatic == extMethod.IsStatic && p.Accessors.Any(a => a is SetAccessorDecl));
        if (settableShadow is not null)
        {
            var shadowedType = ParsePropertyReturn(extMethod, typeDatabase, logger) is { returnTypeSpec: { } declared }
                ? ResolveConformerAssociatedTypes(declared, moduleDecl, conformingType, extMethod.ProtocolQualifiedName)
                : null;
            if (shadowedType is null || settableShadow.SwiftTypeSpec is not { } shadowType || shadowType.Equals(shadowedType)
                || ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(shadowType)
                    == ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(shadowedType))
                return InjectOutcome.Carried;
            return InjectOutcome.Declined(SkipReason.AmbiguousSwiftOverloadCall,
                $"the conformer declares its own settable '{extMethod.MethodName}' of type '{shadowType}', whose setter an "
                + "assignment on the conformer may reach instead of the extension's");
        }

        // A generic conformer's extension members are specialized per type argument, a path that
        // binds property getters only.
        if (conformingType.IsGeneric)
            return InjectOutcome.Declined(SkipReason.GenericProtocolConstraint,
                "its setter is not bound on a generic conformer, whose extension members are specialized per type argument for reading only");

        if (ParsePropertyReturn(extMethod, typeDatabase, logger) is not { returnTypeSpec: { } declaredType })
            return InjectOutcome.Declined(SkipReason.UnsupportedType,
                "its setter takes Self or a type the property's declaration does not spell readably, which the setter wrapper does not take");
        var valueType = ResolveConformerAssociatedTypes(declaredType, moduleDecl, conformingType, extMethod.ProtocolQualifiedName);
        if (WrapperValidation.ContainsRawGenericTypeParam(valueType) || ContainsAssociatedTypeReference(valueType))
            return InjectOutcome.Declined(SkipReason.GenericProtocolConstraint,
                "its setter's value names a generic parameter or associated type the wrapper cannot resolve");
        if (!IsCdeclCompatibleType(valueType, typeDatabase))
            return InjectOutcome.Declined(SkipReason.UnsupportedType,
                "its setter's value type has no C-compatible wrapper projection");

        var parameters = new List<(string label, TypeSpec typeSpec, string swiftType)> { ("_", valueType, valueType.ToString()) };
        var existentialHandler = new ExistentialHandler(typeDatabase);
        bool useCdecl = !ContainsNonCRepresentable(valueType, existentialHandler);
        var symbolName = BuildSymbolName(flatTypeName,
            $"{(extMethod.IsStatic ? "static_" : string.Empty)}{extMethod.MethodName}_set", parameters, useCdecl);
        var setterName = $"set{char.ToUpperInvariant(extMethod.MethodName[0])}{extMethod.MethodName[1..]}";
        var sourceKey = $"{BuildSourceKey(extMethod)}::set";

        if (ctx.IsWrapperSymbolRegistered(symbolName))
            return ctx.IsWrapperStructuralIdentityClaimed(typeName, setterName, sourceKey)
                ? InjectOutcome.Carried
                : WrapperSymbolTaken(symbolName);

        var setter = BuildSyntheticMethodDecl(moduleDecl, conformingType, extMethod, parameters,
            returnTypeSpec: null, returnTypeName: "void", symbolName, isThrows: false, useCdecl);
        setter.Name = setterName;
        setter.IsExtensionPropertyGetter = false;
        setter.ExtensionPropertySetterOf = extMethod.MethodName;
        setter.CSSignature[1].PrivateName = "newValue";

        // The setter's C# member must not land on one the conformer already has.
        var siblingPropertyNames = BuildSiblingPropertyNames(conformingType, typeDatabase);
        string projectedKey;
        try
        {
            projectedKey = BaseHandler.GetProjectedCSharpMethodKey(setter, typeDatabase, logger, siblingPropertyNames);
        }
        catch
        {
            projectedKey = string.Empty;
        }
        if (projectedKey.Length > 0)
        {
            foreach (var m in conformingType.Methods)
            {
                if (m.IsAccessor || m.IsConstructor)
                    continue;
                string existing;
                try
                {
                    existing = BaseHandler.GetProjectedCSharpMethodKey(m, typeDatabase, logger, siblingPropertyNames);
                }
                catch
                {
                    continue;
                }
                if (existing == projectedKey)
                    return InjectOutcome.Declined(SkipReason.DuplicateSignature,
                        $"its setter's C# projection collides with another member of the conforming type ({projectedKey})");
            }
        }

        var protocolAvailability = ExtensionMemberAvailability(moduleDecl, conformingType, extMethod, typeDatabase, logger, out var memberFloor);
        if (!ctx.TryClaimWrapperSymbol(typeName, setterName, sourceKey, symbolName, out var sameDeclaration))
            return sameDeclaration ? InjectOutcome.Carried : WrapperSymbolTaken(symbolName);

        setter.StructuralIdentityKey = sourceKey;
        ApplyMemberFloor(setter, memberFloor);
        conformingType.Methods.Add(setter);
        ctx.ProtocolExtInjectedCount++;

        EmitPropertySetterWrapper(conformingType, extMethod, valueType, symbolName, useCdecl, typeDatabase, ctx, protocolAvailability);
        return InjectOutcome.Carried;
    }

    /// <summary>
    /// Writes the wrapper of a setter <see cref="TryInjectPropertySetter"/> binds:
    /// <c>(self, newValue)</c>, or <c>(newValue)</c> for a static property.
    /// </summary>
    private static void EmitPropertySetterWrapper(
        TypeDecl conformingType,
        ProtocolExtensionMethodDecl extMethod,
        TypeSpec valueType,
        string symbolName,
        bool useCdecl,
        ITypeDatabase typeDatabase,
        ModuleEmissionContext ctx,
        IReadOnlyList<AvailabilityAnnotation>? protocolAvailability)
    {
        var typeName = conformingType.SwiftTypeName.ModuleQualifiedName;
        var existentialHandler = new ExistentialHandler(typeDatabase);
        var swiftParams = new List<string>();
        if (!extMethod.IsStatic)
            swiftParams.Add("_ self_: Swift.UnsafeMutableRawPointer");
        swiftParams.Add(RenderSwiftParam("newValue", valueType, existentialHandler, typeDatabase));

        ctx.AddProtocolExtWrapperLine("");
        EmitProtocolExtAvailabilityLines(conformingType, ctx, protocolAvailability);
        var needsMainActor = extMethod.IsMainActorIsolated || conformingType.IsMainActorIsolated;
        var declaration = $"public func {symbolName}({string.Join(", ", swiftParams)}) {{";
        if (useCdecl)
        {
            if (needsMainActor)
                ctx.AddProtocolExtWrapperLine("@MainActor");
            ctx.AddProtocolExtWrapperLine($"@_cdecl(\"{symbolName}\")");
            ctx.AddProtocolExtWrapperLine(declaration);
        }
        else
        {
            WriteSilgenWrapperDeclaration(ctx, conformingType, protocolAvailability, typeDatabase,
                $"@_silgen_name(\"{symbolName}\")", needsMainActor ? "@MainActor" : null, declaration);
        }

        var value = RenderCallArg("_", "newValue", valueType, existentialHandler, typeDatabase, ctx, useCdecl);
        var member = NameProvider.EscapeSwiftKeyword(extMethod.MethodName);
        if (extMethod.IsStatic)
        {
            ctx.AddProtocolExtWrapperLine($"    {typeName}.{member} = {value}");
        }
        else if (conformingType is StructDecl)
        {
            ctx.AddProtocolExtWrapperLine($"    var instance = self_.assumingMemoryBound(to: {typeName}.self).pointee");
            ctx.AddProtocolExtWrapperLine($"    instance.{member} = {value}");
            ctx.AddProtocolExtWrapperLine($"    self_.assumingMemoryBound(to: {typeName}.self).pointee = instance");
        }
        else
        {
            // `var`: the setter is mutating unless the protocol is class-bound. A class receiver is
            // a reference, so assigning through it changes the object the C# value holds.
            ctx.AddProtocolExtWrapperLine($"    var instance = Swift.Unmanaged<{typeName}>.fromOpaque(self_).takeUnretainedValue()");
            ctx.AddProtocolExtWrapperLine($"    instance.{member} = {value}");
        }
        ctx.AddProtocolExtWrapperLine("}");
    }

    /// <summary>
    /// Reports the setter of a settable extension property <paramref name="conformingType"/> binds
    /// the getter of but not the setter, under an identity of its own so the getter's binding stands.
    /// </summary>
    private static void RecordSetterDecline(
        ModuleEmissionContext ctx, ModuleDecl moduleDecl, TypeDecl conformingType,
        ProtocolExtensionMethodDecl extMethod, InjectOutcome outcome)
    {
        var receiver = QualifiedName(conformingType);
        var propertyId = DeclIdFactory.ForForeignExtensionMember(receiver, extMethod, includeConstraints: true,
            declaringProtocol: receiver == extMethod.ProtocolQualifiedName ? null : extMethod.ProtocolQualifiedName);
        var memberId = propertyId with { Accessor = AccessorKind.Setter };
        var details = $"Setter of the extension property of protocol '{extMethod.ProtocolQualifiedName}', inherited by "
            + $"{receiver}: {outcome.Details}; its getter is bound.";
        ReportCollector.RecordMemberSkipped(memberId, moduleDecl, outcome.Reason, details);
        ctx.AddProtocolExtDecline(new ProtocolExtensionDecline(memberId, outcome.Reason, details));
    }

    /// <summary>
    /// Parses the raw swiftinterface signature into structured parameter and return type info.
    /// Returns null if parsing fails or types can't be resolved.
    /// </summary>
    private static (List<(string label, TypeSpec typeSpec, string swiftType)> parameters,
                     TypeSpec? returnTypeSpec, string returnTypeName)?
        ParseExtensionSignature(
            ProtocolExtensionMethodDecl extMethod,
            ITypeDatabase typeDatabase,
            ILogger logger)
        => ParseFunctionSignature(extMethod.RawSignature, extMethod.MethodName, extMethod.ReturnsSelf, logger);

    /// <summary>
    /// Parses the parameters and return type of the <c>func <paramref name="methodName"/></c>
    /// declaration on <paramref name="line"/> (interface text, module selectors as dots). The return
    /// type name is <c>"Self"</c> for a Self return, <c>"void"</c> when there is none. Null when the
    /// declaration or one of its types does not read. Shared by the protocol-extension reader and the
    /// typed reader of an SDK protocol's requirements (<see cref="ForeignProtocolRequirements.TypedParentOf"/>).
    /// </summary>
    internal static (List<(string label, TypeSpec typeSpec, string swiftType)> parameters,
                     TypeSpec? returnTypeSpec, string returnTypeName)?
        ParseFunctionSignature(string line, string methodName, bool returnsSelf, ILogger logger)
    {
        // Extract parameter section
        var funcIdx = line.IndexOf($"func {methodName}", StringComparison.Ordinal);
        if (funcIdx < 0)
            return null;

        var parenStart = line.IndexOf('(', funcIdx);
        if (parenStart < 0)
            return null;

        // A string literal in a default value neither opens nor closes the list.
        var parenEnd = SwiftParameterClause.ClosingParen(line, parenStart);
        if (parenEnd < 0)
            return null;

        var paramStr = line.Substring(parenStart + 1, parenEnd - parenStart - 1);

        // Parse parameters
        var parameters = new List<(string label, TypeSpec typeSpec, string swiftType)>();
        if (!string.IsNullOrWhiteSpace(paramStr))
        {
            var parts = SplitParameters(paramStr);
            foreach (var part in parts)
            {
                var parsed = ParseParameter(part.Trim());
                if (parsed == null)
                {
                    logger.LogDebug("Skipping extension method {Method}: could not parse parameter '{Param}'",
                        methodName, part.Trim());
                    return null;
                }
                parameters.Add(parsed.Value);
            }
        }

        // Parse return type
        TypeSpec? returnTypeSpec = null;
        string returnTypeName = "void";
        if (returnsSelf)
        {
            // Will be resolved to the concrete type later
            returnTypeName = "Self";
        }
        else
        {
            // Extract return type from after the closing paren
            var afterParen = line.Substring(parenEnd + 1).Trim();
            // Remove trailing "{"
            var braceIdx = afterParen.IndexOf('{');
            if (braceIdx >= 0)
                afterParen = afterParen.Substring(0, braceIdx).Trim();

            var arrowIdx = SwiftTypeListText.IndexOfTopLevelArrow(afterParen);
            if (arrowIdx >= 0)
            {
                var returnTypeStr = afterParen.Substring(arrowIdx + 2).Trim();
                if (returnTypeStr != "Self")
                {
                    try
                    {
                        // ParsePrefix, not the EOF-strict Parse: this slice is everything after the
                        // top-level "->" and can legitimately carry a trailing method-level "where"
                        // clause (e.g. "T where T: Equatable"). The return type IS the leading prefix;
                        // the where-tail is part of the signature, not garbage. (The closure-only path
                        // rejects method-level where clauses via HasMethodLevelWhereClause, but the
                        // non-closure path does not — so prefix parsing is what preserves the historical
                        // lenient behavior here rather than silently skipping the method.)
                        returnTypeSpec = TypeSpecParser.ParsePrefix(returnTypeStr);
                    }
                    catch
                    {
                        logger.LogDebug("Skipping extension method {Method}: TypeSpecParser error for return type '{Type}'",
                            methodName, returnTypeStr);
                        return null;
                    }
                    if (returnTypeSpec == null)
                    {
                        logger.LogDebug("Skipping extension method {Method}: could not parse return type '{Type}'",
                            methodName, returnTypeStr);
                        return null;
                    }
                    returnTypeName = returnTypeStr;
                }
                else
                {
                    // Detected Self in arrow — set flag
                    returnTypeName = "Self";
                }
            }
        }

        return (parameters, returnTypeSpec, returnTypeName);
    }

    /// <summary>
    /// Parses the declared type of a read-only protocol-extension PROPERTY default from its
    /// raw swiftinterface signature (e.g. "public var shouldDisplayTip: Swift.Bool { get }").
    /// Properties carry no parameter list, so <see cref="ParseExtensionSignature"/>'s
    /// `func {name}(` anchor never matches — this slices the type between the property name's
    /// `:` and the accessor block `{`, returning a zero-parameter result so the getter flows
    /// through the same wrapper + synthetic-MethodDecl pipeline as a 0-arg extension method.
    /// Returns null if the type can't be isolated/parsed, the accessor is async or throwing
    /// (a getter the synchronous, non-throwing wrapper body can't honor), or the getter
    /// returns `Self` (no return signal exists for property defaults). The primary drop for
    /// effectful (async/throwing) getters happens upstream on the structured accessor AST in
    /// the facts walker, which is robust to the multi-line accessor blocks the swiftinterface
    /// printer emits; the accessor-tail scan here is a defense-in-depth check for the
    /// single-line accessor representation.
    /// </summary>
    private static (List<(string label, TypeSpec typeSpec, string swiftType)> parameters,
                     TypeSpec? returnTypeSpec, string returnTypeName)?
        ParsePropertyReturn(
            ProtocolExtensionMethodDecl extMethod,
            ITypeDatabase typeDatabase,
            ILogger logger)
    {
        var line = extMethod.RawSignature;
        var emptyParams = new List<(string label, TypeSpec typeSpec, string swiftType)>();

        // Anchor on the property name so any leading "public var "/"var " (and attributes)
        // are skipped without assuming a fixed prefix.
        var nameIdx = line.IndexOf($"var {extMethod.MethodName}", StringComparison.Ordinal);
        if (nameIdx < 0)
            return null;

        // The first ':' after the name begins the declared type. Swift property types carry
        // no top-level ':' (a dictionary's ':' lives inside '[...]'), so this is unambiguous.
        var colonIdx = line.IndexOf(':', nameIdx);
        if (colonIdx < 0)
            return null;

        var afterColon = line.Substring(colonIdx + 1);

        // The accessor block ('{ get }', '{ get throws }', '{ get async }') terminates the
        // type. Defer async AND throwing getters: this path emits a plain synchronous,
        // non-throwing read (`return instance.name`), and the throws signal can't be
        // recovered downstream — IsThrowingSignature/ExtractQualifiers key off the func
        // parameter list, which a property has none of, so a `{ get throws }` getter would
        // otherwise emit an invalid wrapper (throwing access with no `try`). Effectful
        // getters are PRIMARILY dropped upstream in the facts walker off the structured
        // accessor AST — robust to the multi-line accessor blocks the swiftinterface printer
        // emits (where the `throws`/`async` keyword lands on its own line and the captured
        // raw signature is truncated at `{`). This tail scan is the single-line defense-in-
        // depth: only the `{ accessor }` tail is scanned, so a type name containing
        // "async"/"throws" can't false-positive.
        var braceIdx = afterColon.IndexOf('{');
        var accessorPart = braceIdx >= 0 ? afterColon.Substring(braceIdx) : string.Empty;
        if (accessorPart.Contains("async") || accessorPart.Contains("throws"))
        {
            logger.LogDebug("Skipping extension property {Property}: async/throwing getter not supported",
                extMethod.MethodName);
            return null;
        }

        var typeStr = (braceIdx >= 0 ? afterColon.Substring(0, braceIdx) : afterColon).Trim();
        if (string.IsNullOrWhiteSpace(typeStr))
            return null;

        // `var foo: Self { get }`: the facts walker records no ReturnsSelf signal for properties
        // (it's a method-only flag), so the type comes back as the "Self" return name with no
        // spec, and TryInjectMethod carries it through the Self-return path (the wrapper and the
        // synthetic member must agree on it, or the wrapper returns nothing the member expects).
        if (extMethod.ReturnsSelf || typeStr == "Self")
            return (emptyParams, null, "Self");

        TypeSpec? typeSpec;
        try
        {
            // ParsePrefix (not the EOF-strict Parse), mirroring the method return path's
            // lenience — the accessor block is already sliced off, so typeStr is the type.
            typeSpec = TypeSpecParser.ParsePrefix(typeStr);
        }
        catch
        {
            logger.LogDebug("Skipping extension property {Property}: TypeSpecParser error for type '{Type}'",
                extMethod.MethodName, typeStr);
            return null;
        }
        if (typeSpec == null)
        {
            logger.LogDebug("Skipping extension property {Property}: could not parse type '{Type}'",
                extMethod.MethodName, typeStr);
            return null;
        }

        return (emptyParams, typeSpec, typeStr);
    }

    /// <summary>
    /// What a parameter declares beyond its label and type, read off the same swiftinterface text
    /// <see cref="ParseFunctionSignature"/> parses: its default-argument expression (<c>= false</c>,
    /// <c>= .zero</c>), whether it is <c>inout</c>, and whether it is variadic (<c>T...</c>).
    /// <see cref="ParseParameter"/> strips the first two to read the type.
    /// </summary>
    internal readonly record struct ParameterModifiers(string? DefaultExpression, bool IsInOut, bool IsVariadic = false);

    /// <summary>
    /// The <see cref="ParameterModifiers"/> of each parameter of the <c>func</c> on
    /// <paramref name="extMethod"/>'s signature, in declaration order, or an empty list for a
    /// property (or a signature that does not read, which <see cref="ParseExtensionSignature"/>
    /// has already declined).
    /// </summary>
    internal static IReadOnlyList<ParameterModifiers> ParseParameterModifiers(ProtocolExtensionMethodDecl extMethod)
    {
        if (extMethod.IsProperty)
            return Array.Empty<ParameterModifiers>();
        var line = extMethod.RawSignature;
        var funcIdx = line.IndexOf($"func {extMethod.MethodName}", StringComparison.Ordinal);
        if (funcIdx < 0)
            return Array.Empty<ParameterModifiers>();
        var parenStart = line.IndexOf('(', funcIdx);
        if (parenStart < 0)
            return Array.Empty<ParameterModifiers>();
        var parenEnd = SwiftParameterClause.ClosingParen(line, parenStart);
        if (parenEnd < 0)
            return Array.Empty<ParameterModifiers>();
        var paramStr = line.Substring(parenStart + 1, parenEnd - parenStart - 1);
        if (string.IsNullOrWhiteSpace(paramStr))
            return Array.Empty<ParameterModifiers>();

        var modifiers = new List<ParameterModifiers>();
        foreach (var part in SplitParameters(paramStr))
        {
            var colonIdx = part.IndexOf(':');
            if (colonIdx < 0)
            {
                modifiers.Add(default);
                continue;
            }
            var typeText = part.Substring(colonIdx + 1).Trim();
            while (typeText.StartsWith("@", StringComparison.Ordinal))
            {
                var spaceIdx = typeText.IndexOf(' ');
                if (spaceIdx < 0) break;
                typeText = typeText.Substring(spaceIdx + 1).TrimStart();
            }
            var isInOut = typeText.StartsWith("inout ", StringComparison.Ordinal);
            var defaultIdx = FindDefaultValueStart(typeText);
            string? defaultExpression = null;
            var declaredType = defaultIdx >= 0 ? typeText.Substring(0, defaultIdx).TrimEnd() : typeText;
            var isVariadic = declaredType.EndsWith("...", StringComparison.Ordinal);
            if (defaultIdx >= 0)
            {
                // FindDefaultValueStart points at the space before '='.
                var afterEquals = typeText.Substring(defaultIdx).TrimStart();
                if (afterEquals.StartsWith("=", StringComparison.Ordinal))
                    afterEquals = afterEquals.Substring(1);
                defaultExpression = afterEquals.Trim();
                if (defaultExpression.Length == 0)
                    defaultExpression = null;
            }
            modifiers.Add(new ParameterModifiers(defaultExpression, isInOut, isVariadic));
        }
        return modifiers;
    }

    /// <summary>
    /// Parses a single parameter from a swiftinterface parameter declaration.
    /// e.g., "_ cache: Module.TypeName" → ("_", NamedTypeSpec("Module.TypeName"), "Module.TypeName")
    /// </summary>
    private static (string label, TypeSpec typeSpec, string swiftType)?
        ParseParameter(string paramDecl)
    {
        var colonIdx = paramDecl.IndexOf(':');
        if (colonIdx < 0)
            return null;

        var beforeColon = paramDecl.Substring(0, colonIdx).Trim();
        var afterColon = paramDecl.Substring(colonIdx + 1).Trim();

        // Strip @escaping, @Sendable, @autoclosure attributes from the type string before
        // handing it to TypeSpecParser (which doesn't accept Swift parameter attributes), and
        // capture which closure-attributes were present so they can be reattached to the
        // parsed ClosureTypeSpec. The escaping flag is load-bearing for the _SBClosureCtx
        // owner-token wiring.
        var (strippedType, attrNames) = StripSwiftAttributes(afterColon);
        afterColon = strippedType;

        // Remove default value (e.g., "= true", "= .init()", "= StatementArguments()")
        var defaultIdx = FindDefaultValueStart(afterColon);
        if (defaultIdx >= 0)
            afterColon = afterColon.Substring(0, defaultIdx).Trim();

        if (string.IsNullOrWhiteSpace(afterColon))
            return null;

        // Extract label (first word before colon)
        var words = beforeColon.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var label = words.Length > 0 ? words[0] : "_";

        // Parse the type — catch TypeSpecParser errors for unrecognized syntax
        TypeSpec? typeSpec;
        try
        {
            typeSpec = TypeSpecParser.Parse(afterColon);
        }
        catch
        {
            return null;
        }
        if (typeSpec == null)
            return null;

        // Reattach closure-affecting attributes that the parser would not have seen.
        if (typeSpec is ClosureTypeSpec parsedClosure)
        {
            foreach (var attrName in attrNames)
            {
                if (!parsedClosure.Attributes.Exists(a => a.Name == attrName))
                    parsedClosure.Attributes.Add(new TypeSpecAttribute(attrName));
            }
        }

        return (label, typeSpec, afterColon);
    }

    /// <summary>
    /// Strips Swift parameter attributes like @escaping, @Sendable, @autoclosure from the
    /// front of <paramref name="typeStr"/> and returns the remaining type along with the
    /// list of attribute names that were stripped (in order). Also strips the "inout"
    /// prefix without recording it. The attribute list lets callers reattach
    /// closure-affecting attributes (notably <c>escaping</c>) to the parsed TypeSpec.
    /// </summary>
    private static (string remaining, List<string> attrNames) StripSwiftAttributes(string typeStr)
    {
        var attrNames = new List<string>();
        while (typeStr.StartsWith("@"))
        {
            var spaceIdx = typeStr.IndexOf(' ');
            if (spaceIdx < 0) break;
            // Capture the attribute name (without the '@' and without any parameter list)
            var attrToken = typeStr.Substring(1, spaceIdx - 1);
            var parenIdx = attrToken.IndexOf('(');
            var attrName = parenIdx >= 0 ? attrToken.Substring(0, parenIdx) : attrToken;
            attrNames.Add(attrName);
            typeStr = typeStr.Substring(spaceIdx + 1).TrimStart();
        }
        if (typeStr.StartsWith("inout "))
            typeStr = typeStr.Substring(6).TrimStart();
        return (typeStr, attrNames);
    }

    /// <summary>
    /// Finds the start of a default value assignment in a parameter type string.
    /// Handles nested angle brackets and parentheses.
    /// Returns -1 if no default value.
    /// </summary>
    private static int FindDefaultValueStart(string typeStr)
    {
        int depth = 0;
        for (int i = 0; i < typeStr.Length; i++)
        {
            char c = typeStr[i];
            if (c == '<' || c == '(' || c == '[') depth++;
            // A closure type's arrow is not a closing angle bracket.
            if ((c == '>' && (i == 0 || typeStr[i - 1] != '-')) || c == ')' || c == ']') depth--;
            if (c == '=' && depth == 0 && i > 0 && typeStr[i - 1] == ' ')
                return i - 1; // Include the space before '='
        }
        return -1;
    }

    /// <summary>
    /// Checks if a TypeSpec represents a cdecl-compatible type for Swift wrapper parameters.
    /// Recursively checks if a TypeSpec contains an AssociatedTypeReferenceSpec.
    /// These represent unresolved associated types (e.g., τ_0_0.Element) that can't be
    /// expressed in wrapper signatures outside the protocol generic context.
    /// </summary>
    private static bool ContainsAssociatedTypeReference(TypeSpec typeSpec)
    {
        if (typeSpec is AssociatedTypeReferenceSpec)
            return true;

        if (typeSpec is NamedTypeSpec namedType)
        {
            // Self.X references that weren't resolved
            if (namedType.Name.StartsWith("Self."))
                return true;

            foreach (var gp in namedType.GenericParameters)
            {
                if (ContainsAssociatedTypeReference(gp))
                    return true;
            }
        }
        else if (typeSpec is ClosureTypeSpec closure)
        {
            if (closure.HasArguments() && ContainsAssociatedTypeReference(closure.Arguments))
                return true;
            if (ContainsAssociatedTypeReference(closure.ReturnType))
                return true;
        }
        else if (typeSpec is TupleTypeSpec tuple && !tuple.IsEmptyTuple)
        {
            foreach (var elem in tuple.Elements)
            {
                if (ContainsAssociatedTypeReference(elem))
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Currently supports: class types (IntPtr) and primitives (Bool, Int, Float, etc.).
    /// SimpleEnum and ObjCBridged are excluded — the wrapper marshals all non-primitives as Unmanaged.
    /// </summary>
    private static bool IsCdeclCompatibleType(TypeSpec typeSpec, ITypeDatabase typeDatabase)
    {
        if (typeSpec is NamedTypeSpec namedType)
        {
            // NamedTypeSpec{IsAny=true} is a single-protocol existential — check param support
            if (namedType.IsAny)
                return IsSupportedExistentialParam(typeSpec, typeDatabase);

            // Reject closures embedded in named types
            if (namedType.ContainsGenericParameters)
            {
                // Swift.Array<T>: single-pointer-width value type.
                // Wrapper passes as UnsafeMutableRawPointer, converts via unsafeBitCast.
                if (MarshallingHelpers.IsSwiftArray(typeSpec))
                    return true;

                // Optional<T> is ok if T is cdecl-compatible (but NOT Optional<BoundGeneric>
                // like Optional<Array<T>> — wrapper rendering can't handle optional bound generics)
                if (namedType.Name == "Swift.Optional" && namedType.GenericParameters.Count == 1)
                {
                    var inner = namedType.GenericParameters[0];
                    if (inner is NamedTypeSpec innerNamed && innerNamed.ContainsGenericParameters)
                        return false;
                    // Optional<Closure> has no carrier on this path. A closure crosses the
                    // boundary as a function pointer PLUS a context word, and the C# P/Invoke
                    // for a synthesized extension member renders exactly that (a by-value
                    // two-word SwiftClosureData), while this emitter's parameter renderer has
                    // no closure arm for an Optional and falls through to the ordinary
                    // one-word `UnsafeRawPointer` + `assumingMemoryBound(to: Optional<...>)`
                    // treatment. The two signatures then disagree on register count, which
                    // shifts every later argument (including the receiver) and dereferences a
                    // function pointer as if it were memory — silent corruption that compiles
                    // cleanly on both sides. The bare-closure shape is handled by the separate
                    // protocol-extension closure bridge, which the Optional never reaches, so
                    // the honest answer here is to leave the member unbound.
                    if (inner is ClosureTypeSpec)
                        return false;
                    return IsCdeclCompatibleType(inner, typeDatabase);
                }
                return false; // Generic types not handled above
            }

            // Check built-in Swift primitives
            if (MarshallingHelpers.IsSwiftPrimitive(namedType.Name))
                return true;

            // Foundation.Data is a frozen blittable struct with NativeTypeRemapping.
            // C# Swift.Foundation.Data struct mirrors the ABI layout — pass by value through CallConvSwift.
            if (namedType.Name == "Foundation.Data")
                return true;

            // Check TypeDatabase for class types only
            // SimpleEnum and ObjCBridged are excluded because EmitSwiftWrapper marshals
            // all non-primitive NamedTypeSpec as Unmanaged<T> (class ABI).
            try
            {
                if (typeDatabase.TryGetTypeRecord(
                        SwiftTypeName.FromModuleQualifiedName(namedType.Name), out var typeRecord))
                {
                    return typeRecord.Kind == TypeRecordKind.Class;
                }
            }
            catch (ArgumentException)
            {
                // Not a valid module-qualified name (e.g., opaque types like "some Protocol")
                return false;
            }

            return false;
        }

        if (typeSpec is ClosureTypeSpec closureSpec)
            return IsClosureBridgeable(closureSpec, typeDatabase);

        if (typeSpec is TupleTypeSpec tuple)
            return tuple.IsEmptyTuple; // Only empty tuple (Void) is ok

        if (typeSpec is ProtocolListTypeSpec)
            return IsSupportedExistentialParam(typeSpec, typeDatabase);

        return false;
    }

    /// <summary>
    /// Checks if a TypeSpec represents a class type in the TypeDatabase.
    /// </summary>
    private static bool IsClassType(TypeSpec typeSpec, ITypeDatabase typeDatabase)
    {
        if (typeSpec is not NamedTypeSpec namedType)
            return false;

        // For generic types like Observable<Self.Element>, strip generic params and check base
        var lookupName = namedType.Name;

        try
        {
            if (typeDatabase.TryGetTypeRecord(
                    SwiftTypeName.FromModuleQualifiedName(lookupName), out var typeRecord))
            {
                return typeRecord.Kind == TypeRecordKind.Class;
            }
        }
        catch (ArgumentException)
        {
            return false;
        }

        return false;
    }

    /// <summary>
    /// Checks if a TypeSpec represents a Swift primitive type (Int, Bool, Float, etc.)
    /// that EmitSwiftWrapper already handles correctly via direct rendering.
    /// </summary>
    private static bool IsPrimitiveReturn(TypeSpec ts)
        => ts is NamedTypeSpec n && MarshallingHelpers.IsSwiftPrimitive(n.Name);

    /// <summary>
    /// Checks if a return TypeSpec is a supported existential type that the downstream
    /// MethodHandler → PInvokeEmitter → WrapperEmitter.Return pipeline can handle.
    /// Requires: recognized existential, ≤8 witness tables, all protocols have TypeRecords,
    /// no ObjC mixed-composition mismatch, a valid proxy class exists, and the proxy
    /// will actually be emitted (no associated types, Self requirements, or inherited-only
    /// requirements that skip proxy emission).
    /// </summary>
    internal static bool IsSupportedExistentialReturn(TypeSpec typeSpec, ITypeDatabase typeDatabase)
    {
        if (!IsSupportedExistentialCore(typeSpec, typeDatabase, out var protocolList, out var existentialHandler, out var earlyAccepted))
            return false;
        if (earlyAccepted)
            return true;

        // Must have a valid proxy class name (TryGetFilteredProxyClassName filters ObjC protocols)
        if (!existentialHandler.TryGetFilteredProxyClassName(protocolList!, out _))
            return false;

        // Verify each protocol's TypeRecord doesn't have flags that prevent proxy emission.
        // ProtocolProxyEmitter.Emit() skips protocols with associated types or Self requirements,
        // so the proxy class won't exist at compile time despite having a valid name.
        // InheritedRequirementsOnly also prevents proxy emission (return-only concern).
        if (HasBlockingProtocolFlags(protocolList!, typeDatabase,
                TypeRecordFlags.HasAssociatedTypes | TypeRecordFlags.HasSelfRequirement | TypeRecordFlags.InheritedRequirementsOnly))
            return false;

        return true;
    }

    /// <summary>
    /// Checks if a TypeSpec is a supported existential parameter type.
    /// Same safety checks as IsSupportedExistentialReturn EXCEPT proxy class name /
    /// InheritedRequirementsOnly (return-only concerns — params don't need proxies).
    /// PAT/Self-requirement protocols are still rejected because GetPublicExistentialType returns
    /// a non-generic interface name while the actual emitted interface is generic.
    /// </summary>
    internal static bool IsSupportedExistentialParam(TypeSpec typeSpec, ITypeDatabase typeDatabase)
    {
        if (!IsSupportedExistentialCore(typeSpec, typeDatabase, out var protocolList, out _, out var earlyAccepted))
            return false;
        if (earlyAccepted)
            return true;

        // Reject protocols with associated types or Self requirements.
        // GetPublicExistentialType returns a non-generic interface name (e.g., "ICollection"),
        // but PAT/Self protocols are emitted as generic interfaces (e.g., "ICollection<TElement>").
        if (HasBlockingProtocolFlags(protocolList!, typeDatabase,
                TypeRecordFlags.HasAssociatedTypes | TypeRecordFlags.HasSelfRequirement))
            return false;

        return true;
    }

    /// <summary>
    /// Shared validation core for existential return and param support.
    /// Returns false if the existential fails common checks. Returns true with earlyAccepted=true
    /// for Any/well-known protocols that need no further validation. Returns true with
    /// earlyAccepted=false when common checks pass and caller should apply its own validation.
    /// </summary>
    private static bool IsSupportedExistentialCore(TypeSpec typeSpec, ITypeDatabase typeDatabase,
        out ProtocolListTypeSpec? protocolList, out ExistentialHandler existentialHandler,
        out bool earlyAccepted)
    {
        existentialHandler = new ExistentialHandler(typeDatabase);
        protocolList = null;
        earlyAccepted = false;

        if (!existentialHandler.IsExistential(typeSpec))
            return false;

        protocolList = existentialHandler.ToProtocolListTypeSpec(typeSpec);
        if (protocolList == null)
            return false;

        if (!existentialHandler.IsSupportedExistential(protocolList))
            return false;

        // Zero-protocol "Any" → ExistentialContainer0, allowed
        if (existentialHandler.IsAnyType(protocolList))
        {
            earlyAccepted = true;
            return true;
        }

        // Well-known protocols (e.g., Swift.Error → AnyError) are always supported
        if (existentialHandler.TryGetWellKnownProtocolType(protocolList, out _))
        {
            earlyAccepted = true;
            return true;
        }

        // All protocols must have TypeRecords
        if (!existentialHandler.AllProtocolsHaveTypeRecords(protocolList))
            return false;

        // Block public types that don't map to a usable interface.
        // "object" = unresolved/unknown protocols.
        // AnyType = generic protocol existentials (e.g., "any EventStream<τ_0_0.Event>").
        var publicType = existentialHandler.GetPublicExistentialType(protocolList);
        if (publicType == "object")
            return false;
        if (publicType == TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName)
            return false;

        // ObjC filtering guard: if filtering drops protocols, ExistentialContainer size mismatches.
        // Mirrors ExistentialHandler.GetEffectiveProtocols so the parity check stays in sync.
        var filteredCount = protocolList.Protocols.Keys
            .Count(p => !TypeDatabaseExtensions.IsObjCExistentialBridgedProtocol(p));
        if (filteredCount != protocolList.Protocols.Count)
            return false;

        return true;
    }

    /// <summary>
    /// Checks if any protocol in the list has TypeRecord flags that prevent proxy emission
    /// for return types (HasAssociatedTypes, HasSelfRequirement, InheritedRequirementsOnly).
    /// Used by WitnessDispatchEmitter for Optional existential return validation.
    /// </summary>
    internal static bool HasBlockingProtocolFlagsForReturn(ProtocolListTypeSpec protocolList,
        ITypeDatabase typeDatabase)
    {
        return HasBlockingProtocolFlags(protocolList, typeDatabase,
            TypeRecordFlags.HasAssociatedTypes | TypeRecordFlags.HasSelfRequirement | TypeRecordFlags.InheritedRequirementsOnly);
    }

    /// <summary>
    /// Checks if any protocol in the list has TypeRecord flags matching the specified mask.
    /// Used by both return and param existential validators with different flag sets.
    /// </summary>
    private static bool HasBlockingProtocolFlags(ProtocolListTypeSpec protocolList,
        ITypeDatabase typeDatabase, TypeRecordFlags blockingFlags)
    {
        foreach (var protocol in protocolList.Protocols.Keys)
        {
            try
            {
                var swiftTypeName = SwiftTypeName.FromTypeSpec(protocol);
                if (typeDatabase.TryGetTypeRecord(swiftTypeName, out var typeRecord))
                {
                    if ((typeRecord.Flags & blockingFlags) != 0)
                        return true;
                }
            }
            catch
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Checks if a closure TypeSpec can be bridged via the protocol extension closure bridge.
    /// Requirements: not async, all args are generic params or classes (no primitives),
    /// return is Void, Bool, or method-level generic param (no primitive/class returns).
    /// </summary>
    internal static bool IsClosureBridgeable(ClosureTypeSpec closure, ITypeDatabase typeDatabase)
    {
        if (closure.IsAsync) return false;

        // This predicate is also the admission exception that routes a member PAST the closure
        // tombstone and on to ProtocolExtensionClosureBridge. The bridge lowers each closure
        // argument by value and so declines `inout` outright, and the two have to agree: a shape
        // admitted here but refused there is not skipped and not bridged, it just reaches ordinary
        // emission with the delegate projected against a by-value parameter.
        if (ClosureHandler.HasInOutArgument(closure)) return false;

        foreach (var arg in closure.EachArgument())
        {
            if (!IsClosureArgBridgeable(arg, typeDatabase))
                return false;
        }

        if (!closure.ReturnType.IsEmptyTuple)
        {
            if (!IsClosureReturnBridgeable(closure.ReturnType, typeDatabase))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Checks if a closure argument type is bridgeable (can be passed as raw pointer).
    /// Only generic type parameters and class types are supported — primitives are NOT
    /// supported because the cdecl callback ABI hardcodes UnsafeMutableRawPointer for all args.
    /// </summary>
    private static bool IsClosureArgBridgeable(TypeSpec argType, ITypeDatabase typeDatabase)
    {
        if (argType is not NamedTypeSpec namedArg) return false;

        // Generic type parameters (τ_0_0 etc.) — passed as UnsafeMutableRawPointer
        if (TypeSpecHelpers.IsGenericTypeParameter(namedArg.Name)) return true;

        // Self.Element — resolved to generic param later
        if (namedArg.Name.StartsWith("Self.")) return true;

        // Primitives are NOT bridgeable — the Swift cdecl callback type uses
        // UnsafeMutableRawPointer for all args, but the primitive path passes values
        // directly (__arg{i}) instead of through a pointer buffer.
        if (MarshallingHelpers.IsSwiftPrimitive(namedArg.Name)) return false;

        // Bound generic (e.g., Event<Self.Element>) — check base type is class
        if (namedArg.ContainsGenericParameters)
        {
            try
            {
                if (typeDatabase.TryGetTypeRecord(
                    SwiftTypeName.FromModuleQualifiedName(namedArg.Name), out var record))
                    return record.Kind == TypeRecordKind.Class;
            }
            catch (ArgumentException) { }
            return false;
        }

        // Non-generic named type — check if class
        try
        {
            if (typeDatabase.TryGetTypeRecord(
                SwiftTypeName.FromModuleQualifiedName(namedArg.Name), out var record))
                return record.Kind == TypeRecordKind.Class;
        }
        catch (ArgumentException) { }
        return false;
    }

    /// <summary>
    /// Checks if a closure return type is bridgeable.
    /// Only Void, Bool, and method-level generic type parameters are supported.
    /// Primitive and class closure returns are NOT supported — the C# bridge only
    /// implements closureReturnIsVoid, closureReturnIsBool, and closureReturnIsMethodGeneric
    /// paths. Other shapes would produce malformed delegate types (Func&lt;..., &gt;).
    /// </summary>
    private static bool IsClosureReturnBridgeable(TypeSpec returnType, ITypeDatabase typeDatabase)
    {
        // Void — always bridgeable
        if (returnType.IsEmptyTuple) return true;
        if (returnType is not NamedTypeSpec namedRet) return false;

        // Bool — directly supported
        if (namedRet.Name == "Swift.Bool") return true;

        // Reject τ_X_X generic type parameters — these are class-level generics
        // resolved by ResolveSelfElement (e.g., Self.Element → τ_0_0). The bridge
        // only supports method-level generics, which appear as unqualified sugared
        // names (e.g., "Result") from swiftinterface parsing, handled below.
        if (namedRet.Name.StartsWith("τ_", StringComparison.Ordinal)) return false;

        // Reject Swift keywords that appear as opaque type placeholders
        if (namedRet.Name is "some" or "any" or "Self" or "Error" or "Never")
            return false;

        // Unqualified name not in DB → likely a method-level generic (e.g., "Result" in map<Result>)
        if (!namedRet.Name.Contains('.'))
        {
            try
            {
                // If it's a known concrete type, reject — we only support generics here
                if (typeDatabase.TryGetTypeRecord(
                    SwiftTypeName.FromModuleQualifiedName(namedRet.Name), out _))
                    return false;
            }
            catch (ArgumentException) { }
            // Not in DB + no module → probably a method-level generic
            return true;
        }

        // Module-qualified types (primitives, classes) are not bridgeable as closure returns
        return false;
    }

    /// <summary>
    /// Detects method-level generic type parameter names from a raw swiftinterface signature.
    /// e.g., "func map&lt;Result&gt;(...)" → ["Result"]
    /// </summary>
    internal static List<string> ExtractMethodLevelGenerics(string rawSignature, string methodName)
    {
        var result = new List<string>();
        var funcIdx = rawSignature.IndexOf($"func {methodName}", StringComparison.Ordinal);
        if (funcIdx < 0) return result;

        var afterMethodName = funcIdx + $"func {methodName}".Length;
        if (afterMethodName >= rawSignature.Length) return result;

        if (rawSignature[afterMethodName] == '<')
        {
            var closeAngle = rawSignature.IndexOf('>', afterMethodName);
            if (closeAngle > afterMethodName)
            {
                var genericStr = rawSignature.Substring(afterMethodName + 1, closeAngle - afterMethodName - 1);
                result.AddRange(genericStr.Split(',').Select(g => g.Trim()));
            }
        }

        return result;
    }

    /// <summary>
    /// Checks if the method's raw signature contains a method-level where clause
    /// (e.g., "where Source : ObservableConvertibleType"). These constrained generics
    /// often have associated types (Source.Element) that can't be represented in C#.
    /// </summary>
    private static bool HasMethodLevelWhereClause(string rawSignature)
    {
        if (SwiftParameterClause.Find(rawSignature) is not { } clause)
            return false;

        // Check for "where" after the closing paren
        var afterParen = rawSignature.Substring(clause.Close + 1);
        return afterParen.Contains(" where ", StringComparison.Ordinal);
    }

    /// <summary>
    /// Checks if a raw swiftinterface signature represents an async method.
    /// Detects "async" keyword after the closing paren and before "->"/"{".
    /// </summary>
    internal static bool IsAsyncSignature(string rawSignature)
    {
        var qualifiers = ExtractQualifiers(rawSignature);
        if (qualifiers == null) return false;
        return System.Text.RegularExpressions.Regex.IsMatch(qualifiers, @"\basync\b");
    }

    /// <summary>
    /// Checks if a raw swiftinterface signature represents an untyped throwing method.
    /// Matches "throws" but NOT "rethrows" or typed "throws(ErrorType)".
    /// </summary>
    internal static bool IsThrowingSignature(string rawSignature)
    {
        var qualifiers = ExtractQualifiers(rawSignature);
        if (qualifiers == null) return false;
        // Match "throws" as a whole word, but NOT "rethrows" and NOT "throws("
        return System.Text.RegularExpressions.Regex.IsMatch(qualifiers, @"(?<!\bre)throws(?!\s*\()");
    }

    /// <summary>
    /// Checks if a raw swiftinterface signature represents a typed throwing method.
    /// Matches "throws(ErrorType)" — these stay gated because extracting the error type
    /// from raw swiftinterface and resolving it to a TypeSpec is non-trivial.
    /// </summary>
    internal static bool IsTypedThrowsSignature(string rawSignature)
    {
        var qualifiers = ExtractQualifiers(rawSignature);
        if (qualifiers == null) return false;
        return System.Text.RegularExpressions.Regex.IsMatch(qualifiers, @"\bthrows\s*\(");
    }

    /// <summary>
    /// Checks if a raw swiftinterface signature represents a rethrowing method.
    /// Rethrows methods are treated as non-throwing since the closure bridge doesn't
    /// propagate closure throws.
    /// </summary>
    internal static bool IsRethrowsSignature(string rawSignature)
    {
        var qualifiers = ExtractQualifiers(rawSignature);
        if (qualifiers == null) return false;
        return System.Text.RegularExpressions.Regex.IsMatch(qualifiers, @"\brethrows\b");
    }

    /// <summary>
    /// Extracts the qualifier string between the closing paren and return arrow / opening brace.
    /// Returns null if parsing fails.
    /// </summary>
    private static string? ExtractQualifiers(string rawSignature)
        => SwiftParameterClause.Effects(rawSignature);

    /// <summary>
    /// Checks if a TypeSpec represents Foundation.Data, a frozen blittable struct
    /// that passes by value through CallConvSwift (not as UnsafeMutableRawPointer).
    /// </summary>
    private static bool IsFoundationData(TypeSpec typeSpec)
        => typeSpec is NamedTypeSpec n && n.Name == "Foundation.Data";

    /// <summary>
    /// Recursive non-C-representable check: returns true if <paramref name="typeSpec"/> or
    /// any Optional generic argument it wraps is an existential or Foundation.Data. The
    /// useCdecl gate must reject Optional&lt;any P&gt; / Optional&lt;Foundation.Data&gt; alongside
    /// the bare forms — the wrapper would render Swift.Optional&lt;any P&gt; in the @_cdecl
    /// signature and swiftc refuses ("type is not representable in C").
    /// </summary>
    private static bool ContainsNonCRepresentable(TypeSpec typeSpec, ExistentialHandler existentialHandler)
    {
        if (existentialHandler.IsExistential(typeSpec) || IsFoundationData(typeSpec))
            return true;

        if (typeSpec is NamedTypeSpec named &&
            named.Name == "Swift.Optional" &&
            named.GenericParameters.Count == 1)
        {
            return ContainsNonCRepresentable(named.GenericParameters[0], existentialHandler);
        }

        return false;
    }

    /// <summary>
    /// Checks if a TypeSpec represents Swift.Array&lt;T&gt;.
    /// Used in wrapper param rendering to decide unsafeBitCast vs Unmanaged.
    /// </summary>
    private static bool IsSwiftArrayType(TypeSpec typeSpec)
        => MarshallingHelpers.IsSwiftArray(typeSpec);

    /// <summary>
    /// Checks if a Swift primitive type should be passed as UnsafeMutableRawPointer in the wrapper.
    /// CGSize/CGPoint/CGRect are struct types that need pointer passing.
    /// </summary>
    private static bool IsStructPrimitive(string typeName)
    {
        return typeName switch
        {
            "CoreFoundation.CGSize" or "CoreFoundation.CGPoint" or "CoreFoundation.CGRect" => true,
            _ => false,
        };
    }

    /// <summary>
    /// Renders a non-closure parameter's Swift declaration for the @_silgen_name wrapper.
    /// Existentials → "any Protocol", Data → "Foundation.Data", Array → "UnsafeMutableRawPointer",
    /// Class → "UnsafeMutableRawPointer", Optional&lt;Class&gt; → "UnsafeMutableRawPointer?"
    /// (mirrors <see cref="CdeclParamMapper.IsOptionalWithReferenceInner"/>'s nullable-pointer
    /// ABI), Primitive → rendered type. Noncopyable (~Copyable) named types fall through to the
    /// generic rendering path and require a `borrowing` ownership keyword in Swift 6.
    /// </summary>
    private static string RenderSwiftParam(string paramName, TypeSpec typeSpec,
        ExistentialHandler existentialHandler, ITypeDatabase typeDatabase)
    {
        if (existentialHandler.IsExistential(typeSpec))
        {
            // Module-qualify the protocol name in the wrapper parameter type. Foundation defines
            // a top-level `Expression` (and other Apple frameworks may add more), so emitting
            // unqualified `any Expression` triggers swiftc "ambiguous for type lookup" when the
            // wrapper compiles against the bound module + Foundation. The wrapper file imports
            // both modules, so the only safe disambiguation is the module-qualified existential.
            var protocolList = existentialHandler.ToProtocolListTypeSpec(typeSpec);
            var renderedType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(protocolList ?? typeSpec);
            return $"_ {paramName}: {renderedType}";
        }
        if (IsFoundationData(typeSpec))
            return $"_ {paramName}: Foundation.Data";
        if (IsSwiftArrayType(typeSpec))
            return $"_ {paramName}: Swift.UnsafeMutableRawPointer";
        // Optional<reference type>: nullable pointer ABI matching CdeclParamMapper. The C# side
        // passes IntPtr (0 for nil); without this branch the wrapper renders `Optional<Entity>`
        // and swiftc rejects with "type is not representable in Objective-C".
        if (WrapperValidation.IsOptionalWithReferenceInner(typeSpec, typeDatabase))
            return $"_ {paramName}: Swift.UnsafeMutableRawPointer?";
        // Optional<value-type> (Optional<Double>, Optional<Int32>, Optional<Bool>, …):
        // bare Optional<…> isn't C-representable, so @_cdecl rejects it. The C# side already
        // passes a SwiftOptional<T>.Payload IntPtr through DangerousGetHandle, so accept
        // UnsafeRawPointer here and let RenderCallArg decode (tag-byte for blittable primitives,
        // assumingMemoryBound pointee fallback for everything else — mirrors CdeclParamMapper.Map).
        if (WrapperValidation.IsOptionalType(typeSpec))
            return $"_ {paramName}: Swift.UnsafeRawPointer";
        if (typeSpec is NamedTypeSpec namedType && !namedType.ContainsGenericParameters &&
            !MarshallingHelpers.IsSwiftPrimitive(namedType.Name))
            return $"_ {paramName}: Swift.UnsafeMutableRawPointer";

        var rendered = ExistentialBypassEmitter.RenderSwiftTypeSpec(typeSpec);
        // Noncopyable parameters require explicit ownership in Swift 6; we use `consuming`
        // (the default convention for ~Copyable params per SE-0390) so the wrapper body can
        // forward the value to the underlying method without needing to borrow re-borrow.
        var ownership = WrapperValidation.IsNonCopyableType(typeSpec, typeDatabase) ? "consuming " : "";
        return $"_ {paramName}: {ownership}{rendered}";
    }

    /// <summary>
    /// Renders a non-closure parameter's call-site argument for the method invocation.
    /// Existentials/Data → pass directly, Array → unsafeBitCast, Class → Unmanaged.fromOpaque,
    /// Optional&lt;Class&gt; → map nullable-pointer through Unmanaged.fromOpaque,
    /// Primitive → pass through. May emit a local `let` binding via ctx for conversions.
    /// Returns the call argument string (e.g., "label: __paramName" or just "__paramName").
    /// </summary>
    private static string RenderCallArg(string label, string paramName, TypeSpec typeSpec,
        ExistentialHandler existentialHandler, ITypeDatabase typeDatabase, ModuleEmissionContext ctx, bool useCdecl)
    {
        // Existential and Data: pass directly by value
        if (existentialHandler.IsExistential(typeSpec) || IsFoundationData(typeSpec))
            return label == "_" ? paramName : $"{label}: {paramName}";

        // A collection with an element that bridges to Objective-C (`[URL]`, `[String: NSObject]`):
        // the C# side bridges the whole collection and passes the Objective-C collection's handle,
        // under either convention, which casts back to the typed collection.
        if (CdeclParamMapper.IsObjCBridgeableContainer(typeSpec, typeDatabase))
        {
            var collectionType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(typeSpec);
            var bridgedLocal = $"__{paramName}";
            ctx.AddProtocolExtWrapperLine(
                $"    let {bridgedLocal}: {collectionType} = Swift.Unmanaged<Swift.AnyObject>.fromOpaque({paramName}).takeUnretainedValue() as! {collectionType}");
            return label == "_" ? bridgedLocal : $"{label}: {bridgedLocal}";
        }

        // Array: the raw pointer becomes [Element]. A C-convention caller hands over the address
        // of the array value it owns, which is loaded from; a Swift-convention caller hands over
        // the array value itself (its one storage word), which is reinterpreted.
        // Module-qualify the element so an Array<Expression> stays `[Module.Expression]`
        // when the wrapper compiles against multiple modules that declare the same type leaf
        // name (e.g., Foundation.Expression vs a third-party module's Expression).
        if (IsSwiftArrayType(typeSpec))
        {
            var arrayTypeSpec = (NamedTypeSpec)typeSpec;
            var elementType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(arrayTypeSpec.GenericParameters[0]);
            var localName = $"__{paramName}";
            ctx.AddProtocolExtWrapperLine(useCdecl
                ? $"    let {localName} = {paramName}.load(as: [{elementType}].self)"
                : $"    let {localName} = Swift.unsafeBitCast({paramName}, to: [{elementType}].self)");
            return label == "_" ? localName : $"{label}: {localName}";
        }

        // Optional<reference type>: paired with the UnsafeMutableRawPointer? param shape.
        // map over the nullable pointer so nil stays nil; reconstruct via AnyObject for
        // safety against ObjC-bridged structs (IndexPath etc.) — Unmanaged<T> requires
        // T: AnyObject so Unmanaged<IndexPath> would fail at runtime.
        if (WrapperValidation.IsOptionalWithReferenceInner(typeSpec, typeDatabase))
        {
            var innerType = ((NamedTypeSpec)typeSpec).GenericParameters[0];
            var renderedInner = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(innerType);
            var localName = $"__{paramName}";
            ctx.AddProtocolExtWrapperLine($"    let {localName}: {renderedInner}? = {paramName}.map {{ Swift.Unmanaged<Swift.AnyObject>.fromOpaque($0).takeUnretainedValue() as! {renderedInner} }}");
            return label == "_" ? localName : $"{label}: {localName}";
        }

        // Optional<value-type>: paired with the UnsafeRawPointer param shape.
        // The upstream IsCdeclCompatibleType gate only admits Optional<primitive> here
        // (Int*, UInt*, Float, Double, CGFloat, CGSize/CGPoint/CGRect, Bool) — structs and
        // complex enums are rejected entirely before reaching this branch. Two sub-paths:
        //   (a) Blittable primitive — tag-byte at offset sizeof(T); shared with
        //       CdeclParamMapper.Map via OptionalMarshalClassifier.TryGetBlittablePrimitiveOptionalDecode
        //       so the (blittable set × tag-offset table × decode RHS) can't drift.
        //   (b) Bool (extra-inhabitant encoding, no separate tag byte) and frozen primitive
        //       value-types (CGSize/CGPoint/CGRect) — assumingMemoryBound(to:
        //       Swift.Optional<T>.self).pointee fallback.
        // If the gate is ever lifted to admit non-class structs or complex enums, this branch
        // must grow the opaque-pointer decode path that mirrors CdeclParamMapper.Map's
        // Optional<OpaqueType> branch (lines ~215-247) — SwiftOptional<IntPtr> on the C# side
        // ships a pointer-or-null buffer, not an Optional<T> tag-byte buffer.
        if (WrapperValidation.IsOptionalType(typeSpec))
        {
            var localName = $"__{paramName}";
            var blittableDecode = OptionalMarshalClassifier.TryGetBlittablePrimitiveOptionalDecode(typeSpec, paramName);
            if (blittableDecode is not null)
            {
                var (localType, rhs) = blittableDecode.Value;
                ctx.AddProtocolExtWrapperLine($"    let {localName}: {localType} = {rhs}");
            }
            else
            {
                var renderedOptional = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(typeSpec);
                ctx.AddProtocolExtWrapperLine(
                    $"    let {localName} = {paramName}.assumingMemoryBound(to: {renderedOptional}.self).pointee");
            }
            return label == "_" ? localName : $"{label}: {localName}";
        }

        // Class/ObjC-bridged: Unmanaged.fromOpaque
        // Use Unmanaged<AnyObject> + cast to handle both true classes and ObjC-bridged structs
        // (e.g., IndexPath bridged to NSIndexPath). Unmanaged<T> requires T: AnyObject, so
        // Unmanaged<IndexPath> fails for bridged structs.
        if (typeSpec is NamedTypeSpec namedType && !namedType.ContainsGenericParameters &&
            !MarshallingHelpers.IsSwiftPrimitive(namedType.Name))
        {
            var renderedType = ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(typeSpec);
            var localName = $"__{paramName}";
            ctx.AddProtocolExtWrapperLine($"    let {localName} = Swift.Unmanaged<Swift.AnyObject>.fromOpaque({paramName}).takeUnretainedValue() as! {renderedType}");
            return label == "_" ? localName : $"{label}: {localName}";
        }

        // Primitive: pass through
        return label == "_" ? paramName : $"{label}: {paramName}";
    }

    /// <summary>
    /// How a protocol-extension wrapper hands its result back when the managed side does not read
    /// it straight out of the return register: a struct conformer's <c>Self</c> result, or a value
    /// result (a geometry struct such as <c>CGPoint</c>) that the C-convention P/Invoke takes
    /// through a leading buffer.
    /// </summary>
    /// <remarks>
    /// The binding surfaces the member on the conformer as an ordinary method, so the managed side
    /// calls the wrapper exactly as it calls any member returning that type. The wrapper's shape
    /// follows from that call, not from the Swift declaration: a <c>@_cdecl</c> wrapper initializes
    /// a caller-provided result buffer passed ahead of self (<see cref="CdeclSignatureContract"/>'s
    /// protocol-extension order; a static member has no self, so the buffer leads its arguments),
    /// and a Swift-convention wrapper returns the struct by value, which Swift lowers the way the
    /// P/Invoke expects for any Swift function returning it. A heap pointer returned instead put the
    /// C# result buffer in self's slot, so Swift copied uninitialized memory as the receiver; a
    /// geometry value returned in registers left the buffer unwritten.
    /// </remarks>
    internal enum ResultHandoff
    {
        /// <summary>The result is returned as the wrapper always returns it (or there is none).</summary>
        NotApplicable,

        /// <summary><c>@_cdecl</c>: write the result into the leading result buffer.</summary>
        ResultPointer,

        /// <summary><c>@_silgen_name</c>: return a struct <c>Self</c> by value under the Swift convention.</summary>
        ByValue,

        /// <summary>
        /// A closure-bearing member <see cref="ProtocolExtensionClosureBridge"/> emits: its P/Invoke
        /// takes self first and reads a struct <c>Self</c> out of a returned pointer to a heap copy
        /// (<c>SwiftMarshal.MarshalFromSwift</c>), so the wrapper returns one.
        /// </summary>
        HeapCopy,

        /// <summary>
        /// The P/Invoke does not take a leading result buffer for a struct <c>Self</c> (an
        /// Objective-C-bridgeable value type returns its bridged object instead). No wrapper shape
        /// matches it, so the member is declined.
        /// </summary>
        Unsupported,
    }

    private const string ResultPointerName = "__sbwResultPtr";

    /// <summary>
    /// Classifies the result of <paramref name="syntheticMethod"/>, the member the managed side
    /// calls. Two results can travel other than through the return register: a struct conformer's
    /// <c>Self</c>, and a value result the wrapper would otherwise return by value
    /// (<see cref="IsValueResult"/>). The <c>@_cdecl</c> arm asks <see cref="CdeclSignatureContract"/>
    /// — the same decision the P/Invoke signature is built from — whether the result travels
    /// through a buffer. A struct <c>Self</c> does unless the P/Invoke expects a bridged object for
    /// it; that case is <see cref="ResultHandoff.Unsupported"/> and the caller declines the member.
    /// A value result the contract keeps in registers is returned as it always was.
    /// </summary>
    internal static ResultHandoff ClassifyResultHandoff(
        TypeDecl conformingType,
        ProtocolExtensionMethodDecl extMethod,
        MethodDecl syntheticMethod,
        TypeSpec? returnTypeSpec,
        bool useCdecl,
        ITypeDatabase typeDatabase,
        bool closureBridged = false)
    {
        var structSelf = conformingType is StructDecl && extMethod.ReturnsSelf;
        if (!structSelf && (extMethod.ReturnsSelf || !IsValueResult(returnTypeSpec, typeDatabase)))
            return ResultHandoff.NotApplicable;
        if (closureBridged)
            return structSelf ? ResultHandoff.HeapCopy : ResultHandoff.NotApplicable;
        if (!useCdecl)
            return structSelf ? ResultHandoff.ByValue : ResultHandoff.NotApplicable;

        var order = CdeclSignatureContract.DetermineParameterOrder(new MethodEnvironment(syntheticMethod, typeDatabase));
        if (order.NeedsResultPtr && order.Phases.Count > 0 && order.Phases[0] == CdeclPhase.ResultPtr)
            return ResultHandoff.ResultPointer;
        return structSelf ? ResultHandoff.Unsupported : ResultHandoff.NotApplicable;
    }

    /// <summary>
    /// Whether the wrapper returns <paramref name="returnTypeSpec"/> as a value that may not fit the
    /// C convention's return register: a Swift primitive the wrapper returns by value rather than
    /// as a retained object pointer or an existential, other than a C primitive (an integer, a
    /// floating-point value, a <c>Bool</c>), which that register always carries. What is left is
    /// the geometry structs (<c>CGPoint</c>, <c>CGSize</c>, <c>CGRect</c>), whose transport the
    /// contract decides.
    /// </summary>
    private static bool IsValueResult(TypeSpec? returnTypeSpec, ITypeDatabase typeDatabase)
        => returnTypeSpec is NamedTypeSpec named
            && MarshallingHelpers.IsSwiftPrimitive(named.Name)
            && !CdeclParamMapper.IsCdeclPrimitive(named)
            && !new ExistentialHandler(typeDatabase).IsExistential(named);

    private static InjectOutcome StructSelfReturnDeclined(string typeName, ProtocolExtensionMethodDecl extMethod, ILogger logger)
    {
        logger.LogDebug("Skipping extension method {Type}.{Method}: struct Self result has no matching @_cdecl wrapper shape",
            typeName, extMethod.MethodName);
        return InjectOutcome.Declined(SkipReason.UnsupportedType,
            "it returns Self on a struct whose binding does not take the result through a buffer");
    }

    /// <summary>
    /// The Swift return type of a wrapper whose result is handed off: the struct for
    /// <see cref="ResultHandoff.ByValue"/>, the heap copy's pointer for
    /// <see cref="ResultHandoff.HeapCopy"/>, and none when the result goes through the buffer.
    /// </summary>
    private static string ResultHandoffReturnType(ResultHandoff handoff, string resultType)
        => handoff switch
        {
            ResultHandoff.ByValue => resultType,
            ResultHandoff.HeapCopy => "Swift.UnsafeMutableRawPointer",
            _ => "",
        };

    /// <summary>
    /// Emits the tail of a wrapper whose result is handed off: binds the result, writes a mutated
    /// struct receiver back, then hands the result over as <paramref name="handoff"/> says.
    /// </summary>
    private static void EmitResultHandoff(
        ModuleEmissionContext ctx,
        ResultHandoff handoff,
        string callStr,
        string resultType,
        string resultAnnotation,
        string qualifiedTypeName,
        bool needsWriteBack)
    {
        ctx.AddProtocolExtWrapperLine($"    let result{resultAnnotation} = {callStr}");
        if (needsWriteBack)
        {
            ctx.AddProtocolExtWrapperLine($"    self_.assumingMemoryBound(to: {qualifiedTypeName}.self).pointee = instance");
        }
        if (handoff == ResultHandoff.ResultPointer)
        {
            // initializeMemory copies with the value witness, retaining the struct's references.
            ctx.AddProtocolExtWrapperLine($"    {ResultPointerName}.initializeMemory(as: {resultType}.self, repeating: result, count: 1)");
        }
        else if (handoff == ResultHandoff.HeapCopy)
        {
            ctx.AddProtocolExtWrapperLine($"    let buf = Swift.UnsafeMutableRawPointer.allocate(byteCount: Swift.MemoryLayout<{resultType}>.size, alignment: Swift.MemoryLayout<{resultType}>.alignment)");
            ctx.AddProtocolExtWrapperLine($"    buf.initializeMemory(as: {resultType}.self, repeating: result, count: 1)");
            ctx.AddProtocolExtWrapperLine("    return buf");
        }
        else
        {
            ctx.AddProtocolExtWrapperLine("    return result");
        }
    }

    /// <summary>
    /// Emits the @_silgen_name Swift wrapper function for a protocol extension method.
    /// For generic conforming types, emits a generic wrapper with unsafeBitCast and
    /// explicit T.Type metatype parameters (required by Swift 6).
    /// Handles both class self (Unmanaged) and struct self (assumingMemoryBound).
    /// </summary>
    private static void EmitSwiftWrapper(
        TypeDecl conformingType,
        ProtocolExtensionMethodDecl extMethod,
        List<(string label, TypeSpec typeSpec, string swiftType)> parameters,
        TypeSpec? returnTypeSpec,
        string symbolName,
        bool isThrows,
        bool useCdecl,
        ResultHandoff resultHandoff,
        ITypeDatabase typeDatabase,
        ModuleEmissionContext ctx,
        IReadOnlyList<AvailabilityAnnotation>? protocolAvailability = null)
    {
        var typeName = conformingType.SwiftTypeName.ModuleQualifiedName;
        var isGenericConforming = conformingType.IsGeneric;

        // Build generic parameter names for the wrapper function
        var genericParamNames = new List<string>();
        if (isGenericConforming)
        {
            foreach (var gp in conformingType.GenericParameters)
            {
                genericParamNames.Add(gp.SugaredTypeName ?? $"T{genericParamNames.Count}");
            }
        }
        var genericClause = isGenericConforming
            ? $"<{string.Join(", ", genericParamNames)}>"
            : "";

        // Build where clause from parent type's generic constraints.
        // Free functions need module-qualified conformance names (e.g., Module.ProtocolName).
        var whereClause = isGenericConforming
            ? WrapperEmitterHelpers.BuildSwiftWhereClause(conformingType.GenericParameters, moduleQualify: true)
            : "";

        // Build the qualified type name with generic parameters for unsafeBitCast
        var qualifiedTypeName = isGenericConforming
            ? $"{typeName}<{string.Join(", ", genericParamNames)}>"
            : typeName;

        // Build Swift parameter list for the wrapper function.
        // Compute unique names up front so the wrapper signature and the call args agree
        // on suffixes (e.g. `expression, expression2`) when params share a leaf type.
        // A static member is called on the conformer's type, so its wrapper takes no instance.
        var isStatic = extMethod.IsStatic;
        var swiftParams = new List<string>();
        // Phase order is CdeclSignatureContract's protocol-extension order — the result buffer
        // comes first, ahead of self (a static member has none) — and it is the order the P/Invoke
        // is built in.
        if (resultHandoff == ResultHandoff.ResultPointer)
            swiftParams.Add($"_ {ResultPointerName}: Swift.UnsafeMutableRawPointer");
        if (!isStatic)
            swiftParams.Add("_ self_: Swift.UnsafeMutableRawPointer");

        var existentialHandler = new ExistentialHandler(typeDatabase);
        // Reserve the result buffer and the appended generic-metatype bindings (`__tType`) so a user
        // param that sanitizes to one is escaped away from it.
        var syntheticBindings = SyntheticBindings(resultHandoff, isGenericConforming ? genericParamNames : null);
        var uniqueParamNames = ComputeUniqueParamNames(parameters, appendedSyntheticBindings: syntheticBindings);

        for (int i = 0; i < parameters.Count; i++)
        {
            var (_, typeSpec, _) = parameters[i];
            swiftParams.Add(RenderSwiftParam(uniqueParamNames[i], typeSpec, existentialHandler, typeDatabase));
        }

        // For generic conforming types, add explicit T.Type metatype params.
        // Swift 6 requires generic params to appear in the function signature.
        // T.Type is ABI-equivalent to TypeMetadata* — C# passes TypeMetadata.
        if (isGenericConforming)
        {
            foreach (var gpName in genericParamNames)
            {
                swiftParams.Add($"_ {MetatypeBindingName(gpName)}: {gpName}.Type");
            }
        }

        // Build return type
        string swiftReturnType;
        bool returnIsClass;
        if (extMethod.ReturnsSelf || (returnTypeSpec == null && !extMethod.ReturnsSelf))
        {
            if (resultHandoff != ResultHandoff.NotApplicable)
            {
                swiftReturnType = ResultHandoffReturnType(resultHandoff, qualifiedTypeName);
                returnIsClass = false;
            }
            else if (extMethod.ReturnsSelf)
            {
                swiftReturnType = "Swift.UnsafeMutableRawPointer";
                returnIsClass = true;
            }
            else
            {
                // Void return
                swiftReturnType = "";
                returnIsClass = false;
            }
        }
        else
        {
            // Check existential first — return by value, not Unmanaged pointer
            if (existentialHandler.IsExistential(returnTypeSpec!))
            {
                var protocolList = existentialHandler.ToProtocolListTypeSpec(returnTypeSpec!);
                swiftReturnType = ExistentialBypassEmitter.RenderSwiftTypeSpec(protocolList ?? returnTypeSpec!);
                returnIsClass = false;  // existentials return by value
            }
            else if (returnTypeSpec is NamedTypeSpec retNamedType && !MarshallingHelpers.IsSwiftPrimitive(retNamedType.Name))
            {
                swiftReturnType = "Swift.UnsafeMutableRawPointer";
                returnIsClass = true;
            }
            else
            {
                swiftReturnType = resultHandoff == ResultHandoff.ResultPointer
                    ? ""
                    : ExistentialBypassEmitter.RenderSwiftTypeSpec(returnTypeSpec!);
                returnIsClass = false;
            }
        }

        var throwsClause = isThrows ? " throws" : "";
        var returnArrow = string.IsNullOrEmpty(swiftReturnType) ? "" : $" -> {swiftReturnType}";

        // Emit the wrapper function. The annotation choice mirrors the entry-point prefix:
        // useCdecl=true ⇒ SBW_ + @_cdecl (Cdecl P/Invoke); useCdecl=false ⇒ SBSW_ + @_silgen_name
        // (Swift CC P/Invoke). @_cdecl is illegal on generic functions, so generic conforming
        // types and method-level generics force @_silgen_name.
        ctx.AddProtocolExtWrapperLine("");
        // Top-level Swift wrappers don't inherit the conforming type's availability. Without
        // these annotations the wrapper body can reference types/constraints the host wrapper
        // module — built at the framework's deployment target — doesn't satisfy. Emit the
        // strictest per-platform introduced version walking the conforming type's ancestor chain.
        EmitProtocolExtAvailabilityLines(conformingType, ctx, protocolAvailability);
        bool needsMainActor = extMethod.IsMainActorIsolated || conformingType.IsMainActorIsolated;
        if (useCdecl)
        {
            if (needsMainActor)
            {
                ctx.AddProtocolExtWrapperLine("@MainActor");
            }
            ctx.AddProtocolExtWrapperLine($"@_cdecl(\"{symbolName}\")");
            ctx.AddProtocolExtWrapperLine($"public func {symbolName}{genericClause}({string.Join(", ", swiftParams)}){throwsClause}{returnArrow}{whereClause} {{");
        }
        else
        {
            WriteSilgenWrapperDeclaration(ctx, conformingType, protocolAvailability, typeDatabase,
                $"@_silgen_name(\"{symbolName}\")",
                needsMainActor ? "@MainActor" : null,
                $"public func {symbolName}{genericClause}({string.Join(", ", swiftParams)}){throwsClause}{returnArrow}{whereClause} {{");
        }

        var isStructConformer = conformingType is StructDecl;

        // Emit self conversion
        if (isStatic)
        {
            // No instance: the member is reached through the conformer's type below.
        }
        else if (isStructConformer)
        {
            // Struct types: load value from opaque pointer via assumingMemoryBound.
            // Works for both generic and non-generic structs.
            ctx.AddProtocolExtWrapperLine($"    var instance = self_.assumingMemoryBound(to: {qualifiedTypeName}.self).pointee");
        }
        else if (isGenericConforming)
        {
            // Generic class types use unsafeBitCast to cast the opaque pointer to the
            // parameterized type. Unmanaged<T>.fromOpaque requires non-generic T.
            ctx.AddProtocolExtWrapperLine($"    {ClassReceiverBinding(extMethod)} instance = Swift.unsafeBitCast(self_, to: {qualifiedTypeName}.self)");
        }
        else
        {
            ctx.AddProtocolExtWrapperLine($"    {ClassReceiverBinding(extMethod)} instance = Swift.Unmanaged<{typeName}>.fromOpaque(self_).takeUnretainedValue()");
        }

        // Emit parameter conversions — use the same deduplicated names as the signature.
        var callArgs = new List<string>();
        for (int i = 0; i < parameters.Count; i++)
        {
            var (label, typeSpec, _) = parameters[i];
            callArgs.Add(RenderCallArg(label, uniqueParamNames[i], typeSpec, existentialHandler, typeDatabase, ctx, useCdecl));
        }

        // Emit member access. A read-only extension PROPERTY is read as a getter
        // (`instance.name`, no parens); a method is invoked (`instance.name(args)`).
        var tryPrefix = isThrows ? "try " : "";
        var memberRef = $"{(isStatic ? $"{qualifiedTypeName}" : "instance")}.{NameProvider.EscapeSwiftKeyword(extMethod.MethodName)}";
        var callStr = extMethod.IsProperty
            ? $"{tryPrefix}{memberRef}"
            : $"{tryPrefix}{memberRef}({string.Join(", ", callArgs)})";

        // For mutating methods on struct conformers, write back the mutated value
        // to the original pointer after the call. Non-frozen structs are heap-allocated
        // (ClassWithOpaquePayload), so the pointer is to a mutable buffer owned by
        // the C# SafeHandle.
        bool needsWriteBack = isStructConformer && extMethod.IsMutating && !isStatic;

        // A result bound to a local names the type the member is bound for. The conformer may
        // declare a member of the same name with another type (its own property beside the
        // extension's), or the extension may overload the name on its result alone, and an
        // unannotated read takes whichever Swift prefers: the conformer's own, or an ambiguity.
        // A `return` of the call needs nothing, as the wrapper's return type gives the context.
        var resultAnnotation = ResultAnnotation(extMethod, returnTypeSpec, qualifiedTypeName,
            resultHandoff == ResultHandoff.ResultPointer || needsWriteBack, isGenericConforming);

        if (resultHandoff != ResultHandoff.NotApplicable)
        {
            // The struct Self result, or a value result the C convention takes through a buffer.
            var resultType = extMethod.ReturnsSelf
                ? qualifiedTypeName
                : ExistentialBypassEmitter.RenderSwiftTypeSpec(returnTypeSpec!);
            EmitResultHandoff(ctx, resultHandoff, callStr, resultType, resultAnnotation, qualifiedTypeName, needsWriteBack);
        }
        else if (returnIsClass)
        {
            // Class return: passRetained transfers +1 ownership to the caller so the object
            // stays alive after this wrapper returns. The C# SafeHandle calls
            // Arc.Release on Dispose to balance.
            // Use `as AnyObject` for safety — handles both true classes and ObjC-bridged structs
            // (e.g., IndexPath). Unmanaged.passRetained requires T: AnyObject.
            ctx.AddProtocolExtWrapperLine($"    let result{resultAnnotation} = {callStr}");
            if (needsWriteBack)
            {
                ctx.AddProtocolExtWrapperLine($"    self_.assumingMemoryBound(to: {qualifiedTypeName}.self).pointee = instance");
            }
            ctx.AddProtocolExtWrapperLine($"    return Swift.Unmanaged.passRetained(result as Swift.AnyObject).toOpaque()");
        }
        else if (string.IsNullOrEmpty(swiftReturnType))
        {
            ctx.AddProtocolExtWrapperLine($"    {callStr}");
            if (needsWriteBack)
            {
                ctx.AddProtocolExtWrapperLine($"    self_.assumingMemoryBound(to: {qualifiedTypeName}.self).pointee = instance");
            }
        }
        else
        {
            if (needsWriteBack)
            {
                ctx.AddProtocolExtWrapperLine($"    let result{resultAnnotation} = {callStr}");
                ctx.AddProtocolExtWrapperLine($"    self_.assumingMemoryBound(to: {qualifiedTypeName}.self).pointee = instance");
                ctx.AddProtocolExtWrapperLine($"    return result");
            }
            else
            {
                ctx.AddProtocolExtWrapperLine($"    return {callStr}");
            }
        }

        ctx.AddProtocolExtWrapperLine("}");
    }

    /// <summary>
    /// Marks a member bound through the ordinary <c>@_cdecl</c> method wrapper as an ordinary
    /// method carrying the same shapes is marked, so the managed side lowers its parameters the
    /// way <see cref="EmitOrdinaryCdeclWrapper"/>'s shared argument lowering expects: a closure
    /// (an optional one included) crosses as a function pointer and a context. A mutating member is
    /// marked mutating, so what is emitted from the member besides its wrapper (the shortened
    /// overload a defaulted argument gets) calls it on a mutable receiver.
    /// </summary>
    /// <summary>
    /// The call arguments of a member whose every parameter is a caller-location one, which the
    /// signature contract gives no argument phase: the ones the pin plan spells out.
    /// </summary>
    private static List<string> DebugOnlyCallArgs(MethodDecl method, SwiftCallPinPlan? debugPins)
        => method.CSSignature.Skip(1).Select(a => debugPins?.PinFor(a)).OfType<string>().ToList();

    private static void MarkOrdinaryCdeclLane(MethodDecl syntheticMethod, ProtocolExtensionMethodDecl extMethod, ITypeDatabase typeDatabase)
    {
        // A mutating method's shortened default overloads call it on a mutable receiver. A property
        // accessor has no defaults and keeps its accessor name (a mutating getter is still GetX).
        syntheticMethod.IsMutating = extMethod.IsMutating && !extMethod.IsStatic && !extMethod.IsProperty;
        var env = new MethodEnvironment(syntheticMethod, typeDatabase);
        if (syntheticMethod.CSSignature.Skip(1).Any(env.ClosureHandler.IsClosure))
            syntheticMethod.HasClosureParams = true;
    }

    /// <summary>
    /// Emits the <c>@_cdecl</c> wrapper for a protocol-extension member on the ordinary lane. Its
    /// signature and body are the ordinary method wrapper's: <see cref="CdeclSignatureContract"/>'s
    /// protocol-extension parameter order (result buffer, self, arguments, error slot),
    /// <see cref="MethodWrapperEmitter.LowerArguments"/> for every parameter,
    /// <see cref="MethodWrapperEmitter.ClassifyCdeclReturn"/> for the result and the shared result
    /// and error bodies, so the managed call the conformer's member makes, which the ordinary
    /// marshalling already builds, lines up with it by construction. What differs is only how the
    /// member is reached: through the conformer's instance (or type, for a static member), with the
    /// extension's availability floor.
    /// </summary>
    private static void EmitOrdinaryCdeclWrapper(
        TypeDecl conformingType,
        ProtocolExtensionMethodDecl extMethod,
        MethodDecl syntheticMethod,
        string symbolName,
        ITypeDatabase typeDatabase,
        ModuleEmissionContext ctx,
        IReadOnlyList<AvailabilityAnnotation>? protocolAvailability)
    {
        var typeName = conformingType.SwiftTypeName.ModuleQualifiedName;
        var env = new MethodEnvironment(syntheticMethod, typeDatabase);
        var isStatic = extMethod.IsStatic;
        var isStructConformer = conformingType is StructDecl;

        // Top-level helpers the lowering needs (the String result slice, closure context boxes) are
        // written ahead of the wrapper; the wrapper itself is written to its own buffer.
        var helperText = new StringWriter();
        var helperWriter = new SwiftWriter(helperText);
        var bodyText = new StringWriter();
        var bodyWriter = new SwiftWriter(bodyText);

        var (returnTypeSpec, isVoid, isString, isLsr, mapping, needsResultPtr) =
            MethodWrapperEmitter.ClassifyCdeclReturn(env);
        if (isString)
        {
            Utf8SliceEmitter.EmitIfNeeded(helperWriter, ctx);
            Utf8SliceEmitter.EmitFreeIfNeeded(helperWriter, conformingType.SwiftTypeName.Module, ctx);
        }

        var swiftParams = new List<string>();
        CdeclArgumentLowering? lowered = null;
        // The caller-location arguments the call spells out to stay on this member (the gate declined
        // the member when none can).
        var pinPlan = SwiftOverloadCallPinning.Plan(syntheticMethod, DefaultParameterOverloadEmitter.IsDebugParameter, typeDatabase);
        var debugPins = pinPlan.IsRefused ? null : pinPlan;
        var order = CdeclSignatureContract.DetermineParameterOrder(env, overrideNeedsResultPtr: needsResultPtr);
        foreach (var phase in order.Phases)
        {
            switch (phase)
            {
                case CdeclPhase.ResultPtr:
                    swiftParams.Add("_ resultPtr: Swift.UnsafeMutableRawPointer");
                    break;
                case CdeclPhase.Self:
                    swiftParams.Add("_ self_: Swift.UnsafeMutableRawPointer");
                    break;
                case CdeclPhase.Arguments:
                    lowered = MethodWrapperEmitter.LowerArguments(helperWriter, env, ctx,
                        syntheticMethod.CSSignature.Skip(1).ToList(), omitLabels: false, calleeTakesAFunction: false,
                        debugPins);
                    swiftParams.AddRange(lowered.SwiftParams);
                    break;
                case CdeclPhase.ErrorOut:
                    swiftParams.Add("_ errorOut: Swift.UnsafeMutablePointer<Swift.UnsafeMutableRawPointer?>");
                    break;
                case CdeclPhase.Metadata:
                    // A non-generic conformer has no type-argument metadata.
                    break;
            }
        }

        // The receiver. A struct conformer's mutating member runs in place on the caller's buffer,
        // so the mutation is the caller's; a class conformer's mutating member needs a mutable
        // reference binding to be reachable at all.
        string receiver;
        if (isStatic)
            receiver = typeName;
        else if (isStructConformer && extMethod.IsMutating)
            receiver = $"self_.assumingMemoryBound(to: {typeName}.self).pointee";
        else
            receiver = OrdinaryReceiverName;

        var memberRef = $"{receiver}.{NameProvider.EscapeSwiftKeyword(extMethod.MethodName)}";
        var callExpr = extMethod.IsProperty
            ? memberRef
            : $"{memberRef}({string.Join(", ", lowered?.CallArgs ?? DebugOnlyCallArgs(syntheticMethod, debugPins))})";
        // The conformer may declare a member of the same name with another type, or the extension
        // may overload the name on its result alone; coercing the call to the bound result picks
        // the member this binding is for.
        if (!isVoid)
        {
            var resultType = ResultAnnotation(extMethod, returnTypeSpec, typeName, valueResult: false,
                isGenericConforming: false);
            if (resultType.Length > 0)
                callExpr = $"({callExpr} as {resultType.Substring(2)})";
        }
        if (isLsr)
            callExpr = $"Swift.String(localized: {callExpr})";

        var returnClause = isVoid || needsResultPtr ? "" : $" -> {mapping.CdeclReturnType}";
        bodyWriter.WriteLine($"public func {symbolName}({string.Join(", ", swiftParams)}){returnClause} {{");
        bodyWriter.Indent++;
        if (lowered != null)
        {
            foreach (var line in lowered.ReconstructionLines)
                bodyWriter.WriteLine(line);
            foreach (var line in lowered.ClosureAdapterLines)
                bodyWriter.WriteLine(line);
            if (lowered.WriteBackLines.Count == 1)
            {
                bodyWriter.WriteLine($"defer {{ {lowered.WriteBackLines[0]} }}");
            }
            else if (lowered.WriteBackLines.Count > 1)
            {
                bodyWriter.WriteLine("defer {");
                bodyWriter.Indent++;
                foreach (var line in lowered.WriteBackLines)
                    bodyWriter.WriteLine(line);
                bodyWriter.Indent--;
                bodyWriter.WriteLine("}");
            }
        }
        if (!isStatic && receiver == OrdinaryReceiverName)
        {
            bodyWriter.WriteLine(isStructConformer
                ? $"let {OrdinaryReceiverName} = self_.assumingMemoryBound(to: {typeName}.self).pointee"
                : $"{ClassReceiverBinding(extMethod)} {OrdinaryReceiverName} = Swift.Unmanaged<{typeName}>.fromOpaque(self_).takeUnretainedValue()");
        }
        if (syntheticMethod.Throws)
        {
            MethodWrapperEmitter.EmitThrowingMethodBody(bodyWriter, callExpr, returnTypeSpec, mapping,
                needsResultPtr, isVoid, isString, typeDatabase);
        }
        else
        {
            MethodWrapperEmitter.EmitNonThrowingResultBody(bodyWriter, callExpr, returnTypeSpec, mapping,
                needsResultPtr, isVoid, isString, typeDatabase);
        }
        bodyWriter.Indent--;
        bodyWriter.WriteLine("}");
        MethodWrapperEmitter.EmitClosureReturnInvokeThunkIfNeeded(bodyWriter, env, ctx, symbolName, returnTypeSpec, needsResultPtr);

        helperWriter.Flush();
        bodyWriter.Flush();
        foreach (var line in SplitLines(helperText.ToString()))
            ctx.AddProtocolExtWrapperLine(line);

        ctx.AddProtocolExtWrapperLine("");
        EmitProtocolExtAvailabilityLines(conformingType, ctx, protocolAvailability);
        if (extMethod.IsMainActorIsolated || conformingType.IsMainActorIsolated)
            ctx.AddProtocolExtWrapperLine("@MainActor");
        ctx.AddProtocolExtWrapperLine($"@_cdecl(\"{symbolName}\")");
        foreach (var line in SplitLines(bodyText.ToString()))
            ctx.AddProtocolExtWrapperLine(line);
    }

    /// <summary>
    /// The ordinary lane's receiver binding. The arguments keep their Swift names, so a parameter
    /// named like an everyday word (<c>instance</c>) would otherwise be shadowed by the receiver and
    /// passed the conformer in its place.
    /// </summary>
    private const string OrdinaryReceiverName = "__sbwSelf";

    private static IEnumerable<string> SplitLines(string text)
    {
        if (text.Length == 0)
            yield break;
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var count = lines.Length;
        if (count > 0 && lines[count - 1].Length == 0)
            count--;
        for (int i = 0; i < count; i++)
            yield return lines[i];
    }

    /// <summary>
    /// How a class receiver is bound: <c>var</c> for a mutating member (a <c>mutating func</c> or a
    /// <c>mutating get</c>), which Swift reaches only through a mutable value even when that value
    /// is a reference, and <c>let</c> otherwise.
    /// </summary>
    private static string ClassReceiverBinding(ProtocolExtensionMethodDecl extMethod)
        => extMethod.IsMutating ? "var" : "let";

    /// <summary>
    /// The <c>: Type</c> annotation of the local an extension member's result is bound to: the
    /// conformer for a Self result, and otherwise the declared result, closed generic types
    /// included, unless the conformer is generic (its wrapper names the type parameters by their
    /// sugared names, which a result type spelled from the ABI does not) or the result names a
    /// generic parameter. Empty when there is none to give.
    /// <paramref name="valueResult"/> spells a primitive result as the wrapper's own signature does.
    /// </summary>
    private static string ResultAnnotation(
        ProtocolExtensionMethodDecl extMethod, TypeSpec? returnTypeSpec, string qualifiedTypeName, bool valueResult,
        bool isGenericConforming)
    {
        if (extMethod.ReturnsSelf)
            return $": {qualifiedTypeName}";
        if (isGenericConforming || returnTypeSpec is not NamedTypeSpec named || named.IsAny
            || WrapperValidation.ContainsRawGenericTypeParam(named))
            return "";
        return valueResult && MarshallingHelpers.IsSwiftPrimitive(named.Name)
            ? $": {ExistentialBypassEmitter.RenderSwiftTypeSpec(named)}"
            : $": {ExistentialBypassEmitter.RenderModuleQualifiedSwiftTypeSpec(named)}";
    }

    /// <summary>
    /// Emits a Swift wrapper that bridges a closure parameter via @convention(c) function pointer + context.
    /// The wrapper constructs a native Swift closure from the cdecl callback, handling generic type
    /// marshalling via buffer allocation.
    /// </summary>
    private static void EmitClosureSwiftWrapper(
        TypeDecl conformingType,
        ProtocolExtensionMethodDecl extMethod,
        List<(string label, TypeSpec typeSpec, string swiftType)> parameters,
        TypeSpec? returnTypeSpec,
        string symbolName,
        ClosureTypeSpec closureTypeSpec,
        int closureParamIndex,
        List<string> methodLevelGenerics,
        bool isThrows,
        bool useCdecl,
        ResultHandoff resultHandoff,
        ITypeDatabase typeDatabase,
        ModuleEmissionContext ctx,
        IReadOnlyList<AvailabilityAnnotation>? protocolAvailability = null)
    {
        var typeName = conformingType.SwiftTypeName.ModuleQualifiedName;
        var isGenericConforming = conformingType.IsGeneric;

        // Build generic parameter names for the wrapper function
        var genericParamNames = new List<string>();
        if (isGenericConforming)
        {
            foreach (var gp in conformingType.GenericParameters)
            {
                genericParamNames.Add(gp.SugaredTypeName ?? $"T{genericParamNames.Count}");
            }
        }
        // Add method-level generics
        genericParamNames.AddRange(methodLevelGenerics);

        var genericClause = genericParamNames.Count > 0
            ? $"<{string.Join(", ", genericParamNames)}>"
            : "";

        // Build where clause from parent type's generic constraints.
        // Free functions need module-qualified conformance names (e.g., Module.ProtocolName).
        var whereClause = isGenericConforming
            ? WrapperEmitterHelpers.BuildSwiftWhereClause(conformingType.GenericParameters, moduleQualify: true)
            : "";

        // Build the qualified type name with generic parameters for unsafeBitCast
        var qualifiedTypeName = isGenericConforming
            ? $"{typeName}<{string.Join(", ", genericParamNames.Take(conformingType.GenericParameters.Count))}>"
            : typeName;

        // Analyze closure
        var closureArgs = closureTypeSpec.EachArgument().ToList();
        var closureReturnIsVoid = closureTypeSpec.ReturnType.IsEmptyTuple;
        var closureReturnIsBool = closureTypeSpec.ReturnType is NamedTypeSpec retNamed &&
            retNamed.Name == "Swift.Bool";
        var closureReturnIsGeneric = !closureReturnIsVoid && !closureReturnIsBool &&
            closureTypeSpec.ReturnType is NamedTypeSpec retGenNamed &&
            (TypeSpecHelpers.IsGenericTypeParameter(retGenNamed.Name) ||
             methodLevelGenerics.Contains(retGenNamed.Name));

        // Build Swift parameter list — precompute unique names so the wrapper signature
        // and the call args agree on suffixes when params share a leaf type name.
        var existentialHandler = new ExistentialHandler(typeDatabase);
        // Reserve the result buffer and the appended generic-metatype bindings (class-level +
        // method-level) so a user param that sanitizes to one is escaped away from it.
        var syntheticBindings = SyntheticBindings(resultHandoff, genericParamNames);
        var uniqueParamNames = ComputeUniqueParamNames(parameters, closureTypeSpec, closureParamIndex, syntheticBindings);
        var swiftParams = new List<string>();
        // Phase order is CdeclSignatureContract's protocol-extension order — the result buffer
        // comes first, ahead of self — and it is the order the P/Invoke is built in.
        if (resultHandoff == ResultHandoff.ResultPointer)
            swiftParams.Add($"_ {ResultPointerName}: Swift.UnsafeMutableRawPointer");
        swiftParams.Add("_ self_: Swift.UnsafeMutableRawPointer");

        for (int i = 0; i < parameters.Count; i++)
        {
            var (_, typeSpec, _) = parameters[i];
            if (i == closureParamIndex)
            {
                // Replace closure with funcPtr + context.
                var paramName = uniqueParamNames[i];
                swiftParams.Add($"_ {paramName}FuncPtr: Swift.UnsafeMutableRawPointer");
                swiftParams.Add($"_ {paramName}Context: Swift.UnsafeMutableRawPointer?");
            }
            else
            {
                swiftParams.Add(RenderSwiftParam(uniqueParamNames[i], typeSpec, existentialHandler, typeDatabase));
            }
        }

        // Add explicit T.Type metatype params for ALL generic params (class-level + method-level)
        foreach (var gpName in genericParamNames)
        {
            swiftParams.Add($"_ {MetatypeBindingName(gpName)}: {gpName}.Type");
        }

        // Build return type
        string swiftReturnType;
        bool returnIsClass;
        if (resultHandoff != ResultHandoff.NotApplicable)
        {
            // A struct Self by value or as a heap copy; nothing when it goes through the buffer.
            swiftReturnType = ResultHandoffReturnType(resultHandoff, qualifiedTypeName);
            returnIsClass = false;
        }
        else if (extMethod.ReturnsSelf)
        {
            swiftReturnType = "Swift.UnsafeMutableRawPointer";
            returnIsClass = true;
        }
        else if (returnTypeSpec == null || returnTypeSpec.IsEmptyTuple)
        {
            swiftReturnType = "";
            returnIsClass = false;
        }
        else
        {
            // Check existential first — return by value, not Unmanaged pointer
            if (existentialHandler.IsExistential(returnTypeSpec))
            {
                var protocolList = existentialHandler.ToProtocolListTypeSpec(returnTypeSpec);
                swiftReturnType = ExistentialBypassEmitter.RenderSwiftTypeSpec(protocolList ?? returnTypeSpec);
                returnIsClass = false;  // existentials return by value
            }
            else if (returnTypeSpec is NamedTypeSpec retNamedType && !MarshallingHelpers.IsSwiftPrimitive(retNamedType.Name))
            {
                swiftReturnType = "Swift.UnsafeMutableRawPointer";
                returnIsClass = true;
            }
            else
            {
                swiftReturnType = ExistentialBypassEmitter.RenderSwiftTypeSpec(returnTypeSpec);
                returnIsClass = false;
            }
        }

        var throwsClause = isThrows ? " throws" : "";
        var returnArrow = string.IsNullOrEmpty(swiftReturnType) ? "" : $" -> {swiftReturnType}";

        // Emit the wrapper function. useCdecl=true ⇒ SBW_ + @_cdecl (Cdecl P/Invoke);
        // useCdecl=false ⇒ SBSW_ + @_silgen_name (Swift CC P/Invoke). @_cdecl is illegal on
        // generic functions, so generic conforming types and method-level generics force
        // @_silgen_name regardless of closure presence.
        ctx.AddProtocolExtWrapperLine("");
        EmitProtocolExtAvailabilityLines(conformingType, ctx, protocolAvailability);
        bool needsMainActorClosure = extMethod.IsMainActorIsolated || conformingType.IsMainActorIsolated;
        if (useCdecl)
        {
            if (needsMainActorClosure)
            {
                ctx.AddProtocolExtWrapperLine("@MainActor");
            }
            ctx.AddProtocolExtWrapperLine($"@_cdecl(\"{symbolName}\")");
            ctx.AddProtocolExtWrapperLine($"public func {symbolName}{genericClause}({string.Join(", ", swiftParams)}){throwsClause}{returnArrow}{whereClause} {{");
        }
        else
        {
            WriteSilgenWrapperDeclaration(ctx, conformingType, protocolAvailability, typeDatabase,
                $"@_silgen_name(\"{symbolName}\")",
                needsMainActorClosure ? "@MainActor" : null,
                $"public func {symbolName}{genericClause}({string.Join(", ", swiftParams)}){throwsClause}{returnArrow}{whereClause} {{");
        }

        var isStructConformer = conformingType is StructDecl;

        // Self conversion
        if (isStructConformer)
        {
            // Struct types: load value from opaque pointer via assumingMemoryBound.
            ctx.AddProtocolExtWrapperLine($"    var instance = self_.assumingMemoryBound(to: {qualifiedTypeName}.self).pointee");
        }
        else if (isGenericConforming)
        {
            ctx.AddProtocolExtWrapperLine($"    {ClassReceiverBinding(extMethod)} instance = Swift.unsafeBitCast(self_, to: {qualifiedTypeName}.self)");
        }
        else
        {
            ctx.AddProtocolExtWrapperLine($"    {ClassReceiverBinding(extMethod)} instance = Swift.Unmanaged<{typeName}>.fromOpaque(self_).takeUnretainedValue()");
        }

        // Build cdecl callback type. Reuse the already-deduped-and-reserved-escaped binding from
        // ComputeUniqueParamNames so the `{closureParamName}FuncPtr`/`{closureParamName}Context` body
        // references stay in lockstep with the wrapper's parameter decls (which use the same list).
        // Recomputing it here would drop both the dedup suffix and the reserved escape.
        var closureParamName = uniqueParamNames[closureParamIndex];

        var cdeclArgTypes = new List<string>();
        foreach (var arg in closureArgs)
        {
            cdeclArgTypes.Add("Swift.UnsafeMutableRawPointer"); // All args as raw pointers
        }
        if (closureReturnIsGeneric)
        {
            cdeclArgTypes.Add("Swift.UnsafeMutableRawPointer"); // Result buffer for generic return
        }
        cdeclArgTypes.Add("Swift.UnsafeMutableRawPointer?"); // Context

        string cdeclReturnType = closureReturnIsBool ? "Swift.Bool" : "Swift.Void";
        var cdeclTypeStr = $"(@convention(c) ({string.Join(", ", cdeclArgTypes)}) -> {cdeclReturnType}).self";

        ctx.AddProtocolExtWrapperLine($"    let cdecl = Swift.unsafeBitCast({closureParamName}FuncPtr, to: {cdeclTypeStr})");

        // Wrap the GCHandle context pointer in a Swift-ARC-owned `_SBClosureCtx` box for
        // escaping closures so the box's deinit upcalls C# and frees the handle exactly
        // once when Swift releases the captured closure.
        // Non-escaping closures do not retain past the call — their handles are freed by
        // the C# wrapper's `finally`. The `_box` constant becomes part of the closure's
        // capture list so its lifetime tracks the closure.
        bool isEscapingProtoExt = closureTypeSpec.IsEscaping;
        if (isEscapingProtoExt)
        {
            ctx.AddProtocolExtWrapperLine($"    let _box: Swift.AnyObject = {ClosureContextHelperEmitter.WrapFunctionName}({closureParamName}Context!)");
            ctx.ProtocolExtUsesClosureContextHelper = true;
        }

        // Build the inline closure that calls the cdecl callback
        var closureSwiftArgs = new List<string>();
        int argIdx = 0;
        foreach (var arg in closureArgs)
        {
            var renderedType = ExistentialBypassEmitter.RenderSwiftTypeSpec(arg);
            closureSwiftArgs.Add($"__arg{argIdx}: {renderedType}");
            argIdx++;
        }

        var closureReturnStr = closureReturnIsVoid ? "Swift.Void" :
            ExistentialBypassEmitter.RenderSwiftTypeSpec(closureTypeSpec.ReturnType);
        var throwsKeyword = closureTypeSpec.Throws ? " throws" : "";

        // Capture list `[_box]` for escaping closures keeps the owner-token alive for the
        // closure's full Swift-ARC lifetime. For zero-parameter closures, omit the parameter
        // list and `in` keyword (Swift treats `{ in ... }` as a syntax error) — but escaping
        // zero-arg closures still need an explicit `in` after `[_box]`.
        string closureParamList;
        if (closureArgs.Count > 0)
        {
            var args = string.Join(", ", Enumerable.Range(0, closureArgs.Count).Select(i => $"__arg{i}"));
            closureParamList = isEscapingProtoExt
                ? $" [_box] {args} in"
                : $" {args} in";
        }
        else
        {
            closureParamList = isEscapingProtoExt
                ? " [_box] in"
                : "";
        }
        ctx.AddProtocolExtWrapperLine($"    let __closure: ({string.Join(", ", closureSwiftArgs.Select(a => a.Split(':')[1].Trim()))}){throwsKeyword} -> {closureReturnStr} = {{{closureParamList}");

        if (isEscapingProtoExt)
        {
            // Observe `_box` inside the body so the capture list is non-vacuous and the
            // optimizer cannot release the box before the closure runs.
            ctx.AddProtocolExtWrapperLine("        _ = _box");
        }

        // For each arg: allocate buffer, copy, pass to cdecl
        for (int i = 0; i < closureArgs.Count; i++)
        {
            var arg = closureArgs[i];
            bool isGenericArg = arg is NamedTypeSpec gn &&
                (TypeSpecHelpers.IsGenericTypeParameter(gn.Name) ||
                 gn.Name.StartsWith("Self.") ||
                 (gn.ContainsGenericParameters && !MarshallingHelpers.IsSwiftPrimitive(gn.Name)));

            if (isGenericArg || (arg is NamedTypeSpec na && !MarshallingHelpers.IsSwiftPrimitive(na.Name)))
            {
                // Generic or class type: allocate buffer, copy bytes, pass pointer
                var argType = ExistentialBypassEmitter.RenderSwiftTypeSpec(arg);
                ctx.AddProtocolExtWrapperLine($"        let __buf{i} = Swift.UnsafeMutableRawPointer.allocate(byteCount: Swift.max(Swift.MemoryLayout<{argType}>.size, 1), alignment: Swift.MemoryLayout<{argType}>.alignment)");
                ctx.AddProtocolExtWrapperLine($"        defer {{ __buf{i}.deallocate() }}");
                ctx.AddProtocolExtWrapperLine($"        Swift.withUnsafePointer(to: __arg{i}) {{ __buf{i}.copyMemory(from: Swift.UnsafeRawPointer($0), byteCount: Swift.MemoryLayout<{argType}>.size) }}");
            }
        }

        // Build cdecl call arguments
        var cdeclCallArgs = new List<string>();
        for (int i = 0; i < closureArgs.Count; i++)
        {
            var arg = closureArgs[i];
            bool isGenericArg = arg is NamedTypeSpec gn2 &&
                (TypeSpecHelpers.IsGenericTypeParameter(gn2.Name) ||
                 gn2.Name.StartsWith("Self.") ||
                 (gn2.ContainsGenericParameters && !MarshallingHelpers.IsSwiftPrimitive(gn2.Name)));

            if (isGenericArg || (arg is NamedTypeSpec na2 && !MarshallingHelpers.IsSwiftPrimitive(na2.Name)))
            {
                cdeclCallArgs.Add($"__buf{i}");
            }
            else
            {
                // Unreachable: IsClosureArgBridgeable rejects primitives.
                // Defensive fallback — pass value directly.
                cdeclCallArgs.Add($"__arg{i}");
            }
        }

        if (closureReturnIsGeneric)
        {
            // Generic return: allocate result buffer, pass to cdecl, load from buffer
            var retType = ExistentialBypassEmitter.RenderSwiftTypeSpec(closureTypeSpec.ReturnType);
            ctx.AddProtocolExtWrapperLine($"        let __resultBuf = Swift.UnsafeMutableRawPointer.allocate(byteCount: Swift.max(Swift.MemoryLayout<{retType}>.size, 1), alignment: Swift.MemoryLayout<{retType}>.alignment)");
            ctx.AddProtocolExtWrapperLine($"        defer {{ __resultBuf.deallocate() }}");
            cdeclCallArgs.Add("__resultBuf");
            cdeclCallArgs.Add($"{closureParamName}Context");
            ctx.AddProtocolExtWrapperLine($"        cdecl({string.Join(", ", cdeclCallArgs)})");
            ctx.AddProtocolExtWrapperLine($"        return __resultBuf.load(as: {retType}.self)");
        }
        else if (closureReturnIsBool)
        {
            // Bool return: cdecl returns Bool directly
            cdeclCallArgs.Add($"{closureParamName}Context");
            ctx.AddProtocolExtWrapperLine($"        return cdecl({string.Join(", ", cdeclCallArgs)})");
        }
        else
        {
            // Void return
            cdeclCallArgs.Add($"{closureParamName}Context");
            ctx.AddProtocolExtWrapperLine($"        cdecl({string.Join(", ", cdeclCallArgs)})");
        }

        ctx.AddProtocolExtWrapperLine("    }");

        // Build method call arguments — use the same deduplicated names as the signature.
        var callArgs = new List<string>();
        for (int i = 0; i < parameters.Count; i++)
        {
            var (label, typeSpec, _) = parameters[i];
            if (i == closureParamIndex)
            {
                var closureArg = SwiftClosureArgument.Render("__closure", typeSpec);
                callArgs.Add(label == "_" ? closureArg : $"{label}: {closureArg}");
            }
            else
            {
                callArgs.Add(RenderCallArg(label, uniqueParamNames[i], typeSpec, existentialHandler, typeDatabase, ctx, useCdecl));
            }
        }

        // Throwing semantics:
        // - isThrows (method-level "throws"): use "try" — error propagates via Swift error register
        // - closureTypeSpec.Throws (rethrows): use "try!" — closure bridge doesn't propagate errors
        var callStr = $"instance.{NameProvider.EscapeSwiftKeyword(extMethod.MethodName)}({string.Join(", ", callArgs)})";
        if (isThrows)
            callStr = $"try {callStr}";
        else if (closureTypeSpec.Throws)
            callStr = $"try! {callStr}";

        // For mutating methods on struct conformers, write back the mutated value
        bool needsWriteBack = isStructConformer && extMethod.IsMutating;

        if (resultHandoff != ResultHandoff.NotApplicable)
        {
            // The struct Self result, or a value result the C convention takes through a buffer.
            var resultType = extMethod.ReturnsSelf
                ? qualifiedTypeName
                : ExistentialBypassEmitter.RenderSwiftTypeSpec(returnTypeSpec!);
            EmitResultHandoff(ctx, resultHandoff, callStr, resultType, resultAnnotation: "", qualifiedTypeName, needsWriteBack);
        }
        else if (returnIsClass)
        {
            // Use `as AnyObject` for safety — handles both true classes and ObjC-bridged structs.
            ctx.AddProtocolExtWrapperLine($"    let result = {callStr}");
            if (needsWriteBack)
            {
                ctx.AddProtocolExtWrapperLine($"    self_.assumingMemoryBound(to: {qualifiedTypeName}.self).pointee = instance");
            }
            ctx.AddProtocolExtWrapperLine($"    return Swift.Unmanaged.passRetained(result as Swift.AnyObject).toOpaque()");
        }
        else if (string.IsNullOrEmpty(swiftReturnType))
        {
            ctx.AddProtocolExtWrapperLine($"    {callStr}");
            if (needsWriteBack)
            {
                ctx.AddProtocolExtWrapperLine($"    self_.assumingMemoryBound(to: {qualifiedTypeName}.self).pointee = instance");
            }
        }
        else
        {
            if (needsWriteBack)
            {
                ctx.AddProtocolExtWrapperLine($"    let result = {callStr}");
                ctx.AddProtocolExtWrapperLine($"    self_.assumingMemoryBound(to: {qualifiedTypeName}.self).pointee = instance");
                ctx.AddProtocolExtWrapperLine($"    return result");
            }
            else
            {
                ctx.AddProtocolExtWrapperLine($"    return {callStr}");
            }
        }

        ctx.AddProtocolExtWrapperLine("}");
    }

    /// <summary>
    /// Builds a synthetic MethodDecl for a closure-bearing protocol extension method.
    /// Preserves the ClosureTypeSpec in CSSignature so ProtocolExtensionClosureBridge
    /// can detect and handle it in MethodHandler.
    /// </summary>
    private static MethodDecl BuildClosureSyntheticMethodDecl(
        ModuleDecl moduleDecl,
        TypeDecl conformingType,
        ProtocolExtensionMethodDecl extMethod,
        List<(string label, TypeSpec typeSpec, string swiftType)> parameters,
        TypeSpec? returnTypeSpec,
        string returnTypeName,
        string symbolName,
        ClosureTypeSpec closureTypeSpec,
        List<string> methodLevelGenerics,
        bool isThrows,
        bool useCdecl)
    {
        var csSignature = new List<ArgumentDecl>();

        // Resolve Self.Element → τ_0_0 (generic) or concrete type (graph) in return type
        var conformanceGraph = moduleDecl.ConformanceGraph;
        if ((conformingType.IsGeneric || conformanceGraph.Count > 0) && returnTypeSpec != null)
        {
            returnTypeSpec = ResolveSelfElement(returnTypeSpec, conformingType,
                conformanceGraph, extMethod.ProtocolQualifiedName);
        }

        // Return type
        TypeSpec resolvedReturnTypeSpec;
        if (extMethod.ReturnsSelf || returnTypeName == "Self")
        {
            resolvedReturnTypeSpec = new NamedTypeSpec(conformingType.SwiftTypeName.ModuleQualifiedName);
        }
        else if (returnTypeSpec != null)
        {
            resolvedReturnTypeSpec = returnTypeSpec;
        }
        else
        {
            resolvedReturnTypeSpec = TupleTypeSpec.Empty;
        }

        csSignature.Add(new ArgumentDecl
        {
            Name = "",
            PrivateName = "",
            SwiftTypeSpec = resolvedReturnTypeSpec,
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = moduleDecl
        });

        // Parameters — preserve ClosureTypeSpec (resolve Self.Element inside it).
        // Deduplicate internal names so two unlabelled params sharing a type leaf name
        // (e.g. two `Expression`) don't collide on the C# side as `expression, expression`.
        var seenInternalNames = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (label, typeSpec, _) in parameters)
        {
            var resolvedTypeSpec = typeSpec;
            if (conformingType.IsGeneric || conformanceGraph.Count > 0)
            {
                resolvedTypeSpec = ResolveSelfElement(typeSpec, conformingType,
                    conformanceGraph, extMethod.ProtocolQualifiedName);
            }

            string baseInternalName;
            if (typeSpec is ClosureTypeSpec)
            {
                // For closure params, use a sensible name based on closure shape
                // (GetParamNameFromType can't handle ClosureTypeSpec.ToString() output)
                baseInternalName = label != "_" ? label : GetClosureParamName(closureTypeSpec);
            }
            else
            {
                baseInternalName = label == "_" ? GetParamNameFromType(typeSpec.ToString()) : label;
            }
            string internalName;
            if (seenInternalNames.TryGetValue(baseInternalName, out var count))
            {
                seenInternalNames[baseInternalName] = count + 1;
                internalName = $"{baseInternalName}{count + 1}";
            }
            else
            {
                seenInternalNames[baseInternalName] = 1;
                internalName = baseInternalName;
            }
            csSignature.Add(new ArgumentDecl
            {
                Name = label,
                PrivateName = internalName,
                SwiftTypeSpec = resolvedTypeSpec,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = conformingType,
                ModuleDecl = moduleDecl,
                // These dispatch params are reconstructed from raw .swiftinterface text via
                // ParseExtensionSignature, which carries no ownership qualifier — there is no
                // source Ownership to copy here. A `consuming`/`borrowing` protocol-extension
                // param is currently suppressed upstream by the IsCdeclCompatibleType two-layer
                // gate (the keyword mis-parses to an unknown type and the method is dropped), so
                // Default is correct today. If that gate is ever taught to strip + project
                // ownership-qualified params, thread the parsed ownership through to here, or the
                // @_cdecl cleanup path will skip .move()/MarkConsumed → double-free.
                Ownership = ParameterOwnership.Default
            });
        }

        // Build generic parameters: class-level + method-level
        var genericParams = conformingType.IsGeneric
            ? new List<GenericArgumentDecl>(conformingType.GenericParameters)
            : new List<GenericArgumentDecl>();

        // Add method-level generics (e.g., Result in map<Result>)
        for (int i = 0; i < methodLevelGenerics.Count; i++)
        {
            var methodGenericName = methodLevelGenerics[i];
            // Use τ_1_X naming for method-level generics (depth 1)
            var typeParamName = $"τ_1_{i}";
            genericParams.Add(new GenericArgumentDecl(
                TypeName: typeParamName,
                SugaredTypeName: methodGenericName,
                GenericConformances: new List<GenericParameterConformance>(),
                AssosiatedTypeConformances: new List<GenericParameterConformance>()
            ));
        }

        var (storedName, originalSwiftName) = SyntheticMethodName(extMethod);
        return new MethodDecl
        {
            Name = storedName,
            OriginalSwiftName = originalSwiftName,
            MangledName = symbolName,
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = csSignature,
            Throws = isThrows,
            IsAsync = false,
            GenericParameters = genericParams,
            IsSynthesizedAccessor = false,
            ParentDecl = conformingType,
            ModuleDecl = moduleDecl,
            UsesWrapperLibrary = true,
            UsesFreeFunctionWrapper = true,
            UsesCdeclMethodWrapper = useCdecl,
            IsProtocolExtensionMethod = true,
            ExtendedProtocolName = extMethod.ProtocolQualifiedName,
            // Read-only extension-default properties are surfaced through this synthetic-method
            // pipeline but must be READ, not called, in every wrapper body — including the CSM
            // path for generic conformers, which would otherwise emit `__self.name()` and fail
            // swiftc with "cannot call value of non-function type".
            IsExtensionPropertyGetter = extMethod.IsProperty,
            IsActorIsolated = extMethod.IsMainActorIsolated || conformingType.IsMainActorIsolated,
            IsMainActorIsolated = extMethod.IsMainActorIsolated || conformingType.IsMainActorIsolated,
        };
    }

    /// <summary>
    /// The name a synthetic method stores, as the parser stores the same member read from the ABI: a
    /// method named with a C# keyword under an underscore (<c>lock</c> → <c>_lock</c>, so its C# name
    /// is the one every other path gives it) with the Swift spelling kept for generated Swift; a
    /// property under its Swift name, which the parser never escapes.
    /// </summary>
    internal static (string Name, string? OriginalSwiftName) SyntheticMethodName(ProtocolExtensionMethodDecl extMethod)
        => extMethod.IsProperty ? (extMethod.MethodName, null) : NameProvider.ToParserMethodName(extMethod.MethodName);

    /// <summary>
    /// Rebuilds the sibling-property/nested-type name set that ClassHandler / StructHandler
    /// thread into the main dedup loop's <see cref="BaseHandler.GetProjectedCSharpMethodKey"/>
    /// (ClassHandler.cs collects it from <c>Properties</c> + nested <c>Types</c>). The
    /// projected-key gate must use the same set so its key matches the authoritative emitted
    /// name (the <c>Foo</c>→<c>FooMethod</c> property-collision rename is folded into the name).
    /// </summary>
    private static IReadOnlySet<string> BuildSiblingPropertyNames(
        TypeDecl conformingType, ITypeDatabase typeDatabase)
        => NameProvider.BuildSiblingMemberNames(conformingType, typeDatabase);

    /// <summary>
    /// Builds a synthetic MethodDecl that the existing MethodHandler → PInvokeEmitter pipeline
    /// will process like any other method. Sets UsesWrapperLibrary + UsesFreeFunctionWrapper
    /// so PInvokeEmitter routes to the wrapper library with explicit IntPtr self.
    /// </summary>
    private static MethodDecl BuildSyntheticMethodDecl(
        ModuleDecl moduleDecl,
        TypeDecl conformingType,
        ProtocolExtensionMethodDecl extMethod,
        List<(string label, TypeSpec typeSpec, string swiftType)> parameters,
        TypeSpec? returnTypeSpec,
        string returnTypeName,
        string symbolName,
        bool isThrows,
        bool useCdecl,
        IReadOnlyList<ParameterModifiers>? modifiers = null)
    {
        // Build CSSignature: [returnType, param1, param2, ...]
        var csSignature = new List<ArgumentDecl>();

        // Resolve Self.Element → τ_0_0 (generic) or concrete type (graph) in the return type
        var conformanceGraph = moduleDecl.ConformanceGraph;
        if ((conformingType.IsGeneric || conformanceGraph.Count > 0) && returnTypeSpec != null)
        {
            returnTypeSpec = ResolveSelfElement(returnTypeSpec, conformingType,
                conformanceGraph, extMethod.ProtocolQualifiedName);
        }

        // Return type (first element of CSSignature)
        TypeSpec resolvedReturnTypeSpec;
        if (extMethod.ReturnsSelf || returnTypeName == "Self")
        {
            resolvedReturnTypeSpec = new NamedTypeSpec(conformingType.SwiftTypeName.ModuleQualifiedName);
        }
        else if (returnTypeSpec != null)
        {
            resolvedReturnTypeSpec = returnTypeSpec;
        }
        else
        {
            resolvedReturnTypeSpec = TupleTypeSpec.Empty;
        }

        csSignature.Add(new ArgumentDecl
        {
            Name = "",
            PrivateName = "",
            SwiftTypeSpec = resolvedReturnTypeSpec,
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = moduleDecl
        });

        // Parameters — deduplicate internal names so two unlabelled params sharing a
        // type leaf name (e.g. two `any P` projecting to the same `p` base name) don't
        // collide on the C# side as duplicate parameter identifiers.
        var seenInternalNames = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int parameterIndex = 0; parameterIndex < parameters.Count; parameterIndex++)
        {
            var (label, typeSpec, _) = parameters[parameterIndex];
            var parameterModifiers = modifiers != null && parameterIndex < modifiers.Count
                ? modifiers[parameterIndex]
                : default;
            var baseInternalName = label == "_" ? GetParamNameFromType(typeSpec.ToString()) : label;
            string internalName;
            if (seenInternalNames.TryGetValue(baseInternalName, out var count))
            {
                seenInternalNames[baseInternalName] = count + 1;
                internalName = $"{baseInternalName}{count + 1}";
            }
            else
            {
                seenInternalNames[baseInternalName] = 1;
                internalName = baseInternalName;
            }
            csSignature.Add(new ArgumentDecl
            {
                Name = label,
                // The label as Swift spells it, so a call site renders it verbatim rather than
                // un-escaping a label that only looks like the parser's keyword escape (`_class`).
                OriginalSwiftName = label == "_" ? null : label,
                PrivateName = internalName,
                SwiftTypeSpec = typeSpec,
                IsInOut = parameterModifiers.IsInOut,
                IsGeneric = false,
                ParentDecl = conformingType,
                ModuleDecl = moduleDecl,
                // The declared default carries into the same default-value mapping an ordinary
                // method's parameter gets: a C# optional parameter where the default has a managed
                // literal, shorter forwarding overloads where it does not.
                HasDefaultArg = parameterModifiers.DefaultExpression != null,
                SwiftDefaultExpression = parameterModifiers.DefaultExpression,
                // These dispatch params are reconstructed from raw .swiftinterface text via
                // ParseExtensionSignature, which carries no ownership qualifier — there is no
                // source Ownership to copy here. A `consuming`/`borrowing` protocol-extension
                // param is currently suppressed upstream by the IsCdeclCompatibleType two-layer
                // gate (the keyword mis-parses to an unknown type and the method is dropped), so
                // Default is correct today. If that gate is ever taught to strip + project
                // ownership-qualified params, thread the parsed ownership through to here, or the
                // @_cdecl cleanup path will skip .move()/MarkConsumed → double-free.
                Ownership = ParameterOwnership.Default
            });
        }

        // For generic conforming types, copy the generic parameters so PInvokeEmitter
        // generates TypeMetadata parameters for each generic type parameter.
        var genericParams = conformingType.IsGeneric
            ? new List<GenericArgumentDecl>(conformingType.GenericParameters)
            : new List<GenericArgumentDecl>();

        var (storedName, originalSwiftName) = SyntheticMethodName(extMethod);
        return new MethodDecl
        {
            Name = storedName,
            OriginalSwiftName = originalSwiftName,
            MangledName = symbolName,
            MethodType = extMethod.IsStatic ? MethodType.Static : MethodType.Instance,
            IsConstructor = false,
            CSSignature = csSignature,
            Throws = isThrows,
            IsAsync = false,
            GenericParameters = genericParams,
            IsSynthesizedAccessor = false,
            ParentDecl = conformingType,
            ModuleDecl = moduleDecl,
            UsesWrapperLibrary = true,
            UsesFreeFunctionWrapper = true,
            UsesCdeclMethodWrapper = useCdecl,
            IsProtocolExtensionMethod = true,
            ExtendedProtocolName = extMethod.ProtocolQualifiedName,
            // Read-only extension-default properties are surfaced through this synthetic-method
            // pipeline but must be READ, not called, in every wrapper body — including the CSM
            // path for generic conformers, which would otherwise emit `__self.name()` and fail
            // swiftc with "cannot call value of non-function type".
            IsExtensionPropertyGetter = extMethod.IsProperty,
            IsActorIsolated = extMethod.IsMainActorIsolated || conformingType.IsMainActorIsolated,
            IsMainActorIsolated = extMethod.IsMainActorIsolated || conformingType.IsMainActorIsolated,
        };
    }

    /// <summary>
    /// Resolves Self.Element (and other Self.AssociatedType references) in a TypeSpec
    /// to the conforming type's generic parameter (τ_0_0, τ_0_1, etc.).
    /// For example, Observable<Element> conforming to ObservableType:
    ///   Self.Element → τ_0_0 (the first generic parameter of Observable)
    /// </summary>
    internal static TypeSpec ResolveSelfElement(TypeSpec typeSpec, TypeDecl conformingType,
        ConformanceGraph? conformanceGraph = null, string? protocolQualifiedName = null)
    {
        if (typeSpec is NamedTypeSpec namedType)
        {
            // Direct Self.Element reference
            if (namedType.Name.StartsWith("Self."))
            {
                var assocTypeName = namedType.Name.Substring(5); // Remove "Self."
                // Find the matching generic parameter by sugared name
                for (int i = 0; i < conformingType.GenericParameters.Count; i++)
                {
                    if (conformingType.GenericParameters[i].SugaredTypeName == assocTypeName)
                    {
                        return WithTypeSpecMetadataOf(namedType, new NamedTypeSpec(conformingType.GenericParameters[i].TypeName));
                    }
                }

                // ConformanceGraph fallback — resolve via TypeWitness data
                if (conformanceGraph != null && protocolQualifiedName != null &&
                    conformanceGraph.TryResolve(
                        conformingType.SwiftTypeName.ModuleQualifiedName,
                        protocolQualifiedName,
                        assocTypeName,
                        out var resolved) &&
                    resolved != null)
                {
                    // Concrete resolution (e.g., Self.Element → Module.ConcreteType)
                    // or generic forwarding (e.g., Self.Element → τ_0_0).
                    // Chained references (AssociatedTypeReferenceSpec) fall through
                    // to unchanged → AnyType downstream.
                    if (resolved is not AssociatedTypeReferenceSpec)
                        return resolved;
                }

                // The associated type may be declared by a protocol the extended one refines, whose
                // conformance carries the witness. Taken only when every conformance of the
                // conformer that witnesses the name agrees on it.
                if (conformanceGraph != null && protocolQualifiedName != null
                    && WitnessOnAnyConformance(conformanceGraph, conformingType, assocTypeName) is { } inherited)
                    return inherited;

                // If no matching generic parameter or graph entry found, return
                // unchanged so downstream gates reject the unresolvable Self.X reference.
                // Do NOT silently fall back to GenericParameters[0] — that could
                // produce a valid-but-wrong signature for protocols with multiple
                // or differently-named associated types.
            }

            // Recurse into generic parameters and the nested segment:
            // Observable<Self.Element> → Observable<τ_0_0>, Box<Self.Element>.Inner → Box<τ_0_0>.Inner
            if (namedType.ContainsGenericParameters || namedType.InnerType != null)
            {
                var resolvedGenericParams = namedType.GenericParameters
                    .Select(gp => ResolveSelfElement(gp, conformingType, conformanceGraph, protocolQualifiedName))
                    .ToList();
                var resolvedInner = namedType.InnerType is { } inner
                    ? ResolveSelfElement(inner, conformingType, conformanceGraph, protocolQualifiedName) as NamedTypeSpec ?? inner
                    : null;

                // Check if any were actually resolved
                bool changed = !ReferenceEquals(resolvedInner, namedType.InnerType);
                for (int i = 0; !changed && i < resolvedGenericParams.Count; i++)
                {
                    if (!ReferenceEquals(resolvedGenericParams[i], namedType.GenericParameters[i]))
                        changed = true;
                }

                if (changed)
                {
                    var rebuilt = new NamedTypeSpec(namedType.Name, resolvedGenericParams.ToArray()) { InnerType = resolvedInner };
                    return WithTypeSpecMetadataOf(namedType, rebuilt);
                }
            }
        }

        // Recurse into closure arguments and return type
        if (typeSpec is ClosureTypeSpec closureType)
        {
            bool changed = false;

            // Resolve closure arguments
            TypeSpec resolvedArgs;
            if (closureType.HasArguments())
            {
                resolvedArgs = ResolveSelfElement(closureType.Arguments, conformingType, conformanceGraph, protocolQualifiedName);
                if (!ReferenceEquals(resolvedArgs, closureType.Arguments))
                    changed = true;
            }
            else
            {
                resolvedArgs = closureType.Arguments;
            }

            // Resolve closure return type
            var resolvedReturn = ResolveSelfElement(closureType.ReturnType, conformingType, conformanceGraph, protocolQualifiedName);
            if (!ReferenceEquals(resolvedReturn, closureType.ReturnType))
                changed = true;

            if (changed)
            {
                return WithTypeSpecMetadataOf(closureType, new ClosureTypeSpec(resolvedArgs, resolvedReturn)
                {
                    Throws = closureType.Throws,
                    IsAsync = closureType.IsAsync,
                    IsConventionC = closureType.IsConventionC,
                });
            }
        }

        return typeSpec;
    }

    /// <summary>
    /// Gives <paramref name="rebuilt"/>, a type built in place of <paramref name="source"/>, the
    /// attributes (<c>@escaping</c> above all, which decides who owns a closure after the call), label,
    /// <c>inout</c> and <c>any</c> marks <paramref name="source"/> was spelled with.
    /// </summary>
    /// <summary>
    /// Replaces the protocol's <c>Self</c> nested in an ordinary-lane member's parameters and result
    /// with the conformer, returning the reason the member is declined when that is unsound: an
    /// argument of a non-final class conformer (whose member expects its dynamic type), or a
    /// <c>Self</c> inside a tuple or function type, which is left unrewritten.
    /// </summary>
    private static string? SubstituteNestedSelf(
        TypeDecl conformingType,
        ref List<(string label, TypeSpec typeSpec, string swiftType)> parameters,
        ref TypeSpec? returnTypeSpec)
    {
        var conformer = conformingType.SwiftTypeName.ModuleQualifiedName;
        bool argumentsAreExactlySelf = conformingType is not ClassDecl classDecl || classDecl.IsFinal;
        var substituted = new List<(string label, TypeSpec typeSpec, string swiftType)>(parameters.Count);
        foreach (var parameter in parameters)
        {
            if (!MentionsSelf(parameter.typeSpec))
            {
                substituted.Add(parameter);
                continue;
            }
            if (!argumentsAreExactlySelf)
                return "it takes Self as an argument, which on a non-final class conformer is the receiver's dynamic type, not the conformer a wrapper can name";
            var rewritten = SubstituteSelf(parameter.typeSpec, conformer);
            if (rewritten == null)
                return "it takes Self inside a tuple or function type, which its wrapper cannot name";
            substituted.Add((parameter.label, rewritten, rewritten.ToString()));
        }
        if (returnTypeSpec != null && MentionsSelf(returnTypeSpec))
        {
            var rewritten = SubstituteSelf(returnTypeSpec, conformer);
            if (rewritten == null)
                return "it returns Self inside a tuple or function type, which its wrapper cannot name";
            returnTypeSpec = rewritten;
        }
        parameters = substituted;
        return null;
    }

    private static bool MentionsSelf(TypeSpec typeSpec) => typeSpec switch
    {
        NamedTypeSpec named => named.Name == "Self" || named.GenericParameters.Any(MentionsSelf)
                               || (named.InnerType is { } inner && MentionsSelf(inner)),
        TupleTypeSpec tuple => tuple.Elements.Any(MentionsSelf),
        ClosureTypeSpec closure => MentionsSelf(closure.Arguments) || MentionsSelf(closure.ReturnType),
        _ => false,
    };

    /// <summary>
    /// <paramref name="typeSpec"/> with every <c>Self</c> reached through named types, their
    /// generic arguments and their nested segments (<c>Box&lt;Self&gt;.Nested</c>) replaced by
    /// <paramref name="conformer"/>; null when a <c>Self</c> sits in a tuple or function type.
    /// </summary>
    internal static TypeSpec? SubstituteSelf(TypeSpec typeSpec, string conformer)
    {
        if (typeSpec is not NamedTypeSpec named)
            return MentionsSelf(typeSpec) ? null : typeSpec;
        if (!MentionsSelf(named))
            return named;
        if (named.Name == "Self" && named.InnerType == null)
            return WithTypeSpecMetadataOf(named, new NamedTypeSpec(conformer));
        var arguments = new List<TypeSpec>(named.GenericParameters.Count);
        foreach (var argument in named.GenericParameters)
        {
            var rewritten = SubstituteSelf(argument, conformer);
            if (rewritten == null)
                return null;
            arguments.Add(rewritten);
        }
        var rebuilt = new NamedTypeSpec(named.Name == "Self" ? conformer : named.Name, arguments.ToArray());
        if (named.InnerType != null)
        {
            if (SubstituteSelf(named.InnerType, conformer) is not NamedTypeSpec inner)
                return null;
            rebuilt.InnerType = inner;
        }
        return WithTypeSpecMetadataOf(named, rebuilt);
    }

    private static TypeSpec WithTypeSpecMetadataOf(TypeSpec source, TypeSpec rebuilt)
    {
        rebuilt.Attributes.AddRange(source.Attributes);
        rebuilt.TypeLabel = source.TypeLabel;
        rebuilt.IsInOut = source.IsInOut;
        rebuilt.IsAny = source.IsAny;
        return rebuilt;
    }

    /// <summary>
    /// The one type the conformances of <paramref name="conformingType"/> witness
    /// <paramref name="associatedTypeName"/> with, or null when none does, they disagree, or the
    /// witness is itself an unresolved associated-type reference.
    /// </summary>
    private static TypeSpec? WitnessOnAnyConformance(
        ConformanceGraph conformanceGraph, TypeDecl conformingType, string associatedTypeName)
    {
        var conformances = conformingType switch
        {
            ClassDecl c => c.Conformances,
            StructDecl s => s.Conformances,
            _ => null,
        };
        TypeSpec? found = null;
        foreach (var conformance in conformances ?? new List<TypeConformance>())
        {
            if (!conformanceGraph.TryResolve(conformingType.SwiftTypeName.ModuleQualifiedName,
                    conformance.Protocol.ModuleQualifiedName, associatedTypeName, out var witness) || witness is null)
                continue;
            if (witness is AssociatedTypeReferenceSpec)
                return null;
            if (found != null && found.ToString() != witness.ToString())
                return null;
            found = witness;
        }
        return found;
    }

    /// <summary>
    /// Emits one <c>@available({Platform} {Version}, *)</c> line per platform for the conforming
    /// type's ancestor chain so the top-level <c>@_silgen_name</c> wrapper can reference
    /// availability-gated types and constraints. Mirrors the @_cdecl path which already runs
    /// availability through <see cref="WrapperEmitterHelpers.EmitSwiftAvailability"/>.
    /// <paramref name="extraAvailability"/> carries the @available floor of the protocol whose
    /// extension supplied the wrapper body — without it, a wrapper for an iOS-13 conforming
    /// type calling an iOS-18 protocol-extension method (e.g. RealityFoundation
    /// Entity.ChildCollection.insert(_:beforeIndex:) inherited from EntityCollection at iOS 18)
    /// would carry only the conforming type's lower floor and fail wrapper compile.
    /// </summary>
    /// <summary>
    /// Writes a Swift-convention wrapper's attributes and declaration line, and describes the
    /// wrapper from them so the binding's transition carries its facts. The wrapper takes the
    /// conforming instance as an explicit raw pointer, so it is a top-level function with no self.
    /// </summary>
    private static void WriteSilgenWrapperDeclaration(
        ModuleEmissionContext ctx,
        TypeDecl conformingType,
        IReadOnlyList<AvailabilityAnnotation>? protocolAvailability,
        ITypeDatabase typeDatabase,
        string silgenLine,
        string? mainActorLine,
        string declarationLine)
    {
        var lines = mainActorLine is null
            ? new[] { silgenLine, declarationLine }
            : new[] { silgenLine, mainActorLine, declarationLine };
        foreach (var line in lines)
            ctx.AddProtocolExtWrapperLine(line);
        ctx.RegisterSyntheticSwiftDeclaration(
            lines,
            SwiftWrapperSynthesizer.ProtocolExtension,
            PInvokeEmitHelper.ResolveWrapperLibrary(typeDatabase),
            availability: SyntheticSwiftFunction.FloorsOf(
                WrapperEmitterHelpers.MergeAvailability(memberAnnotations: protocolAvailability, parentDecl: conformingType)));
    }

    private static void EmitProtocolExtAvailabilityLines(
        TypeDecl conformingType,
        ModuleEmissionContext ctx,
        IReadOnlyList<AvailabilityAnnotation>? extraAvailability = null)
    {
        var availability = WrapperEmitterHelpers.MergeAvailability(memberAnnotations: extraAvailability, parentDecl: conformingType);
        foreach (var key in WrapperEmitterHelpers.CollectStrictestAvailabilityKeys(availability))
        {
            ctx.AddProtocolExtWrapperLine($"@available({key}, *)");
        }
    }

    /// <summary>
    /// Gives an injected member the floor of the extension member it calls, so it advertises it and
    /// its body refuses below it before the P/Invoke.
    /// </summary>
    private static void ApplyMemberFloor(MethodDecl syntheticMethod, IReadOnlyList<AvailabilityAnnotation>? memberFloor)
    {
        if (memberFloor is null)
            return;
        syntheticMethod.AvailabilityAnnotations =
            AvailabilityHelpers.WithIntroducedFloors(syntheticMethod.AvailabilityAnnotations, memberFloor)?.ToList();
    }

    /// <summary>
    /// Resolves a protocol TypeDecl from <paramref name="moduleDecl"/> by qualified name
    /// (e.g. "RealityFoundation.EntityCollection"), and failing that by its last component, which
    /// finds a protocol the ABI qualifies by another module of its umbrella, or one an interface
    /// extends unqualified. By name, a top-level protocol comes first, as Swift's lookup at file scope
    /// finds it ahead of a nested namesake. Returns null when the protocol isn't owned by this
    /// module — protocol extensions from foreign modules are out of scope here.
    /// </summary>
    private static ProtocolDecl? LookupProtocol(ModuleDecl moduleDecl, string protocolQualifiedName)
    {
        if (FindProtocol(moduleDecl.Types, p => p.SwiftTypeName.ModuleQualifiedName == protocolQualifiedName) is { } exact)
            return exact;
        var dotIdx = protocolQualifiedName.LastIndexOf('.');
        var unqualifiedName = dotIdx >= 0 ? protocolQualifiedName.Substring(dotIdx + 1) : protocolQualifiedName;
        return moduleDecl.Types.OfType<ProtocolDecl>().FirstOrDefault(p => p.Name == unqualifiedName)
            ?? FindProtocol(moduleDecl.Types, p => p.Name == unqualifiedName);
    }

    /// <summary>
    /// The floor a conformer's copy of <paramref name="extMethod"/> needs: the protocol's
    /// <c>@available</c>, plus the introduced floors of the extension member the ABI lists under the
    /// protocol that the copy calls (its own <c>@available</c>, or a floor inferred because an older OS
    /// lacks it). <paramref name="memberFloor"/> is what the injected member advertises and guards on:
    /// those floors and the floor inferred for the conformer's conformance to the protocol, which the
    /// wrapper uses to reach the member. Each is emitted only where it exceeds the conformer's own
    /// floor, so a member that ships wherever its conformer does keeps the conformer's.
    /// </summary>
    private static IReadOnlyList<AvailabilityAnnotation>? ExtensionMemberAvailability(
        ModuleDecl moduleDecl, TypeDecl conformingType, ProtocolExtensionMethodDecl extMethod, ITypeDatabase typeDatabase,
        ILogger logger, out IReadOnlyList<AvailabilityAnnotation>? memberFloor)
    {
        memberFloor = null;
        var protocol = LookupProtocol(moduleDecl, extMethod.ProtocolQualifiedName);
        if (protocol is null)
            return null;
        var reached = AvailabilityHelpers.WithIntroducedFloors(null,
            ReachedExtensionMembers(protocol, extMethod, typeDatabase, logger)
                .SelectMany(member => member.AvailabilityAnnotations ?? Enumerable.Empty<AvailabilityAnnotation>()));
        memberFloor = AvailabilityHelpers.WithIntroducedFloors(
            AvailabilityHelpers.WithIntroducedFloors(reached, protocol.AvailabilityAnnotations),
            AvailabilityHelpers.InferredConformanceFloor(conformingType, protocol.SwiftTypeName.ModuleQualifiedName));
        if (reached is not { Count: > 0 })
            return protocol.AvailabilityAnnotations;
        return protocol.AvailabilityAnnotations is { Count: > 0 } own ? own.Concat(reached).ToList() : reached;
    }

    /// <summary>
    /// The extension members the ABI lists under <paramref name="protocol"/> that
    /// <paramref name="extMethod"/> may be: same kind, name and labels and static-ness, narrowed to
    /// the one whose parameter and return types read the same when exactly one does. Overloads the
    /// types cannot tell apart all stay, so the copy takes the strictest of their floors rather than
    /// none.
    /// </summary>
    private static IEnumerable<BaseDecl> ReachedExtensionMembers(
        ProtocolDecl protocol, ProtocolExtensionMethodDecl extMethod, ITypeDatabase typeDatabase, ILogger logger)
    {
        if (extMethod.IsProperty)
        {
            return protocol.ExtensionMembers.OfType<PropertyDecl>()
                .Where(p => p.Name == extMethod.MethodName && p.IsStatic == extMethod.IsStatic);
        }
        var candidates = protocol.ExtensionMembers.OfType<MethodDecl>()
            .Where(m => !m.IsConstructor && !m.IsAccessor
                && (m.MethodType == MethodType.Static) == extMethod.IsStatic
                && AbiLabelKey(m) == extMethod.PrintedName)
            .ToList();
        if (candidates.Count <= 1 || ExtensionOverloadKey(extMethod, logger) is not { } key)
            return candidates;
        var exact = candidates.Where(m => AbiOverloadKey(m) == key).ToList();
        return exact.Count == 1 ? exact : candidates;
    }

    private static ProtocolDecl? FindProtocol(IEnumerable<TypeDecl> types, Func<ProtocolDecl, bool> matches)
    {
        foreach (var type in types)
        {
            if (type is ProtocolDecl pd && matches(pd)) return pd;
            var nested = FindProtocol(type.Types, matches);
            if (nested != null) return nested;
        }
        return null;
    }

    /// <summary>
    /// Builds a unique symbol name for the Swift wrapper function.
    /// Format: <c>{prefix}{FlatTypeName}_{methodName}[_{label1}_{label2}_...]</c>.
    /// Uses parameter labels (like Swift's PrintedName) for precise overload disambiguation.
    /// <para>
    /// Prefix is <c>SBW_</c> when the wrapper is emitted as <c>@_cdecl</c> (Cdecl P/Invoke)
    /// and <c>SBSW_</c> when it must remain <c>@_silgen_name</c> (Swift CC P/Invoke — used
    /// for generic conforming types and method-level generics where <c>@_cdecl</c> is illegal).
    /// The distinct prefix keeps the (entry-point → calling-convention) pairing self-describing
    /// for <see cref="PInvokeEmitHelper.SelectCallingConvention"/>'s audit.
    /// </para>
    /// </summary>
    /// <summary>
    /// Cross-emitter structural identity for a protocol-extension method. Pairs
    /// the originating protocol's qualified name with the full raw signature so
    /// two emitters reaching the same underlying Swift function arrive at the
    /// same key independent of the rendered C symbol — and two overloads with
    /// identical external labels but different parameter types stay distinct.
    /// <see cref="ProtocolExtensionMethodDecl.PrintedName"/> alone is label-only
    /// (e.g. <c>step(_:)</c>), so a <c>step(Bool)</c> / <c>step(Int32)</c>
    /// overload pair collapses to one key and the second overload's wrapper
    /// gets silently dropped. <see cref="ProtocolExtensionMethodDecl.RawSignature"/>
    /// preserves the parameter and return types verbatim, which is enough to
    /// disambiguate every overload the swiftinterface parser produces. Stashed
    /// on the synthetic <see cref="MethodDecl.StructuralIdentityKey"/> so a downstream
    /// <see cref="MethodWrapperEmitter"/> pass uses the same identity.
    /// </summary>
    private static string BuildSourceKey(ProtocolExtensionMethodDecl extMethod) =>
        $"{extMethod.ProtocolQualifiedName}::{extMethod.PrintedName}::{extMethod.RawSignature}";

    private static string BuildSymbolName(string flatTypeName, string methodName,
        List<(string label, TypeSpec typeSpec, string swiftType)> parameters,
        bool useCdecl = true)
    {
        var prefix = useCdecl ? "SBW_" : "SBSW_";
        var baseName = $"{prefix}{flatTypeName}_{methodName}";
        if (parameters.Count > 0)
        {
            // Use parameter labels for disambiguation (mirrors Swift's PrintedName semantics)
            var labels = string.Join("_", parameters.Select(p =>
            {
                var label = p.label == "_" ? "" : p.label;
                // Also append a short type suffix for same-label overloads
                var typeSpec = p.typeSpec;
                string typeSuffix;
                if (typeSpec is NamedTypeSpec named)
                    typeSuffix = named.Name.Substring(named.Name.LastIndexOf('.') + 1);
                else if (typeSpec is ClosureTypeSpec)
                    typeSuffix = "closure";
                else
                    typeSuffix = "";
                return string.IsNullOrEmpty(label) ? typeSuffix : $"{label}{typeSuffix}";
            }));
            baseName += $"_{labels}";
        }
        return baseName;
    }

    /// <summary>
    /// Renders a parsed argument's Swift EXTERNAL label the way a swiftinterface PrintedName
    /// does. A Swift wildcard label (<c>_</c>) reaches the emitter as the parser's synthesized
    /// <c>arg{i}</c> placeholder — that is a C# identifier, never a Swift label, so rendering it
    /// verbatim produces a key (<c>apply(arg1:context:)</c>) that can never match the
    /// swiftinterface-derived <c>apply(_:context:)</c>.
    /// </summary>
    internal static string GetExternalLabel(ArgumentDecl arg)
    {
        if (string.IsNullOrEmpty(arg.Name) || arg.Name == "_" || SwiftBuilder.IsAutoGeneratedArgName(arg.Name))
            return "_";
        return arg.Name;
    }

    /// <summary>
    /// Reconstructs a PrintedName-like key from a MethodDecl for collision checking.
    /// Format: "methodName(label1:label2:)" matching Swift's PrintedName convention, so the name and
    /// labels are Swift's own spelling: a label or name that is a C# keyword (`for`, `in`) is stored
    /// escaped on the decl and would otherwise never match the extension member's printed name.
    /// </summary>
    internal static string BuildMethodKey(MethodDecl method)
        => AbiLabelKey(method);

    /// <summary>
    /// Overload-aware variant of <see cref="BuildMethodKey"/> that pairs each label
    /// with the parameter's printed Swift type name so genuine Swift overloads sharing
    /// the same external labels (e.g. <c>step(_:Bool)</c> and <c>step(_:Int32)</c>)
    /// produce distinct keys. Used by the early collision gate in
    /// <see cref="TryInjectMethod"/>; the projected C# signature check just below
    /// stays as the authoritative "would-this-shadow-a-C#-method" arbiter.
    /// </summary>
    internal static string BuildOverloadAwareMethodKey(MethodDecl method)
    {
        if (method.CSSignature.Count <= 1)
            return $"{method.GetSwiftName()}()";

        var labelTypes = string.Join(",", method.CSSignature.Skip(1).Select(arg =>
        {
            var typeName = arg.SwiftTypeSpec?.ToString() ?? string.Empty;
            return $"{SwiftLabel(arg)}:{typeName}";
        }));
        return $"{method.GetSwiftName()}({labelTypes})";
    }

    /// <summary>
    /// Mirror of <see cref="BuildOverloadAwareMethodKey"/> for a parsed protocol-extension
    /// method's parameter list. Same key shape so the two sides can be compared in a
    /// single HashSet lookup.
    /// </summary>
    private static string BuildOverloadAwareExtensionKey(
        string methodName,
        List<(string label, TypeSpec typeSpec, string swiftType)> parameters)
    {
        if (parameters.Count == 0)
            return $"{methodName}()";

        var labelTypes = string.Join(",", parameters.Select(p =>
        {
            var label = string.IsNullOrEmpty(p.label) || p.label == "_" ? "_" : p.label;
            return $"{label}:{p.typeSpec}";
        }));
        return $"{methodName}({labelTypes})";
    }

    /// <summary>
    /// Flattens a SwiftTypeName for use in symbol names.
    /// e.g., "Module.ParentType.NestedType" → "ParentType_NestedType"
    /// </summary>
    private static string FlattenTypeName(SwiftTypeName swiftTypeName)
    {
        // Use ModuleQualifiedName but strip module prefix and replace dots with underscores
        var name = swiftTypeName.ModuleQualifiedName;
        var dotIdx = name.IndexOf('.');
        if (dotIdx >= 0)
            name = name.Substring(dotIdx + 1);
        return name.Replace(".", "_");
    }

    /// <summary>
    /// Extracts a reasonable parameter name from a Swift type string.
    /// e.g., "Module.ImageCache" → "cache", "Swift.Bool" → "enabled"
    /// </summary>
    private static string GetParamNameFromType(string swiftType)
    {
        var trimmed = swiftType.Trim();

        // Array types: [Element] or [any Module.Type] → "items"
        if (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
            return "items";

        // Closure/function types: (...) -> ... → "closure"
        if (trimmed.StartsWith("(", StringComparison.Ordinal) || trimmed.Contains("->"))
            return "closure";

        // Strip "any " prefix from existential types
        var cleaned = trimmed.StartsWith("any ", StringComparison.Ordinal) ? trimmed.Substring(4) : trimmed;

        // Strip generic parameters (e.g., "RetryStrategy<T>" → "RetryStrategy")
        var angleIdx = cleaned.IndexOf('<');
        if (angleIdx >= 0)
            cleaned = cleaned.Substring(0, angleIdx);

        var dotIdx = cleaned.LastIndexOf('.');
        var typeName = dotIdx >= 0 ? cleaned.Substring(dotIdx + 1) : cleaned;

        if (typeName == "Bool") return "enabled";
        if (typeName == "Int" || typeName == "Int32" || typeName == "Int64") return "value";
        if (typeName == "Float" || typeName == "Double" || typeName == "CGFloat") return "value";
        if (typeName == "String") return "str";

        // Lowercase first character and sanitize — strip any type-syntax chars (brackets, parens, etc.)
        string result;
        if (typeName.Length > 0)
            result = char.ToLowerInvariant(typeName[0]) + typeName.Substring(1);
        else
            return "arg";

        result = SwiftBuilder.SanitizeIdentifier(result);
        return string.IsNullOrEmpty(result) ? "arg" : result;
    }

    /// <summary>
    /// Derives a reasonable C# parameter name for a closure parameter.
    /// ClosureTypeSpec.ToString() produces the full closure type (e.g., "(Element) throws -> Bool")
    /// which can't be used as a parameter name — use closure shape to pick a standard name.
    /// </summary>
    private static string GetClosureParamName(ClosureTypeSpec closure)
    {
        if (closure.ReturnType is NamedTypeSpec retNamed && retNamed.Name == "Swift.Bool")
            return "predicate";
        if (closure.ReturnType.IsEmptyTuple)
            return "handler";
        return "transform";
    }

    /// <summary>
    /// Computes deduplicated Swift parameter names for the wrapper.
    /// Two parameters both labelled `_` whose types share a leaf name (e.g. both
    /// `Expression`) would otherwise produce identical internal names like
    /// `expression`, which swiftc rejects as "invalid redeclaration". Duplicates are
    /// suffixed with a numeric index: expression, expression2, expression3, ...
    /// </summary>
    /// <param name="parameters">The method's parameter list.</param>
    /// <param name="closureParamIndex">
    /// Index of a closure parameter that uses GetClosureParamName instead of
    /// GetParamNameFromType, or -1 if there is no closure replacement.
    /// </param>
    /// <summary>
    /// The synthetic metatype binding the generic-conformer wrapper appends for a generic param
    /// (<c>T</c> → <c>_ __tType: T.Type</c>). Centralized so the append sites and the reserved-collision
    /// set in <see cref="ComputeUniqueParamNames"/> never drift: a drift would let a user param spelled
    /// <c>__tType</c> duplicate the binding, swiftc would strip the wrapper, and the entry point would
    /// be missing at runtime.
    /// </summary>
    private static string MetatypeBindingName(string genericParamName)
        => $"__{genericParamName.ToLowerInvariant()}Type";

    /// <summary>
    /// The per-method synthetic bindings a wrapper adds beside the user parameters: the leading
    /// result buffer of a handed-off result and a metatype binding per generic parameter.
    /// </summary>
    private static List<string>? SyntheticBindings(ResultHandoff resultHandoff, IEnumerable<string>? genericParamNames)
    {
        var bindings = genericParamNames?.Select(MetatypeBindingName).ToList() ?? new List<string>();
        if (resultHandoff == ResultHandoff.ResultPointer)
            bindings.Add(ResultPointerName);
        return bindings.Count > 0 ? bindings : null;
    }

    private static List<string> ComputeUniqueParamNames(
        List<(string label, TypeSpec typeSpec, string swiftType)> parameters,
        ClosureTypeSpec? closureTypeSpec = null,
        int closureParamIndex = -1,
        IReadOnlyCollection<string>? appendedSyntheticBindings = null)
    {
        var names = new List<string>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < parameters.Count; i++)
        {
            var (label, _, swiftType) = parameters[i];
            string baseName;
            if (i == closureParamIndex && closureTypeSpec != null)
            {
                baseName = SanitizeSwiftParamName(label == "_" ? GetClosureParamName(closureTypeSpec) : label);
            }
            else
            {
                baseName = SanitizeSwiftParamName(label == "_" ? GetParamNameFromType(swiftType) : label);
            }
            if (seen.TryGetValue(baseName, out var count))
            {
                seen[baseName] = count + 1;
                names.Add($"{baseName}{count + 1}");
            }
            else
            {
                seen[baseName] = 1;
                names.Add(baseName);
            }
        }

        // Escape each user-derived binding that collides with a reserved synthetic the
        // @_cdecl wrapper injects into the same signature (self_, resultPtr, errorOut, cdecl, …)
        // or with a sibling binding. The dedup loop above only resolves user-vs-user collisions;
        // a param named or sanitized to a reserved synthetic — e.g. a `self` label → `self_`, or a
        // literal `cdecl` colliding with the injected `let cdecl` — would emit a DUPLICATE Swift
        // binding (or shadow an injected local). swiftc rejects the wrapper, it is silently stripped
        // from the dylib, and the entry point is missing at runtime (EntryPointNotFoundException).
        // This renames only the source-local binding; the external forwarding labels (RenderCallArg's
        // `label`) are computed separately and stay unchanged. The fixed injected synthetics (self_,
        // cdecl, …) are covered by ReservedSwiftWrapperParamNames inside the escape; per-method
        // synthetics added beside the user params — the generic metatype bindings (`__tType`) and a
        // handed-off result's leading buffer (`__sbwResultPtr`) — are not fixed and so are passed via
        // `appendedSyntheticBindings`. They must be unioned into each
        // param's reserved set AFTER ExcludeSelf, never before: a user param literally named `__tType`
        // is its own ExcludeSelf target, so folding the metatype name into the same set would strip it
        // and the collision would slip through. So the global set closes user-vs-fixed-synthetic, the
        // sibling set closes user-vs-user, and the appended set closes user-vs-metatype.
        var siblingBindings = new HashSet<string>(names, StringComparer.Ordinal);
        for (int i = 0; i < names.Count; i++)
        {
            var reserved = new HashSet<string>(siblingBindings, StringComparer.Ordinal);
            reserved.Remove(names[i]); // exclude self
            if (appendedSyntheticBindings != null)
            {
                foreach (var synthetic in appendedSyntheticBindings)
                    reserved.Add(synthetic); // appended synthetics are never the param's own binding
            }
            names[i] = NameProvider.EscapeReservedSwiftWrapperLabel(names[i], reserved);
        }

        return names;
    }

    /// <summary>
    /// Sanitizes a Swift parameter name to avoid keyword conflicts.
    /// </summary>
    private static string SanitizeSwiftParamName(string name)
    {
        // Avoid Swift keywords
        return name switch
        {
            "self" => "self_",
            "class" => "class_",
            "struct" => "struct_",
            "enum" => "enum_",
            "protocol" => "protocol_",
            "func" => "func_",
            "return" => "return_",
            "import" => "import_",
            "let" => "let_",
            "var" => "var_",
            "in" => "in_",
            "for" => "for_",
            "if" => "if_",
            "else" => "else_",
            "while" => "while_",
            "switch" => "switch_",
            "case" => "case_",
            "default" => "default_",
            "where" => "where_",
            "guard" => "guard_",
            "throw" => "throw_",
            "try" => "try_",
            "catch" => "catch_",
            "as" => "as_",
            "is" => "is_",
            "true" => "true_",
            "false" => "false_",
            "nil" => "nil_",
            _ => name,
        };
    }

    /// <summary>
    /// Splits a parameter list string by commas at top-level nesting depth. Delegates to the
    /// shared <see cref="SwiftTypeListText.SplitTopLevelParameters"/> implementation (Finding 49
    /// grammar consolidation), which adds the closure-arrow guard and string-literal tracking
    /// this local clone previously lacked.
    /// </summary>
    private static List<string> SplitParameters(string paramStr)
        => SwiftTypeListText.SplitTopLevelParameters(paramStr);
}
