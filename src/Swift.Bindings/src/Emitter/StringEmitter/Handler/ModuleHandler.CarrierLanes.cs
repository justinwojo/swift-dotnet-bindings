// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration
{
    public partial class ModuleHandler
    {
        /// <summary>
        /// Assigns every carrier-conforming protocol (local and cross-module parent) a carrier lane.
        /// Lane 0 is <c>EveryProtocol</c>; lane k is <c>EveryProtocol{k+1}</c>, a class of the same
        /// shape with its own factory symbols. One class cannot witness two requirements that share a
        /// name in different shapes (<c>var label</c> beside <c>func label()</c>, or one property name
        /// with two types), so protocols that would clash are put on different carriers instead of
        /// being dropped.
        ///
        /// <para>Protocols linked by refinement or composition form one component and always share a
        /// lane: a refining protocol's conformance needs its parents' witnesses on the same class.
        /// Components are placed greedily, in declaration order, on the first lane where they clash
        /// with nothing already there, so a module without clashes keeps every protocol on lane 0.
        /// A component that clashes within itself (a protocol refining both sides) is placed like any
        /// other; the per-lane conflict scan (<see cref="DropCarrierMemberConflicts"/>) then drops and
        /// reports it as before. A component holding a class-bound protocol stays on lane 0: such
        /// protocols may route to the Objective-C or Entity-rooted carriers, which have no lanes.</para>
        /// </summary>
        internal static Dictionary<ProtocolDecl, int> AssignCarrierLanes(
            IReadOnlyList<ProtocolDecl> suitableProtocols,
            IReadOnlyList<ProtocolDecl> crossModuleParents,
            IReadOnlyList<ProtocolDecl> moduleProtocols,
            ITypeDatabase typeDatabase)
        {
            var conformers = suitableProtocols.Concat(crossModuleParents).ToList();
            var lanes = new Dictionary<ProtocolDecl, int>(ReferenceEqualityComparer.Instance);
            if (conformers.Count == 0)
                return lanes;

            // Union-find over the conformers plus every module protocol, so two conformers linked
            // only through a protocol that is not itself a conformer still share a component.
            var nodes = conformers.Concat(moduleProtocols.Where(p => !conformers.Contains(p, ReferenceEqualityComparer.Instance))).ToList();
            var index = new Dictionary<ProtocolDecl, int>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < nodes.Count; i++)
                index[nodes[i]] = i;
            var parent = Enumerable.Range(0, nodes.Count).ToArray();
            int Find(int x)
            {
                while (parent[x] != x)
                    x = parent[x] = parent[parent[x]];
                return x;
            }
            void Union(int a, int b) => parent[Find(a)] = Find(b);

            foreach (var node in nodes)
            {
                foreach (var inheritedName in CarrierLaneParentNames(node))
                {
                    foreach (var target in ResolveCarrierLaneParents(inheritedName, nodes))
                        Union(index[node], index[target]);
                }
            }

            // Components in the order their first conformer is declared.
            var components = new List<List<ProtocolDecl>>();
            var componentOfRoot = new Dictionary<int, List<ProtocolDecl>>();
            foreach (var p in conformers)
            {
                var root = Find(index[p]);
                if (!componentOfRoot.TryGetValue(root, out var component))
                {
                    component = new List<ProtocolDecl>();
                    componentOfRoot[root] = component;
                    components.Add(component);
                }
                component.Add(p);
            }

            var laneMembers = new List<CarrierLaneMembers>();
            bool IsPinned(List<ProtocolDecl> component) => component.Any(p =>
                EveryProtocolEmitter.IsClassBoundProtocol(p, moduleProtocols)
                || EveryProtocolEmitter.HasClassSuperclassRequirement(p, typeDatabase, moduleProtocols));

            void Place(List<ProtocolDecl> component, int lane)
            {
                while (laneMembers.Count <= lane)
                    laneMembers.Add(new CarrierLaneMembers());
                foreach (var p in component)
                {
                    laneMembers[lane].Add(p);
                    lanes[p] = lane;
                }
            }

            foreach (var component in components.Where(IsPinned))
                Place(component, 0);
            foreach (var component in components.Where(c => !IsPinned(c)))
            {
                var members = new CarrierLaneMembers();
                foreach (var p in component)
                    members.Add(p);
                var lane = 0;
                while (lane < laneMembers.Count && laneMembers[lane].ClashesWith(members))
                    lane++;
                Place(component, lane);
            }
            return lanes;
        }

        // A protocol's parents: its inherited protocols, or, when the ABI left that list empty, the
        // conformance targets its generic signature places on Self itself. A constraint on one of its
        // associated types (`associatedtype A: Gauge`) is not a refinement and joins nothing.
        private static IEnumerable<string> CarrierLaneParentNames(ProtocolDecl protocolDecl)
        {
            if (protocolDecl.InheritedProtocols.Count > 0)
                return protocolDecl.InheritedProtocols.Select(p => p.Name);
            return protocolDecl.ParsedGenericSignature.Requirements
                .Where(r => r.Kind == GenericRequirementKind.Conformance && r.IsDirect)
                .Select(r => r.Target);
        }

        // The nodes an inherited-protocol reference may name: the exact module-qualified match when
        // there is one, otherwise every node with that simple name in the reference's module, or of
        // no known module (merging too much only keeps protocols together, which is the old
        // single-carrier behaviour).
        private static IEnumerable<ProtocolDecl> ResolveCarrierLaneParents(string inheritedName, IReadOnlyList<ProtocolDecl> nodes)
        {
            var exact = nodes.Where(n =>
                string.Equals(ModuleEmissionContext.ProtocolKey(n), inheritedName, StringComparison.Ordinal)
                || string.Equals(n.ModuleDecl?.Name is { Length: > 0 } m ? $"{m}.{n.Name}" : n.Name, inheritedName, StringComparison.Ordinal))
                .ToList();
            if (exact.Count > 0)
                return exact;
            var lastDot = inheritedName.LastIndexOf('.');
            var simple = lastDot >= 0 ? inheritedName[(lastDot + 1)..] : inheritedName;
            // A qualified reference never names a node of another known module (`Swift.Error` is not
            // a local `Error`).
            var firstDot = inheritedName.IndexOf('.');
            var module = firstDot >= 0 ? inheritedName[..firstDot] : null;
            return nodes.Where(n => string.Equals(n.Name, simple, StringComparison.Ordinal)
                && (module == null || CarrierLaneModuleOf(n) is not { } nodeModule || nodeModule == module));
        }

        private static string? CarrierLaneModuleOf(ProtocolDecl protocolDecl)
        {
            var module = protocolDecl.SwiftTypeName?.Module;
            if (string.IsNullOrEmpty(module))
                module = protocolDecl.ModuleDecl?.Name;
            return string.IsNullOrEmpty(module) ? null : module;
        }

        /// <summary>
        /// The requirement shapes a carrier lane already witnesses, for the clash test of
        /// <see cref="AssignCarrierLanes"/>: instance property requirements by name and type, and
        /// zero-parameter instance methods by name (the ones a same-named property redeclares).
        /// Mirrors the member filters of <see cref="DropCarrierMemberConflicts"/>.
        /// </summary>
        private sealed class CarrierLaneMembers
        {
            private readonly Dictionary<string, HashSet<string>> _propertyTypes = new(StringComparer.Ordinal);
            private readonly HashSet<string> _zeroArgumentMethods = new(StringComparer.Ordinal);

            public void Add(ProtocolDecl protocolDecl)
            {
                foreach (var prop in protocolDecl.Properties)
                {
                    if (prop.IsStatic || prop.IsObjCOptional || !prop.IsProtocolRequirement)
                        continue;
                    if (!_propertyTypes.TryGetValue(prop.Name, out var types))
                        _propertyTypes[prop.Name] = types = new HashSet<string>(StringComparer.Ordinal);
                    types.Add(prop.SwiftTypeSpec.ToString());
                }
                foreach (var m in protocolDecl.Methods)
                {
                    if (m.IsConstructor || m.MethodType == MethodType.Static || m.IsObjCOptional || m.CSSignature.Count != 1)
                        continue;
                    _zeroArgumentMethods.Add(m.Name);
                }
            }

            public bool ClashesWith(CarrierLaneMembers other)
            {
                foreach (var (name, types) in other._propertyTypes)
                {
                    if (_zeroArgumentMethods.Contains(name))
                        return true;
                    if (_propertyTypes.TryGetValue(name, out var mine) && (mine.Count > 1 || types.Count > 1 || !mine.SetEquals(types)))
                        return true;
                }
                foreach (var name in other._zeroArgumentMethods)
                {
                    if (_propertyTypes.ContainsKey(name))
                        return true;
                }
                return false;
            }
        }

        /// <summary>
        /// The conflict scan of one carrier lane: drops the protocols whose requirements the lane's
        /// carrier class cannot witness together (one property name with two types, or a property
        /// beside a same-named zero-parameter method), and adds the conflicting names to the sinks
        /// the dropped-candidacy classification reads.
        /// </summary>
        private static (List<ProtocolDecl> Suitable, List<ProtocolDecl> Parents) DropCarrierMemberConflicts(
            List<ProtocolDecl> suitableProtocols,
            List<ProtocolDecl> crossModuleParents,
            ModuleDecl moduleDecl,
            HashSet<string> conflictingPropertyNamesSink,
            HashSet<string> methodNamesCollidingWithPropertiesSink)
        {
            // Global dedup of EveryProtocol stubs is keyed by property name, so two protocols
            // that each require a property with the SAME name but DIFFERENT types produce one
            // successful conformance and one whose required member gets skipped (breaking the
            // extension with "type 'EveryProtocol' does not conform"). Pre-scan to find such
            // conflicting names and drop every protocol that participates, so the remaining
            // conformances compile cleanly. Example: MusicKit.LibraryAlbumFilter.artistName is
            // `String` while MusicKit.LibraryMusicVideoFilter.artistName is `String?`.
            // Only protocol *requirements* contribute witnesses to EveryProtocol's conformance —
            // default implementations from same-protocol extensions are extension methods on the
            // existential, not witness-table entries. Including them in the conflict scan turned
            // RealityFoundation umbrella-prefixed protocols (e.g. RealityKit.Material's
            // `name: String?` extension default) into false positives that dropped the canonical
            // BlendTreeNode/AnimationDefinition/MaterialFunction protocols whose `name: String`
            // is genuinely required.
            //
            // Scans the union of local protocols + cross-module parents — both contribute
            // EveryProtocol conformances and must agree on the property type or both get
            // dropped from their respective lists.
            var propertyTypeCounts = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var p in suitableProtocols.Concat(crossModuleParents))
            {
                foreach (var prop in p.Properties)
                {
                    if (prop.IsStatic || prop.IsObjCOptional || !prop.IsProtocolRequirement)
                        continue;
                    if (!propertyTypeCounts.TryGetValue(prop.Name, out var types))
                    {
                        types = new HashSet<string>(StringComparer.Ordinal);
                        propertyTypeCounts[prop.Name] = types;
                    }
                    types.Add(prop.SwiftTypeSpec.ToString());
                }
            }
            var conflictingPropertyNames = propertyTypeCounts
                .Where(kvp => kvp.Value.Count > 1)
                .Select(kvp => kvp.Key)
                .ToHashSet(StringComparer.Ordinal);
            if (conflictingPropertyNames.Count > 0)
            {
                bool ContributesConflict(ProtocolDecl p) => p.Properties.Any(prop =>
                    !prop.IsStatic && !prop.IsObjCOptional && prop.IsProtocolRequirement &&
                    conflictingPropertyNames.Contains(prop.Name));
                // Drop conflicting locals first. This typically resolves the union conflict
                // (one side gone), so cross-module parents stay intact — any other local
                // protocol that inherits from a parent keeps its inherited witness body.
                suitableProtocols = suitableProtocols.Where(p => !ContributesConflict(p)).ToList();
                // Residual conflicts after the local-drop pass mean two or more cross-module
                // parents collide with each other (different dependency modules contributing
                // the same property name with different types). Drop those parents too — any
                // local protocol that inherited from them will fail conformance at swiftc
                // time and be removed by the strip-salvage path, same as before this gate
                // existed for the local case.
                var postLocalTypes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                foreach (var p in suitableProtocols.Concat(crossModuleParents))
                {
                    foreach (var prop in p.Properties)
                    {
                        if (prop.IsStatic || prop.IsObjCOptional || !prop.IsProtocolRequirement)
                            continue;
                        if (!postLocalTypes.TryGetValue(prop.Name, out var types))
                        {
                            types = new HashSet<string>(StringComparer.Ordinal);
                            postLocalTypes[prop.Name] = types;
                        }
                        types.Add(prop.SwiftTypeSpec.ToString());
                    }
                }
                var residualConflictNames = postLocalTypes
                    .Where(kvp => kvp.Value.Count > 1)
                    .Select(kvp => kvp.Key)
                    .ToHashSet(StringComparer.Ordinal);
                if (residualConflictNames.Count > 0)
                {
                    bool ContributesResidual(ProtocolDecl p) => p.Properties.Any(prop =>
                        !prop.IsStatic && !prop.IsObjCOptional && prop.IsProtocolRequirement &&
                        residualConflictNames.Contains(prop.Name));
                    var droppedParents = crossModuleParents.Where(ContributesResidual).ToList();
                    crossModuleParents = crossModuleParents.Where(p => !ContributesResidual(p)).ToList();
                    if (droppedParents.Count > 0)
                    {
                        // Cascade-drop any local whose inheritance chain reaches a dropped parent.
                        // Without this, the local's `extension EveryProtocol: L` would emit but the
                        // parent body it depends on for the inherited witness would not — leaving
                        // strip-salvage to clean up the wrapper, which can leave the C# proxy and
                        // P/Invoke surface out of sync with the stripped Swift.
                        var droppedParentKeys = droppedParents
                            .Select(p => $"{p.ModuleDecl?.Name}.{p.Name}")
                            .ToHashSet(StringComparer.Ordinal);
                        suitableProtocols = suitableProtocols
                            .Where(local => !TransitivelyInheritsCrossModuleParent(local, moduleDecl, droppedParentKeys))
                            .ToList();
                    }
                }
            }

            // Accessor-set conflict is no longer resolved by dropping protocols. Instead the
            // emitter computes a property-emission-ownership map below (over the union of
            // local + cross-module-parent protocols) — the protocol with the fattest accessor
            // set owns the body, siblings emit empty extensions, and Swift's cross-extension
            // witness resolution stitches them together.
            //
            // See EveryProtocolEmitter.ComputePropertyEmissionPlans and the matching property
            // dedup + fan-out branches in EmitProtocolExtension / EmitPropertyImplementation.

            // Member-kind conflict: protocol A requires `var label: T { get }` while protocol B
            // requires `func label() -> T`. Swift rejects `var label` and `func label()` on the
            // same class as "invalid redeclaration of 'label()'". Drop the function-side
            // protocols (property-side keeps the more common shape).
            //
            // Scans the union of local protocols + cross-module parents. Property names
            // contributed by EITHER side preempt method names on EITHER side — a parent
            // declaring `var label` plus a local declaring `func label() -> T` (or the
            // inverse) would otherwise emit both shapes on EveryProtocol and trigger the
            // same swiftc redeclaration. Drop the method-side protocol from whichever
            // list (`suitableProtocols` or `crossModuleParents`) it lives in.
            var propertyNamesAsRequirements = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in suitableProtocols.Concat(crossModuleParents))
            {
                foreach (var prop in p.Properties)
                {
                    if (prop.IsStatic || prop.IsObjCOptional || !prop.IsProtocolRequirement)
                        continue;
                    propertyNamesAsRequirements.Add(prop.Name);
                }
            }
            var methodNamesCollidingWithProperties = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in suitableProtocols.Concat(crossModuleParents))
            {
                foreach (var m in p.Methods)
                {
                    if (m.IsConstructor || m.MethodType == MethodType.Static || m.IsObjCOptional)
                        continue;
                    // Only zero-parameter methods can collide with a property base name.
                    if (m.CSSignature.Count > 1)
                        continue;
                    if (propertyNamesAsRequirements.Contains(m.Name))
                        methodNamesCollidingWithProperties.Add(m.Name);
                }
            }
            if (methodNamesCollidingWithProperties.Count > 0)
            {
                bool ContributesMemberKindConflict(ProtocolDecl p) => p.Methods.Any(m =>
                    !m.IsConstructor && m.MethodType != MethodType.Static && !m.IsObjCOptional &&
                    m.CSSignature.Count == 1 &&
                    methodNamesCollidingWithProperties.Contains(m.Name));
                var droppedMemberKindParents = crossModuleParents.Where(ContributesMemberKindConflict).ToList();
                suitableProtocols = suitableProtocols.Where(p => !ContributesMemberKindConflict(p)).ToList();
                crossModuleParents = crossModuleParents.Where(p => !ContributesMemberKindConflict(p)).ToList();
                if (droppedMemberKindParents.Count > 0)
                {
                    // Cascade-drop locals that inherit a method-side cross-module parent we just
                    // dropped. Mirrors the property-type-count residual cascade above — without
                    // it, the local's `extension EveryProtocol: L` would emit, swiftc would
                    // accept it (the parent body is no longer there to redeclare), but the
                    // inherited witness body the local depends on for dispatch is gone, leaving
                    // strip-salvage to clean up the wrapper while the C# proxy/P/Invoke surface
                    // remains out of sync.
                    var droppedMemberKindParentKeys = droppedMemberKindParents
                        .Select(p => $"{p.ModuleDecl?.Name}.{p.Name}")
                        .ToHashSet(StringComparer.Ordinal);
                    suitableProtocols = suitableProtocols
                        .Where(local => !TransitivelyInheritsCrossModuleParent(local, moduleDecl, droppedMemberKindParentKeys))
                        .ToList();
                }
            }
            conflictingPropertyNamesSink.UnionWith(conflictingPropertyNames);
            methodNamesCollidingWithPropertiesSink.UnionWith(methodNamesCollidingWithProperties);
            return (suitableProtocols, crossModuleParents);
        }
    }
}
