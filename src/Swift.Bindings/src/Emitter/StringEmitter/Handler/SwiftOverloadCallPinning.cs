// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Text.RegularExpressions;

namespace BindingsGeneration;

/// <summary>
/// What a generated Swift call needs to keep reaching the declaration it was generated for once
/// some defaulted arguments are left out. Produced by <see cref="SwiftOverloadCallPinning.Plan"/>.
/// </summary>
internal sealed class SwiftCallPinPlan
{
    private static readonly IReadOnlyDictionary<ArgumentDecl, string> NoPins =
        new Dictionary<ArgumentDecl, string>(ReferenceEqualityComparer.Instance);

    /// <summary>A call that already reaches its declaration, or omits nothing.</summary>
    public static readonly SwiftCallPinPlan Unchanged = new(NoPins, null);

    private readonly IReadOnlyDictionary<ArgumentDecl, string> _pins;

    internal SwiftCallPinPlan(IReadOnlyDictionary<ArgumentDecl, string> pins, string? winningSibling, bool isAmbiguous = false)
    {
        _pins = pins;
        WinningSibling = winningSibling;
        IsAmbiguous = isAmbiguous;
    }

    /// <summary>
    /// The same-named declaration Swift may bind the call to instead, when no spelled-out default
    /// can steer it back, or that Swift cannot tell the call's declaration from
    /// (<see cref="IsAmbiguous"/>). Non-null means the call must not be emitted.
    /// </summary>
    public string? WinningSibling { get; }

    /// <summary>
    /// True when Swift's own call, with the omitted arguments left out and nothing spelled in their
    /// place, fits <see cref="WinningSibling"/> exactly as well as the declaration, so Swift rejects
    /// it as ambiguous. A spelled-out default could still pick one of the two, but the reduced
    /// binding would then stand for a choice Swift itself refuses to make.
    /// </summary>
    public bool IsAmbiguous { get; }

    /// <summary>
    /// Why the call was refused, as a predicate of "the Swift call", for a log line; null when the
    /// plan is not refused.
    /// </summary>
    public string? RefusalReason => WinningSibling == null
        ? null
        : IsAmbiguous
            ? $"fits the same-named '{WinningSibling}' exactly as well, which Swift rejects as ambiguous"
            : $"resolves to the same-named '{WinningSibling}', and no omitted default can be spelled out to keep it on this declaration";

    /// <summary>True when the call cannot be made to reach its declaration.</summary>
    public bool IsRefused => WinningSibling != null;

    /// <summary>How many omitted arguments the call has to spell out.</summary>
    public int PinCount => _pins.Count;

    /// <summary>
    /// The complete call argument (label included) to write in place of the omitted
    /// <paramref name="arg"/>, or null when it stays omitted.
    /// </summary>
    public string? PinFor(ArgumentDecl arg) => _pins.TryGetValue(arg, out var pin) ? pin : null;
}

/// <summary>
/// Keeps a generated Swift call that omits defaulted arguments bound to the declaration it was
/// generated for.
///
/// <para>Wrappers call the original declaration by name and leave defaulted arguments out so that
/// Swift evaluates its own defaults. A shorter call fits more declarations, though, and Swift then
/// ranks every same-named declaration that accepts it, inherited ones included: a favored one beats
/// an <c>@_disfavoredOverload</c> one, the one needing fewer defaults beats an otherwise identical
/// one, and literal typing, conversions and generic specificity weigh in too. The wrapper compiles
/// whichever wins, so a binding named for one declaration could silently run another.</para>
///
/// <para><see cref="Plan"/> is deliberately one-sided. A sibling counts as able to take the call
/// unless that is provably impossible: an argument label it does not have, or an argument no implicit
/// conversion carries to its parameter's type (between distinct closed standard-library types, into a
/// struct or enum other than its own, from a value type into a class, from an existential into a value
/// type, from a struct or enum into a protocol it provably does not conform to, from a struct or
/// enum into a type parameter whose required protocol it provably does not conform to, between
/// function types of different arity, or between a function and a non-function, an existential
/// being no function and a non-optional function conforming to no protocol a module declares). The target counts
/// as winning only on rules that hold whatever else the solver weighs: it is synchronous where the
/// sibling is async (wrappers call a synchronous target from a synchronous body, and await a target
/// lifted to async by its isolation from an async body, where a declared-async sibling beats it
/// instead: see <see cref="LiftedCallWinner"/>); it is favored
/// where the sibling is disfavored; it is async where the sibling is not and neither is favored
/// over the other; or, as its declaration states it, it takes every passed argument at exactly the
/// same type and needs fewer defaults. Every other sibling is a competitor. Competitors are removed by spelling out omitted
/// defaults whose text is a literal the wrapper can repeat verbatim — the smallest such set that
/// leaves none — and a spelled-out default carries the value Swift would have supplied, so the call
/// means the same thing. When no set works, the plan is refused and the caller declines the member
/// rather than risk a call to the wrong declaration.</para>
/// </summary>
internal static class SwiftOverloadCallPinning
{
    // Literals that mean the same thing in the wrapper module as in the declaring one. #file and
    // #function evaluate the same written out as omitted; #line and #column are left out because a
    // written-out one evaluates at its own token, which need not be on the call's line.
    private static readonly Regex PortableDefault = new(
        @"^(nil|true|false|\[\]|\[:\]|-?(0x[0-9A-Fa-f_]+|0b[01_]+|0o[0-7_]+|[0-9][0-9_]*(\.[0-9_]+)?([eE][+-]?[0-9]+)?)" +
        @"|""([^""\\]|\\[^(])*""|\.[A-Za-z_][A-Za-z0-9_]*|#(file|fileID|filePath|function|dsohandle))$",
        RegexOptions.CultureInvariant);

    // Above this many spellable omitted defaults only "spell none" and "spell all" are tried.
    private const int MaxExhaustivePins = 10;

    /// <summary>
    /// Plans the call <paramref name="callTarget"/>'s wrapper makes when it leaves out every
    /// defaulted parameter <paramref name="isOmitted"/> accepts (debug parameters included).
    /// <paramref name="concreteArgType"/> supplies the Swift type the wrapper actually passes for a
    /// parameter whose declared type is generic; returning null leaves it unknown.
    /// <paramref name="typeDatabase"/> says which named types are structs, enums or classes; a type
    /// it does not know is taken to be convertible. <paramref name="boundGenericType"/> names the
    /// concrete Swift type the wrapper binds to one of the declaration's own generic parameters
    /// (given by its canonical <c>τ_d_i</c> name), or null when the call leaves it to inference;
    /// an omitted <c>T.Type</c> parameter whose <c>T</c> is bound can then be spelled out as
    /// <c>C.self</c>.
    /// </summary>
    public static SwiftCallPinPlan Plan(
        MethodDecl callTarget,
        Func<ArgumentDecl, bool> isOmitted,
        ITypeDatabase? typeDatabase,
        Func<ArgumentDecl, string?>? concreteArgType = null,
        Func<string, string?>? boundGenericType = null)
    {
        if (callTarget.GateReducedFrom is { } reduction)
            return PlanReducedCall(callTarget, reduction, isOmitted, typeDatabase, concreteArgType, boundGenericType);
        return PlanCall(callTarget, isOmitted, typeDatabase, concreteArgType, boundGenericType, canPin: null);
    }

    /// <summary>
    /// A gate-reduced overload's wrapper calls the declaration it was reduced from, leaving out the
    /// parameters the reduction dropped as well as those <paramref name="isOmitted"/> accepts, and
    /// Swift ranks that call against the full declaration. Only a parameter the overload still
    /// carries can be spelled out, so a call that needs a dropped one written out is refused.
    /// </summary>
    private static SwiftCallPinPlan PlanReducedCall(
        MethodDecl callTarget,
        GateReductionOrigin reduction,
        Func<ArgumentDecl, bool> isOmitted,
        ITypeDatabase? typeDatabase,
        Func<ArgumentDecl, string?>? concreteArgType,
        Func<string, string?>? boundGenericType)
    {
        var originalArgs = reduction.Original.CSSignature.Skip(1).ToList();
        // The overload's parameters pair with the kept indices by position. Once emission has
        // stripped the debug parameters, the signature holds the kept list without them (a replayed
        // render may hold copies of its arguments), and those are left to Swift as well.
        var keptArgs = (callTarget.SignatureBeforeDebugStrip ?? callTarget.CSSignature).Skip(1).ToList();
        var carriedArgs = callTarget.CSSignature.Skip(1).ToList();
        bool debugStripped = callTarget.SignatureBeforeDebugStrip != null;
        var counterpart = new Dictionary<ArgumentDecl, ArgumentDecl>(ReferenceEqualityComparer.Instance);
        int carriedCount = 0;
        for (int k = 0; k < keptArgs.Count; k++)
        {
            if (debugStripped && DefaultParameterOverloadEmitter.IsDebugParameter(keptArgs[k]))
                continue;
            // A signature that no longer lines up with the reduction cannot be replayed; refuse.
            if (k >= reduction.KeptIndices.Count || reduction.KeptIndices[k] >= originalArgs.Count || carriedCount >= carriedArgs.Count)
                return new SwiftCallPinPlan(NoPins, Describe(reduction.Original));
            counterpart[originalArgs[reduction.KeptIndices[k]]] = carriedArgs[carriedCount++];
        }
        if (carriedCount != carriedArgs.Count)
            return new SwiftCallPinPlan(NoPins, Describe(reduction.Original));

        var plan = PlanCall(
            reduction.Original,
            arg => !counterpart.TryGetValue(arg, out var own) || isOmitted(own),
            typeDatabase,
            concreteArgType is null ? null : arg => counterpart.TryGetValue(arg, out var own) ? concreteArgType(own) : null,
            boundGenericType,
            canPin: counterpart.ContainsKey);
        if (plan.IsRefused || plan.PinCount == 0)
            return plan;

        var pins = new Dictionary<ArgumentDecl, string>(ReferenceEqualityComparer.Instance);
        foreach (var (arg, own) in counterpart)
        {
            if (plan.PinFor(arg) is { } pin)
                pins[own] = pin;
        }
        return new SwiftCallPinPlan(pins, null);
    }

    private static SwiftCallPinPlan PlanCall(
        MethodDecl callTarget,
        Func<ArgumentDecl, bool> isOmitted,
        ITypeDatabase? typeDatabase,
        Func<ArgumentDecl, string?>? concreteArgType,
        Func<string, string?>? boundGenericType,
        Func<ArgumentDecl, bool>? canPin)
    {
        var kinds = new NominalKinds(typeDatabase);
        var args = callTarget.CSSignature.Skip(1).Where(a => !a.SwiftTypeSpec.IsEmptyTuple).ToList();
        var omitted = new HashSet<ArgumentDecl>(
            args.Where(a => a.HasDefaultArg && isOmitted(a)),
            ReferenceEqualityComparer.Instance);
        var declaration = callTarget.SpecializedFrom ?? callTarget;
        // Debug parameters already removed from the signature are left out of every call too.
        int strippedDefaults = StrippedDebugParameterCount(callTarget, declaration);
        // A call that forwards an autoclosure parameter as a value (see Competitors) fits a sibling
        // taking that value even when it omits nothing, so it is planned like a shortened call.
        if (omitted.Count == 0 && strippedDefaults == 0 && !args.Any(IsAutoclosure))
            return SwiftCallPinPlan.Unchanged;

        var siblings = VisibleSiblings(declaration);
        // A member lifted to async by its isolation is awaited, so a declared-async sibling another
        // declaration adds takes the shortened call too (LiftedCallWinner). Where such a declaration
        // was not parsed, nothing says the call this base name writes reaches the member.
        if (declaration.IsAsyncByIsolation)
        {
            siblings.AddRange(FurtherAsyncSiblings(declaration, typeDatabase, out var unseen, out _).Where(IsDeclaredAsync));
            if (unseen != null)
                return new SwiftCallPinPlan(NoPins, "async declaration " + unseen + " may hold");
        }
        var bound = BoundTypeParameters(declaration, callTarget, concreteArgType);
        if (bound.Count > 0)
            siblings.RemoveAll(sibling => PinsAnotherSpecialization(sibling, declaration, bound));
        if (siblings.Count == 0)
            return SwiftCallPinPlan.Unchanged;
        var declared = DeclaredParameters(callTarget, declaration);

        var pinnedTypes = new Dictionary<ArgumentDecl, string>(ReferenceEqualityComparer.Instance);
        var unpinned = Competitors(declaration, siblings, args, declared, omitted, NoPins, pinnedTypes, strippedDefaults, concreteArgType, kinds);
        if (unpinned.Count == 0)
            return SwiftCallPinPlan.Unchanged;

        // Swift's own reduced call may fit a sibling exactly as well as this declaration, which
        // swiftc rejects as ambiguous. A spelled-out default could still pick one of the two, but the
        // reduced binding would then stand for a choice Swift itself refuses to make, so it is refused.
        if (AmbiguousTwin(declaration, siblings, args, declared, omitted, strippedDefaults, concreteArgType, kinds) is { } twin)
            return new SwiftCallPinPlan(NoPins, Describe(twin), isAmbiguous: true);

        // A default read from the interface is this declaration's own even beside a sibling that
        // prints the same name: the parser keys a family's defaults by parameter types as well, and
        // gives an overload it cannot place a default only when the whole family agrees on it
        // (SwiftABIParser.TryGetOverloadFact). A metatype the wrapper binds is spelled from its type.
        var spellable = new List<(ArgumentDecl Arg, string Pin)>();
        foreach (var arg in args)
        {
            if (!omitted.Contains(arg) || !(canPin?.Invoke(arg) ?? true))
                continue;
            if (SpellBoundMetatype(arg, declaration, declared(arg), boundGenericType) is { } metatype)
            {
                spellable.Add((arg, CdeclParamMapper.BuildSwiftCallArgLabel(arg) + metatype + ".self"));
                pinnedTypes[arg] = metatype + ".Type";
            }
            else if (SpellDefault(arg) is { } pin)
            {
                spellable.Add((arg, pin));
            }
        }

        foreach (var subset in PinSubsets(spellable.Count))
        {
            var pins = new Dictionary<ArgumentDecl, string>(ReferenceEqualityComparer.Instance);
            foreach (var index in subset)
                pins[spellable[index].Arg] = spellable[index].Pin;
            if (Competitors(declaration, siblings, args, declared, omitted, pins, pinnedTypes, strippedDefaults, concreteArgType, kinds).Count == 0)
                return new SwiftCallPinPlan(pins, null);
        }
        return new SwiftCallPinPlan(NoPins, Describe(unpinned[0]));
    }

    /// <summary>The Swift spelling of <paramref name="method"/>, e.g. <c>create(grid:options:using:_:)</c>.</summary>
    public static string Describe(MethodDecl method)
    {
        var labels = SwiftParameters(method)
            .Where(a => !a.SwiftTypeSpec.IsEmptyTuple)
            .Select(a =>
            {
                var label = CdeclParamMapper.BuildSwiftCallArgLabel(a);
                return label.Length == 0 ? "_:" : label.TrimEnd();
            });
        return (method.IsConstructor ? "init" : method.Name) + "(" + string.Concat(labels) + ")";
    }

    private static readonly IReadOnlyDictionary<ArgumentDecl, string> NoPins =
        new Dictionary<ArgumentDecl, string>(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Whether Swift sees <paramref name="method"/> as <c>async</c>: declared so, not lifted to async
    /// by its isolation (<see cref="MethodDecl.IsAsyncByIsolation"/>), which leaves the declaration
    /// synchronous.
    /// </summary>
    internal static bool IsDeclaredAsync(MethodDecl method) => method.IsAsync && !method.IsAsyncByIsolation;

    /// <summary>
    /// Whether the awaited call to <paramref name="method"/>, a synchronous member lifted to async by
    /// its isolation, names it by its full name (<c>bump(_:extra:)(a, b)</c>) rather than by its base
    /// name (<see cref="SpellAwaitedCall"/>).
    ///
    /// <para>The binding awaits such a member from an async body, where Swift takes a declared-async
    /// overload over a synchronous one: <c>await box.bump(a)</c> would run a sibling
    /// <c>bump(_:extra:) async</c> whose defaulted <c>extra</c> lets it accept the call. A full name
    /// leaves only the declarations with exactly those argument labels to choose from, so it reaches
    /// the member whatever the module, or a module extending the type, declares beside it. It takes
    /// every argument, so it is used only where the call passes every parameter: not for a member
    /// with no parameters (a full name needs at least one label), nor for a call that leaves
    /// defaulted or debug parameters to Swift, nor for a variadic or empty-tuple parameter. Those calls
    /// keep the base name, and <see cref="LiftedCallWinner"/> refuses the member when a sibling Swift
    /// could prefer is visible.</para>
    /// </summary>
    internal static bool CallsByFullName(MethodDecl method)
    {
        if (!method.IsAsyncByIsolation || method.AsyncPropertyName != null || method.IsAccessor
            || method.DefaultArgumentsOmittedFrom != null || method.GateReducedFrom != null
            || method.SignatureBeforeDebugStrip != null)
            return false;
        var parameters = method.CSSignature.Skip(1).ToList();
        return parameters.Count > 0
            && parameters.All(a => !a.SwiftTypeSpec.IsEmptyTuple && !a.SwiftTypeSpec.IsVariadic
                && !SwiftABIParser.IsVariadicArraySpec(a.SwiftTypeSpec));
    }

    /// <summary>Whether two declarations share Swift's argument labels (a full name), whatever emission stripped.</summary>
    private static bool SameArgumentLabels(MethodDecl a, MethodDecl b) =>
        SwiftParameters(a).Select(CdeclParamMapper.BuildSwiftCallArgLabel)
            .SequenceEqual(SwiftParameters(b).Select(CdeclParamMapper.BuildSwiftCallArgLabel));

    /// <summary>
    /// The awaited call <c>{callee}(…)</c> to <paramref name="method"/> with <paramref name="arguments"/>
    /// (each the label the call writes, e.g. <c>"extra: "</c> or <c>""</c>, and the value): by full
    /// name with the labels moved into it when <see cref="CallsByFullName"/> says so and the call
    /// passes every parameter, by base name otherwise. <paramref name="separator"/> joins the values.
    /// </summary>
    internal static string SpellAwaitedCall(MethodDecl method, string callee,
        IReadOnlyList<(string Label, string Value)> arguments, string separator = ", ")
    {
        if (!CallsByFullName(method))
            return $"{callee}({string.Join(separator, arguments.Select(a => a.Label + a.Value))})";
        // LiftedCallWinner let the member through on the promise of a call by full name, which takes
        // every argument; a call passing fewer would reach whatever Swift prefers.
        if (arguments.Count != method.CSSignature.Count - 1)
            throw new InvalidOperationException(
                $"The awaited call to '{Describe(method)}' must pass every argument to call it by its full name; it passes {arguments.Count}.");
        // A label in a full name is a name, so a keyword one is written in backticks there.
        var fullName = string.Concat(arguments.Select(a => FullNameLabel(a.Label) + ":"));
        return $"{callee}({fullName})({string.Join(separator, arguments.Select(a => a.Value))})";
    }

    /// <summary>
    /// One argument of a call, written with its label in front, as that label
    /// (<see cref="CdeclParamMapper.BuildSwiftCallArgLabel"/>, e.g. <c>"extra: "</c>) and the value.
    /// An argument written without the label is all value.
    /// </summary>
    internal static (string Label, string Value) SplitCallArgLabel(ArgumentDecl parameter, string argument)
    {
        var label = CdeclParamMapper.BuildSwiftCallArgLabel(parameter);
        return label.Length > 0 && argument.StartsWith(label, StringComparison.Ordinal)
            ? (label, argument[label.Length..])
            : ("", argument);
    }

    private static string FullNameLabel(string callLabel)
    {
        var label = callLabel.TrimEnd().TrimEnd(':');
        if (label.Length == 0)
            return "_";
        return label.StartsWith('`') ? label : NameProvider.EscapeSwiftKeyword(label);
    }

    /// <summary>
    /// The same-named declared-async sibling the awaited call to <paramref name="method"/> may reach
    /// instead of it, or null. Only a member lifted to async by its isolation is at risk: the binding
    /// awaits it from an async body, where Swift takes any declared-async overload that accepts the
    /// call over the synchronous member, favoring included. A call by full name
    /// (<see cref="CallsByFullName"/>) still reaches a sibling under the same full name (an async twin
    /// taking the same arguments), which no spelling of the call can tell apart; a call by base name
    /// reaches any sibling that accepts it, defaulted parameters included. Such a member is withheld.
    ///
    /// <para>The siblings are every same-named member the wrapper's call can see: the type's own and
    /// inherited ones (<see cref="VisibleSiblings"/>), and those other declarations add
    /// (<see cref="FurtherAsyncSiblings"/>): the members a dependency declares on a type this module
    /// extends, a dependency superclass's, and the extension members of a protocol the type conforms
    /// to. Where such a declaration was not parsed (a dependency read from its database alone, a
    /// superclass from another framework), a call by base name is withheld too
    /// (<see cref="IsUnseenRival"/>): nothing says no sibling there takes it. A call by full name
    /// keeps its member, since only a twin under the same full name could take it.</para>
    /// </summary>
    public static string? LiftedCallWinner(MethodDecl method, ITypeDatabase? typeDatabase)
    {
        if (!method.IsAsyncByIsolation || method.AsyncPropertyName != null || method.IsAccessor)
            return null;
        var declaration = method.SpecializedFrom ?? method;
        var siblings = VisibleSiblings(declaration)
            .Concat(FurtherAsyncSiblings(declaration, typeDatabase, out var unseen, out var unseenTwin))
            .Where(IsDeclaredAsync)
            .ToList();
        // An unparsed declaration under the member's own full name takes even a call by full name.
        if (unseenTwin != null)
            return UnseenRivalPrefix + unseenTwin;
        bool byFullName = CallsByFullName(method);
        if (siblings.Count == 0)
            return byFullName || unseen == null ? null : UnseenRivalPrefix + unseen;

        var kinds = new NominalKinds(typeDatabase);
        var declared = DeclaredParameters(method, declaration);
        var call = new List<CallArg>();
        foreach (var arg in method.CSSignature.Skip(1).Where(a => !a.SwiftTypeSpec.IsEmptyTuple))
        {
            var label = CdeclParamMapper.BuildSwiftCallArgLabel(arg);
            var passed = arg.SwiftTypeSpec is ClosureTypeSpec { IsAutoClosure: true } autoclosure
                ? autoclosure.ReturnType
                : arg.SwiftTypeSpec;
            call.Add(arg.IsGeneric || IsGenericSpec(passed)
                ? new CallArg(label, declared(arg), null, null, null)
                : new CallArg(label, declared(arg), passed.ToString(), passed, null));
        }

        foreach (var sibling in siblings)
        {
            // A full name names only the declarations with exactly the member's argument labels.
            if (byFullName && !SameArgumentLabels(sibling, method))
                continue;
            if (!MayAccept(sibling, call, kinds, out _, out _, out _))
                continue;
            return Describe(sibling) + " async";
        }
        return byFullName || unseen == null ? null : UnseenRivalPrefix + unseen;
    }

    private const string UnseenRivalPrefix = "\u0001unseen:";

    /// <summary>
    /// Whether <paramref name="winningSibling"/>, from <see cref="LiftedCallWinner"/>, names
    /// declarations this generation could not see rather than one sibling.
    /// </summary>
    internal static bool IsUnseenRival(string winningSibling) =>
        winningSibling.StartsWith(UnseenRivalPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The report detail of a member <see cref="LiftedCallWinner"/> refused for
    /// <paramref name="winningSibling"/>.
    /// </summary>
    public static string LiftedCallSkipDetail(MethodDecl method, string winningSibling) =>
        IsUnseenRival(winningSibling) && CallsByFullName(method)
            ? $"'{Describe(method)}' is isolated to an actor, so its binding awaits it by its full name; from that async body " +
              $"Swift prefers an async declaration under the same full name over a synchronous one, and " +
              $"{winningSibling[UnseenRivalPrefix.Length..]} may be one this generation cannot see."
        : IsUnseenRival(winningSibling)
            ? $"'{Describe(method)}' is isolated to an actor, so its binding awaits it by its base name; from that async body " +
              $"Swift prefers a same-named async declaration that accepts the call over a synchronous one, and " +
              $"{winningSibling[UnseenRivalPrefix.Length..]} may declare one this generation cannot see."
            : $"'{Describe(method)}' is isolated to an actor, so its binding awaits it; from that async body Swift resolves " +
              $"the call to the same-named '{winningSibling}', which it prefers over a synchronous declaration.";

    /// <summary>
    /// <see cref="LiftedCallWinner"/>'s rival for a log line: the sibling, or where an unseen one may be.
    /// </summary>
    public static string DescribeRival(string winningSibling) =>
        IsUnseenRival(winningSibling) ? winningSibling[UnseenRivalPrefix.Length..] : winningSibling;

    /// <summary>
    /// Same-named members the awaited call to <paramref name="declaration"/> can see that
    /// <see cref="VisibleSiblings"/> does not: declarations of another module, and protocol
    /// extensions. <paramref name="unseen"/> names, for the report, declarations that may hold more
    /// but were not parsed, or is null. A standard-library or platform protocol's extensions are not
    /// looked at.
    /// </summary>
    private static List<MethodDecl> FurtherAsyncSiblings(
        MethodDecl declaration, ITypeDatabase? typeDatabase, out string? unseen, out string? unseenTwin)
    {
        unseen = null;
        unseenTwin = null;
        var found = new List<MethodDecl>();
        var dependencies = typeDatabase?.GetDependencyModuleDecls() ?? Array.Empty<ModuleDecl>();
        var ownModule = declaration.ModuleDecl;
        var modules = (ownModule != null ? new[] { ownModule } : Array.Empty<ModuleDecl>()).Concat(dependencies).ToList();

        void AddSameNamed(IEnumerable<MethodDecl> members)
        {
            found.AddRange(members.Where(m =>
                !ReferenceEquals(m, declaration) &&
                string.Equals(m.Name, declaration.Name, StringComparison.Ordinal) &&
                m.IsConstructor == declaration.IsConstructor &&
                m.MethodType == declaration.MethodType &&
                !m.IsAccessor && !m.IsModuleInternal && !m.IsSpiProtected &&
                !IsSameDeclaration(m, declaration)));
        }

        if (declaration.ParentDecl is not TypeDecl typeDecl)
        {
            // A free function: the wrapper imports every dependency, whose free functions its
            // unqualified call sees beside the module's own.
            foreach (var dependency in dependencies.Where(d => d.Name != ownModule?.Name))
                AddSameNamed(dependency.Methods);
            return found;
        }

        // The type, then its superclasses. VisibleSiblings has already read the type's own members
        // and the superclasses it reaches through ResolvedSuperclass; a type another module declares
        // adds what that module gives it, and a superclass only a dependency declares is read here.
        var protocols = new List<SwiftTypeName>();
        var visited = new HashSet<TypeDecl>(ReferenceEqualityComparer.Instance);
        TypeDecl? node = typeDecl;
        bool covered = true;
        while (node != null && visited.Add(node))
        {
            if (!covered)
                AddSameNamed(node.Methods);
            protocols.AddRange(ConformancesOf(node));
            TypeDecl? declared = null;
            if (ownModule != null && !string.Equals(node.SwiftTypeName.Module, ownModule.Name, StringComparison.Ordinal))
            {
                declared = dependencies.Where(d => d.Name == node.SwiftTypeName.Module)
                    .Select(d => FindTypeDecl(d, node.SwiftTypeName)).FirstOrDefault(t => t != null);
                if (declared == null)
                {
                    if (!IsTransparentForeignType(node.SwiftTypeName))
                        unseen ??= $"the members module '{node.SwiftTypeName.Module}' declares on '{node.SwiftTypeName.ModuleQualifiedName}'";
                }
                else if (!ReferenceEquals(declared, node))
                {
                    AddSameNamed(declared.Methods);
                    protocols.AddRange(ConformancesOf(declared));
                }
                // Another dependency extending the same type adds members the wrapper, which imports
                // every dependency, sees beside it.
                foreach (var extending in dependencies.Where(d => d.Name != node.SwiftTypeName.Module)
                             .Select(d => FindTypeDecl(d, node.SwiftTypeName))
                             .OfType<TypeDecl>()
                             .Where(t => !ReferenceEquals(t, node) && !ReferenceEquals(t, declared)))
                {
                    AddSameNamed(extending.Methods);
                    protocols.AddRange(ConformancesOf(extending));
                }
            }

            var viaNode = node as ClassDecl;
            var source = (declared as ClassDecl) ?? viaNode;
            if (source == null)
                break;
            if (source.ResolvedSuperclass != null)
            {
                covered = covered && ReferenceEquals(source, viaNode);
                node = source.ResolvedSuperclass;
                continue;
            }
            if (source.DirectSuperclassName is not { } superName || superName == "NSObject")
                break;
            if (!SwiftTypeName.TryFromModuleQualifiedName(superName, out var superType))
            {
                unseen ??= $"its superclass '{superName}'";
                break;
            }
            if (IsTransparentForeignType(superType))
                break;
            var superDecl = modules.Select(m => FindTypeDecl(m, superType)).FirstOrDefault(t => t != null);
            if (superDecl == null)
            {
                unseen ??= $"its superclass '{superName}'";
                break;
            }
            covered = false;
            node = superDecl;
        }

        // The extension members of every protocol the type, or the protocol itself, conforms to.
        if (typeDecl is ProtocolDecl ownProtocol)
            protocols.Add(ownProtocol.SwiftTypeName);
        var seenProtocols = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<SwiftTypeName>(protocols);
        while (queue.Count > 0)
        {
            var name = queue.Dequeue();
            if (!seenProtocols.Add(name.ModuleQualifiedName))
                continue;
            // A parsed module's extension of a protocol another module declares is not kept as
            // members (only class and struct receivers reach the cross-module path); the parser
            // records each such member unbound, without a signature to rank. A same-named one that
            // may be async may take the call: by base name always, by full name when it is a twin.
            // The parser records the ABI's spelling: the Swift name (`checked`, where the declaration
            // holds the C#-safe `_checked`) and labels without backticks.
            var swiftName = Unescaped(declaration.GetSwiftName());
            var labels = LabelsOf(Describe(declaration));
            bool isStatic = declaration.MethodType != MethodType.Instance;
            foreach (var (extendingModule, member) in modules
                         .SelectMany(m => m.UnboundForeignReceiverMembers.Select(u => (m, u)))
                         .Where(x => x.u.Kind == BindingItemKind.Method && x.u.IsPublic && x.u.IsAsync != false
                             && string.Equals(x.u.ForeignTypeQualifiedName, name.ModuleQualifiedName, StringComparison.Ordinal)
                             && string.Equals(Unescaped(x.u.Name), swiftName, StringComparison.Ordinal)
                             && (x.u.IsStatic ?? false) == isStatic))
            {
                var where = $"the extension member '{member.PrintedName ?? member.Name}' module '{extendingModule.Name}' adds to protocol '{name.ModuleQualifiedName}'";
                unseen ??= where;
                if (member.PrintedName == null || string.Equals(LabelsOf(member.PrintedName), labels, StringComparison.Ordinal))
                    unseenTwin ??= where;
            }
            var protocol = modules.SelectMany(m => m.Protocols)
                .FirstOrDefault(p => p.SwiftTypeName.ModuleQualifiedName == name.ModuleQualifiedName)
                ?? modules.Select(m => FindTypeDecl(m, name)).OfType<ProtocolDecl>().FirstOrDefault();
            if (protocol == null)
            {
                // A protocol of a module this generation read only from its database can carry
                // extension members it cannot see. One a parsed module does not declare publicly has
                // no extension the wrapper can call, and the standard library's and the platform's
                // are not looked at.
                if (!string.IsNullOrEmpty(name.Module) && !modules.Any(m => m.Name == name.Module)
                    && !AppleFrameworkRegistry.IsSwiftSystemModule(name.Module)
                    && !AppleFrameworkRegistry.IsKnownModule(name.Module))
                    unseen ??= $"the extensions of protocol '{name.ModuleQualifiedName}'";
                continue;
            }
            AddSameNamed(protocol.ExtensionMembers.OfType<MethodDecl>());
            if (!ReferenceEquals(protocol, typeDecl))
                AddSameNamed(protocol.Methods);
            foreach (var inherited in protocol.InheritedProtocols)
            {
                var inheritedModule = string.IsNullOrEmpty(inherited.Module) ? protocol.SwiftTypeName.Module : inherited.Module;
                queue.Enqueue(SwiftTypeName.FromModuleQualifiedName($"{inheritedModule}.{inherited.NameWithoutModule}"));
            }
        }
        return found;
    }

    private static string Unescaped(string name) => name.Replace("`", "", StringComparison.Ordinal);

    /// <summary>The argument-label part of a full name (<c>(_:extra:)</c>), without backticks.</summary>
    private static string LabelsOf(string fullName)
    {
        var open = fullName.IndexOf('(');
        return open < 0 ? "()" : Unescaped(fullName[open..]);
    }

    private static IEnumerable<SwiftTypeName> ConformancesOf(TypeDecl typeDecl) => typeDecl switch
    {
        ClassDecl c => c.Conformances.Select(x => x.Protocol),
        StructDecl s => s.Conformances.Select(x => x.Protocol),
        EnumDecl e => e.Conformances.Select(x => x.Protocol),
        _ => [],
    };

    /// <summary>A foreign type whose members hold no same-named async declaration a binding could lose a call to.</summary>
    private static bool IsTransparentForeignType(SwiftTypeName typeName) =>
        typeName.Name == "NSObject" && typeName.Module is "ObjectiveC" or "Foundation";

    private static TypeDecl? FindTypeDecl(ModuleDecl module, SwiftTypeName typeName)
    {
        static TypeDecl? Search(IEnumerable<TypeDecl> types, SwiftTypeName name)
        {
            foreach (var type in types)
            {
                if (type.SwiftTypeName == name)
                    return type;
                if (Search(type.Types, name) is { } nested)
                    return nested;
            }
            return null;
        }
        return Search(module.Types, typeName) ?? Search(module.Protocols, typeName);
    }

    /// <summary>The parameters Swift declares, debug parameters emission removed included.</summary>
    private static IEnumerable<ArgumentDecl> SwiftParameters(MethodDecl method)
        => (method.SignatureBeforeDebugStrip ?? method.CSSignature).Skip(1);

    /// <summary>
    /// How many of the declaration's debug parameters <paramref name="callTarget"/>'s signature no
    /// longer carries: its wrapper cannot pass them, so they are always left to Swift.
    /// </summary>
    private static int StrippedDebugParameterCount(MethodDecl callTarget, MethodDecl declaration)
    {
        var full = declaration.SignatureBeforeDebugStrip ?? callTarget.SignatureBeforeDebugStrip;
        if (full == null)
            return 0;
        int declared = full.Skip(1).Count(DefaultParameterOverloadEmitter.IsDebugParameter);
        int passed = callTarget.CSSignature.Skip(1).Count(DefaultParameterOverloadEmitter.IsDebugParameter);
        return Math.Max(0, declared - passed);
    }

    private static string? SpellDefault(ArgumentDecl arg)
    {
        var expression = arg.SwiftDefaultExpression?.Trim();
        if (string.IsNullOrEmpty(expression) || !PortableDefault.IsMatch(expression))
            return null;
        return CdeclParamMapper.BuildSwiftCallArgLabel(arg) + expression;
    }

    /// <summary>
    /// The concrete type to spell an omitted <c>T.Type = T.self</c> parameter with (<c>C.self</c>),
    /// when the wrapper binds the declaration's own <c>T</c> to the plain named type <c>C</c>. Swift
    /// then binds <c>T</c> from the argument and passes the value the default would have, without
    /// evaluating anything else. The default must read <c>T.self</c>: a default that only produces
    /// a metatype (<c>log(T.self)</c>) would no longer run. That text is this declaration's even
    /// when a sibling shares its printed name: the parser applies a shared default only when every
    /// overload of that signature agrees on it (<c>SwiftABIParser.TryGetOverloadFact</c>).
    /// </summary>
    private static string? SpellBoundMetatype(
        ArgumentDecl arg, MethodDecl declaration, ArgumentDecl? declared, Func<string, string?>? boundGenericType)
    {
        if (boundGenericType == null || MetatypeInstance((declared ?? arg).SwiftTypeSpec.ToString()) is not { } parameter
            || !IsGenericName(parameter) || parameter.IndexOfAny(['<', '[', '(', '?', '!', ' ', '&', '.']) >= 0)
            return null;
        if (boundGenericType(parameter) is not { } concrete || !IsPlainName(concrete))
            return null;
        return ReadsOwnMetatype((declared ?? arg).SwiftDefaultExpression ?? arg.SwiftDefaultExpression, parameter, declaration)
            ? concrete
            : null;
    }

    /// <summary>Whether a default expression is <c>T.self</c> for <paramref name="method"/>'s generic parameter <paramref name="parameter"/>.</summary>
    private static bool ReadsOwnMetatype(string? expression, string parameter, MethodDecl method)
    {
        expression = expression?.Trim();
        var sugared = method.GenericParameters.FirstOrDefault(p => string.Equals(p.TypeName, parameter, StringComparison.Ordinal))?.SugaredTypeName;
        return expression != null && (expression == parameter + ".self" || (sugared != null && expression == sugared + ".self"));
    }

    /// <summary>The instance type a metatype spelling <c>X.Type</c> names, or null.</summary>
    private static string? MetatypeInstance(string text)
    {
        text = text.Trim();
        return text.Length > ".Type".Length && text.EndsWith(".Type", StringComparison.Ordinal) ? text[..^".Type".Length] : null;
    }

    /// <summary>
    /// The index sets of <paramref name="count"/> spellable defaults to try, smallest first, so the
    /// call spells out no more than it needs to. The empty set is skipped: the caller has already
    /// found the unpinned call at risk.
    /// </summary>
    private static IEnumerable<int[]> PinSubsets(int count)
    {
        if (count == 0)
            yield break;
        if (count > MaxExhaustivePins)
        {
            yield return Enumerable.Range(0, count).ToArray();
            yield break;
        }
        for (int size = 1; size <= count; size++)
        {
            foreach (var subset in Combinations(count, size))
                yield return subset;
        }
    }

    private static IEnumerable<int[]> Combinations(int count, int size)
    {
        var indices = Enumerable.Range(0, size).ToArray();
        while (true)
        {
            yield return (int[])indices.Clone();
            int i = size - 1;
            while (i >= 0 && indices[i] == count - size + i)
                i--;
            if (i < 0)
                yield break;
            indices[i]++;
            for (int j = i + 1; j < size; j++)
                indices[j] = indices[j - 1] + 1;
        }
    }

    /// <summary>
    /// The same-named declarations a call to <paramref name="declaration"/> could also reach: its
    /// type's own members, then those it inherits from superclasses in the module that its own
    /// members do not override.
    /// </summary>
    private static List<MethodDecl> VisibleSiblings(MethodDecl declaration)
    {
        var scopes = new List<IEnumerable<MethodDecl>>();
        if (declaration.ParentDecl is TypeDecl typeDecl)
        {
            scopes.Add(typeDecl.Methods);
            for (var ancestor = (typeDecl as ClassDecl)?.ResolvedSuperclass; ancestor != null; ancestor = ancestor.ResolvedSuperclass)
                scopes.Add(ancestor.Methods);
        }
        else if (declaration.ModuleDecl?.Methods is { } moduleMethods)
        {
            scopes.Add(moduleMethods);
        }

        var siblings = new List<MethodDecl>();
        var nearer = new List<MethodDecl> { declaration };
        for (int scope = 0; scope < scopes.Count; scope++)
        {
            var sameName = scopes[scope].Where(m =>
                    string.Equals(m.Name, declaration.Name, StringComparison.Ordinal) &&
                    m.IsConstructor == declaration.IsConstructor &&
                    m.MethodType == declaration.MethodType &&
                    !m.IsAccessor &&
                    !m.IsModuleInternal &&
                    !m.IsSpiProtected)
                .ToList();

            if (scope == 0)
            {
                // The declaration itself is normally in its own member list; a copy of it (same
                // symbol, or the same parameter list when the copy's symbol was rewritten) must not
                // count as a rival.
                bool found = sameName.Any(m => IsSameDeclaration(m, declaration));
                siblings.AddRange(sameName.Where(m =>
                    found ? !IsSameDeclaration(m, declaration) : !HasSameSignature(m, declaration)));
            }
            else
            {
                // An ancestor member is overridden only by a nearer `override` that repeats its
                // whole signature; Swift also overloads on the result type and on generic
                // constraints alone. An initializer's result is its own class, so an overriding
                // one (a redeclared `required init` included) repeats everything but that.
                siblings.AddRange(sameName.Where(m => !nearer.Any(n => n.IsOverride && (n.IsConstructor
                    ? HasSameParameterList(n, m) && string.Equals(n.RawGenericSig, m.RawGenericSig, StringComparison.Ordinal)
                    : HasSameSignature(n, m)))));
            }
            nearer.AddRange(sameName);
        }
        return siblings;
    }

    /// <summary>
    /// The concrete types the planned call puts in place of the declaring type's own generic
    /// parameters: from a specialized copy's signature, or from what
    /// <paramref name="concreteArgType"/> says the wrapper passes for a parameter typed with one. A
    /// parameter bound two ways, or to anything but a plain named type, maps to null.
    /// </summary>
    private static Dictionary<string, string?> BoundTypeParameters(
        MethodDecl declaration, MethodDecl callTarget, Func<ArgumentDecl, string?>? concreteArgType)
    {
        var bound = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (declaration.ParentDecl is not TypeDecl { GenericParameters.Count: > 0 } parent)
            return bound;
        var typeParameters = parent.GenericParameters.Select(p => p.TypeName).ToHashSet(StringComparer.Ordinal);

        if (!ReferenceEquals(callTarget, declaration) && callTarget.CSSignature.Count == declaration.CSSignature.Count)
        {
            for (int i = 0; i < declaration.CSSignature.Count; i++)
                Bind(declaration.CSSignature[i].SwiftTypeSpec, callTarget.CSSignature[i].SwiftTypeSpec, typeParameters, bound);
        }
        if (concreteArgType != null)
        {
            foreach (var arg in callTarget.CSSignature.Skip(1))
            {
                if (arg.SwiftTypeSpec is NamedTypeSpec { GenericParameters.Count: 0 } named && typeParameters.Contains(named.Name)
                    && concreteArgType(arg) is { } concrete)
                    Record(named.Name, IsPlainName(concrete) ? concrete : null, bound);
            }
        }
        return bound;
    }

    /// <summary>
    /// Records the concrete named type <paramref name="specialized"/> puts where
    /// <paramref name="declared"/> has a bare type parameter.
    /// </summary>
    private static void Bind(TypeSpec declared, TypeSpec specialized, HashSet<string> typeParameters, Dictionary<string, string?> bound)
    {
        if (declared is not NamedTypeSpec named)
            return;
        if (named.GenericParameters.Count == 0 && typeParameters.Contains(named.Name))
        {
            var plain = specialized is NamedTypeSpec { GenericParameters.Count: 0 } other && IsPlainName(other.Name) ? other.Name : null;
            Record(named.Name, plain, bound);
            return;
        }
        if (specialized is NamedTypeSpec same
            && string.Equals(named.Name, same.Name, StringComparison.Ordinal)
            && named.GenericParameters.Count == same.GenericParameters.Count)
        {
            for (int i = 0; i < named.GenericParameters.Count; i++)
                Bind(named.GenericParameters[i], same.GenericParameters[i], typeParameters, bound);
        }
    }

    private static void Record(string parameter, string? concrete, Dictionary<string, string?> bound) =>
        bound[parameter] = bound.TryGetValue(parameter, out var earlier) && !string.Equals(earlier, concrete, StringComparison.Ordinal)
            ? null
            : concrete;

    private static bool IsPlainName(string type) =>
        type.Length > 0 && !IsGenericName(type) && type.IndexOfAny(['<', '[', '(', '?', '!', ' ', '&']) < 0;

    /// <summary>
    /// Whether <paramref name="sibling"/>, a member of the same generic type, pins one of the type's
    /// parameters to a concrete type (<c>extension Box where V == A</c>) that the planned call binds
    /// to another. The wrapper calls that specialization, which such a member is not part of. Swift
    /// prints a same-type requirement with the canonical type, never an alias, but may name the
    /// module a type was first defined in, so only differing simple names count as different types.
    /// </summary>
    private static bool PinsAnotherSpecialization(MethodDecl sibling, MethodDecl declaration, Dictionary<string, string?> bound)
    {
        if (!ReferenceEquals(sibling.ParentDecl, declaration.ParentDecl))
            return false;
        foreach (var parameter in sibling.GenericParameters)
        {
            if (!bound.TryGetValue(parameter.TypeName, out var concrete) || concrete == null)
                continue;
            foreach (var pin in parameter.GenericConformances)
            {
                if (pin.Kind == ConformanceKind.ConcreteType && pin.Path.Length == 1
                    && IsPlainName(pin.ConformanceTarget.ModuleQualifiedName)
                    && !string.Equals(SimpleName(pin.ConformanceTarget.ModuleQualifiedName), SimpleName(concrete), StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    private static string SimpleName(string qualified) => qualified[(qualified.LastIndexOf('.') + 1)..];

    private static bool IsSameDeclaration(MethodDecl candidate, MethodDecl declaration) =>
        ReferenceEquals(candidate, declaration) ||
        string.Equals(candidate.MangledName, declaration.MangledName, StringComparison.Ordinal);

    /// <summary>Same parameter list, result type and generic signature.</summary>
    private static bool HasSameSignature(MethodDecl a, MethodDecl b) =>
        HasSameParameterList(a, b) &&
        string.Equals(a.CSSignature[0].SwiftTypeSpec.ToString(), b.CSSignature[0].SwiftTypeSpec.ToString(), StringComparison.Ordinal) &&
        string.Equals(a.RawGenericSig, b.RawGenericSig, StringComparison.Ordinal);

    private static bool HasSameParameterList(MethodDecl a, MethodDecl b)
    {
        var left = SwiftParameters(a).Select(x => CdeclParamMapper.BuildSwiftCallArgLabel(x) + x.SwiftTypeSpec).ToList();
        var right = SwiftParameters(b).Select(x => CdeclParamMapper.BuildSwiftCallArgLabel(x) + x.SwiftTypeSpec).ToList();
        return left.SequenceEqual(right, StringComparer.Ordinal);
    }

    /// <summary>
    /// One argument the planned call passes: a value of a known (or unknown) type, or a literal.
    /// <see cref="ValueSpec"/> is the value's structured type when the call passes exactly that
    /// type. <see cref="Declared"/> is the parameter as the called declaration declares it, before
    /// any specialization, or null when that is not known.
    /// </summary>
    private readonly record struct CallArg(string Label, ArgumentDecl? Declared, string? ValueType, TypeSpec? ValueSpec, string? Literal);

    /// <summary>
    /// Maps <paramref name="callTarget"/>'s parameters to <paramref name="declaration"/>'s. A
    /// specialized copy substitutes concrete types for the declaration's generic ones, but the
    /// wrapper still calls the generic declaration, and Swift ranks that.
    /// </summary>
    private static Func<ArgumentDecl, ArgumentDecl?> DeclaredParameters(MethodDecl callTarget, MethodDecl declaration)
    {
        if (ReferenceEquals(callTarget, declaration))
            return arg => arg;
        var map = new Dictionary<ArgumentDecl, ArgumentDecl>(ReferenceEqualityComparer.Instance);
        if (callTarget.CSSignature.Count == declaration.CSSignature.Count)
        {
            for (int i = 1; i < callTarget.CSSignature.Count; i++)
            {
                if (string.Equals(CdeclParamMapper.BuildSwiftCallArgLabel(callTarget.CSSignature[i]),
                        CdeclParamMapper.BuildSwiftCallArgLabel(declaration.CSSignature[i]), StringComparison.Ordinal))
                    map[callTarget.CSSignature[i]] = declaration.CSSignature[i];
            }
        }
        return arg => map.TryGetValue(arg, out var own) ? own : null;
    }

    /// <summary>The siblings that are not sure to lose the call as planned.</summary>
    private static List<MethodDecl> Competitors(
        MethodDecl declaration,
        IReadOnlyList<MethodDecl> siblings,
        IReadOnlyList<ArgumentDecl> args,
        Func<ArgumentDecl, ArgumentDecl?> declared,
        HashSet<ArgumentDecl> omitted,
        IReadOnlyDictionary<ArgumentDecl, string> pins,
        IReadOnlyDictionary<ArgumentDecl, string> pinnedTypes,
        int strippedDefaults,
        Func<ArgumentDecl, string?>? concreteArgType,
        NominalKinds kinds)
    {
        var (call, targetDefaults) = BuildCall(args, declared, omitted, pins, pinnedTypes, strippedDefaults, concreteArgType);

        var competitors = new List<MethodDecl>();
        foreach (var sibling in siblings)
        {
            // A wrapper calls a synchronous target from a synchronous body, where Swift takes a
            // synchronous declaration over an async one whatever else it weighs, variadics included.
            // It awaits an async target, one declared async or lifted to async by its isolation,
            // from an async body, where SurelyLoses weighs the two against each other.
            if (!declaration.IsAsync && sibling.IsAsync)
                continue;
            if (!MayAccept(sibling, call, kinds, out var bound, out int siblingDefaults, out bool usesVariadic))
                continue;
            if (!usesVariadic && SurelyLoses(declaration, sibling, call, bound, targetDefaults, siblingDefaults))
                continue;
            competitors.Add(sibling);
        }
        return competitors;
    }

    /// <summary>
    /// A sibling Swift cannot tell from the one it would pick on the call that leaves every omitted
    /// argument out and spells nothing in its place, or null when Swift picks one declaration, or
    /// when this model cannot rank the declarations in play. Swift takes a declaration that ranks
    /// above every other one taking the call, and rejects the call as ambiguous when none does:
    /// <c>annotate(_:note: Int32 = 0, …)</c> beside <c>annotate(_:note: String = "auto", …)</c>
    /// leaves <c>annotate(subject)</c>. The ranking is <see cref="Ranks"/>. A sibling unavailable on
    /// the platform the binding is built for takes no call there, and neither does one that takes a
    /// passed argument <c>inout</c> where the call passes it by value, or the other way round.
    /// </summary>
    private static MethodDecl? AmbiguousTwin(
        MethodDecl declaration,
        IReadOnlyList<MethodDecl> siblings,
        IReadOnlyList<ArgumentDecl> args,
        Func<ArgumentDecl, ArgumentDecl?> declared,
        HashSet<ArgumentDecl> omitted,
        int strippedDefaults,
        Func<ArgumentDecl, string?>? concreteArgType,
        NominalKinds kinds)
    {
        var (call, targetDefaults) = BuildCall(args, declared, omitted, NoPins, NoPins, strippedDefaults, concreteArgType);
        var platform = AppleTypeSurfaceIndex.AmbientPlatform ?? ApplePlatform.iOS;
        var candidates = new List<Candidate> { new(declaration, targetDefaults, Exact: true) };
        foreach (var sibling in siblings)
        {
            if (!declaration.IsAsync && sibling.IsAsync)
                continue;
            if (AvailabilityHelpers.DescribeUnavailability(sibling.AvailabilityAnnotations, platform) != null)
                continue;
            if (!MayAccept(sibling, call, kinds, out var bound, out int siblingDefaults, out bool usesVariadic))
                continue;
            if (Enumerable.Range(0, call.Count).Any(i => call[i].Declared is { } own && own.IsInOut != bound[i].IsInOut))
                continue;
            bool sameContext = SameGenericContext(declaration, sibling);
            bool exact = !usesVariadic && Enumerable.Range(0, call.Count).All(i => PassesAtSameType(call[i], bound[i], sameContext));
            candidates.Add(new(sibling, siblingDefaults, exact));
        }
        if (candidates.Count < 2)
            return null;

        // Swift picks a declaration only when it ranks above every other one.
        if (candidates.Any(c => candidates.All(d => ReferenceEquals(c, d) || Ranks(c, d) == Rank.Above)))
            return null;
        // Otherwise the call is ambiguous among those nothing ranks above, provided the model
        // knows each of them ties with each other one.
        var unbeaten = candidates.Where(c => !candidates.Any(d => !ReferenceEquals(c, d) && Ranks(d, c) == Rank.Above)).ToList();
        if (unbeaten.Count < 2
            || unbeaten.Any(c => unbeaten.Any(d => !ReferenceEquals(c, d) && Ranks(c, d) != Rank.Tie)))
            return null;
        return unbeaten.First(c => !ReferenceEquals(c.Method, declaration)).Method;
    }

    /// <summary>
    /// A declaration taking the call: how many of its own defaults it needs, and whether it takes
    /// every passed argument at the declaration's own type (<see cref="PassesAtSameType"/>) with no
    /// variadic parameter, rather than through a conversion this model does not weigh.
    /// </summary>
    private sealed record Candidate(MethodDecl Method, int Defaults, bool Exact);

    private enum Rank { Above, Below, Tie, Unknown }

    /// <summary>
    /// How Swift ranks <paramref name="a"/> against <paramref name="b"/> for the same call. Between
    /// two exact candidates: a more constrained twin is above; two of one generic context that rank
    /// alike are ordered by the defaults they need, fewer above, equal a tie; otherwise
    /// <see cref="OutranksByKind"/> decides. A candidate taking an argument through a conversion
    /// loses to an exact one unless favoring or declared async separates them, which Swift weighs
    /// before any conversion; two such candidates are not ranked.
    /// </summary>
    private static Rank Ranks(Candidate a, Candidate b)
    {
        if (a.Exact && b.Exact)
        {
            if (IsMoreConstrainedTwin(a.Method, b.Method))
                return Rank.Above;
            if (IsMoreConstrainedTwin(b.Method, a.Method))
                return Rank.Below;
            if (SameGenericContext(a.Method, b.Method) && RanksAlike(a.Method, b.Method))
                return a.Defaults < b.Defaults ? Rank.Above : a.Defaults > b.Defaults ? Rank.Below : Rank.Tie;
            return OutranksByKind(a.Method, b.Method) ? Rank.Above
                : OutranksByKind(b.Method, a.Method) ? Rank.Below
                : Rank.Unknown;
        }
        if (!a.Exact && !b.Exact)
            return Rank.Unknown;
        var (exact, converted) = a.Exact ? (a, b) : (b, a);
        return RanksAboveAConversion(exact.Method, converted.Method) == a.Exact ? Rank.Above : Rank.Below;
    }

    /// <summary>
    /// Whether a declaration taking the call at its own types ranks above one taking it through a
    /// conversion: in an async body a lifted member never outranks a declared-async one, then
    /// favoring decides, then the conversion loses.
    /// </summary>
    private static bool RanksAboveAConversion(MethodDecl exact, MethodDecl converted)
    {
        if (!IsDeclaredAsync(exact) && IsDeclaredAsync(converted))
            return false;
        if (exact.IsDisfavoredOverload != converted.IsDisfavoredOverload)
            return converted.IsDisfavoredOverload;
        return true;
    }

    /// <summary>
    /// Whether the two declarations read their types in one generic context: both concrete, or both
    /// generic under the same printed signature, so a type spelled alike in each is the same type.
    /// </summary>
    private static bool SameGenericContext(MethodDecl a, MethodDecl b) =>
        IsFullyConcrete(a) == IsFullyConcrete(b)
        && string.Equals(a.RawGenericSig, b.RawGenericSig, StringComparison.Ordinal);

    /// <summary>
    /// Whether the sibling's parameter <paramref name="bound"/> takes the passed argument at exactly
    /// the type the called declaration declares for it. A generic type counts only between
    /// declarations of one generic context (<see cref="SameGenericContext"/>).
    /// </summary>
    private static bool PassesAtSameType(CallArg arg, ArgumentDecl bound, bool sameContext) =>
        sameContext && !IsFullyConcreteArg(arg, bound)
            ? arg.Declared is { } own && string.Equals(own.SwiftTypeSpec.ToString(), bound.SwiftTypeSpec.ToString(), StringComparison.Ordinal)
            : PassesAtIdenticalType(arg, bound);

    private static bool IsFullyConcreteArg(CallArg arg, ArgumentDecl bound) =>
        arg.Declared is { } own && !IsGenericType(own) && !IsGenericType(bound);

    /// <summary>
    /// Whether a ranking rule other than defaults puts <paramref name="declaration"/> above a sibling
    /// taking the call at the same types, in the order <see cref="SurelyLoses"/> weighs them: in an
    /// async body a lifted member never outranks a declared-async one, then a favored member
    /// outranks a disfavored one, then a declared-async member a lifted one, then a declared member
    /// a protocol extension's, then a concrete member a generic one.
    /// </summary>
    private static bool OutranksByKind(MethodDecl declaration, MethodDecl sibling)
    {
        bool declaredAsync = IsDeclaredAsync(declaration);
        bool siblingDeclaredAsync = IsDeclaredAsync(sibling);
        if (!declaredAsync && siblingDeclaredAsync)
            return false;
        if (declaration.IsDisfavoredOverload != sibling.IsDisfavoredOverload)
            return sibling.IsDisfavoredOverload;
        if (declaredAsync != siblingDeclaredAsync)
            return true;
        if (declaration.IsProtocolExtensionMethod != sibling.IsProtocolExtensionMethod)
            return sibling.IsProtocolExtensionMethod;
        return !declaration.IsGeneric && sibling.IsGeneric;
    }

    /// <summary>
    /// Whether nothing in <paramref name="method"/>'s signature is generic: no type parameter of its
    /// own or of its type in any parameter or the result. Swift ranks a concrete declaration over a
    /// generic one the same call reaches (<c>decode(_: Row.Type = Row.self, …)</c> over
    /// <c>decode&lt;R&gt;(_: R.Type = R.self, …)</c>), which planning weighs instead.
    /// </summary>
    private static bool IsFullyConcrete(MethodDecl method) =>
        !method.IsGeneric
        && !IsGenericSpec(method.CSSignature[0].SwiftTypeSpec)
        && SwiftParameters(method).All(a => !IsGenericType(a));

    /// <summary>
    /// Whether no rule beyond the arguments and defaults ranks one declaration over the other: both
    /// favored or both disfavored, both declared async or neither, and of the same kind (a protocol
    /// extension's member or not).
    /// </summary>
    private static bool RanksAlike(MethodDecl a, MethodDecl b) =>
        a.IsDisfavoredOverload == b.IsDisfavoredOverload
        && IsDeclaredAsync(a) == IsDeclaredAsync(b)
        && a.IsProtocolExtensionMethod == b.IsProtocolExtensionMethod;

    /// <summary>
    /// Whether the sibling's parameter <paramref name="bound"/> takes the passed argument at exactly
    /// the non-generic type the called declaration declares for it.
    /// </summary>
    private static bool PassesAtIdenticalType(CallArg arg, ArgumentDecl bound) =>
        arg.Declared is { } own && !IsGenericType(own) && !IsGenericType(bound)
        && string.Equals(own.SwiftTypeSpec.ToString(), bound.SwiftTypeSpec.ToString(), StringComparison.Ordinal);

    /// <summary>
    /// The call as planned: every argument it passes, each spelled-out default in
    /// <paramref name="pins"/> as a literal (or a metatype value), and how many defaults the target
    /// itself supplies.
    /// </summary>
    private static (List<CallArg> Call, int TargetDefaults) BuildCall(
        IReadOnlyList<ArgumentDecl> args,
        Func<ArgumentDecl, ArgumentDecl?> declared,
        HashSet<ArgumentDecl> omitted,
        IReadOnlyDictionary<ArgumentDecl, string> pins,
        IReadOnlyDictionary<ArgumentDecl, string> pinnedTypes,
        int strippedDefaults,
        Func<ArgumentDecl, string?>? concreteArgType)
    {
        var call = new List<CallArg>();
        int targetDefaults = strippedDefaults;
        foreach (var arg in args)
        {
            var label = CdeclParamMapper.BuildSwiftCallArgLabel(arg);
            var own = declared(arg);
            if (omitted.Contains(arg))
            {
                if (pins.TryGetValue(arg, out var pin))
                {
                    // A spelled metatype (`C.self`) is a value of type `C.Type`, not a literal.
                    call.Add(pinnedTypes.TryGetValue(arg, out var metatype)
                        ? new CallArg(label, own, metatype, null, null)
                        : new CallArg(label, own, null, null, pin[label.Length..].Trim()));
                }
                else
                    targetDefaults++;
                continue;
            }
            // Every emitter forwards an autoclosure parameter as an expression of its result type
            // (`value()`), which Swift wraps back into the autoclosure.
            var passed = arg.SwiftTypeSpec is ClosureTypeSpec { IsAutoClosure: true } autoclosure
                ? autoclosure.ReturnType
                : arg.SwiftTypeSpec;
            var concrete = concreteArgType?.Invoke(arg);
            if (concrete != null)
                call.Add(new CallArg(label, own, concrete, null, null));
            else if (arg.IsGeneric || IsGenericSpec(passed))
                call.Add(new CallArg(label, own, null, null, null));
            else
                call.Add(new CallArg(label, own, passed.ToString(), passed, null));
        }
        return (call, targetDefaults);
    }

    /// <summary>
    /// Replays Swift's argument matching of <paramref name="call"/> against
    /// <paramref name="sibling"/>: each parameter binds the next argument when the label matches and
    /// the argument is not provably the wrong type, or else must supply its own default. A variadic
    /// parameter takes no argument, or the one with its label and every unlabeled one after it.
    /// Answers false only when the sibling certainly cannot take the call; whenever a variadic
    /// parameter is involved, no ranking rule beyond synchronous-over-async is trusted.
    /// </summary>
    private static bool MayAccept(
        MethodDecl sibling, IReadOnlyList<CallArg> call, NominalKinds kinds, out List<ArgumentDecl> bound,
        out int defaultsUsed, out bool usesVariadic)
    {
        bound = new List<ArgumentDecl>(call.Count);
        defaultsUsed = 0;
        usesVariadic = false;
        int cursor = 0;
        foreach (var param in SwiftParameters(sibling))
        {
            if (param.SwiftTypeSpec.IsEmptyTuple)
                continue;
            bool variadic = param.SwiftTypeSpec.IsVariadic || SwiftABIParser.IsVariadicArraySpec(param.SwiftTypeSpec);
            usesVariadic |= variadic;

            if (cursor < call.Count
                && string.Equals(CdeclParamMapper.BuildSwiftCallArgLabel(param), call[cursor].Label, StringComparison.Ordinal)
                && (variadic || !ProvablyRejects(param, sibling, call[cursor], kinds)))
            {
                bound.Add(param);
                cursor++;
                while (variadic && cursor < call.Count && call[cursor].Label.Length == 0)
                {
                    bound.Add(param);
                    cursor++;
                }
                continue;
            }

            if (!param.HasDefaultArg && !DefaultParameterOverloadEmitter.IsDebugParameter(param) && !variadic)
                return false;
            defaultsUsed++;
        }
        return cursor == call.Count;
    }

    /// <summary>
    /// Whether Swift is sure to rank <paramref name="sibling"/> below the target for a call both
    /// may take. A synchronous target against an async sibling is settled before this. Every rule
    /// here needs the same type at every literal argument (literal typing outranks favoring). In an
    /// async body a target lifted to async by its isolation, a synchronous declaration, never beats
    /// a declared-async sibling. Then a favored target beats a disfavored sibling. In an async body
    /// Swift ranks a synchronous sibling below a declared-async target whatever conversions either
    /// needs; only favoring weighs more.
    /// Between declarations of the same async-ness, a target taking every argument at exactly the
    /// sibling's types wins on needing fewer defaults. Types are compared as the target declares
    /// them: a specialized copy still calls its generic declaration.
    /// </summary>
    private static bool SurelyLoses(
        MethodDecl target, MethodDecl sibling, IReadOnlyList<CallArg> call, IReadOnlyList<ArgumentDecl> bound,
        int targetDefaults, int siblingDefaults)
    {
        if (IsMoreConstrainedTwin(target, sibling))
            return true;
        bool allIdentical = true;
        for (int i = 0; i < call.Count; i++)
        {
            bool identical = PassesAtIdenticalType(call[i], bound[i]);
            if (call[i].Literal != null && !identical)
                return false;
            allIdentical &= identical;
        }

        // The target is awaited from an async body here. A member lifted to async by its isolation
        // is a synchronous declaration, which Swift ranks below a declared-async sibling there before
        // it weighs favoring or anything else.
        bool targetDeclaredAsync = IsDeclaredAsync(target);
        bool siblingDeclaredAsync = IsDeclaredAsync(sibling);
        if (!targetDeclaredAsync && siblingDeclaredAsync)
            return false;
        if (!target.IsDisfavoredOverload && sibling.IsDisfavoredOverload)
            return true;
        if (target.IsDisfavoredOverload != sibling.IsDisfavoredOverload)
            return false;
        if (targetDeclaredAsync != siblingDeclaredAsync)
            return true;
        // A member the conformer declares itself outranks a protocol extension's member of the
        // same name however many defaults it needs, so fewer defaults keep the call only between
        // declarations of the same kind.
        if (target.IsProtocolExtensionMethod && !sibling.IsProtocolExtensionMethod)
            return false;
        return allIdentical && siblingDefaults > targetDefaults;
    }

    /// <summary>
    /// Whether <paramref name="target"/> and <paramref name="sibling"/> are the same generic member
    /// of one type, parameter for parameter, except that the target's generic signature adds
    /// requirements to the sibling's. Every call both accept binds them alike, and Swift ranks the
    /// more constrained declaration first (<c>decode&lt;T: P &amp; Q&gt;</c> over
    /// <c>decode&lt;T: P&gt;</c>), whatever literals or defaults the call carries. Requirements are
    /// compared as the interface prints them, minimized, so a target whose requirements merely
    /// imply the sibling's is not recognized and the call stays at risk.
    /// </summary>
    private static bool IsMoreConstrainedTwin(MethodDecl target, MethodDecl sibling)
    {
        if (!ReferenceEquals(target.ParentDecl, sibling.ParentDecl) || target.ParentDecl == null
            || IsDeclaredAsync(target) != IsDeclaredAsync(sibling) || target.Throws != sibling.Throws
            || target.IsDisfavoredOverload != sibling.IsDisfavoredOverload
            || target.MethodType != sibling.MethodType || target.IsConstructor != sibling.IsConstructor
            || string.IsNullOrEmpty(target.RawGenericSig) || string.IsNullOrEmpty(sibling.RawGenericSig))
            return false;
        if (!HasSameParameterList(target, sibling)
            || !string.Equals(target.CSSignature[0].SwiftTypeSpec.ToString(), sibling.CSSignature[0].SwiftTypeSpec.ToString(), StringComparison.Ordinal)
            || SwiftParameters(target).Any(a => a.SwiftTypeSpec.IsVariadic || SwiftABIParser.IsVariadicArraySpec(a.SwiftTypeSpec)))
            return false;
        // A call can only bind both alike when they default the same parameters to the same
        // expression, and that expression means the same in both generic contexts: otherwise a
        // shortened call fills different positions of each, or a default binds a type parameter on
        // one side only (`T.Type = D.self`, or a `pick()` a constrained extension overloads).
        if (!SwiftParameters(target).Select(DefaultKey).SequenceEqual(SwiftParameters(sibling).Select(DefaultKey), StringComparer.Ordinal)
            || SwiftParameters(target).Any(a => a.HasDefaultArg && !IsContextFreeDefault(a, target)))
            return false;
        var targetSig = GenericSignatureParser.ParseSignature(target.RawGenericSig);
        var siblingSig = GenericSignatureParser.ParseSignature(sibling.RawGenericSig);
        if (!targetSig.Parameters.SequenceEqual(siblingSig.Parameters, StringComparer.Ordinal))
            return false;
        var targetRequirements = targetSig.Requirements.Select(RequirementKey).ToHashSet(StringComparer.Ordinal);
        var siblingRequirements = siblingSig.Requirements.Select(RequirementKey).ToHashSet(StringComparer.Ordinal);
        return siblingRequirements.IsProperSubsetOf(targetRequirements);
    }

    /// <summary>
    /// Whether a parameter's default reads the same in every generic context of its declaration: a
    /// portable literal for a parameter of concrete type, or the parameter's own <c>T.self</c>.
    /// </summary>
    private static bool IsContextFreeDefault(ArgumentDecl arg, MethodDecl method)
    {
        var expression = arg.SwiftDefaultExpression?.Trim();
        if (string.IsNullOrEmpty(expression))
            return false;
        if (MetatypeInstance(arg.SwiftTypeSpec.ToString()) is { } parameter && IsGenericName(parameter))
            return ReadsOwnMetatype(expression, parameter, method);
        return !IsGenericSpec(arg.SwiftTypeSpec) && PortableDefault.IsMatch(expression);
    }

    private static string DefaultKey(ArgumentDecl arg) => arg.HasDefaultArg ? "=" + arg.SwiftDefaultExpression?.Trim() : "";

    private static string RequirementKey(GenericRequirement requirement) =>
        $"{requirement.Kind}|{string.Join(".", requirement.Subject)}|{requirement.Target}";

    private static bool IsAutoclosure(ArgumentDecl arg) => arg.SwiftTypeSpec is ClosureTypeSpec { IsAutoClosure: true };

    private static bool IsGenericType(ArgumentDecl arg) => arg.IsGeneric || IsGenericSpec(arg.SwiftTypeSpec);

    private static bool IsGenericSpec(TypeSpec spec) => spec.ToString().Contains("τ_", StringComparison.Ordinal);

    // ─── Provable type mismatches ───────────────────────────────────────

    // Standard-library types no implicit conversion reaches from a different one of them. Anything
    // else (classes, protocols, Any, pointers, CGFloat beside Double, user types) may convert.
    private static readonly HashSet<string> ClosedIntegers = new(StringComparer.Ordinal)
    {
        "Swift.Int", "Swift.Int8", "Swift.Int16", "Swift.Int32", "Swift.Int64",
        "Swift.UInt", "Swift.UInt8", "Swift.UInt16", "Swift.UInt32", "Swift.UInt64",
    };
    private static readonly HashSet<string> ClosedFloats = new(StringComparer.Ordinal) { "Swift.Float", "Swift.Double" };
    private static readonly HashSet<string> ClosedOthers = new(StringComparer.Ordinal)
    {
        "Swift.Bool", "Swift.String", "Swift.Character", "Swift.Array", "Swift.Set", "Swift.Dictionary",
    };

    private static bool IsClosed(string head) =>
        ClosedIntegers.Contains(head) || ClosedFloats.Contains(head) || ClosedOthers.Contains(head);

    private static bool ProvablyRejects(ArgumentDecl param, MethodDecl sibling, CallArg arg, NominalKinds kinds)
    {
        if (RejectsAsTypeParameter(param, sibling, arg, kinds))
            return true;
        // An autoclosure parameter wraps an expression of any type that converts to its result.
        if (param.SwiftTypeSpec is ClosureTypeSpec { IsAutoClosure: true } autoclosure)
            return ProvablyRejects(autoclosure.ReturnType, IsGenericSpec(autoclosure.ReturnType), arg, kinds);
        return ProvablyRejects(param.SwiftTypeSpec, IsGenericType(param), arg, kinds);
    }

    private static bool ProvablyRejects(TypeSpec paramSpec, bool paramIsGeneric, CallArg arg, NominalKinds kinds)
    {
        if (RejectsAsFunction(paramSpec, arg, kinds))
            return true;
        if (paramIsGeneric && !IsClosed(SplitType(paramSpec.ToString()).Head))
            return false;
        var paramType = paramSpec.ToString();
        return arg.Literal != null
            ? ProvablyRejectsLiteral(paramType, arg.Literal)
            : arg.ValueType != null && ProvablyRejectsValue(paramType, arg.ValueType, kinds);
    }

    /// <summary>
    /// Function-type mismatches: no literal but <c>nil</c> (into an optional) and no value of a
    /// known named type is a function, a function is no closed standard-library type, and a
    /// function value or closure never fits a function type of different arity — save the one-tuple
    /// parameter Swift destructures. An autoclosure parameter takes a plain value and is not judged
    /// here. An existential is no function either: no implicit conversion opens one into a function
    /// type, whatever its protocol. A named type the database does not know may be an alias of a
    /// function type.
    /// </summary>
    private static bool RejectsAsFunction(TypeSpec paramSpec, CallArg arg, NominalKinds kinds)
    {
        var (param, paramOptional) = UnwrapOptional(paramSpec);
        if (param is ClosureTypeSpec paramFunction && !paramFunction.IsAutoClosure)
        {
            if (arg.Literal != null)
                return arg.Literal != "nil" || !paramOptional;
            if (arg.ValueSpec == null)
                return arg.ValueType != null && IsKnownNominal(SplitType(arg.ValueType).Head, kinds);
            var (value, valueOptional) = UnwrapOptional(arg.ValueSpec);
            if (valueOptional && !paramOptional)
                return true;
            return value switch
            {
                ClosureTypeSpec valueFunction => !MayDestructure(paramFunction) && !MayDestructure(valueFunction)
                    && paramFunction.ArgumentCount() != valueFunction.ArgumentCount(),
                NamedTypeSpec named => IsKnownNominal(SplitType(named.ToString()).Head, kinds)
                    || IsExistentialValue(named, kinds),
                ProtocolListTypeSpec => true,
                _ => false,
            };
        }
        if (arg.ValueSpec != null && UnwrapOptional(arg.ValueSpec) is (ClosureTypeSpec, var functionOptional))
        {
            // A function converts to Any or an existential at most, and conforms to no protocol a
            // module declares; only the standard library's marker protocols (a @Sendable function
            // is Sendable) take one, so a protocol of the Swift module stays a possible target. A
            // composition takes a function only when every member does. An optional function is an
            // Optional, which a module may make conform to its own protocol, so only a concrete
            // nominal type refuses it.
            return param switch
            {
                NamedTypeSpec target when !IsGenericName(target.Name) => IsClosed(target.Name) || TakesNoFunction(target.Name, functionOptional, kinds),
                ProtocolListTypeSpec composition => composition.Protocols.Keys.Any(member => TakesNoFunction(member.Name, functionOptional, kinds)),
                _ => false,
            };
        }
        return false;
    }

    /// <summary>
    /// A nominal type a function value never converts to: a struct, enum or class, or a protocol
    /// outside the Swift module unless the function is optional.
    /// </summary>
    private static bool TakesNoFunction(string name, bool functionOptional, NominalKinds kinds) =>
        kinds.Of(name) is TypeRecordKind.Struct or TypeRecordKind.Enum or TypeRecordKind.Class
        || (!functionOptional && kinds.Of(name) == TypeRecordKind.Protocol && !name.StartsWith("Swift.", StringComparison.Ordinal));

    /// <summary>
    /// Whether a parameter typed with a bare type parameter cannot take a value of a struct or enum
    /// type that provably lacks one of the parameter's required protocols. Swift binds the
    /// parameter to the argument's own type: neither an Optional, an <c>AnyHashable</c> nor the
    /// Objective-C class a value bridges to is tried in its place (swiftc refuses
    /// <c>f&lt;T: P&gt;(_: T)</c> with a <c>URL</c> when only <c>URL?</c>, <c>AnyHashable</c> or
    /// <c>NSURL</c> conforms to <c>P</c>), and a struct or enum has no superclass. Only the
    /// requirements the sibling's own signature records count; a literal argument may take any
    /// type its literal protocol allows and is not judged here. A <c>T.Type</c> parameter given a
    /// spelled metatype <c>C.self</c> binds <c>T</c> to <c>C</c> the same way: no metatype of a
    /// struct or enum converts to another.
    /// </summary>
    private static bool RejectsAsTypeParameter(ArgumentDecl param, MethodDecl sibling, CallArg arg, NominalKinds kinds)
    {
        if (arg.Literal != null || arg.ValueType == null)
            return false;
        string typeParameter;
        string head;
        if (MetatypeInstance(param.SwiftTypeSpec.ToString()) is { } instance && IsGenericName(instance)
            && MetatypeInstance(arg.ValueType) is { } argInstance)
        {
            // Metatypes take no implicit conversion, so the value conversions excluded below
            // (Double and CGFloat, pointers, AnyHashable) do not apply.
            typeParameter = instance;
            head = argInstance;
            if (!IsPlainName(head))
                return false;
        }
        else if (param.SwiftTypeSpec is NamedTypeSpec { GenericParameters.Count: 0 } named && IsGenericName(named.Name))
        {
            typeParameter = named.Name;
            head = SplitType(arg.ValueType).Head;
            if (HasImplicitConversionsIn(head) || IsCGFloat(head) || head == "Swift.Double")
                return false;
        }
        else
        {
            return false;
        }
        if (IsGenericName(head))
            return false;
        foreach (var parameter in sibling.GenericParameters)
        {
            if (!string.Equals(parameter.TypeName, typeParameter, StringComparison.Ordinal))
                continue;
            foreach (var requirement in parameter.GenericConformances)
            {
                if (requirement.Kind == ConformanceKind.Protocol && requirement.Path.Length == 1
                    && kinds.ProvablyLacksConformance(head, requirement.ConformanceTarget.ModuleQualifiedName))
                    return true;
            }
        }
        return false;
    }

    /// <summary>A value of protocol type, spelled <c>any P</c> or as the bare protocol name.</summary>
    private static bool IsExistentialValue(NamedTypeSpec value, NominalKinds kinds) =>
        !IsGenericName(value.Name) && (value.IsAny || kinds.Of(value.Name) == TypeRecordKind.Protocol);

    private static bool IsKnownNominal(string head, NominalKinds kinds) =>
        !IsGenericName(head) && (IsClosed(head) || head == "Swift.Optional" || kinds.Of(head) is TypeRecordKind.Struct or TypeRecordKind.Enum or TypeRecordKind.Class);

    private static bool MayDestructure(ClosureTypeSpec function) =>
        function.ArgumentCount() == 1 && function.GetArgument(0) is TupleTypeSpec;

    private static (TypeSpec Spec, bool Optional) UnwrapOptional(TypeSpec spec) =>
        spec is NamedTypeSpec { Name: "Swift.Optional" } optional && optional.GenericParameters.Count == 1
            ? (optional.GenericParameters[0], true)
            : (spec, false);

    private static bool IsGenericName(string name) => name.Contains("τ_", StringComparison.Ordinal);

    private static bool ProvablyRejectsValue(string paramType, string argType, NominalKinds kinds)
    {
        if (string.Equals(paramType, argType, StringComparison.Ordinal))
            return false;
        if (MetatypeInstance(paramType) is { } paramInstance && MetatypeInstance(argType) is { } argInstance)
            return ProvablyRejectsMetatype(paramInstance, argInstance, kinds);
        var (paramHead, paramArgs) = SplitType(paramType);
        var (argHead, argArgs) = SplitType(argType);
        if (paramHead == "Swift.Optional")
        {
            if (paramArgs.Count != 1)
                return false;
            // T? takes a T, and U? takes a T? when U takes a T.
            var inner = argHead == "Swift.Optional" && argArgs.Count == 1 ? argArgs[0] : argType;
            return ProvablyRejectsValue(paramArgs[0], inner, kinds);
        }
        if (IsGenericName(paramHead) || IsGenericName(argHead))
            return false;
        if (ExistentialProtocol(paramHead, kinds) is { } protocol)
            return argHead != "Swift.Optional" && kinds.ProvablyLacksConformance(argHead, protocol);

        // An existential converts to no value type and no closed type (it may reach a class through
        // a superclass-constrained protocol).
        var argKind = IsClosed(argHead) ? TypeRecordKind.Struct
            : IsExistential(argHead) ? TypeRecordKind.Existential
            : kinds.Of(argHead);
        if (IsClosed(paramHead))
        {
            if (argHead == "Swift.Optional")
                return true;
            // Collections of the same kind upcast between element types; Double and CGFloat
            // convert both ways; nothing else reaches a closed type.
            if (string.Equals(paramHead, argHead, StringComparison.Ordinal))
                return false;
            if (paramHead == "Swift.Double" && IsCGFloat(argHead))
                return false;
            return argKind != null;
        }

        switch (kinds.Of(paramHead))
        {
            case TypeRecordKind.Struct or TypeRecordKind.Enum when !HasImplicitConversionsIn(paramHead):
                // A value type takes only itself (an alias of it may be spelled differently, so an
                // argument of unknown kind may still be one).
                if (string.Equals(paramHead, argHead, StringComparison.Ordinal))
                    return false;
                return argHead == "Swift.Optional" || argKind != null;
            case TypeRecordKind.Class:
                // A class takes its subclasses; no value type or optional converts to it.
                return argHead == "Swift.Optional" || argKind is TypeRecordKind.Struct or TypeRecordKind.Enum;
            default:
                return false;
        }
    }

    /// <summary>
    /// Whether a metatype parameter <c>P.Type</c> cannot take the metatype <c>A.self</c>. A metatype
    /// converts only to its superclass's metatype or to an existential metatype, never by value
    /// conversion, so a struct's or enum's metatype parameter takes only that type's own metatype,
    /// and a class's takes no metatype of a struct or enum. A name the database does not know may
    /// be an alias of the parameter's type or of a subclass, and a protocol's <c>.Type</c> spelling
    /// may name its existential metatype, so neither is judged.
    /// </summary>
    private static bool ProvablyRejectsMetatype(string paramInstance, string argInstance, NominalKinds kinds)
    {
        if (string.Equals(paramInstance, argInstance, StringComparison.Ordinal)
            || !IsPlainName(paramInstance) || !IsPlainName(argInstance))
            return false;
        var argKind = IsClosed(argInstance) ? TypeRecordKind.Struct : kinds.Of(argInstance);
        var paramKind = IsClosed(paramInstance) ? TypeRecordKind.Struct : kinds.Of(paramInstance);
        return paramKind switch
        {
            TypeRecordKind.Struct or TypeRecordKind.Enum => argKind is TypeRecordKind.Struct or TypeRecordKind.Enum or TypeRecordKind.Class,
            TypeRecordKind.Class => argKind is TypeRecordKind.Struct or TypeRecordKind.Enum,
            _ => false,
        };
    }

    private static bool IsCGFloat(string name) => name.EndsWith(".CGFloat", StringComparison.Ordinal) || name == "CGFloat";

    /// <summary>Value types Swift converts other types into implicitly.</summary>
    private static bool HasImplicitConversionsIn(string head) =>
        IsCGFloat(head)
        || head is "Swift.AnyHashable" or "Swift.OpaquePointer" or "Swift.AutoreleasingUnsafeMutablePointer"
        || head.StartsWith("Swift.Unsafe", StringComparison.Ordinal);

    private static string StripParens(string type)
    {
        type = type.Trim();
        while (type.Length > 1 && type[0] == '(' && type[^1] == ')' && SplitTopLevel(type[1..^1], ',').Count == 1)
            type = type[1..^1].Trim();
        return type;
    }

    private static bool IsExistential(string head) => StripParens(head).StartsWith("any ", StringComparison.Ordinal);

    /// <summary>The single protocol an existential parameter type names, or null.</summary>
    private static string? ExistentialProtocol(string head, NominalKinds kinds)
    {
        head = StripParens(head);
        if (head.StartsWith("any ", StringComparison.Ordinal))
            head = head[4..].Trim();
        return kinds.Of(head) == TypeRecordKind.Protocol ? head : null;
    }

    /// <summary>Reads what the type database knows about named types.</summary>
    private sealed class NominalKinds(ITypeDatabase? typeDatabase)
    {
        private readonly Dictionary<string, TypeRecord?> _cache = new(StringComparer.Ordinal);

        public TypeRecordKind? Of(string head) => Record(head)?.Kind;

        private TypeRecord? Record(string head)
        {
            if (typeDatabase == null || head.Length == 0 || !head.Contains('.') ||
                head.IndexOfAny(['<', '(', ' ', '&', '[', '?', '!']) >= 0 || IsGenericName(head))
                return null;
            if (!_cache.TryGetValue(head, out var found))
            {
                found = typeDatabase.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName(head), out var record)
                    ? record
                    : null;
                _cache[head] = found;
            }
            return found;
        }

        /// <summary>
        /// Whether a value of struct or enum <paramref name="typeHead"/> provably does not conform
        /// to <paramref name="protocol"/>, as the wrapper's module sees it: every module it loads
        /// may add the conformance. Two records can show that.
        ///
        /// <para>A platform type whose database entry carries a closed claim
        /// (<see cref="TypeRecord.ClosedConformances"/>): the claim covers every SDK module, and each
        /// module the generator loads records the conformances it adds on the type's record, which
        /// are walked through their recorded refinements. One whose refinements are not recorded
        /// leaves the answer unknown. Objective-C bridging does not matter here: Swift converts a
        /// value to its bridged class only when asked to with <c>as</c>.</para>
        ///
        /// <para>Otherwise the type and the protocol must come from one module, and the type's
        /// conformance list must be that module's own: it then lists every one its module declares,
        /// extensions included, and a protocol refines only what its module can see, so only
        /// refinements in that module are walked; one whose refinements are not recorded leaves the
        /// answer unknown. A list another module added to says nothing about what is missing.</para>
        /// </summary>
        public bool ProvablyLacksConformance(string typeHead, string protocol)
        {
            if (Record(typeHead) is not { Kind: TypeRecordKind.Struct or TypeRecordKind.Enum } type)
                return false;
            if (type.ClosedConformances is { } closed)
                return LacksBeyondClosedClaim(type, closed, protocol);

            var module = ModuleOf(protocol);
            if (module == null || ModuleOf(typeHead) != module)
                return false;
            if (type is not { ProtocolConformances: { } direct, HasConformancesFromOtherModules: false }
                || (type.Flags & (TypeRecordFlags.ObjCBridged | TypeRecordFlags.ObjCBridgeable)) != 0)
                return false;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Queue<SwiftTypeName>(direct);
            while (pending.Count > 0)
            {
                var name = pending.Dequeue().ModuleQualifiedName;
                if (string.Equals(name, protocol, StringComparison.Ordinal))
                    return false;
                if (!seen.Add(name))
                    continue;
                var nameModule = ModuleOf(name);
                if (nameModule == null)
                    return false;
                if (nameModule != module)
                    continue;
                if (Record(name) is not { Kind: TypeRecordKind.Protocol, ProtocolConformances: { } refined })
                    return false;
                foreach (var parent in refined)
                    pending.Enqueue(parent);
            }
            return true;
        }

        /// <summary>
        /// Whether <paramref name="protocol"/> is outside both the closed claim and everything the
        /// conformances loaded modules added to <paramref name="type"/> refine. A protocol inside
        /// the claim has its refinements there too, so the walk stops at it.
        /// </summary>
        private bool LacksBeyondClosedClaim(TypeRecord type, IReadOnlySet<string> closed, string protocol)
        {
            if (closed.Contains(protocol))
                return false;
            var seen = new HashSet<string>(closed, StringComparer.Ordinal);
            var pending = new Queue<SwiftTypeName>(type.ProtocolConformances ?? []);
            while (pending.Count > 0)
            {
                var name = pending.Dequeue().ModuleQualifiedName;
                if (string.Equals(name, protocol, StringComparison.Ordinal))
                    return false;
                if (!seen.Add(name))
                    continue;
                if (Record(name) is not { Kind: TypeRecordKind.Protocol, ProtocolConformances: { } refined })
                    return false;
                foreach (var parent in refined)
                    pending.Enqueue(parent);
            }
            return true;
        }

        private static string? ModuleOf(string qualified)
        {
            int dot = qualified.IndexOf('.');
            return dot > 0 ? qualified[..dot] : null;
        }
    }

    private static bool ProvablyRejectsLiteral(string paramType, string literal)
    {
        var (head, typeArgs) = SplitType(paramType);
        if (head == "Swift.Optional")
            return literal != "nil" && typeArgs.Count == 1 && ProvablyRejectsLiteral(typeArgs[0], literal);
        if (!IsClosed(head))
            return false;

        if (literal == "nil")
            return true;
        if (literal is "true" or "false")
            return head != "Swift.Bool";
        if (literal.StartsWith('.') || literal == "#dsohandle")
            return false;
        if (literal == "[]")
            return head is not ("Swift.Array" or "Swift.Set");
        if (literal == "[:]")
            return head != "Swift.Dictionary";
        if (literal.StartsWith('"') || literal is "#file" or "#fileID" or "#filePath" or "#function")
            return head is not ("Swift.String" or "Swift.Character");
        bool isFloat = !literal.Contains("0x", StringComparison.OrdinalIgnoreCase)
            && (literal.Contains('.') || literal.Contains('e') || literal.Contains('E'));
        return isFloat
            ? !ClosedFloats.Contains(head)
            : !ClosedIntegers.Contains(head) && !ClosedFloats.Contains(head);
    }

    /// <summary>
    /// Splits a type spelling into its head and top-level generic arguments, desugaring
    /// <c>T?</c>, <c>[T]</c> and <c>[K: V]</c>.
    /// </summary>
    private static (string Head, List<string> Args) SplitType(string type)
    {
        type = type.Trim();
        if (type.EndsWith('?') || type.EndsWith('!'))
            return ("Swift.Optional", new List<string> { type[..^1] });
        if (type.StartsWith('[') && type.EndsWith(']'))
        {
            var body = type[1..^1];
            var parts = SplitTopLevel(body, ':');
            return parts.Count == 2
                ? ("Swift.Dictionary", parts)
                : ("Swift.Array", new List<string> { body.Trim() });
        }
        int open = type.IndexOf('<');
        if (open < 0 || !type.EndsWith('>'))
            return (type, new List<string>());
        return (type[..open], SplitTopLevel(type[(open + 1)..^1], ','));
    }

    private static List<string> SplitTopLevel(string text, char separator)
    {
        var parts = new List<string>();
        int depth = 0, start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '<' or '[' or '(':
                    depth++;
                    break;
                case '>' when i > 0 && text[i - 1] == '-':
                    break; // a function arrow, not a closing bracket
                case '>' or ']' or ')':
                    depth--;
                    break;
                default:
                    if (text[i] == separator && depth == 0)
                    {
                        parts.Add(text[start..i].Trim());
                        start = i + 1;
                    }
                    break;
            }
        }
        parts.Add(text[start..].Trim());
        return parts;
    }
}
