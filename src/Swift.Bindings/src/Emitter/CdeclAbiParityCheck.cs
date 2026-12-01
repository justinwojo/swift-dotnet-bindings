// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Microsoft.Extensions.Logging;

namespace BindingsGeneration;

/// <summary>
/// Holds every generated C# P/Invoke to the registers its generated Swift <c>@_cdecl</c> reads, on
/// every generation (<see cref="CdeclAbiParity"/> is the verdict).
/// </summary>
/// <remarks>
/// <para>
/// The two halves of a wrapper call are written by separate code, each with its own parameter
/// list. When they disagree — a missing argument, a 32-bit count against Swift's 64, an integer
/// where Swift reads a floating-point register — both sides compile and the call hands Swift wrong
/// values. That is a generator defect, never a property of the input, so it must not reach a
/// consumer as a callable member.
/// </para>
/// <para>
/// Two checks share the verdict. <see cref="WithdrawOrFail"/> runs inside the render, over the
/// module's own C# and wrapper text before either is written: the member that owns a mismatched
/// wrapper symbol is withdrawn through emission containment (the channel a contradicted Swift call
/// plan takes), so the module is emitted again without it and the skip report carries a row naming
/// both signatures, on every render path (single render, the SDK's two passes, the verify-recover
/// loop). A mismatch no member can be withdrawn for fails the module. <see cref="FindInDirectory"/>
/// runs at the end of generation over everything written to the output directory, including the
/// bridges emitted beside the wrapper and any co-emitted dependency wrapper, which the render
/// cannot withdraw from: anything it finds fails the generation.
/// </para>
/// <para>
/// Pairs are matched by entry point alone. Every symbol checked here is defined by text this
/// generation wrote, and the library an import names is spelled differently from anything the Swift
/// text says about where it is compiled, so matching on it would silently check nothing when the
/// spellings differ. Not every symbol is module-qualified, though (a bridge setter is named after its
/// class), so one entry point can have a definition in each of two co-emitted modules: an import is a
/// mismatch only when it agrees with none of the definitions of its entry point.
/// </para>
/// </remarks>
internal static class CdeclAbiParityCheck
{
    /// <summary>The diagnostic code of a parity mismatch, withdrawn or fatal.</summary>
    public const string Code = CdeclAbiParity.DiagnosticCode;

    // The one library every pair is keyed under (see the remarks on pairing).
    private const string AnyLibrary = "";

    /// <summary>One mismatched entry point and the member withdrawn for it.</summary>
    public sealed record Withdrawal(string EntryPoint, RecoveryUnitId Unit, string Reason);

    /// <summary>One mismatched entry point no member can be withdrawn for, and why.</summary>
    public sealed record Unresolved(string EntryPoint, string Why, string Reason);

    /// <summary>
    /// The mismatches between the P/Invokes in <paramref name="csharp"/> and the <c>@_cdecl</c>
    /// functions in <paramref name="swift"/>, grouped by entry point, in first-seen order.
    /// </summary>
    public static IReadOnlyList<IGrouping<string, CdeclAbiMismatch>> FindMismatches(string csharp, string swift)
    {
        ArgumentNullException.ThrowIfNull(csharp);
        ArgumentNullException.ThrowIfNull(swift);
        var definitions = CdeclAbiParity.ParseSwiftCdecls(swift, AnyLibrary, "wrapper");
        if (definitions.Count == 0)
            return Array.Empty<IGrouping<string, CdeclAbiMismatch>>();
        var imports = CdeclAbiParity.ParsePInvokes(csharp, "binding")
            .Select(p => p with { Library = AnyLibrary })
            .ToList();
        return Group(CdeclAbiParity.Evaluate(definitions, imports, minimumPairs: 0, Array.Empty<CdeclPositiveControl>()), definitions);
    }

    /// <summary>
    /// The reason a withdrawal row and the diagnostic carry: both signatures as each side declares
    /// them, and each place they disagree.
    /// </summary>
    public static string Describe(IEnumerable<CdeclAbiMismatch> mismatches)
    {
        var list = mismatches.ToList();
        var first = list[0];
        return $"{Code}: its C# P/Invoke and the Swift @_cdecl it calls disagree on the registers of the call, so the call " +
               $"would hand Swift wrong values. C# declares {CdeclAbiParity.DescribeSignature(first.PInvoke)}; " +
               $"Swift declares {CdeclAbiParity.DescribeSignature(first.Swift)}. " +
               string.Join(" ", list.Select(m => m.Message).Distinct(StringComparer.Ordinal));
    }

    /// <summary>
    /// Maps each mismatched entry point to the member that owns its wrapper symbol, through the
    /// owner the symbol was registered with (or, failing that, the owner the import's ABI call plan
    /// recorded) and the classification the verify-recover planes use. Only a member is withdrawn: a
    /// coarser owner would take far more than the mismatched call with it.
    /// </summary>
    public static (ImmutableArray<Withdrawal> Withdrawals, ImmutableArray<Unresolved> Unresolved) Resolve(
        IReadOnlyList<IGrouping<string, CdeclAbiMismatch>> mismatches,
        Func<string, ArtifactId?> symbolOwner,
        IReadOnlyList<AbiCallPlan> callPlans)
    {
        ArgumentNullException.ThrowIfNull(mismatches);
        ArgumentNullException.ThrowIfNull(symbolOwner);
        ArgumentNullException.ThrowIfNull(callPlans);

        var withdrawals = ImmutableArray.CreateBuilder<Withdrawal>();
        var unresolved = ImmutableArray.CreateBuilder<Unresolved>();
        foreach (var group in mismatches)
        {
            var reason = Describe(group);
            var owners = new List<ArtifactId>();
            if (symbolOwner(group.Key) is { } registered)
                owners.Add(registered);
            else
                owners.AddRange(callPlans
                    .Where(p => p.EntryPoint == group.Key && p.Owner is not null)
                    .Select(p => p.Owner!.Value)
                    .Distinct());

            if (owners.Count == 0)
            {
                unresolved.Add(new Unresolved(group.Key, "no member is recorded as owning the wrapper symbol", reason));
                continue;
            }

            foreach (var owner in owners)
            {
                var (unit, droppable) = RecoveryUnitClassifier.ClassifyArtifact(owner);
                if (!droppable || unit.Scope is not (RecoveryScope.LeafApi or RecoveryScope.AccessorGroup))
                {
                    unresolved.Add(new Unresolved(group.Key, $"its owner {unit.Describe()} is not a member that can be withdrawn alone", reason));
                    continue;
                }

                if (!withdrawals.Any(w => w.Unit == unit))
                    withdrawals.Add(new Withdrawal(group.Key, unit, reason));
            }
        }

        return (withdrawals.ToImmutable(), unresolved.ToImmutable());
    }

    /// <summary>
    /// Checks the module's C# against its wrapper and withdraws the owner of every mismatched wrapper
    /// symbol from the ambient emission attempt, then abandons it; or fails the module closed. Returns
    /// normally only when every pair agrees.
    /// </summary>
    /// <exception cref="EmissionAttemptAbandoned">At least one member was withdrawn; the module is emitted again.</exception>
    /// <exception cref="CdeclAbiParityException">A mismatch no withdrawal can remove.</exception>
    public static void WithdrawOrFail(
        string moduleName,
        string csharp,
        string swift,
        ModuleEmissionContext emissionContext,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(emissionContext);
        WithdrawOrFail(
            moduleName, csharp, swift,
            symbol => emissionContext.TryGetWrapperSymbolOwner(symbol, out var owner) ? owner : null,
            emissionContext.AbiCallPlans,
            logger);
    }

    /// <inheritdoc cref="WithdrawOrFail(string, string, string, ModuleEmissionContext, ILogger)"/>
    internal static void WithdrawOrFail(
        string moduleName,
        string csharp,
        string swift,
        Func<string, ArtifactId?> symbolOwner,
        IReadOnlyList<AbiCallPlan> callPlans,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        var mismatches = FindMismatches(csharp, swift);
        if (mismatches.Count == 0)
            return;

        var (withdrawals, unresolved) = Resolve(mismatches, symbolOwner, callPlans);
        if (!unresolved.IsEmpty)
            throw new CdeclAbiParityException(moduleName, unresolved);

        var attempt = EmissionAttempt.Current;
        if (attempt is null)
            throw new CdeclAbiParityException(
                moduleName,
                withdrawals.Select(w => new Unresolved(w.EntryPoint, "emission is not contained, so its member cannot be withdrawn", w.Reason))
                    .ToImmutableArray());

        var repeated = ImmutableArray.CreateBuilder<Unresolved>();
        foreach (var withdrawal in withdrawals)
        {
            var fault = EmitterFaultRecord.ForRecoveryWithdrawal(
                withdrawal.Unit.Decl, withdrawal.Unit.Scope, withdrawal.Reason, origin: EmitterFaultOrigin.AbiRecoveryWithdrawal);
            if (!attempt.RecordFault(fault))
            {
                // Already denied, yet its mismatched call is still emitted: the denial did not remove
                // what it was meant to, so withdrawing again would only loop.
                repeated.Add(new Unresolved(withdrawal.EntryPoint,
                    $"{withdrawal.Unit.Describe()} was already withdrawn and its call is still emitted", withdrawal.Reason));
                continue;
            }

            // A generator defect, withdrawn so the consumer gets a binding without the member rather
            // than one whose call breaks. A warning, like any withdrawal, so a consumer's build goes on;
            // the repository's compile gate fails on the row this leaves in the skip report.
            logger.LogWarning(
                "{Code}: {Unit} ({EntryPoint}) is withdrawn from {Module}. {Reason}",
                Code, withdrawal.Unit.Describe(), withdrawal.EntryPoint, moduleName, withdrawal.Reason);
        }

        if (repeated.Count > 0)
            throw new CdeclAbiParityException(moduleName, repeated.ToImmutable());

        throw new EmissionAttemptAbandoned();
    }

    /// <summary>
    /// The mismatches across a finished output directory: every <c>@_cdecl</c> in its generated Swift
    /// against every P/Invoke in its generated C#, build products (<c>bin</c>, <c>obj</c>) excluded.
    /// Logs each as a <see cref="Code"/> error; the caller fails the generation when any is returned.
    /// </summary>
    public static IReadOnlyList<IGrouping<string, CdeclAbiMismatch>> FindInDirectory(string outputDirectory, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        if (string.IsNullOrEmpty(outputDirectory) || !Directory.Exists(outputDirectory))
            return Array.Empty<IGrouping<string, CdeclAbiMismatch>>();

        var definitions = new List<CdeclSignature>();
        var imports = new List<CdeclSignature>();
        foreach (var file in Directory.EnumerateFiles(outputDirectory, "*.*", SearchOption.AllDirectories))
        {
            var isSwift = file.EndsWith(".swift", StringComparison.Ordinal);
            if (!isSwift && !file.EndsWith(".cs", StringComparison.Ordinal))
                continue;
            var relative = Path.GetRelativePath(outputDirectory, file);
            if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(s => s is "obj" or "bin"))
                continue;

            // No read failure is skipped: the bridges are checked nowhere else, so an unreadable one
            // fails the generation rather than passing unchecked.
            var text = File.ReadAllText(file);
            if (isSwift)
                definitions.AddRange(CdeclAbiParity.ParseSwiftCdecls(text, AnyLibrary, relative));
            else if (text.Contains("Import", StringComparison.Ordinal))
                imports.AddRange(CdeclAbiParity.ParsePInvokes(text, relative).Select(p => p with { Library = AnyLibrary }));
        }

        if (definitions.Count == 0)
            return Array.Empty<IGrouping<string, CdeclAbiMismatch>>();

        var mismatches = Group(CdeclAbiParity.Evaluate(definitions, imports, minimumPairs: 0, Array.Empty<CdeclPositiveControl>()), definitions);
        foreach (var group in mismatches)
            logger.LogError("{Code}: {EntryPoint} ({Sources}). {Reason}",
                Code, group.Key, string.Join(" ↔ ", new[] { group.First().PInvoke.Source, group.First().Swift.Source }), Describe(group));
        return mismatches;
    }

    // An import's mismatches, kept only when it disagrees with every definition of its entry point
    // (see the remarks on pairing).
    private static IReadOnlyList<IGrouping<string, CdeclAbiMismatch>> Group(
        CdeclAbiParityVerdict verdict, IReadOnlyList<CdeclSignature> definitions)
    {
        var definitionCounts = definitions
            .GroupBy(d => d.EntryPoint, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        return verdict.Mismatches
            .GroupBy(m => (object)m.PInvoke, ReferenceEqualityComparer.Instance)
            .Where(byImport => byImport.Select(m => (object)m.Swift).Distinct(ReferenceEqualityComparer.Instance).Count()
                               == definitionCounts[byImport.First().Swift.EntryPoint])
            .SelectMany(byImport => byImport)
            .GroupBy(m => m.Swift.EntryPoint, StringComparer.Ordinal)
            .ToList();
    }
}

/// <summary>
/// A generated P/Invoke disagrees with the Swift <c>@_cdecl</c> it calls and no member can be
/// withdrawn for it. Fatal: shipping it would hand Swift wrong values at the call.
/// </summary>
internal sealed class CdeclAbiParityException : InvalidOperationException
{
    public CdeclAbiParityException(string module, ImmutableArray<CdeclAbiParityCheck.Unresolved> unresolved)
        : base(BuildMessage(module, unresolved))
    {
    }

    private static string BuildMessage(string module, ImmutableArray<CdeclAbiParityCheck.Unresolved> unresolved) =>
        $"{CdeclAbiParityCheck.Code}: {module} declares {unresolved.Length} P/Invoke(s) that disagree with the Swift @_cdecl they " +
        "call and that no withdrawal can remove. This is a generator bug; report it. " +
        string.Join(" ", unresolved.Select(u => $"[{u.EntryPoint}: {u.Why}] {u.Reason}"));
}
