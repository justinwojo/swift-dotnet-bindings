// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// What reverse dispatch does with a requirement Swift gives a protocol-extension default when the
/// C# implementation of the interface leaves that member to the interface's default body.
/// </summary>
internal enum DefaultedRequirementVerdict
{
    /// <summary>
    /// The Swift witness asks C# whether the member is implemented and, when it is not, runs
    /// Swift's own default through a forwarding type (<c>_SBDefault_{P}_{ordinal}</c>) that
    /// conforms to the protocol, forwards every other requirement to the conformer, and leaves this
    /// one to the extension. A default that calls another requirement therefore still reaches the
    /// C# member when C# implements that one. The default runs with <c>self</c> bound to that
    /// forwarding object, not to the object Swift holds, so a default that compares or keeps
    /// <c>self</c> by identity sees the forwarding object.
    /// </summary>
    Boxed,

    /// <summary>
    /// Swift's default cannot be reached for this member, and it returns nothing: when C# does not
    /// implement it, the witness returns without calling C#. Reported as degraded.
    /// </summary>
    VoidNoOp,

    /// <summary>
    /// Swift's default cannot be reached and the member returns a value nothing can stand in for.
    /// A C# implementation that does not implement it is refused when it is wrapped for Swift, with
    /// a managed exception, before Swift can call it. Reported as degraded.
    /// </summary>
    RefusedValue,
}

/// <summary>One defaulted requirement of a protocol and the reverse-dispatch verdict for it.</summary>
/// <param name="Ordinal">Position among the protocol's defaulted requirements (properties first,
/// then methods, in declaration order). The Swift witness and the C# implementation query agree on
/// it, so it is the whole wire contract between them.</param>
/// <param name="Reason">Why Swift's default cannot be reached; null for <see cref="DefaultedRequirementVerdict.Boxed"/>.</param>
internal sealed record DefaultedRequirement(
    int Ordinal,
    BaseDecl Member,
    DefaultedRequirementVerdict Verdict,
    string? Reason);

/// <summary>
/// The defaulted requirements of one protocol, computed identically by the Swift wrapper emitter
/// (witness prologues and forwarding types) and the C# emitters (implementation query and wrap-time
/// refusal). Everything is derived from declarations, so both sides agree without sharing state.
/// </summary>
internal sealed record ReverseDispatchDefaultsPlan(
    ProtocolDecl Protocol,
    IReadOnlyList<DefaultedRequirement> Requirements,
    string? ForwardingTypeRefusal,
    bool ForwardingTypeIsNSObject,
    IReadOnlyList<ProtocolDecl> ForwardedProtocols)
{
    public static ReverseDispatchDefaultsPlan Empty(ProtocolDecl protocol) =>
        new(protocol, Array.Empty<DefaultedRequirement>(), null, false, Array.Empty<ProtocolDecl>());

    public bool IsEmpty => Requirements.Count == 0;

    public IEnumerable<DefaultedRequirement> Boxed =>
        Requirements.Where(r => r.Verdict == DefaultedRequirementVerdict.Boxed);

    /// <summary>The requirement record for <paramref name="member"/> (reference identity), or null.</summary>
    public DefaultedRequirement? Find(BaseDecl member) =>
        Requirements.FirstOrDefault(r => ReferenceEquals(r.Member, member));
}

/// <summary>
/// Builds <see cref="ReverseDispatchDefaultsPlan"/>s. Pure: a function of the protocol, the module's
/// protocol declarations and the extension-defaults index.
/// </summary>
internal static class ReverseDispatchDefaults
{
    /// <summary>Prefix of the Swift forwarding type that runs one requirement's Swift default.</summary>
    internal const string ForwardingTypePrefix = "_SBDefault_";

    /// <summary>Foreign ancestors the forwarding type satisfies without forwarding anything.</summary>
    private static readonly HashSet<string> TransparentForeignAncestors = new(StringComparer.Ordinal)
    {
        "AnyObject", "Sendable", "Escapable", "Copyable", "SendableMetatype", "NSObjectProtocol",
    };

    public static ReverseDispatchDefaultsPlan Build(
        ProtocolDecl protocol, ITypeDatabase typeDatabase, ProtocolExtensionDefaultsIndex? index)
    {
        // A protocol with associated types or Self requirements gets no proxy (a generic proxy cannot
        // host the UnmanagedCallersOnly receivers), so nothing on the C# side could answer the query.
        if (index == null || protocol.AssociatedTypes.Count > 0 || protocol.HasSelfRequirement)
            return ReverseDispatchDefaultsPlan.Empty(protocol);

        var qualifiedName = QualifiedName(protocol);
        var layout = new VtableLayoutBuilder(typeDatabase).Build(protocol);
        var candidates = new List<(BaseDecl Member, VtableSlot Slot)>();
        foreach (var slot in layout.Slots)
        {
            // A requirement with no slot has a witness that cannot call C#; one whose closure
            // reverse dispatch cannot carry still has a default an implementation may leave out,
            // and that implementation must be refused rather than reach the witness. Generic
            // members are left out: their interface member cannot be bound to a probe delegate.
            if (!slot.Included
                && !(slot.Verdict == SlotVerdict.ExcludedNonDispatchableClosure && !IsGenericMember(slot.Member)))
                continue;
            switch (slot.Member)
            {
                case PropertyDecl property when !property.IsStatic && !property.IsObjCOptional:
                    if (index.HasPropertyDefault(qualifiedName, property.Name, requiresSetter: HasSetter(property)))
                        candidates.Add((property, slot));
                    break;
                case MethodDecl method when slot.Kind == VtableMemberKind.Method:
                    // The same key ProtocolHandler uses to emit the requirement as a default member,
                    // so the candidates are exactly the members the interface gave a throwing body.
                    if (index.HasMethodDefault(qualifiedName, ProtocolExtensionEmitter.BuildMethodKey(method)))
                        candidates.Add((method, slot));
                    break;
            }
        }
        if (candidates.Count == 0)
            return ReverseDispatchDefaultsPlan.Empty(protocol);

        // Properties precede methods in the layout already; keep that order for the ordinals.
        candidates = candidates
            .OrderBy(c => c.Member is PropertyDecl ? 0 : 1)
            .ToList();

        var forwardingRefusal = ForwardingTypeRefusal(protocol, typeDatabase, out var isNSObject, out var forwarded);
        // Keyed the way Swift spells the requirement (`for`, not the parser's escaped `_for`), which
        // is how the interface reader keys the extension members it found.
        var printedNameCounts = protocol.Methods
            .GroupBy(m => ProtocolExtensionEmitter.AbiLabelKey(m), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var requirements = new List<DefaultedRequirement>(candidates.Count);
        for (int ordinal = 0; ordinal < candidates.Count; ordinal++)
        {
            var (member, slot) = candidates[ordinal];
            // A witness that never reaches C# is the more specific reason, and it holds whatever
            // the forwarding type would do.
            var reason = (slot.Included ? forwardingRefusal : null)
                ?? MemberRefusal(member, slot, qualifiedName, index, typeDatabase, printedNameCounts);
            DefaultedRequirementVerdict verdict;
            if (reason == null)
                verdict = DefaultedRequirementVerdict.Boxed;
            else if (member is MethodDecl m && ReturnsVoid(m))
                verdict = DefaultedRequirementVerdict.VoidNoOp;
            else
                verdict = DefaultedRequirementVerdict.RefusedValue;
            requirements.Add(new DefaultedRequirement(ordinal, member, verdict, reason));
        }

        return new ReverseDispatchDefaultsPlan(protocol, requirements, forwardingRefusal, isNSObject, forwarded);
    }

    private static bool IsGenericMember(BaseDecl member) =>
        member is MethodDecl method
        && (EveryProtocolEmitter.HasMethodLevelGenericInSignature(method)
            || EveryProtocolEmitter.HasSelfTypeParamInSignature(method));

    internal static string QualifiedName(ProtocolDecl protocol) =>
        protocol.SwiftTypeName?.ModuleQualifiedName
        ?? $"{protocol.ModuleDecl?.Name ?? "Unknown"}.{protocol.Name}";

    internal static bool HasSetter(PropertyDecl property) =>
        property.Accessors.OfType<SetAccessorDecl>().Any();

    internal static bool ReturnsVoid(MethodDecl method)
    {
        var ret = method.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
        return ret == null || ret.IsEmptyTuple;
    }

    /// <summary>Swift name of the forwarding type that runs requirement <paramref name="ordinal"/>'s default.</summary>
    internal static string ForwardingTypeName(ProtocolDecl protocol, int ordinal) =>
        $"{ForwardingTypePrefix}{SanitizedName(protocol)}_{ordinal}";

    /// <summary>Swift name of the per-protocol query function global the C# proxy registers.</summary>
    internal static string QueryGlobalName(ProtocolDecl protocol) =>
        $"_sbDefaultsQuery_{SanitizedName(protocol)}";

    /// <summary>The <c>@_cdecl</c> symbol that registers the C# implementation query.</summary>
    internal static string QuerySetterSymbol(ProtocolDecl protocol) =>
        $"SBW_{SanitizedName(protocol)}_SetDefaultsQuery";

    private static string SanitizedName(ProtocolDecl protocol)
    {
        var raw = protocol.SwiftTypeName?.ModuleQualifiedName ?? protocol.Name;
        var chars = raw.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray();
        return new string(chars);
    }

    /// <summary>
    /// Why no forwarding type can be written for <paramref name="protocol"/>, or null when one can.
    /// The forwarding type conforms to the protocol alone and forwards every instance requirement of
    /// it and its module-local ancestors through an <c>any P</c> existential, so the protocol must be
    /// usable as an existential and every requirement must be an instance property or method the
    /// forwarder can spell.
    /// </summary>
    internal static string? ForwardingTypeRefusal(
        ProtocolDecl protocol, ITypeDatabase typeDatabase,
        out bool isNSObject, out IReadOnlyList<ProtocolDecl> forwardedProtocols)
    {
        isNSObject = false;
        forwardedProtocols = Array.Empty<ProtocolDecl>();
        var chain = new List<ProtocolDecl>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<ProtocolDecl>();
        queue.Enqueue(protocol);
        visited.Add(QualifiedName(protocol));
        var moduleDecl = protocol.ModuleDecl;
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            chain.Add(current);
            foreach (var inherited in current.InheritedProtocols)
            {
                var simple = inherited.NameWithoutModule;
                if (TransparentForeignAncestors.Contains(simple))
                {
                    if (simple == "NSObjectProtocol")
                        isNSObject = true;
                    continue;
                }
                var sameModule = string.IsNullOrEmpty(inherited.Module)
                    || inherited.Module == moduleDecl?.Name;
                var ancestor = sameModule
                    ? moduleDecl?.Protocols.FirstOrDefault(p => p.Name == simple)
                    : null;
                if (ancestor == null)
                    return $"it refines {inherited.Name}, which the forwarding type cannot conform to";
                if (visited.Add(QualifiedName(ancestor)))
                    queue.Enqueue(ancestor);
            }
            // An Objective-C or class root (`: NSObjectProtocol`, `: NSCoding`, a superclass
            // constraint) arrives in the generic signature, not the inherited-protocol list. Only
            // NSObjectProtocol is satisfied by an NSObject base; any other root needs conformances
            // or a superclass the forwarding type cannot supply.
            foreach (var requirement in current.ParsedGenericSignature.Requirements)
            {
                if (requirement.Kind != GenericRequirementKind.Conformance || !requirement.IsDirect)
                    continue;
                var target = requirement.TargetSimpleName;
                if (target == current.Name)
                    continue;
                if (TransparentForeignAncestors.Contains(target))
                {
                    if (target == "NSObjectProtocol")
                        isNSObject = true;
                    continue;
                }
                var local = moduleDecl?.Protocols.FirstOrDefault(p => p.Name == target);
                if (local != null)
                {
                    // The protocol itself, or an ancestor the signature spells: forward it too.
                    if (visited.Add(QualifiedName(local)))
                        queue.Enqueue(local);
                    continue;
                }
                return $"it is constrained to {requirement.Target}, which the forwarding type cannot conform to";
            }
        }

        var closureHandler = new ClosureHandler(typeDatabase);
        var forwardedSignatures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var decl in chain)
        {
            var name = decl.Name;
            if (decl.IsObjC)
                return $"{name} is an @objc protocol, whose requirements a protocol-extension default cannot witness";
            if (decl.AssociatedTypes.Count > 0 || decl.HasSelfRequirement)
                return $"{name} has associated types or Self requirements, so it has no existential to forward through";
            if (decl.Subscripts.Count > 0)
                return $"{name} declares a subscript requirement";
            if (decl.Operators.Count > 0)
                return $"{name} declares an operator requirement";
            foreach (var property in decl.Properties)
            {
                if (property.IsStatic)
                    return $"{name} declares the static requirement '{property.Name}'";
                if (property.IsObjCOptional)
                    return $"{name} declares the optional requirement '{property.Name}'";
                if (property.Accessors.Any(a => a.Method.IsAsync || a.Method.Throws))
                    return $"{name}.{property.Name} has an effectful accessor";
                if (VtableLayoutBuilder.ClassifyProperty(property, decl, closureHandler) != SlotVerdict.Included)
                    return $"{name}.{property.Name} has no reverse-dispatch slot";
                if (!forwardedSignatures.Add("var " + property.Name))
                    return $"'{property.Name}' is declared by more than one forwarded protocol";
            }
            foreach (var method in decl.Methods)
            {
                if (method.IsConstructor)
                    return $"{name} declares an initializer requirement";
                if (method.MethodType == MethodType.Static)
                    return $"{name} declares the static requirement '{method.Name}'";
                if (method.IsObjCOptional)
                    return $"{name} declares the optional requirement '{method.Name}'";
                // Every requirement carries the protocol's Self parameter in its generic signature,
                // so ask about the signature rather than the parameter list.
                if (EveryProtocolEmitter.HasMethodLevelGenericInSignature(method)
                    || EveryProtocolEmitter.HasSelfTypeParamInSignature(method))
                    return $"{name}.{method.Name} is generic";
                if (method.HasVariadicParameter)
                    return $"{name}.{method.Name} takes a variadic parameter";
                if (method.CSSignature.Skip(1).Any(a => a.IsInOut))
                    return $"{name}.{method.Name} takes an inout parameter";
                var verdict = VtableLayoutBuilder.ClassifyMethod(method, decl, closureHandler);
                if (verdict != SlotVerdict.Included)
                    return $"{name}.{method.Name} has no reverse-dispatch slot ({verdict})";
                if (method.CSSignature.Skip(1).Any(a =>
                        WrapperValidation.IsNonCopyableType(a.SwiftTypeSpec, typeDatabase, method.ModuleDecl)))
                    return $"{name}.{method.Name} takes a noncopyable parameter";
                if (!forwardedSignatures.Add("func " + VtableLayoutBuilder.GetSlotKey(method)))
                    return $"'{method.Name}' is declared by more than one forwarded protocol";
            }
        }

        forwardedProtocols = chain;
        return null;
    }

    /// <summary>
    /// Why <paramref name="member"/>'s default cannot be reached through the forwarding type even
    /// though one can be written for its protocol, or null when it can.
    /// </summary>
    private static string? MemberRefusal(
        BaseDecl member, VtableSlot slot, string qualifiedName, ProtocolExtensionDefaultsIndex index,
        ITypeDatabase typeDatabase, IReadOnlyDictionary<string, int> printedNameCounts)
    {
        if (!slot.Included)
            return "it takes or returns a closure reverse dispatch cannot carry, so its witness never reaches C#";
        if (slot.IsDispatchableClosure)
            return "its witness dispatches a closure, which the default path does not cover";
        switch (member)
        {
            case PropertyDecl property:
                if (!index.HasUnconstrainedDirectPropertyDefault(qualifiedName, property.Name, HasSetter(property)))
                    return "its default is not an unconstrained extension member of the protocol itself";
                return null;
            case MethodDecl method:
                var key = ProtocolExtensionEmitter.AbiLabelKey(method);
                if (!index.HasUnconstrainedDirectMethodDefault(qualifiedName, method, typeDatabase))
                    return "its default is not an unconstrained extension member of the protocol itself with the same parameter and return types";
                if (printedNameCounts.TryGetValue(key, out var count) && count > 1)
                    return "another requirement shares its Swift name, so the default cannot be told apart";
                if (method.IsAsync)
                    return "it is async";
                if (method.Throws)
                    return "it throws";
                return null;
            default:
                return "unsupported member kind";
        }
    }
}

/// <summary>
/// The C# declaration of a requirement emitted as a Swift extension-default interface member:
/// return (or property) type, member name, and the parameter list as declared (methods only).
/// </summary>
internal sealed record DefaultedMemberSignature(
    string TypeName,
    string Name,
    string Parameters,
    bool IsProperty,
    bool HasGetter);
