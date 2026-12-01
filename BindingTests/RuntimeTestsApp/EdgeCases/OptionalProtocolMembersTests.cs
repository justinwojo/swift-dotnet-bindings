// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Reflection;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.EdgeCases;

/// <summary>
/// Runtime coverage for the fix where <c>@objc optional</c> protocol members
/// were incorrectly emitted as mandatory interface requirements.
///
/// The Swift fixture <c>OptionalCallbackDelegate</c> declares one mandatory
/// method, two `@objc optional` methods (one void, one returning Int32), and
/// one `@objc optional` get-only property. Pre-fix, the C# emitter lowered
/// every member as a mandatory interface requirement, forcing consumers to
/// write CS0535 stubs for every optional. After the fix, optionals must lower
/// to Default Interface Methods (DIMs) with a no-op / `default` body, so a
/// consumer can satisfy the interface by implementing only the mandatory
/// member.
///
/// The compile-time assertion is the strongest one: the
/// <see cref="MinimalCSharpConformer"/> nested below implements ONLY
/// <see cref="IOptionalCallbackDelegate.DidFireRequired"/>; any regression
/// that re-promotes the optional members to required would fail this file's
/// compilation, surfacing as a Layer-A `nuke binding-tests --compile-only`
/// failure rather than a runtime assertion.
/// </summary>
public class OptionalProtocolMembersTests : TestBase
{
    public OptionalProtocolMembersTests(TestResults results) : base(results) { }

    /// <summary>
    /// Minimal pure-C# conformer to <see cref="IOptionalCallbackDelegate"/>.
    /// Implements only the mandatory <c>DidFireRequired</c> method; relies on
    /// the optional DIMs for everything else. If the generator regresses and
    /// emits the optional members as required, this class fails to compile.
    /// </summary>
    private sealed class MinimalCSharpConformer : IOptionalCallbackDelegate
    {
        public int LastRequiredTag = -1;

        public void DidFireRequired(int tag)
        {
            LastRequiredTag = tag;
        }
    }

    /// <summary>
    /// Pure-C# conformer to <see cref="IOptionalFirstDelegate"/>, whose Swift
    /// protocol declares an <c>@objc optional</c> member BEFORE its required
    /// member. Implements only the mandatory <c>FireRequired</c>.
    /// </summary>
    private sealed class RecordingFirstConformer : IOptionalFirstDelegate
    {
        public int LastFiredTag = -1;

        public void FireRequired(int tag)
        {
            LastFiredTag = tag;
        }
    }

    public void TestMinimalCSharpConformerCompiles()
    {
        // Compilation alone proves the optional members lowered to DIMs.
        var conformer = new MinimalCSharpConformer();
        conformer.DidFireRequired(7);
        AssertEqual(7, conformer.LastRequiredTag, "Mandatory method dispatched");
    }

    public void TestReverseDispatchLandsOnRequiredAfterOptional()
    {
        // Defect C end-to-end gate. OptionalFirstDelegate declares
        // `@objc optional func willStartOptional` BEFORE the required
        // `func fireRequired`. The reverse-dispatch vtable must skip the optional
        // before assigning a slot index, so `fireRequired` occupies slot 0 on BOTH
        // the Swift producer side and the C# consumer side.
        //
        // Pre-fix, the C# consumer walks incremented the slot index before skipping
        // the optional, so the C#-side vtable struct gained a phantom slot and pushed
        // FireRequired's function pointer to offset 8 while Swift still read offset 0
        // → null call → SIGSEGV. A green run here proves the slots realign at 0 and
        // the reverse call lands on the required member carrying the right value.
        var conformer = new RecordingFirstConformer();
        Functions.InvokeFireRequired(conformer, 1234);
        AssertEqual(1234, conformer.LastFiredTag,
            "Swift reverse-dispatch landed on the required member after a leading optional");
    }

    public void TestReverseDispatchLandsOnRequiredAfterOptionalProperty()
    {
        // Finding 8 end-to-end gate. OptionalCallbackDelegate declares its required
        // `didFireRequired` method FIRST, then three `@objc optional` methods AND an
        // `@objc optional var optionalLabel`. Properties are walked BEFORE methods when
        // the reverse-dispatch vtable struct is laid out, so a C# walk that emits a slot
        // for the optional property pushes a phantom `func_optionalLabel_get` field ahead
        // of `func_didFireRequired_0`. The Swift producer never assigns the optional a
        // slot, so its struct is just [csVTHandle, func_didFireRequired_0]; the positional
        // memcpy then lands C#'s `func_optionalLabel_get` pointer into the slot Swift reads
        // as `didFireRequired` → Swift calls the wrong/garbage pointer → SIGSEGV.
        //
        // The fix skips optional members in the C# vtable struct so both sides are
        // [csVTHandle, func_didFireRequired_0]. This passes a minimal C# conformer (only
        // the required member implemented) to Swift `invokeRequired`, which dispatches the
        // required member back through reverse-dispatch slot 0. A green run proves the slot
        // realigns and the call carries the right value. (Pre-fix the C# struct carried the
        // phantom `func_optionalLabel_get` field — the ArtifactParityGate vtable mismatch
        // that this fix removed.)
        var conformer = new MinimalCSharpConformer();
        Functions.InvokeRequired(conformer, 4242);
        AssertEqual(4242, conformer.LastRequiredTag,
            "Swift reverse-dispatch landed on the required member after a leading optional property");
    }

    /// <summary>
    /// A C# conformer that implements the optional callbacks. Swift never sees them: the
    /// reverse-dispatch callback table has no slot for an <c>@objc optional</c> requirement
    /// and the carrier does not declare it, so optional chaining finds nothing to call.
    /// </summary>
    private sealed class OptionalImplementingConformer : IOptionalCallbackDelegate
    {
        public int OptionalVoidCalls;
        public void DidFireRequired(int tag) { }
        public void DidFireOptionalVoid(int tag) => OptionalVoidCalls++;
        public int DidReportProgress(int tag) => tag + 1;
    }

    public void TestOptionalCallbacksImplementedInCSharpAreNotCalledBySwift()
    {
        // Accepted limitation, pinned (reported as ObjCOptionalRequirementNotDispatched). The
        // Swift conformer shows what implementing them means: the void callback ran (1) and
        // progress came back (6 * 10).
        AssertEqual(61, Functions.InvokeOptionalCallbacksOnSwiftConformer(5),
            "a Swift conformer's optional callbacks answer");

        var conformer = new OptionalImplementingConformer();
        AssertEqual(-10, Functions.InvokeOptionalCallbacks(conformer, 5),
            "a C# conformer's optional callbacks are not seen by Swift");
        AssertEqual(0, conformer.OptionalVoidCalls, "the C# optional void callback was not called");

        // Omitting them is safe: Swift's optional chaining skips them, as for a Swift conformer.
        AssertEqual(-10, Functions.InvokeOptionalCallbacks(new MinimalCSharpConformer(), 5),
            "an omitted optional callback does nothing");
    }

    public void TestOptionalVoidDIMIsNoOp()
    {
        // Calling the optional void method via the DIM should silently no-op.
        IOptionalCallbackDelegate iface = new MinimalCSharpConformer();
        iface.DidFireOptionalVoid(42); // must not throw
        AssertTrue(true, "Optional void DIM ran without throwing");
    }

    public void TestOptionalReturningDIMReturnsDefault()
    {
        // Calling the optional value-returning method via the DIM should yield
        // `default(int)` == 0. Pre-fix, this method either didn't exist on the
        // interface (because the consumer hadn't implemented it) or threw a
        // NotSupportedException — neither of which matches Swift semantics.
        IOptionalCallbackDelegate iface = new MinimalCSharpConformer();
        var observed = iface.DidReportProgress(99);
        AssertEqual(0, observed, "Optional returning DIM yields default(int32)");
    }

    public void TestOptionalGetterDIMReturnsDefault()
    {
        IOptionalCallbackDelegate iface = new MinimalCSharpConformer();
        var observed = iface.OptionalLabel;
        AssertEqual(0, observed, "Optional getter DIM yields default(int32)");
    }

    public void TestOptionalAsyncReturningDIMReturnsTaskFromResult()
    {
        // The DIM for `@objc optional func fetchValue() async -> Int32` must be
        // `=> Task.FromResult<int>(default!);`. The naive `=> default!;` form
        // returns null Task and any consumer that `await`s it NREs.
        IOptionalCallbackDelegate iface = new MinimalCSharpConformer();
        var task = iface.FetchValueAsync();
        AssertNotNull(task, "Optional async DIM must return a non-null Task");
        // Synchronously wait — Task.FromResult is already completed.
        var observed = task!.GetAwaiter().GetResult();
        AssertEqual(0, observed, "Optional async DIM yields default(int32)");
    }

    public void TestOptionalMembersAreDIMsViaReflection()
    {
        // Reflection-level guard: optional members must NOT carry the
        // `abstract` modifier (interface members default to abstract; DIMs
        // explicitly opt out by carrying a body). A regression that drops
        // the body would silently re-introduce the consumer-stub burden;
        // catch it with a structural check.
        var ifaceType = typeof(IOptionalCallbackDelegate);

        var requiredMethod = ifaceType.GetMethod(
            "DidFireRequired",
            BindingFlags.Public | BindingFlags.Instance);
        AssertNotNull(requiredMethod, "Mandatory method exists on interface");
        AssertTrue(requiredMethod!.IsAbstract,
            "Mandatory method stays abstract — consumers must implement it");

        var optionalVoid = ifaceType.GetMethod(
            "DidFireOptionalVoid",
            BindingFlags.Public | BindingFlags.Instance);
        AssertNotNull(optionalVoid, "Optional void method on interface");
        AssertTrue(!optionalVoid!.IsAbstract,
            "Optional void method must be a DIM (not abstract)");

        var optionalReturning = ifaceType.GetMethod(
            "DidReportProgress",
            BindingFlags.Public | BindingFlags.Instance);
        AssertNotNull(optionalReturning, "Optional returning method on interface");
        AssertTrue(!optionalReturning!.IsAbstract,
            "Optional returning method must be a DIM (not abstract)");

        var optionalProperty = ifaceType.GetProperty(
            "OptionalLabel",
            BindingFlags.Public | BindingFlags.Instance);
        AssertNotNull(optionalProperty, "Optional property on interface");
        var getter = optionalProperty!.GetMethod;
        AssertNotNull(getter, "Optional property has getter");
        AssertTrue(!getter!.IsAbstract,
            "Optional property getter must be a DIM (not abstract)");
    }
}
