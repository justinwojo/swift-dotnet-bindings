// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Properties;

/// <summary>
/// Subscript tests — verifies that Swift subscript declarations are projected
/// as C# indexer properties (this[T index0] { get; set; }).
///
/// IndexedStore: blittable int subscript (get/set by int index).
/// KeyValueStore: string subscript (get/set by string key), returns nullable.
///
/// Tier structure:
/// - Tier 1: IndexedStore construction + blittable subscript get/set
/// - Tier 2: KeyValueStore string subscript CRUD, count, removeAll, allKeys, allValues
/// </summary>
public class SubscriptTests : TestBase
{
    public SubscriptTests(TestResults results) : base(results) { }

    #region IndexedStore — Blittable Subscript (Tier 1)

    public void TestIndexedStoreSubscriptLifecycle()
    {
        var store = new IndexedStore(capacity: 3);
        AssertEqual(3, store.GetCount(), "IndexedStore construction: capacity");
        AssertEqual(0, store[0], "IndexedStore construction: first element starts at zero");
        store[0] = 42;
        store[1] = 99;
        store[2] = -7;
        AssertEqual(42, store[0], "IndexedStore insertion: first value");
        AssertEqual(99, store[1], "IndexedStore insertion: second value");
        AssertEqual(-7, store[2], "IndexedStore insertion: third value");
        store[0] = 20;
        AssertEqual(20, store[0], "IndexedStore overwrite: first value updated");
        AssertEqual(99, store[1], "IndexedStore overwrite: neighboring value unchanged");
    }

    #endregion

    #region KeyValueStore — String Subscript (Tier 2)

    public void TestKeyValueStoreCrudLifecycle()
    {
        var store = new KeyValueStore();
        AssertEqual(0, store.GetCount(), "KeyValueStore construction: empty count");
        AssertNull(store["missing"], "KeyValueStore lookup: absent key");

        store["user"] = "Alice";
        AssertEqual("Alice", store["user"], "KeyValueStore insert: user read-back");
        AssertEqual(1, store.GetCount(), "KeyValueStore insert: one entry");
        store["team"] = "Engineering";
        AssertEqual(2, store.GetCount(), "KeyValueStore insert: two entries");
        store["site"] = "Office";
        AssertEqual(3, store.GetCount(), "KeyValueStore insert: three entries");

        store["user"] = "Bob";
        AssertEqual("Bob", store["user"], "KeyValueStore overwrite: new user value");
        AssertEqual(3, store.GetCount(), "KeyValueStore overwrite: count stays the same");

        var keys = store.GetAllKeys();
        AssertEqual(3, keys.Count, "KeyValueStore keys: three keys");
        AssertTrue(new HashSet<string>(keys).SetEquals(new[] { "user", "team", "site" }),
            "KeyValueStore keys: expected key set");

        var values = store.GetAllValues();
        AssertEqual(3, values.Count, "KeyValueStore values: three values");
        AssertTrue(new HashSet<string>(values).SetEquals(new[] { "Bob", "Engineering", "Office" }),
            "KeyValueStore values: expected value set");

        store["user"] = null;
        AssertNull(store["user"], "KeyValueStore nil assignment: user key removed");
        AssertEqual(2, store.GetCount(), "KeyValueStore nil assignment: decreases the count");
        store.RemoveAll();
        AssertEqual(0, store.GetCount(), "KeyValueStore RemoveAll: empty count");
        AssertNull(store["team"], "KeyValueStore RemoveAll: team key removed");
        AssertNull(store["site"], "KeyValueStore RemoveAll: site key removed");
    }

    #endregion

    #region ItemBag — Optional-Existential Subscript on a Value Type (record-store regression)

    // A value-type struct with a `subscript(key:) -> (any StoredItem)?` routes through
    // OptionalPointerWrapperEmitter, whose setter assignment references the synthesized
    // `newValue` binding by bare name. A prior over-eager reserved-name escape renamed the
    // wrapper's value-param DECLARATION to `__newValue` while the body kept bare `newValue`,
    // so swiftc rejected the wrapper and the build SILENTLY stripped it — the setter entry
    // point went missing and crashed at call time. These round-trip a value through the
    // subscript setter, proving the wrapper survived compilation and forwarded correctly.

    public void TestItemBagSubscriptSetterRoundTrip()
    {
        var bag = new ItemBag();
        AssertEqual("none", bag.DescribeItem("k"), "ItemBag starts empty");

        // Set through the optional-existential subscript setter (the regressed wrapper).
        bag["k"] = new BaggedItem(name: "alpha");

        // Read back through a known-good String method — if the setter wrapper had been
        // stripped, the call above would crash on a missing entry point (or no-op, leaving
        // "none" here). A correct round-trip proves the wrapper survived and forwarded.
        AssertEqual("BaggedItem(alpha)", bag.DescribeItem("k"), "Subscript setter forwarded the value");
        AssertEqual(1, bag.GetCount(), "Count reflects the inserted item");
        TestLogger.Info("ItemBag optional-existential subscript setter round-trip passed");
    }

    public void TestItemBagSubscriptGetterRoundTrip()
    {
        var bag = new ItemBag();
        bag["g"] = new BaggedItem(name: "beta");

        var item = bag["g"];
        AssertNotNull(item, "Subscript getter returns non-null after set");
        AssertEqual("BaggedItem(beta)", item!.GetDescribe(), "Subscript get→describe round-trip");
        TestLogger.Info("ItemBag optional-existential subscript getter round-trip passed");
    }

    public void TestItemBagSubscriptSetNilDeletes()
    {
        var bag = new ItemBag();
        bag["d"] = new BaggedItem(name: "gamma");
        AssertEqual(1, bag.GetCount(), "Count after insert");

        bag["d"] = null;
        AssertEqual("none", bag.DescribeItem("d"), "Setting nil clears the entry");
        AssertEqual(0, bag.GetCount(), "Count after delete");
        TestLogger.Info("ItemBag subscript set-nil delete passed");
    }

    #endregion

    #region ErrorBag — Optional Error Subscript

    public void TestErrorBagSubscriptSomeAndNone()
    {
        using var bag = new ErrorBag();

        var none = bag[""];
        AssertNull(none, "Empty lookup key returns nil");

        using var failure = bag["missing"];
        AssertNotNull(failure, "Non-empty lookup key returns an AnyError");
        AssertEqual("missing", failure!.LocalizedDescription,
            "Present optional error preserves the Swift error payload");
        TestLogger.Info("ErrorBag optional-error subscript returned correct Some/None values");
    }

    public void TestTrackedErrorBagSubscriptOwnsReturnedErrorUntilDispose()
    {
        LifetimeTracker.Reset();

        using (var bag = new TrackedErrorBag())
        {
            var none = bag[-1];
            AssertNull(none, "Negative tag returns nil without allocating a tracked error");
            var nilStats = LifetimeTracker.GetStats();
            AssertEqual(0, nilStats.allocations, "Nil subscript result performs no tracked allocation");

            var error = bag[42];
            AssertNotNull(error, "Non-negative tag returns a tracked AnyError");
            var liveStats = LifetimeTracker.GetStats();
            AssertEqual(1, liveStats.allocations, "Present result constructs exactly one tracked error");
            AssertEqual(0, liveStats.deallocations, "Returned error remains alive before consumer disposal");
            AssertEqual(1, liveStats.live, "Returned error has one live owner before disposal");

            error!.Dispose();
        }

        LifetimeTracker.AssertNoLeaks("optional-error subscript return must release its adopted box");
        var finalStats = LifetimeTracker.GetStats();
        AssertEqual(1, finalStats.allocations, "Lifetime probe constructed exactly one tracked error");
        AssertEqual(1, finalStats.deallocations, "Consumer disposal destroys the tracked error exactly once");
        AssertEqual(0, finalStats.live, "No optional-error subscript payload remains live");
        TestLogger.Info("TrackedErrorBag optional-error subscript balanced one owned error box");
    }

    public void TestErrorPropertyHolderReturnsSomeAndNoneThroughDirectPointerWrapper()
    {
        using var empty = new ErrorPropertyHolder(false);
        AssertNull(empty.LastError, "False property state returns nil");

        using var populated = new ErrorPropertyHolder(true);
        using var failure = populated.LastError;
        AssertNotNull(failure, "True property state returns an AnyError");
        AssertEqual("missing", failure!.LocalizedDescription,
            "Optional-error property preserves the Swift payload");
        TestLogger.Info("ErrorPropertyHolder bypassed the decomposed existential getter path");
    }

    #endregion
}
