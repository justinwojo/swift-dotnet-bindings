// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Threading.Tasks;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using SwiftBindingsTestLibDependency;

namespace RuntimeTestsApp.CrossModule;

/// <summary>
/// This module extends the dependency's <c>DependencyPinTarget</c> with synchronous members isolated to
/// its global actor, which the binding awaits. From that async body Swift prefers a same-named
/// <c>async</c> declaration that accepts the call, whether this extension declares it
/// (<c>pinLocal(_:extra:)</c>) or the dependency does on the type itself (<c>pinBump(_:extra:)</c>).
/// The synchronous members return <c>value + 1</c>, the async ones <c>value + extra</c> with
/// <c>extra</c> defaulting to 100, so the result says which body ran. Fixtures:
/// CrossModule/IsolatedCrossModulePinning.swift and the dependency's IsolatedPinTargets.swift.
/// </summary>
public class IsolatedCrossModulePinningTests : TestBase
{
    public IsolatedCrossModulePinningTests(TestResults results) : base(results) { }

    public async Task TestExtensionMemberBesideItsOwnAsyncSibling_RunsTheSynchronousBody()
    {
        using var target = new DependencyPinTarget();
        AssertEqual(6, await WithTimeout(Task.Run(() => target.PinLocalAsync(5)), DefaultAsyncTimeout),
            "the isolated extension member runs, not the extension's async sibling");
        AssertEqual(12, await WithTimeout(target.PinLocalAsync(5, 7), DefaultAsyncTimeout),
            "the extension's async sibling still binds under its own signature");
    }

    public async Task TestExtensionMemberBesideADependencysAsyncSibling_RunsTheSynchronousBody()
    {
        using var target = new DependencyPinTarget();
        // The dependency's own PinBumpAsync(int, int = 100) is an instance method, which C# prefers
        // over the extension method, so the extension is called by its class.
        AssertEqual(6, await WithTimeout(
                Task.Run(() => DependencyPinTargetSwiftBindingsTestLibExtensions.PinBumpAsync(target, 5)), DefaultAsyncTimeout),
            "the isolated extension member runs, not the dependency's async sibling");
        AssertEqual(105, await WithTimeout(target.PinBumpAsync(5), DefaultAsyncTimeout),
            "the dependency's async member still binds, its default supplied");
    }
}
