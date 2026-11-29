// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using SwiftBindings.TransitionGate;

/// <summary>
/// The pack-time rule that every <c>lib/</c> copy of the packed <c>SwiftBindings.Apple</c> supplement
/// asserts, from its module initializer, the runtime contract epoch of the version being packed.
/// </summary>
/// <remarks>
/// The supplement's initializer passes a literal epoch to <c>RuntimeContract.AssertCompatible</c>. Epoch 0
/// is the development sentinel the load gate accepts on every runtime, so a supplement shipped with it
/// opts out of the handshake for good: no later runtime floor can refuse it, and a published package
/// cannot be fixed. The epoch is read from the assembly's IL with the consumer check's own reader
/// (<see cref="RuntimeContractCheck.ReadGenerated(byte[])"/>), so the pack and SWIFTBIND144 see the same
/// value. Kept free of Nuke types so it can be link-compiled into the unit-test project.
/// </remarks>
public static class SupplementContractEpoch
{
    /// <summary>The supplement's assembly file name inside its package.</summary>
    public const string AssemblyFileName = "SwiftBindings.Apple.dll";

    /// <summary>
    /// One line per violation among the package entries <paramref name="entries"/> (forward-slash
    /// paths and their bytes, every entry of the nupkg or only its assemblies); empty when there is at
    /// least one <c>lib/&lt;tfm&gt;/SwiftBindings.Apple.dll</c> and each one's generated module
    /// initializer asserts exactly the epoch of <paramref name="packVersion"/>.
    /// </summary>
    public static IReadOnlyList<string> Violations(IEnumerable<(string Path, byte[] Image)> entries, string packVersion)
    {
        var expected = BindingsGeneration.RuntimeVersionRange.Epoch(packVersion);
        var violations = new List<string>();
        if (expected == 0)
            violations.Add($"pack version '{packVersion}' has no runtime contract epoch (it parses to 0, the development sentinel)");
        var copies = entries
            .Where(e => e.Path.StartsWith("lib/", StringComparison.Ordinal)
                        && e.Path.EndsWith("/" + AssemblyFileName, StringComparison.Ordinal))
            .OrderBy(e => e.Path, StringComparer.Ordinal)
            .ToList();
        if (copies.Count == 0)
            violations.Add($"the package has no lib/<tfm>/{AssemblyFileName}");
        foreach (var (path, image) in copies)
        {
            var contract = RuntimeContractCheck.ReadGenerated(image);
            if (!contract.Generated)
                violations.Add($"{path} has no generated module initializer (Swift.AppleSupplementRegistration), so it asserts no runtime contract epoch");
            else if (contract.EpochUnknown)
                violations.Add($"{path} passes RuntimeContract.AssertCompatible a value that is not a constant, so the epoch it asserts cannot be read");
            else if (contract.Epochs.IsEmpty)
                violations.Add($"{path} never calls RuntimeContract.AssertCompatible from its module initializer");
            else if (contract.Epochs.Length != 1 || contract.Epochs[0] != expected)
                violations.Add($"{path} asserts runtime contract epoch {string.Join(", ", contract.Epochs.Select(RuntimeContractCheck.Describe))}, expected {RuntimeContractCheck.Describe(expected)} for version {packVersion}");
        }
        return violations;
    }
}
