// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.


namespace BindingsGeneration;

/// <summary>
/// Lowers <c>@autoclosure () -> T</c> parameters to eager <c>T</c> parameters. Swift wraps an
/// argument expression into an autoclosure at the call site, so a wrapper that receives the value and
/// calls the declaration with it is a valid call; the C# member then takes the value itself. The value
/// is evaluated before the call rather than when (or whether) the callee asks for it, which is the
/// only difference a consumer sees.
/// <para>
/// The lowered declaration is a gate-reduced clone of the original (<see cref="MethodDecl.GateReducedFrom"/>):
/// it keeps the declaration's ABI facts, is routed through a Swift-source wrapper only (the native
/// thunk and a direct Swift-convention call would hand the declaration a value where its ABI expects a
/// closure), and plans its Swift call against the declaration it stands for.
/// </para>
/// </summary>
internal static class AutoclosureLowering
{
    /// <summary>
    /// True when <paramref name="typeSpec"/> is an autoclosure the eager form can carry: synchronous
    /// and producing a value. An async autoclosure cannot be filled by a value the caller already has
    /// without changing where the suspension happens, and a <c>Void</c> one carries nothing.
    /// </summary>
    internal static bool IsLowerable(TypeSpec typeSpec)
        => typeSpec is ClosureTypeSpec { IsAutoClosure: true, IsAsync: false } closure
            && !closure.ReturnType.IsEmptyTuple;

    /// <summary>True when any parameter of <paramref name="method"/> is a lowerable autoclosure.</summary>
    internal static bool HasLowerableAutoclosure(MethodDecl method)
        => method.CSSignature.Skip(1).Any(arg => IsLowerable(arg.SwiftTypeSpec));

    /// <summary>
    /// A clone of <paramref name="source"/> whose lowerable autoclosure parameters take their result
    /// type. <paramref name="source"/> may itself be a gate-reduced clone (trailing defaults dropped);
    /// its reduction origin is kept so the call still plans against the declaration.
    /// </summary>
    internal static MethodDecl BuildLoweredDecl(MethodDecl source)
    {
        var origin = source.GateReducedFrom
            ?? new GateReductionOrigin(source, Enumerable.Range(0, source.CSSignature.Count - 1).ToList());
        var lowered = source with
        {
            GenericParameters = new List<GenericArgumentDecl>(source.GenericParameters),
            CSSignature = new List<ArgumentDecl>(),
            WasEmitted = false,
            EmittedCSharpName = null,
            WrapperStrategy = WrapperStrategy.None,
            IsGateReducedOverload = true,
            GateReducedFrom = origin,
        };
        lowered.CSSignature.Add(source.CSSignature[0] with { ParentDecl = lowered, CSharpName = null });
        foreach (var arg in source.CSSignature.Skip(1))
        {
            if (!IsLowerable(arg.SwiftTypeSpec))
            {
                lowered.CSSignature.Add(arg with { ParentDecl = lowered, CSharpName = null });
                continue;
            }
            // The eager parameter is the closure's result: a bare generic parameter when the
            // autoclosure produces one (`@autoclosure () -> some P`), which the parser would have
            // marked generic had it been declared directly. A closure is never generic itself, so
            // the flag is recomputed rather than carried over; left false, the value would be
            // marshalled as a concrete type it is not.
            var result = ((ClosureTypeSpec)arg.SwiftTypeSpec).ReturnType;
            lowered.CSSignature.Add(arg with
            {
                SwiftTypeSpec = result,
                IsGeneric = TypeSpecHelpers.IsGenericTypeParameter(result),
                ParentDecl = lowered,
                CSharpName = null,
            });
        }
        return lowered;
    }

    /// <summary>
    /// True when a same-named sibling of <paramref name="method"/> takes the same argument labels.
    /// The wrapper's call hands each lowered parameter a value, which Swift could then match against
    /// such a sibling's non-closure parameter instead of wrapping it into this declaration's
    /// autoclosure, so the lowering is declined there.
    /// </summary>
    internal static bool HasSameLabelledSibling(MethodDecl method, IEnumerable<MethodDecl> siblings)
    {
        var labels = Labels(method);
        return siblings.Any(sibling => !ReferenceEquals(sibling, method)
            && sibling.MangledName != method.MangledName
            && sibling.IsConstructor == method.IsConstructor
            && sibling.Name == method.Name
            && Labels(sibling).SequenceEqual(labels, StringComparer.Ordinal));
    }

    private static List<string> Labels(MethodDecl method)
        => method.CSSignature.Skip(1).Select(arg => CdeclParamMapper.BuildSwiftCallArgLabel(arg)).ToList();
}
