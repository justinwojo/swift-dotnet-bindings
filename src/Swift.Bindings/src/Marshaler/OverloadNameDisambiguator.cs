// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Text;

namespace BindingsGeneration;

/// <summary>How a colliding overload got the C# name it emits under.</summary>
internal enum OverloadNameOutcome
{
    /// <summary>Uncontested, or the family's single bare-name owner — emits under its natural shaped name.</summary>
    Natural,
    /// <summary>Discriminated by its Swift argument labels (<c>configure(zebra:)</c> → <c>ConfigureZebra</c>).</summary>
    LabelDerived,
    /// <summary>Discriminated by its Swift parameter types (<c>transform(_: RefBox?)</c> → <c>TransformWithOptionalRefBox</c>).</summary>
    TypeDerived,
    /// <summary>Nothing in the ladder could distinguish it from an already-named sibling — dropped, with a report entry.</summary>
    Refused,
}

/// <summary>
/// One member's assignment. <see cref="NameInput"/> is a Swift-LEVEL base name that replaces
/// <c>decl.Name</c> BEFORE <c>NameProvider.GetPublicMethodName</c> shapes it — never a finished C#
/// name. Feeding the shaper an input (rather than concatenating onto its output) is what keeps the
/// property-collision rename, the <c>Get</c> prefix, the CS0542/CS0102 renames and the <c>Async</c>
/// suffix applying to the disambiguated name exactly as they do to a natural one: an async
/// <c>configure(zebra:)</c> becomes <c>ConfigureZebraAsync</c>, not <c>ConfigureAsyncZebra</c>.
/// </summary>
internal readonly record struct OverloadNameAssignment(
    OverloadNameOutcome Outcome,
    string? NameInput,
    string? Detail)
{
    public static OverloadNameAssignment Natural { get; } = new(OverloadNameOutcome.Natural, null, null);

    public bool IsRefused => Outcome == OverloadNameOutcome.Refused;
}

/// <summary>
/// One colliding non-failable initializer's recovery: the static-factory name it emits under instead of
/// the plain constructor, and which rung of the ladder produced that name. Unlike
/// <see cref="OverloadNameAssignment"/> this carries a FINISHED C# name rather than a Swift-level base
/// name — a constructor has no shaper pass to feed (its C# name is the type's), so the factory name is
/// built directly and used verbatim.
/// </summary>
internal readonly record struct ConstructorFactoryAssignment(
    string FactoryName,
    OverloadNameOutcome Outcome);

/// <summary>
/// Assigns content-derived C# names to Swift overloads that collide on the projected C# key.
///
/// The rule this replaces gave the bare name to the first-declared overload and numbered the rest
/// (<c>Configure</c> / <c>Configure2</c> / <c>Configure3</c>). Both halves of that were problems: the
/// suffix carries no meaning at a call site, and the rank shifts when upstream inserts an overload
/// earlier in the file — silently renaming API a consumer already compiled against. Every name here is
/// a function of the member's own Swift signature, so inserting a sibling cannot rename an existing
/// binding, and the name says which overload it is.
///
/// The ladder, applied to a family (all members sharing one projected key):
/// <list type="number">
/// <item><description><b>Bare-name ownership.</b> The bare name goes to the member that is BOTH
/// label-less AND whose name reaches the contested spelling with no collision-avoidance rename applied
/// — a content fact, not a rank. Zero such members (an all-labeled family) or more than one
/// (two label-less siblings that differ only by type) means nobody owns it and every member is
/// discriminated.</description></item>
/// <item><description><b>Label discrimination.</b> <c>method.Name</c> plus each non-positional,
/// non-synthesized external argument label, ObjC-selector style. Deliberately NOT trimmed against what
/// the siblings happen to be called: a family-relative trim makes a member's name depend on its
/// neighbours, so adding one overload renames another — the instability being cured.</description></item>
/// <item><description><b>Type discrimination.</b> <c>With{Type}[And{Type}]</c> from the SWIFT parameter
/// types. Swift-side and not projected: the family is grouped BY the projected key, so every member's
/// projected parameter list is identical by construction and a projected-type token would be constant
/// across the family. Swift types also keep the public name independent of projection changes
/// (<c>nint</c> vs <c>long</c>), which would otherwise be silent source breaks.</description></item>
/// <item><description><b>Refusal.</b> Two members whose Swift parameter lists are also identical differ
/// only by return type (or are true duplicates); C# cannot express both and no token can name them
/// apart. The later one is dropped with a <c>DuplicateSignature</c> report entry naming both Swift
/// signatures, rather than emitted as an opaque <c>Name2</c>.</description></item>
/// </list>
///
/// The map is a pure function of the type's method set and is memoized per <see cref="TypeDecl"/>, so
/// the emission loop and the separately-invoked <c>ProtocolConformanceValidator</c> (which has to
/// predict the very name the class body will emit, or it keeps a conformance the class never satisfies
/// → CS0535) resolve the SAME instance without threading state between them.
///
/// Grouping and assignment are deliberately property-AGNOSTIC, matching
/// <see cref="ProtocolMethodDisambiguator"/>: a <c>Foo</c>→<c>FooMethod</c> property-collision rename
/// shifts every member of a family uniformly, so it cannot change whether two members collide, and
/// threading a caller-supplied property set in here would make the map's content vary by caller — the
/// cross-site divergence the memo exists to prevent. The residual it cannot see (a property rename that
/// pushes an uncontested method onto a name a sibling already took) is caught by the emission loop's own
/// escalation through <see cref="Escalate"/>, which walks the same ladder.
/// </summary>
internal static class OverloadNameDisambiguator
{
    private static readonly Dictionary<MethodDecl, OverloadNameAssignment> EmptyMap = new(ReferenceEqualityComparer.Instance);

    // Keyed by reference identity: TypeDecl is a record, so value equality would alias two distinct
    // types with equal contents onto one map.
    private static readonly ConditionalWeakTable<TypeDecl, Dictionary<MethodDecl, OverloadNameAssignment>> _cache = new();

    /// <summary>
    /// The overload-name assignments for one type body. Memoized per <paramref name="parent"/>; every
    /// caller that needs to know what a class member will be called reads this, so the emitter and the
    /// conformance validator cannot disagree.
    /// </summary>
    public static IReadOnlyDictionary<MethodDecl, OverloadNameAssignment> ForTypeBody(TypeDecl? parent, ITypeDatabase typeDatabase)
    {
        if (parent == null)
            return EmptyMap;
        return _cache.GetValue(parent, p => ComputeForTypeBody(p, typeDatabase));
    }

    /// <summary>
    /// The assignment for one method, or <see cref="OverloadNameAssignment.Natural"/> when it is in no
    /// collision family. Convenience over <see cref="ForTypeBody"/> for single-member queries.
    /// </summary>
    public static OverloadNameAssignment ForMethod(MethodDecl method, ITypeDatabase typeDatabase)
        => ForTypeBody(method.ParentDecl as TypeDecl, typeDatabase).TryGetValue(method, out var a)
            ? a
            : OverloadNameAssignment.Natural;

    private static Dictionary<MethodDecl, OverloadNameAssignment> ComputeForTypeBody(TypeDecl parent, ITypeDatabase typeDatabase)
    {
        // Mirrors the emission loop's structural filters: accessors never take an overload name,
        // constructors cannot be renamed (they resolve through the constructor lane below, which recovers
        // a projected-key collision as a static factory rather than assigning a method name), and a
        // primary-signature duplicate never reaches the projected-collision block at all, so it must
        // not pad a family with a member that does not emit. The loop ALSO applies the member
        // validation pipeline; that is not reproduced here (the validator has no access to it), so a
        // family may include a member the loop later skips. The only effect is that a survivor keeps a
        // discriminated name it could have gone without — deterministic, and never a wrong name.
        var primarySeen = new HashSet<string>(StringComparer.Ordinal);
        var candidates = new List<(MethodDecl Method, string ProjectedKey)>();
        foreach (var m in parent.Methods)
        {
            if (m.IsConstructor || m.IsAccessor || m.IsSubscriptAccessor)
                continue;
            if (!primarySeen.Add(BaseHandler.GetMethodSignatureKey(m, typeDatabase, null)))
                continue;
            candidates.Add((m, BaseHandler.GetProjectedCSharpMethodKey(m, typeDatabase, null, siblingPropertyNames: null)));
        }

        var inherited = InheritedOccupiedKeys(parent, typeDatabase);
        var inheritedProperties = InheritedPropertyNames(parent);
        return Resolve(
            candidates,
            (decl, nameOverride) => BaseHandler.GetProjectedCSharpMethodKey(decl, typeDatabase, null, siblingPropertyNames: null, nameOverride: nameOverride),
            decl => UnrenamedNaturalName(decl),
            inheritedOccupant: inherited.Count == 0
                ? null
                : (method, key) => !method.IsOverride
                    && inherited.TryGetValue(OccupancyKey(method, key), out var occupants)
                    && occupants.Any(o => IsLabelOverloadOf(method, o)),
            inheritedHolds: inherited.Count == 0
                ? null
                : key => inherited.ContainsKey(key) || inherited.ContainsKey("static " + key),
            overridesInheritedOccupant: inherited.Count == 0
                ? null
                : (method, key) => method.IsOverride
                    && inherited.TryGetValue(OccupancyKey(method, key), out var occupants)
                    && occupants.Any(o => IsSameSelector(method, o)),
            inheritedPropertyHolds: inheritedProperties is { Count: > 0 } ? inheritedProperties.Contains : null);
    }

    /// <summary>
    /// The C# names of the properties a class's projected ancestors emit. A label-derived name that
    /// lands on one would hide it: <c>scale(times:)</c> renamed <c>ScaleTimes</c> beside an inherited
    /// <c>scaleTimes</c> property turns every read of the property on the subclass into the method group.
    /// </summary>
    private static HashSet<string> InheritedPropertyNames(TypeDecl parent)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (parent is not ClassDecl classDecl)
            return names;
        for (var ancestor = classDecl.ResolvedSuperclass; ancestor != null; ancestor = ancestor.ResolvedSuperclass)
        {
            if (TypeSkipConditions.ClassAncestorWillBeSkipped(ancestor))
                break;
            foreach (var property in ancestor.Properties)
                names.Add(NameProvider.GetPropertyName(property, ancestor));
        }
        return names;
    }

    /// <summary>
    /// The members a class's projected ancestors emit, by the projected key each occupies (under the
    /// name it emits with) tagged with static-ness. A subclass member that is not an override, shares
    /// an inherited member's Swift name and key, and differs from it only by argument labels is, in
    /// Swift, an overload beside the inherited member: <c>scale(times:)</c> added under an inherited
    /// <c>scale(by:)</c>. Under the shared C# name it would hide the inherited member, so a call on the
    /// subclass, and an interface the inherited member witnesses, would reach the overload instead. It
    /// walks the ladder as a sibling would. A member whose Swift name differs (<c>Foo</c> under
    /// <c>foo</c>) has no label to be named by and keeps hiding, as before.
    /// </summary>
    private static Dictionary<string, List<MethodDecl>> InheritedOccupiedKeys(TypeDecl parent, ITypeDatabase typeDatabase)
    {
        var occupied = new Dictionary<string, List<MethodDecl>>(StringComparer.Ordinal);
        if (parent is not ClassDecl classDecl)
            return occupied;
        for (var ancestor = classDecl.ResolvedSuperclass; ancestor != null; ancestor = ancestor.ResolvedSuperclass)
        {
            if (TypeSkipConditions.ClassAncestorWillBeSkipped(ancestor))
                break;
            var assignments = ForTypeBody(ancestor, typeDatabase);
            foreach (var m in ancestor.Methods)
            {
                if (m.IsConstructor || m.IsAccessor || m.IsSubscriptAccessor)
                    continue;
                var assignment = assignments.TryGetValue(m, out var a) ? a : OverloadNameAssignment.Natural;
                if (assignment.IsRefused)
                    continue;
                var key = BaseHandler.GetProjectedCSharpMethodKey(m, typeDatabase, null, siblingPropertyNames: null,
                    nameOverride: assignment.NameInput);
                var occupancy = OccupancyKey(m, key);
                if (!occupied.TryGetValue(occupancy, out var occupants))
                    occupied[occupancy] = occupants = new List<MethodDecl>();
                occupants.Add(m);
            }
        }
        return occupied;
    }

    /// <summary>
    /// Whether <paramref name="method"/> is a Swift overload of <paramref name="inherited"/> told apart
    /// by its argument labels: the same Swift name, different labels position by position
    /// (<c>combine(_:at:)</c> is not <c>combine(at:_:)</c>, though both flatten to <c>combineAt</c>).
    /// </summary>
    private static bool IsLabelOverloadOf(MethodDecl method, MethodDecl inherited)
        => string.Equals(method.Name, inherited.Name, StringComparison.Ordinal)
           && !SelectorLabels(method).SequenceEqual(SelectorLabels(inherited), StringComparer.Ordinal);

    /// <summary>The C# member name a projected key carries (the text before its parameter list).</summary>
    private static string KeyName(string projectedKey)
    {
        var end = projectedKey.IndexOfAny(['(', '<']);
        return end < 0 ? projectedKey : projectedKey[..end];
    }

    /// <summary>Whether <paramref name="method"/> and <paramref name="inherited"/> share a Swift name and labels.</summary>
    private static bool IsSameSelector(MethodDecl method, MethodDecl inherited)
        => string.Equals(method.Name, inherited.Name, StringComparison.Ordinal)
           && SelectorLabels(method).SequenceEqual(SelectorLabels(inherited), StringComparer.Ordinal);

    /// <summary>The argument labels of <paramref name="method"/>'s Swift selector, <c>_</c> for none.</summary>
    private static IEnumerable<string> SelectorLabels(MethodDecl method)
        => method.CSSignature.Skip(1)
            .Where(arg => arg.SwiftTypeSpec != null && !arg.SwiftTypeSpec.IsEmptyTuple)
            .Select(arg => arg.GetSwiftName() is { Length: > 0 } label && !SwiftBuilder.IsAutoGeneratedArgName(label) ? label : "_");

    private static string OccupancyKey(MethodDecl method, string projectedKey)
        => (method.MethodType == MethodType.Static ? "static " : "") + projectedKey;

    /// <summary>
    /// Resolves one scope's collision families. <paramref name="emittingMethods"/> is the caller's
    /// emitting partition, tagged with the projected key it dedups on, IN the order the caller's
    /// emission walk visits them; only the refusal tie-break consults that order (which of two
    /// C#-indistinguishable members survives), never a name.
    /// </summary>
    /// <param name="projectWithNameOverride">Rebuilds a member's projected key under a candidate base
    /// name — the SAME key builder the caller dedups with, so a candidate name is tested against the
    /// key it will actually occupy.</param>
    /// <param name="unrenamedNaturalName">The member's shaped C# name with every collision-avoidance
    /// rename (property, CS0542 parent-name, CS0102 generic-parameter) suppressed. Bare-name ownership
    /// keys off this: a member that only reaches the contested spelling BECAUSE it was renamed out of
    /// its own natural one has no claim on it.</param>
    /// <param name="bareNameOwner">Replaces the content-based bare-name ownership rule for a lane
    /// whose surface already shipped under a different one: given a contested family, returns the
    /// member that keeps the natural name (null for none). Every other member still walks the ladder.</param>
    /// <param name="inheritedOccupant">Whether an inherited member already holds this member's natural
    /// key (<see cref="InheritedOccupiedKeys"/>). Such a family is contested even with one member, and
    /// the inherited member owns the natural name: every member it answers for walks the ladder.</param>
    /// <param name="inheritedHolds">Whether an inherited member emits under a projected key. A family
    /// renamed because it would hide an inherited member must not land on another one's name instead.</param>
    /// <param name="overridesInheritedOccupant">Whether a member overrides the inherited member that
    /// holds this key. That override keeps the name; an override of another inherited member does not.</param>
    /// <param name="inheritedPropertyHolds">Whether an inherited property emits under a C# name. A
    /// renamed family takes the <c>Method</c> suffix on its label rung rather than land on it.</param>
    public static Dictionary<MethodDecl, OverloadNameAssignment> Resolve(
        IReadOnlyList<(MethodDecl Method, string ProjectedKey)> emittingMethods,
        Func<MethodDecl, string, string> projectWithNameOverride,
        Func<MethodDecl, string> unrenamedNaturalName,
        Func<IReadOnlyList<MethodDecl>, MethodDecl?>? bareNameOwner = null,
        Func<MethodDecl, string, bool>? inheritedOccupant = null,
        Func<string, bool>? inheritedHolds = null,
        Func<MethodDecl, string, bool>? overridesInheritedOccupant = null,
        Func<string, bool>? inheritedPropertyHolds = null)
    {
        var result = new Dictionary<MethodDecl, OverloadNameAssignment>(ReferenceEqualityComparer.Instance);

        var families = new Dictionary<string, List<MethodDecl>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var (method, projectedKey) in emittingMethods)
        {
            if (!families.TryGetValue(projectedKey, out var list))
            {
                families[projectedKey] = list = new List<MethodDecl>();
                order.Add(projectedKey);
            }
            list.Add(method);
        }

        // Scope-wide occupancy: every uncontested member holds its natural key, so a discriminated
        // name can never silently land on one. Without this the ladder would happily rename
        // `configure(mode:)` to `ConfigureMode` on top of a real `configureMode(_:)` sibling.
        var reserved = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in order)
        {
            if (families[key].Count == 1)
                reserved.Add(key);
        }

        foreach (var key in order)
        {
            var family = families[key];
            // Members that would hide an inherited member of the same key; the inherited member keeps
            // the name, so they are discriminated even when nothing in this body contests it.
            var hidesInherited = inheritedOccupant == null
                ? null
                : family.Where(m => inheritedOccupant(m, key)).ToList();
            if (family.Count < 2 && hidesInherited is not { Count: > 0 })
                continue;

            var contestedName = NameComponentOf(key);

            // Bare-name ownership. A member owns the contested name only if it is label-less (nothing
            // to discriminate it with) AND its own un-renamed natural name IS that spelling — the
            // second half is what stops a member that merely got renamed ONTO the contested name
            // (`conflict(_:)` → `ConflictMethod`, because a `conflict` property took `Conflict`) from
            // out-claiming the sibling literally named `conflictMethod`.
            MethodDecl? owner = null;
            if (hidesInherited is { Count: > 0 })
            {
                // The inherited member owns the name. A member of this body that does not hide it keeps
                // the name beside it: the override of that member first (it is that member, in the same
                // slot; an override of another inherited member answers for that member's name), else a
                // member whose Swift name differs only by case (it has no label to be named by).
                owner = family.FirstOrDefault(m => overridesInheritedOccupant?.Invoke(m, key) == true)
                    ?? family.FirstOrDefault(m => !m.IsOverride && !hidesInherited.Contains(m))
                    ?? family.FirstOrDefault(m => !hidesInherited.Contains(m));
            }
            else if (bareNameOwner != null)
            {
                owner = bareNameOwner(family);
            }
            else
            {
                int ownerCandidates = 0;
                foreach (var m in family)
                {
                    if (!string.Equals(BuildLabelDerivedNameInput(m), m.Name, StringComparison.Ordinal))
                        continue;
                    if (!string.Equals(unrenamedNaturalName(m), contestedName, StringComparison.Ordinal))
                        continue;
                    ownerCandidates++;
                    owner ??= m;
                }
                if (ownerCandidates != 1)
                    owner = null;
            }

            var discriminands = new List<MethodDecl>(family.Count);
            foreach (var m in family)
            {
                if (ReferenceEquals(m, owner))
                {
                    result[m] = OverloadNameAssignment.Natural;
                    reserved.Add(key);
                }
                else
                {
                    discriminands.Add(m);
                }
            }
            if (discriminands.Count == 0)
                continue;

            // Rung selection is per-FAMILY, not per-member: the first rung at which every discriminand
            // gets a distinct, unreserved key wins for all of them. Assigning member-by-member would
            // hand the label rung to whichever sibling the walk reached first and push the other down
            // a rung — declaration order leaking back into the names.
            var labelInputs = discriminands.Select(BuildLabelDerivedNameInput).ToList();
            // A label-derived name that an inherited property holds takes the property-collision
            // suffix (`conflict(_:)` beside a `conflict` property is `ConflictMethod`), so a renamed
            // family does not hide an inherited property, whichever collision renamed it.
            if (inheritedPropertyHolds != null)
            {
                for (int i = 0; i < labelInputs.Count; i++)
                {
                    if (inheritedPropertyHolds(KeyName(projectWithNameOverride(discriminands[i], labelInputs[i]))))
                        labelInputs[i] += "Method";
                }
            }
            var typeInputs = discriminands
                .Select((m, i) => BuildTypeDerivedNameInput(m, labelInputs[i]))
                .ToList();

            // A family renamed off an inherited member's name also keeps clear of every other
            // inherited name: `scale(times:)` under inherited `scale(by:)` and `scaleTimes(_:)`
            // must not become a `ScaleTimes` that hides the second one.
            var avoidsInherited = hidesInherited is { Count: > 0 } ? inheritedHolds : null;
            var chosen = RungFits(discriminands, labelInputs, projectWithNameOverride, reserved, avoidsInherited, overridesInheritedOccupant) ? labelInputs
                : RungFits(discriminands, typeInputs, projectWithNameOverride, reserved, avoidsInherited, overridesInheritedOccupant) ? typeInputs
                : null;

            if (chosen != null)
            {
                bool isLabelRung = ReferenceEquals(chosen, labelInputs);
                for (int i = 0; i < discriminands.Count; i++)
                {
                    var m = discriminands[i];
                    var nameInput = chosen[i];
                    reserved.Add(projectWithNameOverride(m, nameInput));
                    // A label-less member in an unowned family keeps its own name as the "input" — the
                    // ladder found nothing to add. Report it as Natural so the emitter takes the plain
                    // shaping path and no consumer-visible rename is recorded.
                    if (string.Equals(nameInput, m.Name, StringComparison.Ordinal))
                    {
                        result[m] = OverloadNameAssignment.Natural;
                    }
                    else
                    {
                        var outcome = isLabelRung ? OverloadNameOutcome.LabelDerived : OverloadNameOutcome.TypeDerived;
                        result[m] = new OverloadNameAssignment(outcome, nameInput, null);
                        RecordAssignment(m, nameInput, outcome);
                    }
                }
                continue;
            }

            // No rung separates the family. Whatever distinguishes these members in Swift — a return
            // type, a type that erases to the same projection — is invisible at a C# call site, so a
            // second member under an invented name would be unusable rather than merely ugly. Keep the
            // first that fits and refuse the rest, naming both signatures in the report.
            MethodDecl? survivor = null;
            for (int i = 0; i < discriminands.Count; i++)
            {
                var m = discriminands[i];
                var nameInput = typeInputs[i];
                var candidateKey = projectWithNameOverride(m, nameInput);
                var holdsAnother = avoidsInherited?.Invoke(candidateKey) == true
                    && overridesInheritedOccupant?.Invoke(m, candidateKey) != true;
                if (!holdsAnother && reserved.Add(candidateKey))
                {
                    survivor ??= m;
                    if (string.Equals(nameInput, m.Name, StringComparison.Ordinal))
                    {
                        result[m] = OverloadNameAssignment.Natural;
                    }
                    else
                    {
                        result[m] = new OverloadNameAssignment(OverloadNameOutcome.TypeDerived, nameInput, null);
                        RecordAssignment(m, nameInput, OverloadNameOutcome.TypeDerived);
                    }
                }
                else
                {
                    var against = survivor ?? owner ?? family[0];
                    result[m] = new OverloadNameAssignment(
                        OverloadNameOutcome.Refused,
                        null,
                        $"Projects to the same C# signature as '{DescribeSwiftSignature(against)}' " +
                        $"and no argument label or parameter type distinguishes them: '{DescribeSwiftSignature(m)}'. " +
                        "Emitting it under a numeric suffix would give consumers two identically-callable members.");
                }
            }
        }

        return result;
    }

    // ---------------------------------------------------------------------------------------------
    // Constructor lane.
    //
    // Two Swift initializers that differ only by argument label — init(paymentIntentClientSecret:
    // configuration:) alongside init(setupIntentClientSecret:configuration:) — project to ONE C#
    // constructor signature. They are different operations, not redundant overloads, so dropping the
    // second (which is what a projected-key collision used to do) silently deletes half the type's
    // construction surface. A constructor cannot be renamed, but a STATIC FACTORY can, which is the
    // same recovery the failable lane already makes for init? — here without the Optional.
    //
    // OWNERSHIP POLICY, and why it is content-based rather than declaration-ordered. The plain
    // constructor slot goes to the family's single FULLY POSITIONAL initializer — the one whose Swift
    // signature carries no argument label to name a factory by, so a factory name could only be
    // invented for it. Zero such members (an all-labeled family, which is the common shape) or more
    // than one means NOBODY owns the constructor and every member of the family emits as a factory.
    // "First-declared keeps the constructor" was rejected: the two colliding initializers are
    // interchangeable at the C# call site but NOT in behaviour, so re-ordering the upstream
    // .swiftinterface would silently re-point `new PaymentSheet(secret, config)` at the other Swift
    // init — a semantic change with no compile error anywhere. Content-based ownership makes the
    // outcome a function of the members' own signatures, exactly as the method ladder above is, and it
    // is the same rule: the bare name belongs to the member that has nothing else it could be called.
    //
    // Every name is likewise a pure function of the member's OWN labels (no family-relative trimming),
    // so inserting a third initializer upstream cannot rename the two that were already shipped.
    // ---------------------------------------------------------------------------------------------

    private static readonly Dictionary<MethodDecl, ConstructorFactoryAssignment> EmptyFactoryMap =
        new(ReferenceEqualityComparer.Instance);

    private static readonly ConditionalWeakTable<TypeDecl, Dictionary<MethodDecl, ConstructorFactoryAssignment>> _ctorFactoryCache = new();

    /// <summary>
    /// The static-factory name a colliding non-failable initializer emits under, or null when it keeps
    /// the plain constructor (uncontested, the family's positional owner, or a family the ladder could
    /// not separate — which stays on the pre-existing first-claimant-wins + DuplicateSignature path).
    /// </summary>
    public static ConstructorFactoryAssignment? ForConstructor(MethodDecl init, ITypeDatabase typeDatabase)
        => ConstructorFactoriesForTypeBody(init.ParentDecl as TypeDecl, typeDatabase).TryGetValue(init, out var a)
            ? a
            : null;

    /// <summary>Init-factory assignments for one type body. Memoized per <paramref name="parent"/>.</summary>
    public static IReadOnlyDictionary<MethodDecl, ConstructorFactoryAssignment> ConstructorFactoriesForTypeBody(
        TypeDecl? parent, ITypeDatabase typeDatabase)
    {
        if (parent == null)
            return EmptyFactoryMap;
        return _ctorFactoryCache.GetValue(parent, p => ComputeConstructorFactories(p, typeDatabase));
    }

    /// <summary>
    /// Whether a parent type's constructors can be recovered as static factories at all.
    ///
    /// <para>A factory has to hand back a finished instance from a STATIC body, so it needs a
    /// terminal that does not write instance state of its own. A class has one (the private
    /// handle-adopting constructor, which takes the Swift init's +1 exactly as
    /// <c>_handle = new SwiftClassHandle&lt;…&gt;(…)</c> does) and so does a frozen blittable struct (the
    /// value is simply returned). A non-frozen struct builds its instance around the result buffer
    /// through the private handle-taking constructor, which adopts it, before the call, as its
    /// constructor does with <c>_payload</c>. A frozen struct projected as a class has a copying
    /// handle-taking constructor, so its factory copies the result in and destroys the source; a
    /// non-copyable one has no copy witness and keeps the pre-existing behaviour — the first claimant
    /// emits as the constructor and the rest are skipped. The emitter re-checks its own half of this
    /// (<c>WrapperEmitter.CanEmitInitFactory</c>), which sees the result convention.</para>
    /// </summary>
    internal static bool SupportsInitFactoryRecovery(TypeDecl parent, ITypeDatabase typeDatabase)
    {
        switch (parent)
        {
            case ClassDecl:
                return true;
            case StructDecl structDecl:
                if (!typeDatabase.TryGetTypeRecord(structDecl.SwiftTypeName, out var record))
                    return false;
                if (!MarshallingHelpers.IsTypeFrozen(record))
                    return true;
                if (MarshallingHelpers.IsFrozenStructProjectedAsClass(record))
                    return !WrapperValidation.IsNonCopyableStructParent(structDecl);
                return !MarshallingHelpers.RequiresMemoryManagement(record);
            default:
                return false;
        }
    }

    /// <summary>
    /// Whether an all-labeled initializer family on <paramref name="parent"/> keeps its first claimant
    /// as the constructor. A non-frozen struct and a frozen struct projected as a class gained the
    /// factory terminal after releases that emitted such a family's first initializer as the
    /// constructor and dropped the rest. Turning every member into a factory would delete that
    /// constructor from code already compiled against it, and handing it to another member would send
    /// that code to a different Swift initializer, so the member that held it keeps it and only the
    /// members that used to be dropped become factories. A class and a frozen blittable struct had the
    /// terminal from the start and keep their all-factory families.
    /// </summary>
    private static bool FirstClaimantKeepsConstructor(TypeDecl parent, ITypeDatabase typeDatabase)
        => parent is StructDecl structDecl
            && typeDatabase.TryGetTypeRecord(structDecl.SwiftTypeName, out var record)
            && (!MarshallingHelpers.IsTypeFrozen(record) || MarshallingHelpers.IsFrozenStructProjectedAsClass(record));

    private static Dictionary<MethodDecl, ConstructorFactoryAssignment> ComputeConstructorFactories(
        TypeDecl parent, ITypeDatabase typeDatabase)
    {
        var empty = new Dictionary<MethodDecl, ConstructorFactoryAssignment>(ReferenceEqualityComparer.Instance);
        if (!SupportsInitFactoryRecovery(parent, typeDatabase))
            return empty;

        // Mirrors the emission loop's structural filters (see ComputeForTypeBody): a primary-signature
        // duplicate never reaches the projected-collision block, so it must not pad a family with a
        // member that does not emit. Failable inits belong to the TryCreate lane and async inits emit
        // as CreateAsync factories through the method path, so neither contends for this slot.
        var primarySeen = new HashSet<string>(StringComparer.Ordinal);
        var inits = new List<(MethodDecl Init, string ProjectedKey)>();
        // A recovered factory is an ordinary static method — same name shape, same parameter list, no
        // trailing `out` to keep it apart (which is what makes the failable lane's separate namespace
        // safe). So a candidate name has to clear the type's other members' projected signatures too,
        // or the recovery would emit CS0111 against a real method.
        // …and the type's property and nested-type names, which a method name cannot share either
        // (CS0102). The same set is threaded into the sibling keys so a method the dedup loop renames
        // away from a property (`Foo`→`FooMethod`) is keyed here under the name it actually emits.
        var siblingMemberNames = NameProvider.BuildSiblingMemberNames(parent, typeDatabase);
        var siblingKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in parent.Methods)
        {
            if (m.IsAccessor || m.IsSubscriptAccessor)
                continue;
            if (!m.IsConstructor)
            {
                siblingKeys.Add(BaseHandler.GetProjectedCSharpMethodKey(m, typeDatabase, null, siblingMemberNames));
                continue;
            }
            if (m.IsFailable || m.IsAsync)
                continue;
            if (!primarySeen.Add(BaseHandler.GetMethodSignatureKey(m, typeDatabase, null)))
                continue;
            inits.Add((m, BaseHandler.GetProjectedCSharpMethodKey(m, typeDatabase, null, siblingMemberNames)));
        }

        return ResolveConstructorFactories(inits, siblingKeys, siblingMemberNames,
            firstClaimantKeepsConstructor: FirstClaimantKeepsConstructor(parent, typeDatabase),
            initializers: parent.Methods.Where(m => m.IsConstructor).ToList());
    }

    /// <summary>
    /// Resolves one type body's colliding non-failable initializer families into static-factory names.
    /// Pure over its inputs (no type database, no emission state) so the policy is directly testable.
    /// A family the ladder cannot separate is simply absent from the result, which leaves it on the
    /// pre-existing first-claimant-wins path.
    /// </summary>
    /// <param name="inits">The type's emitting non-failable initializers with their projected keys.</param>
    /// <param name="siblingProjectedKeys">The projected signatures of the type's other methods.</param>
    /// <param name="siblingMemberNames">The emitted names of the type's properties and nested types,
    /// which a factory name must clear regardless of its parameter list (CS0102).</param>
    /// <param name="firstClaimantKeepsConstructor">The constructor stays with the member that held it
    /// before these lanes had a factory terminal, instead of every member becoming a factory or the
    /// positional one taking it (see <see cref="FirstClaimantKeepsConstructor"/>): the member the
    /// survivor rule of <c>BaseHandler.OrderConstructorCollisionFamilies</c> keeps
    /// (<c>BaseHandler.SurvivorIndex</c>), or the first member after it in that rule's order the
    /// constructor path accepts (it declines a variadic initializer). An <c>@_spi</c> or non-public
    /// member, which the binding suppresses and that rule never saw, is left out of both the ranking
    /// and the factory names.</param>
    /// <param name="initializers">Every initializer of the type, which the survivor rule reads for the
    /// labels of those outside a family; the family's own members when null.</param>
    public static Dictionary<MethodDecl, ConstructorFactoryAssignment> ResolveConstructorFactories(
        IReadOnlyList<(MethodDecl Init, string ProjectedKey)> inits,
        IReadOnlySet<string> siblingProjectedKeys,
        IReadOnlySet<string>? siblingMemberNames = null,
        bool firstClaimantKeepsConstructor = false,
        IReadOnlyList<MethodDecl>? initializers = null)
    {
        var result = new Dictionary<MethodDecl, ConstructorFactoryAssignment>(ReferenceEqualityComparer.Instance);

        var families = new Dictionary<string, List<MethodDecl>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var (init, projectedKey) in inits)
        {
            if (!families.TryGetValue(projectedKey, out var list))
            {
                families[projectedKey] = list = new List<MethodDecl>();
                order.Add(projectedKey);
            }
            list.Add(init);
        }

        foreach (var key in order)
        {
            var family = families[key];
            if (family.Count < 2)
                continue;

            int paren = key.IndexOf('(');
            if (paren <= 0)
                continue;
            var parameterPortion = key[paren..];

            // A member the binding suppresses (SPI, module-internal) emits under no name, so on the lane
            // whose factories are new it neither takes the constructor nor competes for a factory name.
            // The older lane keeps the names it has always produced.
            var visible = firstClaimantKeepsConstructor
                ? family.Where(m => !m.IsSpiProtected && !m.IsModuleInternal).ToList()
                : family;

            // Bare-slot ownership: the single fully positional initializer, if there is exactly one.
            MethodDecl? owner = null;
            int positionalCount = 0;
            foreach (var m in visible)
            {
                if (BaseHandler.BuildFactoryLabelSuffix(m).Length != 0)
                    continue;
                positionalCount++;
                owner ??= m;
            }
            if (positionalCount != 1)
                owner = null;
            // Two positional siblings differ only by a Swift type the projection erases; neither has a
            // label, so neither can be named apart on the label rung and both would want the same
            // constructor. Leave the whole family alone rather than invent names for it.
            if (positionalCount > 1)
                continue;
            if (firstClaimantKeepsConstructor)
            {
                // The constructor loop's own order: the survivor first, the members declared before it
                // next, the rest in place; the first of those the constructor handler accepts (not a
                // variadic) keeps the constructor, exactly as it did before any factory existed.
                owner = null;
                if (visible.Count > 0)
                {
                    int survivor = BaseHandler.SurvivorIndex(visible, initializers ?? family);
                    owner = visible.Where((_, i) => i == survivor)
                        .Concat(visible.Where((_, i) => i != survivor))
                        .FirstOrDefault(m => !m.HasVariadicParameter);
                }
            }

            var discriminands = new List<MethodDecl>(visible.Count);
            foreach (var m in visible)
            {
                if (!ReferenceEquals(m, owner))
                    discriminands.Add(m);
            }
            if (discriminands.Count == 0)
                continue;

            // Same two rungs as the method ladder, and chosen per-FAMILY for the same reason: assigning
            // member-by-member would hand the label rung to whichever sibling the walk reached first.
            var labelNames = discriminands
                .Select(m => "CreateWith" + BaseHandler.BuildFactoryLabelSuffix(m))
                .ToList();
            var typeNames = discriminands
                .Select(m => "Create" + BuildTypeDerivedNameInput(m, string.Empty))
                .ToList();

            var chosen = FactoryRungFits(labelNames, parameterPortion, siblingProjectedKeys, siblingMemberNames) ? labelNames
                : FactoryRungFits(typeNames, parameterPortion, siblingProjectedKeys, siblingMemberNames) ? typeNames
                : null;
            if (chosen == null)
                continue;

            var outcome = ReferenceEquals(chosen, labelNames)
                ? OverloadNameOutcome.LabelDerived
                : OverloadNameOutcome.TypeDerived;
            for (int i = 0; i < discriminands.Count; i++)
            {
                result[discriminands[i]] = new ConstructorFactoryAssignment(chosen[i], outcome);
            }
        }

        return result;
    }

    private static bool FactoryRungFits(
        IReadOnlyList<string> factoryNames,
        string parameterPortion,
        IReadOnlySet<string> siblingProjectedKeys,
        IReadOnlySet<string>? siblingMemberNames)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in factoryNames)
        {
            // "Create" / "CreateWith" mean the rung produced no discriminating token at all.
            if (name.Length == 0 || name == "Create" || name == "CreateWith")
                return false;
            // A property or nested type owns its bare name outright; no parameter list keeps a
            // method apart from it.
            if (siblingMemberNames?.Contains(name) == true)
                return false;
            var key = name + parameterPortion;
            if (siblingProjectedKeys.Contains(key) || !seen.Add(key))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Publishes an init→factory decision to the same ledger the method ladder writes to, so the ship
    /// gate sees it. The natural name is the constructor's C# spelling — the type's own name — because
    /// that is the name the member would carry uncontested; running the method-name shaper over the
    /// Swift spelling <c>init</c> would record a name nothing ever emits.
    ///
    /// <para>Called from the emission site, not from name resolution: a parent shape whose result
    /// convention the emitter cannot express as a factory falls back to the duplicate-signature skip, and
    /// a ledger written at resolution time would then advertise a member that never emitted.</para>
    /// </summary>
    public static void RecordConstructorFactoryRecovery(MethodDecl init, string factoryName, OverloadNameOutcome outcome)
        => ReportCollector.RecordOverloadRenamed(
            init.ParentDecl?.Name ?? "<module>",
            DescribeSwiftSignature(init),
            init.ParentDecl?.Name ?? "init",
            factoryName,
            outcome.ToString());

    private static bool RungFits(
        IReadOnlyList<MethodDecl> discriminands,
        IReadOnlyList<string> nameInputs,
        Func<MethodDecl, string, string> projectWithNameOverride,
        IReadOnlySet<string> reserved,
        Func<string, bool>? inheritedHolds = null,
        Func<MethodDecl, string, bool>? overridesInheritedOccupant = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < discriminands.Count; i++)
        {
            var key = projectWithNameOverride(discriminands[i], nameInputs[i]);
            // An override may land on the name of the inherited member it overrides: that is its slot.
            var holdsAnother = inheritedHolds?.Invoke(key) == true
                && overridesInheritedOccupant?.Invoke(discriminands[i], key) != true;
            if (reserved.Contains(key) || holdsAnother || !seen.Add(key))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Walks the same ladder for a single member whose key is already taken at emission time — the
    /// residual the property-agnostic map cannot see (a property-collision rename landing a member on a
    /// sibling's name) and the adopted-override case (a natural sibling projecting onto the ancestor
    /// slot name an override reserved before the loop). Returns the accepted name input, or null when
    /// nothing in the ladder is free, in which case the caller refuses the member.
    /// </summary>
    public static string? Escalate(
        MethodDecl method,
        Func<string, string> projectWithNameOverride,
        Func<string, bool> tryReserve)
    {
        var labelInput = BuildLabelDerivedNameInput(method);
        if (!string.Equals(labelInput, method.Name, StringComparison.Ordinal) &&
            tryReserve(projectWithNameOverride(labelInput)))
        {
            RecordAssignment(method, labelInput, OverloadNameOutcome.LabelDerived);
            return labelInput;
        }

        var typeInput = BuildTypeDerivedNameInput(method, labelInput);
        if (!string.Equals(typeInput, method.Name, StringComparison.Ordinal) &&
            tryReserve(projectWithNameOverride(typeInput)))
        {
            RecordAssignment(method, typeInput, OverloadNameOutcome.TypeDerived);
            return typeInput;
        }

        return null;
    }

    /// <summary>
    /// ObjC-selector-style base name: the method's bare name followed by the capitalized external label
    /// of each non-empty, non-underscore, non-synthesized argument. <c>conversationManager(_:didActivate:)</c>
    /// yields <c>conversationManagerDidActivate</c>, which the downstream shaping pass PascalCases.
    ///
    /// Argument labels are Swift identifiers and flow into the C# name unsanitized — the same assumption
    /// the generator already makes for <c>method.Name</c>. A label that is not a legal C# identifier
    /// fails closed at the compile gate; sanitizing only this path would be an inconsistent half-fix of a
    /// codebase-wide identifier concern.
    /// </summary>
    public static string BuildLabelDerivedNameInput(MethodDecl method)
    {
        var sb = new StringBuilder(method.Name);
        for (int i = 1; i < method.CSSignature.Count; i++)
        {
            var arg = method.CSSignature[i];
            if (arg.SwiftTypeSpec == null || arg.SwiftTypeSpec.IsEmptyTuple)
                continue;
            var label = arg.GetSwiftName();
            if (string.IsNullOrEmpty(label) || label == "_" || SwiftBuilder.IsAutoGeneratedArgName(label))
                continue;
            AppendCapitalized(sb, label);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Appends <c>With{Type}[And{Type}…]</c> built from the SWIFT parameter types. Used when labels do
    /// not separate a family — identical labels over different Swift types, or an all-positional family
    /// such as <c>transform(_: RefBox)</c> / <c>transform(_: RefBox?)</c>, whose C# nullability is erased
    /// on the projected key but whose Swift specs still differ.
    /// </summary>
    public static string BuildTypeDerivedNameInput(MethodDecl method, string baseInput)
    {
        var sb = new StringBuilder(baseInput);
        var sourceNames = GenericParameterSourceNames(method);
        bool first = true;
        for (int i = 1; i < method.CSSignature.Count; i++)
        {
            var arg = method.CSSignature[i];
            if (arg.SwiftTypeSpec == null || arg.SwiftTypeSpec.IsEmptyTuple)
                continue;
            if (DefaultParameterOverloadEmitter.IsDebugParameter(arg))
                continue;
            sb.Append(first ? "With" : "And");
            sb.Append(BuildSwiftTypeToken(arg.SwiftTypeSpec, sourceNames));
            first = false;
        }
        // A zero-parameter family cannot be type-separated either; hand back the base so the caller's
        // distinctness check fails it and the refusal arm takes over.
        return sb.ToString();
    }

    /// <summary>
    /// ABI dumps print generic parameters by depth and index (<c>τ_0_0</c>); the author's names come
    /// from the member's and its parent's generic signatures, so a token reads <c>Model</c> rather than
    /// carrying the depth/index spelling into a public identifier.
    /// </summary>
    private static Dictionary<string, string>? GenericParameterSourceNames(MethodDecl method)
    {
        Dictionary<string, string>? names = null;
        var parentParameters = (method.ParentDecl as TypeDecl)?.GenericParameters ?? Enumerable.Empty<GenericArgumentDecl>();
        foreach (var parameter in method.GenericParameters.Concat(parentParameters))
        {
            if (string.IsNullOrEmpty(parameter.SugaredTypeName) || parameter.SugaredTypeName == parameter.TypeName)
                continue;
            names ??= new Dictionary<string, string>(StringComparer.Ordinal);
            names.TryAdd(parameter.TypeName, parameter.SugaredTypeName);
        }
        return names;
    }

    /// <summary>
    /// Renders a Swift type spec as a PascalCase identifier fragment. Module qualification and generic
    /// punctuation are dropped, <c>Optional&lt;T&gt;</c> reads as <c>OptionalT</c>, and anything the
    /// structured cases miss falls back to the sanitized printed form so the result is always a usable
    /// identifier fragment.
    /// </summary>
    public static string BuildSwiftTypeToken(TypeSpec spec, IReadOnlyDictionary<string, string>? genericParameterSourceNames = null)
    {
        switch (spec)
        {
            case NamedTypeSpec named:
            {
                var sb = new StringBuilder();
                AppendCapitalized(sb, genericParameterSourceNames != null && genericParameterSourceNames.TryGetValue(named.Name, out var sourceName)
                    ? sourceName
                    : named.NameWithoutModule);
                foreach (var g in named.GenericParameters)
                    sb.Append(BuildSwiftTypeToken(g, genericParameterSourceNames));
                // `Foo!` and `Foo?` are the same C# projection but distinct Swift declarations; the
                // sugar flag lives beside the spec rather than in it, so fold it in explicitly.
                if (named.IsImplicitlyUnwrappedOptional)
                    sb.Append("Unwrapped");
                return Sanitize(sb.ToString());
            }
            case TupleTypeSpec tuple:
            {
                var sb = new StringBuilder("Tuple");
                foreach (var e in tuple.Elements)
                    sb.Append(BuildSwiftTypeToken(e, genericParameterSourceNames));
                return Sanitize(sb.ToString());
            }
            case ClosureTypeSpec:
                return "Closure";
            case ProtocolListTypeSpec protoList:
            {
                var sb = new StringBuilder();
                // SortedList enumerates in key order, so composition member order in the Swift source
                // cannot shuffle the token.
                foreach (var p in protoList.Protocols.Keys)
                    AppendCapitalized(sb, p.NameWithoutModule);
                return Sanitize(sb.Length == 0 ? "Any" : sb.ToString());
            }
            default:
                return Sanitize(spec?.ToString() ?? "Unknown");
        }
    }

    /// <summary>
    /// The member's shaped C# name with every collision-avoidance rename suppressed — no sibling
    /// property set, no parent type name (CS0542), no parent generic parameter names (CS0102). This is
    /// the name the member would carry if it were the only thing in the type, which is exactly the claim
    /// bare-name ownership tests.
    /// </summary>
    private static string UnrenamedNaturalName(MethodDecl decl) => ShapeNameInput(decl, decl.Name);

    /// <summary>
    /// Shapes a base-name input the way the emitter will, with the collision-avoidance renames
    /// suppressed. Both halves of a report record go through here so the record's natural and emitted
    /// names differ ONLY by what the ladder did — the property/CS0542 renames shift a family uniformly
    /// and would otherwise show up as spurious differences in the record.
    /// </summary>
    private static string ShapeNameInput(MethodDecl decl, string nameInput)
    {
        var ctx = PublicMethodNameContext.ForMethod(decl, siblingPropertyNames: null) with
        {
            ParentTypeName = null,
            ParentGenericParameterNames = null,
            MethodName = nameInput,
        };
        return NameProvider.GetPublicMethodName(ctx);
    }

    /// <summary>
    /// Publishes one ladder decision to the binding report. The ship gate reads these rather than the
    /// emitted identifiers: only a record carrying BOTH names can tell a resolver-assigned
    /// <c>Configure2</c> from an author's own <c>Vector3</c>.
    /// </summary>
    /// <summary>
    /// Ledger entry for the protocol lane, which resolves its own families through
    /// <see cref="ProtocolMethodDisambiguator"/> but must land in the same records — the ship gate's
    /// claim is about the whole public surface, not one lane's share of it.
    /// </summary>
    public static void RecordProtocolAssignment(MethodDecl method, OverloadNameOutcome outcome, string nameInput)
        => RecordAssignment(method, nameInput, outcome);

    /// <summary>
    /// Ledger entry for a lane that shapes its own names (the cross-module extension lane), recorded
    /// under the names that lane declares rather than the ones the type-body namer would give.
    /// </summary>
    public static void RecordLaneAssignment(MethodDecl method, OverloadNameOutcome outcome, string naturalName, string emittedName)
        => ReportCollector.RecordOverloadRenamed(
            method.ParentDecl?.Name ?? "<module>",
            DescribeSwiftSignature(method),
            naturalName,
            emittedName,
            outcome.ToString());

    private static void RecordAssignment(MethodDecl method, string nameInput, OverloadNameOutcome outcome)
        => ReportCollector.RecordOverloadRenamed(
            method.ParentDecl?.Name ?? "<module>",
            DescribeSwiftSignature(method),
            UnrenamedNaturalName(method),
            ShapeNameInput(method, nameInput),
            outcome.ToString());

    /// <summary>Swift-source-shaped rendering of a member, for a refusal report a consumer can act on.</summary>
    private static string DescribeSwiftSignature(MethodDecl method)
    {
        var sb = new StringBuilder(method.Name);
        sb.Append('(');
        bool first = true;
        for (int i = 1; i < method.CSSignature.Count; i++)
        {
            var arg = method.CSSignature[i];
            if (arg.SwiftTypeSpec == null || arg.SwiftTypeSpec.IsEmptyTuple)
                continue;
            if (!first) sb.Append(", ");
            var label = arg.GetSwiftName();
            sb.Append(string.IsNullOrEmpty(label) ? "_" : label);
            sb.Append(": ").Append(arg.SwiftTypeSpec.ToString());
            first = false;
        }
        sb.Append(')');
        var ret = method.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
        if (ret != null && !ret.IsEmptyTuple)
            sb.Append(" -> ").Append(ret.ToString());
        return sb.ToString();
    }

    private static string NameComponentOf(string projectedKey)
    {
        int paren = projectedKey.IndexOf('(');
        return paren < 0 ? projectedKey : projectedKey[..paren];
    }

    private static void AppendCapitalized(StringBuilder sb, string value)
    {
        if (string.IsNullOrEmpty(value))
            return;
        sb.Append(char.ToUpperInvariant(value[0]));
        if (value.Length > 1)
            sb.Append(value, 1, value.Length - 1);
    }

    private static string Sanitize(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (char.IsLetterOrDigit(c) || c == '_')
                sb.Append(c);
        }
        return sb.Length == 0 ? "Value" : sb.ToString();
    }
}
