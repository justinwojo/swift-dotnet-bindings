// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Index of protocol extension default implementations (constrained and unconstrained).
/// Used by ProtocolConformanceValidator to allow conformance when concrete types rely
/// on protocol extension defaults (e.g., a protocol providing a default implementation that
/// satisfies a refined protocol's requirement, or a constrained extension
/// `extension DatabaseValueConvertible where Self: RawRepresentable,
/// Self.RawValue: DatabaseValueConvertible` providing databaseValue/fromDatabaseValue for
/// inline-conforming RawRepresentable wrappers).
///
/// Constrained extensions are indexed without evaluating the where-clause: the index is
/// consulted only for types Swift has already deemed conformers (the witness-table
/// dictionary entry exists), so the constraints are guaranteed satisfied. DIM bodies emitted
/// for any matched default just throw NotSupportedException pointing users to the concrete
/// type, so an over-broad index match is a safe fallback — not a false claim of dispatch.
/// </summary>
public class ProtocolExtensionDefaultsIndex
{
    // Key: qualified protocol name (e.g., "Module.ProtocolName")
    // Value: set of method keys in PrintedName format (e.g., "_interpolate(to:amount:spatialOutTangent:spatialInTangent:)")
    private readonly Dictionary<string, HashSet<string>> _methodDefaults = new();

    // Key: qualified protocol name, Value: set of property names that have getter defaults
    private readonly Dictionary<string, HashSet<string>> _propertyDefaults = new();

    // Key: qualified protocol name, Value: set of property names that ALSO have setter defaults
    private readonly Dictionary<string, HashSet<string>> _propertySetterDefaults = new();

    // Key: qualified protocol name, Value: set of qualified parent protocol names (transitive)
    private readonly Dictionary<string, HashSet<string>> _inheritsFrom = new();

    // Defaults a forwarding type that conforms to the protocol alone is guaranteed to pick up as
    // its witness: written in an unconstrained extension of that protocol, on an instance member.
    // Keys are "m:<PrintedName>" for methods, "g:<name>" for property getters and "s:<name>" for
    // property setters. Phantom defaults and the `Self : Q` attributions are never recorded here.
    private readonly Dictionary<string, HashSet<string>> _unconstrainedDefaults = new();

    // Every key some constrained (or static) extension member of the protocol also spells. Swift
    // may pick the constrained member over the unconstrained one, so a key in this set is not
    // reported as reachable by HasUnconstrainedDirectMethodDefault.
    private readonly Dictionary<string, HashSet<string>> _otherDefaults = new();

    // The unconstrained instance extension methods behind each "m:" key above, so a caller can
    // tell an overload that only shares the requirement's name and labels from its default.
    private readonly Dictionary<string, Dictionary<string, List<ProtocolExtensionMethodDecl>>> _unconstrainedMethods = new();

    // The extension methods recorded as defaults in _methodDefaults, by protocol and then by name and
    // labels, so a requirement is matched to a default by its parameter types as well
    // (IsExtensionDefaultFor): two requirements that share a name and labels are two requirements.
    private readonly Dictionary<string, Dictionary<string, List<ProtocolExtensionMethodDecl>>> _methodMembers = new();

    // Method keys DetectPhantomDefaults inferred: no extension member stands behind them, so they
    // are matched by name and labels.
    private readonly Dictionary<string, HashSet<string>> _phantomMethodDefaults = new();

    private readonly Dictionary<string, ProtocolDecl> _protocolsByName = new(StringComparer.Ordinal);

    private readonly Dictionary<ProtocolExtensionMethodDecl, string?> _overloadKeys = new(ReferenceEqualityComparer.Instance);

    public ProtocolExtensionDefaultsIndex(
        Dictionary<string, List<ProtocolExtensionMethodDecl>> extensionMethods,
        List<ProtocolDecl> protocols)
    {
        foreach (var protocol in protocols)
        {
            if (protocol.SwiftTypeName?.ModuleQualifiedName is { } qualified)
                _protocolsByName.TryAdd(qualified, protocol);
        }

        // Build inheritance graph from protocol declarations
        BuildInheritanceGraph(protocols);

        // Index BOTH unconstrained and constrained extension defaults.
        // Rationale: this index feeds CanFullyImplementProtocol, which decides whether a
        // concrete C# type can claim a Swift protocol conformance. When the conformance is
        // satisfied through a constrained extension (e.g.
        //   extension P where Self: Q, Self.RawValue: R { default impl }
        // ), the Swift runtime supplies the witness for any concrete type that meets the
        // where-clause — so the corresponding C# requirement must be marked as covered by
        // a default. The generated C# emits the requirement as a DIM that throws
        // NotSupportedException at the interface level, with the concrete type relying on
        // the Swift-side default. Skipping constrained extensions here makes the validator
        // reject otherwise-valid conformances that rely on a constrained extension default.
        foreach (var (qualifiedProtoName, methods) in extensionMethods)
        {
            foreach (var method in methods)
            {
                IndexDefault(qualifiedProtoName, method);
                IndexReachability(qualifiedProtoName, method);

                // `extension P where Self : Q { ... }` is how Swift supplies the witness for one
                // of Q's requirements to every type conforming to both. The member is spelled on
                // P, and P does not inherit Q, so neither the direct lookup nor the sub-protocol
                // walk can reach it from Q — keyed by the extended protocol alone, Q's
                // requirement looks unsatisfiable and is emitted as an abstract C# member that
                // no conformer relying on the default can implement. Attribute the same member
                // to each protocol a `Self : Q` constraint names, in addition to P.
                foreach (var constrainedProto in ResolveSelfConstraintProtocols(method.WhereConstraints, protocols))
                {
                    if (!string.Equals(constrainedProto, qualifiedProtoName, StringComparison.Ordinal))
                        IndexDefault(constrainedProto, method);
                }
            }
        }
    }

    /// <summary>
    /// Records one extension member as a default under <paramref name="qualifiedProtoName"/>.
    /// </summary>
    private void IndexDefault(string qualifiedProtoName, ProtocolExtensionMethodDecl method)
    {
        if (method.IsProperty)
        {
            // The property sets are keyed by name and asked only about instance requirements. A
            // static default would answer for an instance requirement of the same name (`static
            // var mode` beside `var mode`) and mark it defaulted when nothing supplies it. Method
            // defaults are matched with staticness (IsExtensionDefaultFor), so only properties
            // need this.
            if (method.IsStatic)
                return;
            if (!_propertyDefaults.TryGetValue(qualifiedProtoName, out var propSet))
            {
                propSet = new HashSet<string>();
                _propertyDefaults[qualifiedProtoName] = propSet;
            }
            propSet.Add(method.MethodName);

            if (method.HasSetter)
            {
                if (!_propertySetterDefaults.TryGetValue(qualifiedProtoName, out var setterSet))
                {
                    setterSet = new HashSet<string>();
                    _propertySetterDefaults[qualifiedProtoName] = setterSet;
                }
                setterSet.Add(method.MethodName);
            }
        }
        else
        {
            if (!_methodDefaults.TryGetValue(qualifiedProtoName, out var methodSet))
            {
                methodSet = new HashSet<string>();
                _methodDefaults[qualifiedProtoName] = methodSet;
            }
            methodSet.Add(method.PrintedName);

            if (!_methodMembers.TryGetValue(qualifiedProtoName, out var byKey))
            {
                byKey = new Dictionary<string, List<ProtocolExtensionMethodDecl>>(StringComparer.Ordinal);
                _methodMembers[qualifiedProtoName] = byKey;
            }
            if (!byKey.TryGetValue(method.PrintedName, out var members))
            {
                members = new List<ProtocolExtensionMethodDecl>();
                byKey[method.PrintedName] = members;
            }
            members.Add(method);
        }
    }

    /// <summary>
    /// Whether <paramref name="providerProto"/> supplies the default of <paramref name="requirement"/>,
    /// a requirement of <paramref name="requirementProto"/>: a phantom default of its name and labels,
    /// or an extension method that matches it by name, labels and parameter types.
    /// </summary>
    private bool ProvidesMethodDefault(string providerProto, MethodDecl requirement, string requirementProto)
    {
        var labelKey = ProtocolExtensionEmitter.BuildMethodKey(requirement);
        if (_phantomMethodDefaults.TryGetValue(providerProto, out var phantoms) && phantoms.Contains(labelKey))
            return true;
        if (!_methodMembers.TryGetValue(providerProto, out var byKey)
            || !byKey.TryGetValue(labelKey, out var members))
            return false;
        var requirementSiblings = _protocolsByName.TryGetValue(requirementProto, out var owner)
            ? owner.Methods
            : new List<MethodDecl> { requirement };
        List<string>? siblingKeys = null;
        IReadOnlyList<string> SiblingKeys() => siblingKeys ??= members.Select(OverloadKey).OfType<string>().ToList();
        return members.Any(member => ProtocolExtensionEmitter.IsExtensionDefaultFor(
            member, OverloadKey(member), SiblingKeys, requirement, requirementSiblings));
    }

    private string? OverloadKey(ProtocolExtensionMethodDecl member)
    {
        if (!_overloadKeys.TryGetValue(member, out var key))
        {
            key = ProtocolExtensionEmitter.ExtensionOverloadKey(member,
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            _overloadKeys[member] = key;
        }
        return key;
    }

    /// <summary>
    /// Records whether the member is an unconstrained instance default of
    /// <paramref name="qualifiedProtoName"/>, which a forwarding type conforming to that protocol
    /// alone inherits as its witness.
    /// </summary>
    private void IndexReachability(string qualifiedProtoName, ProtocolExtensionMethodDecl method)
    {
        var target = method.WhereConstraints.Count == 0 && !method.IsStatic
            ? _unconstrainedDefaults
            : _otherDefaults;
        if (!target.TryGetValue(qualifiedProtoName, out var keys))
        {
            keys = new HashSet<string>(StringComparer.Ordinal);
            target[qualifiedProtoName] = keys;
        }
        if (method.IsProperty)
        {
            keys.Add("g:" + method.MethodName);
            if (method.HasSetter)
                keys.Add("s:" + method.MethodName);
        }
        else
        {
            keys.Add("m:" + method.PrintedName);
            if (ReferenceEquals(target, _unconstrainedDefaults))
            {
                if (!_unconstrainedMethods.TryGetValue(qualifiedProtoName, out var byKey))
                {
                    byKey = new Dictionary<string, List<ProtocolExtensionMethodDecl>>(StringComparer.Ordinal);
                    _unconstrainedMethods[qualifiedProtoName] = byKey;
                }
                if (!byKey.TryGetValue(method.PrintedName, out var members))
                {
                    members = new List<ProtocolExtensionMethodDecl>();
                    byKey[method.PrintedName] = members;
                }
                members.Add(method);
            }
        }
    }

    /// <summary>
    /// True when <paramref name="qualifiedProtocolName"/>'s own unconstrained extension supplies an
    /// instance default for the method, and no constrained or static extension member spells the
    /// same key. Only such a default is guaranteed to be the witness a type conforming to the
    /// protocol alone gets, which is what reverse dispatch needs to run it for a C# implementer.
    /// </summary>
    public bool HasUnconstrainedDirectMethodDefault(string qualifiedProtocolName, string methodKey)
        => HasUnconstrainedDirect(qualifiedProtocolName, "m:" + methodKey);

    /// <summary>
    /// <see cref="HasUnconstrainedDirectMethodDefault(string, string)"/> for <paramref name="requirement"/>,
    /// also requiring one of those extension members to take the requirement's parameter types and
    /// return its type. An extension overload that shares only the name and labels is not the
    /// default, and a signature that does not read the same on both sides is not taken for one.
    /// </summary>
    public bool HasUnconstrainedDirectMethodDefault(string qualifiedProtocolName, MethodDecl requirement,
        ITypeDatabase typeDatabase)
    {
        var labelKey = ProtocolExtensionEmitter.AbiLabelKey(requirement);
        if (!HasUnconstrainedDirectMethodDefault(qualifiedProtocolName, labelKey)
            || !_unconstrainedMethods.TryGetValue(qualifiedProtocolName, out var byKey)
            || !byKey.TryGetValue(labelKey, out var members))
            return false;
        var requirementKey = ProtocolExtensionEmitter.AbiOverloadKey(requirement);
        return members.Any(member =>
        {
            // A member with an effect the requirement lacks cannot witness it.
            if (member.IsMutating && !requirement.IsMutating)
                return false;
            if (!requirement.Throws
                && (ProtocolExtensionEmitter.IsThrowingSignature(member.RawSignature)
                    || ProtocolExtensionEmitter.IsTypedThrowsSignature(member.RawSignature)
                    || ProtocolExtensionEmitter.IsRethrowsSignature(member.RawSignature)))
                return false;
            // A synchronous member witnesses an async requirement, so it is that requirement's
            // default with the async marker set aside.
            var key = requirement.IsAsync && !ProtocolExtensionEmitter.IsAsyncSignature(member.RawSignature)
                ? requirementKey.Replace(" async -> ", " -> ", StringComparison.Ordinal)
                : requirementKey;
            return string.Equals(
                ProtocolExtensionEmitter.ExtensionOverloadKey(member,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
                key, StringComparison.Ordinal);
        });
    }

    /// <summary>
    /// Property counterpart of <see cref="HasUnconstrainedDirectMethodDefault"/>. With
    /// <paramref name="requiresSetter"/>, the setter must be defaulted the same way.
    /// </summary>
    public bool HasUnconstrainedDirectPropertyDefault(string qualifiedProtocolName, string propertyName,
        bool requiresSetter)
        => HasUnconstrainedDirect(qualifiedProtocolName, "g:" + propertyName)
           && (!requiresSetter || HasUnconstrainedDirect(qualifiedProtocolName, "s:" + propertyName));

    private bool HasUnconstrainedDirect(string qualifiedProtocolName, string key)
        => _unconstrainedDefaults.TryGetValue(qualifiedProtocolName, out var keys) && keys.Contains(key)
           && !(_otherDefaults.TryGetValue(qualifiedProtocolName, out var other) && other.Contains(key));

    /// <summary>
    /// Yields the qualified names of the protocols named by `Self : Q` constraints on an
    /// extension, which are the protocols whose requirements the extension's members can be
    /// witnessing.
    /// <para/>
    /// Only a constraint on `Self` itself attributes: `Self.RawValue : Q` constrains an
    /// associated type and `Self == C` is a same-type constraint, neither of which makes the
    /// member a witness for a requirement of anything. A name that cannot be resolved to a
    /// declared protocol (`Self : AnyObject`, or a class in a composition) is skipped rather
    /// than invented as a key.
    /// </summary>
    private static IEnumerable<string> ResolveSelfConstraintProtocols(
        IEnumerable<string> whereConstraints, List<ProtocolDecl> protocols)
    {
        foreach (var constraint in whereConstraints)
        {
            var colonIdx = constraint.IndexOf(':');
            if (colonIdx < 0)
                continue;
            if (!string.Equals(constraint.Substring(0, colonIdx).Trim(), "Self", StringComparison.Ordinal))
                continue;

            // A composition (`Self : First & Second`) constrains Self to every member.
            foreach (var part in constraint.Substring(colonIdx + 1).Split('&'))
            {
                var name = part.Trim();
                if (name.Length == 0)
                    continue;

                // Already module-qualified — that is the key shape requirements are looked up by.
                if (name.Contains('.'))
                {
                    yield return name;
                    continue;
                }

                var declared = protocols.FirstOrDefault(p => p.Name == name);
                if (declared != null)
                    yield return declared.SwiftTypeName?.ModuleQualifiedName ?? name;
            }
        }
    }

    /// <summary>
    /// Checks if a method requirement has an extension default, either directly on the protocol
    /// or from a sub-protocol that inherits from it.
    /// </summary>
    /// <param name="qualifiedProtocolName">Module-qualified protocol name (e.g., "Module.AnyInterpolatable")</param>
    /// <param name="methodKey">Method key in PrintedName format (e.g., "_interpolate(to:amount:spatialOutTangent:spatialInTangent:)")</param>
    public bool HasMethodDefault(string qualifiedProtocolName, string methodKey)
    {
        // Direct: protocol itself has the default
        if (_methodDefaults.TryGetValue(qualifiedProtocolName, out var directSet) &&
            directSet.Contains(methodKey))
            return true;

        // Sub-protocol: a child protocol provides the default for a parent's requirement
        foreach (var (providerProto, methodSet) in _methodDefaults)
        {
            if (providerProto == qualifiedProtocolName)
                continue;
            if (methodSet.Contains(methodKey) && InheritsFrom(providerProto, qualifiedProtocolName))
                return true;
        }

        return false;
    }

    /// <summary>
    /// <see cref="HasMethodDefault(string, string)"/> for <paramref name="requirement"/>, matched by its
    /// parameter types as well as its name and labels: a default written for one of two requirements
    /// that share a name and labels is not the other's.
    /// </summary>
    public bool HasMethodDefault(string qualifiedProtocolName, MethodDecl requirement)
    {
        if (ProvidesMethodDefault(qualifiedProtocolName, requirement, qualifiedProtocolName))
            return true;
        foreach (var providerProto in _methodMembers.Keys.Concat(_phantomMethodDefaults.Keys).Distinct(StringComparer.Ordinal))
        {
            if (providerProto != qualifiedProtocolName
                && InheritsFrom(providerProto, qualifiedProtocolName)
                && ProvidesMethodDefault(providerProto, requirement, qualifiedProtocolName))
                return true;
        }
        return false;
    }

    /// <summary>
    /// <see cref="HasMethodDefault(string, string, HashSet{string})"/> for <paramref name="requirement"/>,
    /// matched by its parameter types as well as its name and labels.
    /// </summary>
    public bool HasMethodDefault(string qualifiedProtocolName, MethodDecl requirement, HashSet<string> concreteConformances)
    {
        if (ProvidesMethodDefault(qualifiedProtocolName, requirement, qualifiedProtocolName))
            return true;
        foreach (var providerProto in _methodMembers.Keys.Concat(_phantomMethodDefaults.Keys).Distinct(StringComparer.Ordinal))
        {
            if (providerProto != qualifiedProtocolName
                && concreteConformances.Contains(providerProto)
                && InheritsFrom(providerProto, qualifiedProtocolName)
                && ProvidesMethodDefault(providerProto, requirement, qualifiedProtocolName))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Checks if a method requirement has an extension default, considering the concrete type's
    /// actual conformances. The sub-protocol providing the default must be one that the concrete
    /// type actually conforms to.
    /// </summary>
    public bool HasMethodDefault(string qualifiedProtocolName, string methodKey, HashSet<string> concreteConformances)
    {
        // Direct: protocol itself has the default
        if (_methodDefaults.TryGetValue(qualifiedProtocolName, out var directSet) &&
            directSet.Contains(methodKey))
            return true;

        // Sub-protocol: provider must be in concreteConformances
        foreach (var (providerProto, methodSet) in _methodDefaults)
        {
            if (providerProto == qualifiedProtocolName)
                continue;
            if (methodSet.Contains(methodKey) &&
                concreteConformances.Contains(providerProto) &&
                InheritsFrom(providerProto, qualifiedProtocolName))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Checks if a property requirement has an extension default, considering the concrete type's
    /// actual conformances and accessor contract (getter/setter).
    /// </summary>
    /// <param name="requiresSetter">Whether the protocol requirement includes a setter.</param>
    public bool HasPropertyDefault(string qualifiedProtocolName, string propertyName,
        HashSet<string> concreteConformances, bool requiresSetter = false)
    {
        // Direct: protocol itself has the default
        if (_propertyDefaults.TryGetValue(qualifiedProtocolName, out var directSet) &&
            directSet.Contains(propertyName))
        {
            if (requiresSetter && !HasSetterDefault(qualifiedProtocolName, propertyName))
                return false;
            return true;
        }

        // Sub-protocol: provider must be in concreteConformances
        foreach (var (providerProto, propSet) in _propertyDefaults)
        {
            if (providerProto == qualifiedProtocolName)
                continue;
            if (propSet.Contains(propertyName) &&
                concreteConformances.Contains(providerProto) &&
                InheritsFrom(providerProto, qualifiedProtocolName))
            {
                if (requiresSetter && !HasSetterDefault(providerProto, propertyName))
                    continue;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Checks if a property extension default includes a setter.
    /// </summary>
    private bool HasSetterDefault(string qualifiedProtocolName, string propertyName)
    {
        return _propertySetterDefaults.TryGetValue(qualifiedProtocolName, out var setterSet) &&
               setterSet.Contains(propertyName);
    }

    /// <summary>
    /// Checks if a method requirement has a DIRECT extension default on this protocol only.
    /// Does NOT check sub-protocols. Used by ProtocolHandler for DIM emission — a sub-protocol
    /// default should not turn a parent protocol's requirement into a DIM for all implementers.
    /// </summary>
    public bool HasDirectMethodDefault(string qualifiedProtocolName, string methodKey)
    {
        return _methodDefaults.TryGetValue(qualifiedProtocolName, out var directSet) &&
               directSet.Contains(methodKey);
    }

    /// <summary>
    /// Checks if a property requirement has an extension default on this protocol or a sub-protocol.
    /// Used by ProtocolHandler for DIM emission — both direct and inherited defaults become DIMs.
    /// </summary>
    /// <param name="requiresSetter">When true, the default must include a setter to match.</param>
    public bool HasPropertyDefault(string qualifiedProtocolName, string propertyName,
        bool requiresSetter = false)
    {
        // Direct: protocol itself has the default
        if (_propertyDefaults.TryGetValue(qualifiedProtocolName, out var directSet) &&
            directSet.Contains(propertyName))
        {
            if (requiresSetter && !HasSetterDefault(qualifiedProtocolName, propertyName))
                return false;
            return true;
        }

        // Sub-protocol: a child protocol provides the default for a parent's requirement
        foreach (var (providerProto, propSet) in _propertyDefaults)
        {
            if (providerProto == qualifiedProtocolName)
                continue;
            if (propSet.Contains(propertyName) && InheritsFrom(providerProto, qualifiedProtocolName))
            {
                if (requiresSetter && !HasSetterDefault(providerProto, propertyName))
                    continue;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Checks if a property requirement has a DIRECT extension default on this protocol only.
    /// Does NOT check sub-protocols.
    /// </summary>
    /// <param name="requiresSetter">When true, the default must include a setter to match.</param>
    public bool HasDirectPropertyDefault(string qualifiedProtocolName, string propertyName,
        bool requiresSetter = false)
    {
        if (!_propertyDefaults.TryGetValue(qualifiedProtocolName, out var directSet) ||
            !directSet.Contains(propertyName))
            return false;

        if (requiresSetter && !HasSetterDefault(qualifiedProtocolName, propertyName))
            return false;

        return true;
    }

    /// <summary>
    /// Checks if protocol Q inherits from protocol P (transitively).
    /// </summary>
    private bool InheritsFrom(string childProto, string parentProto)
    {
        return _inheritsFrom.TryGetValue(childProto, out var ancestors) &&
               ancestors.Contains(parentProto);
    }

    /// <summary>
    /// Detects "phantom defaults" — required protocol members that no conforming type in the module
    /// can implement in C#. A member is a phantom default when either:
    /// (a) No conforming type has the member at all (satisfied by an invisible PAT extension), or
    /// (b) All conforming types have the member but none can emit it (e.g., AnyType fallback).
    ///
    /// For example, a protocol's AnyValueProvider requires typeErasedStorage, but a concrete conformer
    /// doesn't have it in its ABI JSON — it's provided by a constrained extension on the
    /// ValueProvider PAT. Since PAT extensions are filtered during index construction, these
    /// defaults are invisible.
    ///
    /// By scanning all conforming types, we infer that a member with no usable implementations
    /// must have an invisible default. We add these as "phantom defaults" so the ProtocolHandler
    /// emits them as DIMs and the ProtocolConformanceValidator accepts the conformance.
    /// </summary>
    /// <param name="moduleDecl">The module declaration containing all types and protocols.</param>
    /// <param name="typeDatabase">Optional type database for checking property emittability.
    /// When null, only checks for missing members (not unemittable ones).</param>
    public void DetectPhantomDefaults(ModuleDecl moduleDecl, ITypeDatabase? typeDatabase = null)
    {
        foreach (var protocolDecl in moduleDecl.Protocols)
        {
            var protoQualifiedName = protocolDecl.SwiftTypeName?.ModuleQualifiedName
                                   ?? $"{moduleDecl.Name}.{protocolDecl.Name}";

            // Get all types in the module that conform to this protocol
            var conformingTypes = new List<TypeDecl>();
            foreach (var type in moduleDecl.Types)
            {
                IEnumerable<TypeConformance> conformances = type switch
                {
                    ClassDecl cd => cd.Conformances,
                    StructDecl sd => sd.Conformances,
                    EnumDecl ed => ed.Conformances,
                    _ => Enumerable.Empty<TypeConformance>()
                };
                if (conformances.Any(c => c.Protocol.Name == protocolDecl.Name ||
                    c.Protocol.ModuleQualifiedName == protoQualifiedName))
                {
                    conformingTypes.Add(type);
                }
            }

            // No conforming types → nothing to infer
            if (conformingTypes.Count == 0)
                continue;

            // Check each required non-static property
            foreach (var property in protocolDecl.Properties)
            {
                if (property.IsStatic) continue;

                // Skip if already known as an extension default
                if (_propertyDefaults.TryGetValue(protoQualifiedName, out var existingProps) &&
                    existingProps.Contains(property.Name))
                    continue;

                // Check if ANY conforming type has this property AND can emit it
                bool anyTypeCanEmitProperty = false;
                foreach (var type in conformingTypes)
                {
                    var properties = type switch
                    {
                        ClassDecl cd => cd.Properties,
                        StructDecl sd => sd.Properties,
                        EnumDecl ed => ed.Properties,
                        _ => Enumerable.Empty<PropertyDecl>()
                    };
                    var matchingProp = properties.FirstOrDefault(p => p.Name == property.Name && !p.IsStatic);
                    // A class can witness the requirement with a property it inherits from a
                    // same-module ancestor. That is a real implementation, not an invisible
                    // default: the conformer's C# class reaches it through the inherited member,
                    // or through InheritedRequirementForwarding when the ancestor renamed it.
                    if (matchingProp == null && type is ClassDecl conformingClass
                        && InheritedRequirementForwarding.FindInheritedWitness(conformingClass, property.Name) is { } inherited
                        && !TypeSkipConditions.ClassAncestorWillBeSkipped(inherited.Ancestor))
                        matchingProp = inherited.Witness;
                    if (matchingProp == null) continue;

                    // If we have a type database, also check emittability
                    if (typeDatabase != null)
                    {
                        var skipReason = MemberEmissionValidator.CanEmitProperty(
                            matchingProp, typeDatabase, out _, out _);
                        if (skipReason != null) continue; // Property exists but can't be emitted
                    }

                    anyTypeCanEmitProperty = true;
                    break;
                }

                if (!anyTypeCanEmitProperty)
                {
                    // Phantom default: no conforming type can provide this property in C#
                    if (!_propertyDefaults.TryGetValue(protoQualifiedName, out var propSet))
                    {
                        propSet = new HashSet<string>();
                        _propertyDefaults[protoQualifiedName] = propSet;
                    }
                    propSet.Add(property.Name);

                    // If the protocol property has a setter, also add to setter defaults
                    bool hasSetter = property.Accessors.OfType<SetAccessorDecl>().Any();
                    if (hasSetter)
                    {
                        if (!_propertySetterDefaults.TryGetValue(protoQualifiedName, out var setterSet))
                        {
                            setterSet = new HashSet<string>();
                            _propertySetterDefaults[protoQualifiedName] = setterSet;
                        }
                        setterSet.Add(property.Name);
                    }
                }
            }

            // Check each required non-static, non-constructor method
            foreach (var method in protocolDecl.Methods)
            {
                if (method.IsConstructor || method.MethodType == MethodType.Static)
                    continue;

                var methodKey = BuildMethodKey(method);

                // Skip if already known as an extension default of this requirement
                if (ProvidesMethodDefault(protoQualifiedName, method, protoQualifiedName))
                    continue;

                // Check if ANY conforming type has this method
                bool anyTypeHasMethod = false;
                foreach (var type in conformingTypes)
                {
                    var methods = type switch
                    {
                        ClassDecl cd => cd.Methods,
                        StructDecl sd => sd.Methods,
                        EnumDecl ed => ed.Methods,
                        _ => Enumerable.Empty<MethodDecl>()
                    };
                    if (methods.Any(m => m.Name == method.Name && !m.IsConstructor &&
                        m.MethodType != MethodType.Static))
                    {
                        anyTypeHasMethod = true;
                        break;
                    }
                }

                if (!anyTypeHasMethod)
                {
                    // Phantom default: no conforming type has this method
                    if (!_methodDefaults.TryGetValue(protoQualifiedName, out var methodSet))
                    {
                        methodSet = new HashSet<string>();
                        _methodDefaults[protoQualifiedName] = methodSet;
                    }
                    methodSet.Add(methodKey);
                    if (!_phantomMethodDefaults.TryGetValue(protoQualifiedName, out var phantomSet))
                    {
                        phantomSet = new HashSet<string>(StringComparer.Ordinal);
                        _phantomMethodDefaults[protoQualifiedName] = phantomSet;
                    }
                    phantomSet.Add(methodKey);
                }
            }
        }
    }

    /// <summary>
    /// Builds a method key from a MethodDecl for phantom default detection. Delegates to the
    /// single key builder so the phantom-detection view and the lookup view cannot drift.
    /// </summary>
    private static string BuildMethodKey(MethodDecl method)
        => ProtocolExtensionEmitter.BuildMethodKey(method);

    /// <summary>
    /// Builds the transitive inheritance graph from protocol declarations.
    /// </summary>
    private void BuildInheritanceGraph(List<ProtocolDecl> protocols)
    {
        // Build direct parent map first
        var directParents = new Dictionary<string, HashSet<string>>();
        foreach (var protocol in protocols)
        {
            var qualifiedName = protocol.SwiftTypeName?.ModuleQualifiedName
                              ?? $"{protocol.ModuleDecl?.Name ?? "Unknown"}.{protocol.Name}";
            var parents = new HashSet<string>();
            var protoModule = protocol.ModuleDecl?.Name;
            foreach (var inherited in protocol.InheritedProtocols)
            {
                // Must match ProtocolHandler.GetInheritedInterfaceList filters:

                // Skip AnyObject — class-bound constraint, not a real interface
                if (inherited.Name is "Swift.AnyObject" or "AnyObject")
                    continue;

                // Skip marker protocols that have no C# representation
                if (inherited.NameWithoutModule is "Sendable" or "Escapable" or "Copyable" or "SendableMetatype")
                    continue;

                // Skip cross-module protocols
                var inheritedModule = inherited.Module;
                if (!string.IsNullOrEmpty(inheritedModule) && !string.IsNullOrEmpty(protoModule) &&
                    inheritedModule != protoModule)
                    continue;

                // Use module-qualified name when available for consistent graph lookups
                var inheritedQualifiedName = inherited.HasModule()
                    ? inherited.Name
                    : $"{protocol.ModuleDecl?.Name ?? "Unknown"}.{inherited.Name}";
                parents.Add(inheritedQualifiedName);
            }
            if (parents.Count > 0)
                directParents[qualifiedName] = parents;
        }

        // Compute transitive closure
        foreach (var (proto, parents) in directParents)
        {
            var allAncestors = new HashSet<string>();
            var queue = new Queue<string>(parents);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (!allAncestors.Add(current))
                    continue;
                if (directParents.TryGetValue(current, out var grandparents))
                {
                    foreach (var gp in grandparents)
                        queue.Enqueue(gp);
                }
            }
            _inheritsFrom[proto] = allAncestors;
        }
    }
}
