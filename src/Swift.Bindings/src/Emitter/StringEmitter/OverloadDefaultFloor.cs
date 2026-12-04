// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;

namespace BindingsGeneration;

/// <summary>
/// Keeps the C# optional tails of one overload set from overlapping, so no consumer call binds two
/// emitted members equally well (CS0121).
///
/// <para>A member's projected signature keeps a Swift default as a C# optional parameter when the
/// default sits in the trailing run of C#-expressible defaults, and an async member always ends in an
/// optional <c>CancellationToken</c>. Two same-named members that agree on a leading run of parameter
/// types and both let a caller stop inside it tie for that call: C# prefers a candidate whose every
/// parameter has an argument, and neither has one. <see cref="OverloadAmbiguityGuard.AreAmbiguous"/>
/// decides that tie; this class answers it for the PRIMARY members, which reserve their signatures
/// unconditionally and are never checked against each other otherwise.</para>
///
/// <para>The answer follows Swift, which resolves such a call to the declaration that needs fewer
/// defaults: the longer member's defaults that overlap the shorter one become required in C#, so
/// the shorter member keeps the short call and the longer one is reached by passing its extra
/// argument. The Swift default still applies on the Swift side; only the C# <c>= value</c> is dropped,
/// which changes no member's metadata signature (binary compatible). Two members of equal arity are
/// ambiguous in Swift too, so both lose the overlapping defaults. The synthetic
/// <c>CancellationToken</c> is never made required.</para>
///
/// <para>The set is one scope's emitting members: a type body's methods and initializers, or a
/// module's free functions. A member is grouped under the C# name it emits as (the overload-name
/// disambiguation; an initializer's constructor, or the static <c>CreateWith…</c> or
/// <c>CreateAsync</c> factory it becomes, which shares the namespace of the methods; a failable
/// initializer's <c>TryCreate</c> lane, whose trailing <c>out</c> keeps it apart), and dropped from
/// the set when the member validation pipeline skips it, so a sibling that never emits does not cost
/// a member its defaults. A position passed by <c>ref</c> differs from the same type passed by value,
/// and a closure tombstone's parameters are all required. A declaration that is not one of its
/// scope's own members (a trimmed or specialized clone) has no floor: the overload producers check
/// their own candidates against the reserved set.</para>
///
/// <para>A floor removes a contiguous run of call lengths from a member, because C# optional
/// parameters only ever admit a contiguous range of argument counts: the shortest of those calls
/// may be ones no sibling takes (a sibling that requires more arguments than the call supplies, or
/// whose leading parameters provably take no argument this member's take). Those calls lose nothing to
/// ambiguity, so <see cref="RecoverableArities"/> names them, and
/// <see cref="DefaultParameterOverloadEmitter"/> gives the member a trimmed overload for each, whose
/// Swift call leaves the omitted defaults to Swift. A call length a sibling's own Swift declaration
/// also takes stays with the sibling, as the floor intends.</para>
///
/// <para>The floors are computed once per scope and emission attempt: a recovery retry can deny a
/// member the previous attempt emitted, and its siblings then keep their defaults.</para>
/// </summary>
internal static class OverloadDefaultFloor
{
    // Keyed by the emission attempt (a recovery retry renders with a new poison list, so the emitting
    // set can change) or, outside the recovery loop, by the type database; then by scope.
    private static readonly ConditionalWeakTable<object, ConditionalWeakTable<object, Dictionary<MethodDecl, MemberFloor>>> _cache = new();

    /// <summary>
    /// One floored member: how many leading projected parameters must be required, and the shorter
    /// argument counts the floor took from it that no sibling takes.
    /// </summary>
    private sealed record MemberFloor(int Required, IReadOnlySet<int> Recoverable);

    [ThreadStatic]
    private static HashSet<object>? _computing;

    /// <summary>
    /// How many leading projected parameters of <paramref name="decl"/> must be required in C#, at
    /// least: zero when no sibling overlaps it. A parameter before this index never carries a C#
    /// default, whatever its Swift default maps to.
    /// </summary>
    internal static int RequiredFloor(MethodDecl decl, ITypeDatabase typeDatabase)
        => FloorOf(decl, typeDatabase)?.Required ?? 0;

    /// <summary>
    /// The argument counts, below <paramref name="decl"/>'s <see cref="RequiredFloor"/> and at or
    /// above the parameters its Swift defaults leave required, that a call to it could supply before
    /// the floor and that no sibling in its overload set takes: no sibling accepts that many
    /// arguments unless its leading parameters provably take none of the arguments this member's
    /// leading parameters take. Each counts projected parameters as
    /// <see cref="RequiredFloor"/> does; an async member's trailing <c>CancellationToken</c> is never
    /// among them. Empty when the member has no floor.
    ///
    /// <para>A sibling's own Swift declaration decides "takes": its range runs from the parameters its
    /// Swift defaults leave required to its full length, whatever floor it was given in turn. Two
    /// members that both lost a call length to each other therefore both keep it lost, rather than
    /// each winning it back through a trim that ties the other's.</para>
    /// </summary>
    internal static IReadOnlySet<int> RecoverableArities(MethodDecl decl, ITypeDatabase typeDatabase)
        => FloorOf(decl, typeDatabase)?.Recoverable ?? EmptyArities;

    private static readonly IReadOnlySet<int> EmptyArities = new HashSet<int>();

    private static MemberFloor? FloorOf(MethodDecl decl, ITypeDatabase typeDatabase)
    {
        if (decl.IsAccessor || decl.IsSubscriptAccessor)
            return null;
        object? scope = decl.ParentDecl switch
        {
            ProtocolDecl => null,
            TypeDecl type => type,
            ModuleDecl module => module,
            null => decl.ModuleDecl,
            _ => null,
        };
        if (scope == null)
            return null;

        // Validating a sibling can build its signature, which asks for its floor in the same scope.
        // That inner question is answered from the natural tails (no floor), which is what the scope
        // computation itself reads.
        _computing ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
        if (_computing.Contains(scope))
            return null;
        var perScope = _cache.GetValue((object?)EmissionAttempt.Current ?? typeDatabase, _ => new());
        if (!perScope.TryGetValue(scope, out var floors))
        {
            _computing.Add(scope);
            try
            {
                floors = Compute(scope, typeDatabase);
            }
            finally
            {
                _computing.Remove(scope);
            }
            floors = perScope.GetValue(scope, _ => floors);
        }
        return floors.TryGetValue(decl, out var floor) ? floor : null;
    }

    /// <summary>
    /// How many leading projected parameters of an async member marked SB0008 must be required in C#
    /// so that the overload without its consume-degraded defaulted existential keeps the short call:
    /// one past the last defaulted parameter, in the trailing default run, that carries an existential
    /// a C#-authored conformer cannot reach Swift through (<see cref="SuppressedProxyTypeSpecWalk"/>).
    /// Zero for any other member, and without an emission context.
    ///
    /// <para><see cref="DefaultParameterOverloadEmitter"/> gives such a member an unmarked trim without
    /// the existential, so a caller that leaves it out is not warned about a parameter it never
    /// passes. A synchronous trim already wins that call (C# prefers the candidate that fills no
    /// default), but an async member and its trim both end in an optional <c>CancellationToken</c>,
    /// so the call ties (CS0121) unless the primary stops accepting it. As with a sibling's overlap
    /// above, Swift still applies the default; only the C# <c>= value</c> goes, and the trim carries
    /// the short call.</para>
    /// </summary>
    internal static int DegradedTrimFloor(MethodDecl decl, ITypeDatabase typeDatabase, ModuleEmissionContext? emissionContext)
    {
        if (emissionContext == null || !decl.IsAsync || decl.IsAccessor || decl.IsSubscriptAccessor
            || decl.ParentDecl is ProtocolDecl)
            return 0;
        var parameters = decl.CSSignature.Skip(1)
            .Where(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !a.SwiftTypeSpec.IsEmptyTuple)
            .ToList();
        // Side-effect free: no composition collector, as the walk requires.
        var handler = new ExistentialHandler(typeDatabase) { CurrentModuleName = (decl.ModuleDecl as ModuleDecl)?.Name };
        for (int i = parameters.Count - 1; i >= 0 && parameters[i].HasDefaultArg; i--)
        {
            if (SuppressedProxyTypeSpecWalk.CollectSuppressedProxyNames(parameters[i].SwiftTypeSpec, handler, emissionContext).Count > 0)
                return i + 1;
        }
        return 0;
    }

    private static Dictionary<MethodDecl, MemberFloor> Compute(object scope, ITypeDatabase typeDatabase)
    {
        var floors = new Dictionary<MethodDecl, MemberFloor>(ReferenceEqualityComparer.Instance);
        IReadOnlyList<MethodDecl> members = scope switch
        {
            TypeDecl type => type.Methods,
            ModuleDecl module => module.Methods,
            _ => Array.Empty<MethodDecl>(),
        };
        var pipeline = new MemberValidationPipeline(typeDatabase);

        // The emitting partition the scope's member walk dedups over: validation-passed, then
        // primary-signature-deduped.
        var emitting = new List<(MethodDecl Decl, bool IsTombstone)>();
        var primarySeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            var (willEmit, isTombstone) = BaseHandler.ClassifyOverridePrePassEmission(member, pipeline, null, typeDatabase);
            if (!willEmit)
                continue;
            if (!primarySeen.Add(BaseHandler.GetMethodSignatureKey(member, typeDatabase, null)))
                continue;
            emitting.Add((member, isTombstone));
        }
        var freeFunctionNames = scope is ModuleDecl ? FreeFunctionOverloadNames(emitting, typeDatabase) : null;

        var shapes = new List<(MethodDecl Decl, OverloadAmbiguityGuard.OverloadShape Shape, int Ceiling)>();
        foreach (var (member, isTombstone) in emitting)
        {
            if (member.IsAccessor || member.IsSubscriptAccessor || member.IsModuleInternal)
                continue;
            var nameOverride = NameOverride(member, typeDatabase, freeFunctionNames, out bool refused);
            if (refused)
                continue;
            var key = BaseHandler.GetProjectedCSharpMethodKey(member, typeDatabase, null, siblingPropertyNames: null,
                treatAsClosureTombstone: isTombstone, nameOverride: nameOverride);
            var natural = OverloadAmbiguityGuard.ParseKey(key, int.MaxValue);
            if (EmittedName(member, natural.Name, typeDatabase) is not { } name)
                continue;
            int arity = natural.ParameterTypes.Count;
            // A tombstone emits every parameter required.
            int required = isTombstone
                ? arity
                : Math.Max(0, arity - OverloadAmbiguityGuard.CountNaturalOptionalTail(member, typeDatabase));
            // The highest floor a member can take: every position but the CancellationToken.
            int ceiling = member.IsAsync ? Math.Max(0, arity - 1) : arity;
            // A member with no optional tail still takes part: it can be the shorter side of a pair.
            shapes.Add((member, new OverloadAmbiguityGuard.OverloadShape(
                name, WithPassingModifiers(member, natural.ParameterTypes), Math.Min(required, arity)), ceiling));
        }

        // Raise floors until no pair is ambiguous. Raising a member's floor only narrows the calls it
        // takes, so a pair found unambiguous stays so and one pass settles every pair.
        var requiredCounts = shapes.Select(s => s.Shape.RequiredCount).ToArray();
        for (int i = 0; i < shapes.Count; i++)
        {
            for (int j = i + 1; j < shapes.Count; j++)
            {
                var a = shapes[i].Shape with { RequiredCount = requiredCounts[i] };
                var b = shapes[j].Shape with { RequiredCount = requiredCounts[j] };
                if (!OverloadAmbiguityGuard.AreAmbiguous(a, b))
                    continue;
                int n = a.ParameterTypes.Count, m = b.ParameterTypes.Count;
                int prefix = OverloadAmbiguityGuard.SharedPrefixLength(a.ParameterTypes, b.ParameterTypes);
                int tieCeiling = Math.Min(prefix, Math.Min(n, m) - 1);
                // The longer member gives up its overlap; equal arity gives up both.
                if (n >= m)
                    requiredCounts[i] = Math.Max(requiredCounts[i], Math.Min(tieCeiling + 1, shapes[i].Ceiling));
                if (m >= n)
                    requiredCounts[j] = Math.Max(requiredCounts[j], Math.Min(tieCeiling + 1, shapes[j].Ceiling));
            }
        }

        for (int i = 0; i < shapes.Count; i++)
        {
            var natural = shapes[i].Shape;
            if (requiredCounts[i] <= natural.RequiredCount)
                continue;
            // The calls the floor took: from what the Swift defaults leave required up to the floor.
            // One stays lost when a sibling's Swift declaration takes that many arguments and the
            // leading parameters of the two are not provably told apart: the call is that sibling's,
            // or one argument list converts to both (`(long, int)` against `(int, long)`, or
            // `(int a, bool b)` against `(bool b, int a)` called with named arguments) and a trim
            // would tie it.
            var recoverable = new HashSet<int>();
            for (int k = natural.RequiredCount; k < requiredCounts[i]; k++)
            {
                bool taken = false;
                for (int j = 0; j < shapes.Count && !taken; j++)
                {
                    var sibling = shapes[j].Shape;
                    taken = j != i
                        && string.Equals(sibling.Name, natural.Name, StringComparison.Ordinal)
                        && sibling.RequiredCount <= k && k <= sibling.ParameterTypes.Count
                        && !LeadingParametersSeparate(shapes[i].Decl, natural, shapes[j].Decl, sibling, k, typeDatabase);
                }
                if (!taken)
                    recoverable.Add(k);
            }
            floors[shapes[i].Decl] = new MemberFloor(requiredCounts[i], recoverable);
        }
        return floors;
    }

    /// <summary>
    /// True when no call that fills <paramref name="a"/>'s first <paramref name="count"/> parameters,
    /// by position or by name, also fits <paramref name="b"/>
    /// (<see cref="OverloadAmbiguityGuard.AreSeparated(IReadOnlyList{string}, IReadOnlyList{string}, IReadOnlyList{TypeSpec?}?, IReadOnlyList{TypeSpec?}?, ITypeDatabase?, IReadOnlyList{string?}?, IReadOnlyList{string?}?)"/>,
    /// judged on the resolved Swift types). All of <paramref name="b"/>'s parameters are compared, not
    /// only its first <paramref name="count"/>: a named argument reaches a parameter of
    /// <paramref name="b"/> past that point when the ones before it are optional.
    /// </summary>
    private static bool LeadingParametersSeparate(MethodDecl a, OverloadAmbiguityGuard.OverloadShape aShape,
        MethodDecl b, OverloadAmbiguityGuard.OverloadShape bShape, int count, ITypeDatabase typeDatabase)
    {
        if (count == 0)
            return false;
        static IReadOnlyList<T> Lead<T>(IReadOnlyList<T> list, int count) => list.Take(count).ToList();
        int aArity = aShape.ParameterTypes.Count, bArity = bShape.ParameterTypes.Count;
        return OverloadAmbiguityGuard.AreSeparated(
            Lead(aShape.ParameterTypes, count), bShape.ParameterTypes,
            Lead(OverloadAmbiguityGuard.ProjectedPositionSpecs(a, aArity), count),
            OverloadAmbiguityGuard.ProjectedPositionSpecs(b, bArity),
            typeDatabase,
            Lead(OverloadAmbiguityGuard.ProjectedPositionNames(a, aArity), count),
            OverloadAmbiguityGuard.ProjectedPositionNames(b, bArity));
    }

    /// <summary>
    /// The C# member name a declaration emits as, keyed so that only members C# resolves together
    /// share it: a method's disambiguated name; an initializer's constructor; the static factory a
    /// label-colliding initializer (<c>CreateWith…</c>) or an async one (<c>CreateAsync</c>) becomes,
    /// under the same name as a method that emits it; a failable initializer's <c>TryCreate</c> lane,
    /// whose trailing <c>out</c> parameter no method shares. Null when the member is not grouped.
    /// </summary>
    private static string? EmittedName(MethodDecl member, string keyName, ITypeDatabase typeDatabase)
    {
        if (!member.IsConstructor)
            return keyName;
        switch (DefaultParameterOverloadEmitter.InitializerMemberKind(member))
        {
            case DefaultParameterOverloadEmitter.InitializerKind.AsyncFactory:
                return member.ParentDecl is TypeDecl ? NameProvider.GetMethodName("createAsync", null) : null;
            case DefaultParameterOverloadEmitter.InitializerKind.FailableFactory:
                return ".TryCreate";
            default:
                return member.ParentDecl is TypeDecl && OverloadNameDisambiguator.ForConstructor(member, typeDatabase) is { } factory
                    ? factory.FactoryName
                    : ".ctor";
        }
    }

    /// <summary>
    /// The key's parameter types with <c>ref</c> on the positions a Swift <c>inout</c> parameter
    /// fills: an argument passed by value is no argument for a <c>ref</c> parameter.
    /// </summary>
    private static IReadOnlyList<string> WithPassingModifiers(MethodDecl member, IReadOnlyList<string> types)
    {
        var inout = member.CSSignature.Skip(1)
            .Where(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !a.SwiftTypeSpec.IsEmptyTuple)
            .Select(a => a.IsInOut)
            .ToList();
        if (!inout.Contains(true) || inout.Count > types.Count)
            return types;
        return types.Select((t, i) => i < inout.Count && inout[i] ? "ref " + t : t).ToList();
    }

    private static string? NameOverride(MethodDecl member, ITypeDatabase typeDatabase,
        IReadOnlyDictionary<MethodDecl, OverloadNameAssignment>? freeFunctionNames, out bool refused)
    {
        refused = false;
        if (member.IsConstructor)
            return null;
        OverloadNameAssignment assignment;
        if (member.ParentDecl is TypeDecl)
            assignment = OverloadNameDisambiguator.ForMethod(member, typeDatabase);
        else if (freeFunctionNames != null)
            assignment = freeFunctionNames.GetValueOrDefault(member, OverloadNameAssignment.Natural);
        else
            return null;
        refused = assignment.IsRefused;
        return refused ? null : assignment.NameInput;
    }

    /// <summary>
    /// The overload names a module's free functions emit under, resolved over the same emitting
    /// partition and with the same key builder the module's free-function walk uses.
    /// </summary>
    private static Dictionary<MethodDecl, OverloadNameAssignment> FreeFunctionOverloadNames(
        IReadOnlyList<(MethodDecl Decl, bool IsTombstone)> emitting, ITypeDatabase typeDatabase)
    {
        var tombstone = new Dictionary<MethodDecl, bool>(ReferenceEqualityComparer.Instance);
        var keyed = new List<(MethodDecl, string)>(emitting.Count);
        foreach (var (decl, isTombstone) in emitting)
        {
            tombstone[decl] = isTombstone;
            keyed.Add((decl, BaseHandler.GetProjectedCSharpMethodKey(decl, typeDatabase, null,
                siblingPropertyNames: null, treatAsClosureTombstone: isTombstone)));
        }
        return OverloadNameDisambiguator.Resolve(
            keyed,
            (decl, nameOverride) => BaseHandler.GetProjectedCSharpMethodKey(decl, typeDatabase, null,
                siblingPropertyNames: null,
                treatAsClosureTombstone: tombstone.GetValueOrDefault(decl),
                nameOverride: nameOverride),
            decl => NameProvider.GetPublicMethodName(PublicMethodNameContext.ForMethod(decl, siblingPropertyNames: null)));
    }
}
