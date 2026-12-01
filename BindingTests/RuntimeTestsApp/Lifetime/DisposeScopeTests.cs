// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Lifetime;

/// <summary>
/// Tests for SwiftDisposeScope — automatic batch disposal of Swift objects.
/// These tests verify that scope-based disposal works correctly with real
/// Swift objects created through the generated bindings.
/// </summary>
public class DisposeScopeTests : TestBase
{
    public DisposeScopeTests(TestResults results) : base(results) { }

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
    // Layer C — lifetime harness: exercises the scope-dispose path.

    #region Basic Scope Disposal

    public void TestScopesDisposeSingleAndMultipleObjects()
    {
        // ScopeDisposesAnimalOnExit
        {
            Animal animal;

            using (new SwiftDisposeScope())
            {
                animal = TestLibFunctions.CreateAnimal("Scoped", "Meow");
                var name = animal.Name.ToString();
                AssertEqual("Scoped", name, "Single-object scope: animal accessible inside scope");
            }

            // After scope exit, the animal should be disposed
            AssertThrows<ObjectDisposedException>(() =>
            {
                _ = animal.Name;
            }, "Single-object scope: animal disposed after exit");

        }

        // ScopeDisposesMultipleObjects
        {
            Animal animal;
            UniqueResource resource;

            using (new SwiftDisposeScope())
            {
                animal = TestLibFunctions.CreateAnimal("Multi1", "Woof");
                resource = TestLibFunctions.CreateUniqueResource(42);

                AssertEqual("Multi1", animal.Name.ToString(), "Multi-object scope: animal accessible inside scope");
                AssertEqual(42, resource.Id, "Multi-object scope: resource accessible inside scope");
            }

            AssertThrows<ObjectDisposedException>(() =>
            {
                _ = animal.Name;
            }, "Multi-object scope: animal disposed after exit");

            AssertThrows<ObjectDisposedException>(() =>
            {
                _ = resource.Id;
            }, "Multi-object scope: resource disposed after exit");

        }
    }

    #endregion

    #region Nested Scopes

    public void TestNestedScopesDisposeIndependently()
    {
        Animal outerAnimal;
        Animal innerAnimal;

        using (new SwiftDisposeScope())
        {
            outerAnimal = TestLibFunctions.CreateAnimal("Outer", "Moo");

            using (new SwiftDisposeScope())
            {
                innerAnimal = TestLibFunctions.CreateAnimal("Inner", "Baa");
                AssertEqual("Inner", innerAnimal.Name.ToString(), "Inner animal accessible");
            }

            // Inner scope exited — inner animal should be disposed
            AssertThrows<ObjectDisposedException>(() =>
            {
                _ = innerAnimal.Name;
            }, "Inner animal disposed after inner scope exit");

            // Outer animal should still be accessible
            AssertEqual("Outer", outerAnimal.Name.ToString(), "Outer animal still accessible");
        }

        // Outer scope exited — outer animal should be disposed
        AssertThrows<ObjectDisposedException>(() =>
        {
            _ = outerAnimal.Name;
        }, "Outer animal disposed after outer scope exit");

        TestLogger.Info("Nested scopes dispose independently");
    }

    #endregion

    #region Detach and MoveToParent

    public void TestTransferChangesWhichScopeOwnsTheObject()
    {
        // DetachFromScopeSurvivesExit
        {
            Animal animal;

            using (new SwiftDisposeScope())
            {
                animal = TestLibFunctions.CreateAnimal("Detached", "Chirp");
                animal.DetachFromScope();
            }

            // Animal was detached — should NOT be disposed
            var name = animal.Name.ToString();
            AssertEqual("Detached", name, "Detached animal survives scope exit");

            // Clean up manually
            animal.Dispose();

        }

        // MoveToParentScope
        {
            Animal animal;

            using (new SwiftDisposeScope())
            {
                using (new SwiftDisposeScope())
                {
                    animal = TestLibFunctions.CreateAnimal("Moved", "Quack");
                    animal.MoveToParentScope();
                }

                // Inner scope exited — animal was moved to outer, so still accessible
                AssertEqual("Moved", animal.Name.ToString(), "Moved animal survives inner scope");
            }

            // Outer scope exited — animal should now be disposed
            AssertThrows<ObjectDisposedException>(() =>
            {
                _ = animal.Name;
            }, "Moved animal disposed when outer scope exits");

        }
    }

    #endregion

    #region Scope With Exception

    public void TestScopeDisposesOnException()
    {
        Animal animal = null!;

        try
        {
            using (new SwiftDisposeScope())
            {
                animal = TestLibFunctions.CreateAnimal("Exception", "Oops");
                AssertEqual("Exception", animal.Name.ToString(), "Animal accessible before throw");
                throw new InvalidOperationException("test");
            }
        }
        catch (InvalidOperationException)
        {
            // Expected
        }

        // Animal should still be disposed despite the exception
        AssertThrows<ObjectDisposedException>(() =>
        {
            _ = animal.Name;
        }, "Animal disposed after scope exits via exception");

        TestLogger.Info("Scope correctly disposes objects when exception occurs");
    }

    #endregion

    #region No Scope Active

    public void TestNoScopeActiveDoesNotCrash()
    {
        // Creating objects without a scope should work normally
        // (no scope to register with — objects must be manually disposed)
        var animal = TestLibFunctions.CreateAnimal("NoScope", "Hiss");
        AssertEqual("NoScope", animal.Name.ToString(), "Animal works without scope");
        animal.Dispose();

        TestLogger.Info("Objects work correctly without an active scope");
    }

    #endregion
}
