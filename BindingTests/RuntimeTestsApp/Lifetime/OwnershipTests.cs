// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Lifetime;

/// <summary>
/// Tests for object ownership: double-dispose safety, access-after-dispose,
/// multiple references, and ownership transfer patterns.
/// These tests do NOT call ForceGC() or construct MutableProps, so they are
/// safe from the Mono JIT frame tracker assertion.
/// </summary>
public class OwnershipTests : TestBase
{
    public OwnershipTests(TestResults results) : base(results) { }

    // ---- 0.10.0 Layer C lifetime harness (populated by Bundles 1 and 3) ------
    //
    // Long-running / GC-pressure assertions for this class are gated by
    // `TestRunFlags.Lifetime` — set via `nuke binding-tests --lifetime`. Off by
    // default for inner-loop simulator runs; enabled unconditionally on the
    // integration serial gate. The 0.10.0 SafeHandle-refcount and
    // closure-lifetime bundles will populate methods here that loop a repro
    // pattern ~10k times with `GC.Collect()` between runs and assert
    // deterministic Swift alloc/dealloc counters return to baseline,
    // `CFGetRetainCount` returns to baseline for bridged ObjC objects, RSS
    // stays under a budget, and no finalizer-thread exceptions are logged.
    // Layer C — lifetime harness: exercises ownership and double-dispose safety.

    #region Double-Dispose Safety

    public void TestDoubleDisposeIsSafe()
    {
        var animal = TestLibFunctions.CreateAnimal("DoubleFree", "Test");
        AssertEqual("DoubleFree", animal.Name, "Animal: readable before double disposal");
        animal.Dispose();
        animal.Dispose();

        var resource = TestLibFunctions.CreateUniqueResource(7);
        AssertEqual(7, resource.Id, "UniqueResource: readable before double disposal");
        resource.Dispose();
        resource.Dispose();
    }

    #endregion

    #region Access-After-Dispose

    public void TestAnimalRejectsAccessAfterDispose()
    {
        var animal = TestLibFunctions.CreateAnimal("Ghost", "Boo");
        animal.Dispose();

        using var replacementName = new SwiftString("NewName");
        AssertThrows<ObjectDisposedException>(() => { _ = animal.Name; }, "Disposed Animal: Name getter");
        AssertThrows<ObjectDisposedException>(() => animal.Name = replacementName, "Disposed Animal: Name setter");
        AssertThrows<ObjectDisposedException>(() => animal.GetSpeak(), "Disposed Animal: Speak");
        AssertThrows<ObjectDisposedException>(() => animal.GetDescribe(), "Disposed Animal: Describe");
    }

    public void TestDisposedResourceRejectsAccess()
    {
        var resource = TestLibFunctions.CreateUniqueResource(42);
        resource.Dispose();

        AssertThrows<ObjectDisposedException>(() => { _ = resource.Id; }, "Disposed UniqueResource: Id");
        AssertThrows<ObjectDisposedException>(() => resource.GetInspect(), "Disposed UniqueResource: Inspect");
    }

    #endregion

    #region Multiple References

    public void TestIndependentlyCreatedObjectsHaveIndependentLifetimes()
    {
        // MultipleReferencesIndependent
        {
            // Two independently created objects are independent
            var animal1 = TestLibFunctions.CreateAnimal("First", "Meow");
            using var animal2 = TestLibFunctions.CreateAnimal("Second", "Woof");

            animal1.Dispose();

            // animal2 should still be functional
            var name2 = animal2.Name.ToString();
            AssertEqual("Second", name2, "Independent animals: second name survives first disposal");

            var speak2 = animal2.GetSpeak();
            AssertNotNull(speak2, "Independent animals: second Speak works after first disposal");

        }

        // MultipleResourcesIndependent
        {
            var r1 = TestLibFunctions.CreateUniqueResource(1);
            using var r2 = TestLibFunctions.CreateUniqueResource(2);

            r1.Dispose();

            // r2 should still work
            AssertEqual(2, r2.Id, "Independent resources: second ID survives first disposal");
            AssertEqual(2, r2.GetInspect(), "Independent resources: second inspection works after first disposal");

        }
    }

    public void TestDisposingEitherAliasInvalidatesTheSharedWrapper()
    {
        var animal = TestLibFunctions.CreateAnimal("Shared", "Moo");
        var alias = animal;
        AssertEqual("Shared", alias.Name, "Dispose via alias: alias sees the live name");
        alias.Dispose();
        AssertThrows<ObjectDisposedException>(() => { _ = animal.Name; }, "Dispose via alias: original Name getter is refused");
        AssertThrows<ObjectDisposedException>(() => { _ = alias.Name; }, "Dispose via alias: alias Name getter is refused");

        var other = TestLibFunctions.CreateAnimal("SharedMethod", "Woof");
        var otherAlias = other;
        AssertNotNull(other.GetSpeak(), "Dispose via original: live original can Speak");
        AssertNotNull(otherAlias.GetDescribe(), "Dispose via original: live alias can Describe");
        other.Dispose();
        AssertThrows<ObjectDisposedException>(() => otherAlias.GetSpeak(), "Dispose via original: alias Speak is refused");
    }

    #endregion

    #region Ownership Transfer Patterns

    public void TestResourceBorrowAndInspectionPreserveAccess()
    {
        // BorrowResourcePreservesOwnership
        {
            // BorrowResource should not consume the resource
            using var resource = TestLibFunctions.CreateUniqueResource(42);

            var borrowed = TestLibFunctions.BorrowResource(resource);
            AssertEqual(42, borrowed, "BorrowResource: returns the borrowed ID");

            // Resource should still be accessible after borrow
            var id = resource.Id;
            AssertEqual(42, id, "BorrowResource: resource still accessible after return");

        }

        // InspectPreservesAccess
        {
            // Inspect should not consume the resource
            using var resource = new UniqueResource(55);

            var inspected1 = resource.GetInspect();
            var inspected2 = resource.GetInspect();
            AssertEqual(55, inspected1, "Repeated inspection: first call returns the ID");
            AssertEqual(55, inspected2, "Repeated inspection: second call returns the ID");

            // Still accessible after multiple inspects
            AssertEqual(55, resource.Id, "Repeated inspection: resource ID still accessible after both calls");

        }
    }

    #endregion
}
