// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

#pragma warning disable SB0001 // CallConvSwift P/Invoke warning

namespace RuntimeTestsApp.Patterns;

/// <summary>Exercises N6, including the nested cache's optional entry returns.</summary>
public class CachePatternTests : TestBase
{
    public CachePatternTests(TestResults results) : base(results) { }

    public void TestDataPipelineSharedSingleton()
    {
        using var pipeline = new DataPipeline(label: "test-pipeline");
        AssertEqual("test-pipeline", pipeline.Label, "New pipeline label");

        using var shared = DataPipeline.Shared;
        AssertNotNull(shared, "Shared pipeline access");
        AssertEqual("shared", shared.Label, "Shared pipeline label");
    }

    public void TestCacheStoreAndRetrieve()
    {
        using var pipeline = new DataPipeline(label: "store-test");
        using var cache = pipeline.Cache;
        using var entry = new CachedEntry(data: "image-data", size: 1024, timestamp: 1.0);
        cache.StoreItem(entry, "key1");
        AssertTrue(cache.ContainsItem("key1"), "Stored key is present");
        using var retrieved = cache.CachedItem("key1");
        AssertNotNull(retrieved, "Lookup returns the stored entry");
        AssertEqual("image-data", retrieved!.Data, "Stored entry data after lookup");
        AssertEqual(1024, retrieved.Size, "Stored entry size after lookup");
    }

    public void TestCacheRetrieveNonexistent()
    {
        using var pipeline = new DataPipeline(label: "miss-test");
        using var cache = pipeline.Cache;
        using var result = cache.CachedItem("nonexistent");
        AssertNull(result, "Lookup of missing key");
        AssertFalse(cache.ContainsItem("nonexistent"), "Containment check of missing key");
    }

    public void TestCacheMultipleEntries()
    {
        using var pipeline = new DataPipeline(label: "multi-test");
        using var cache = pipeline.Cache;
        using var first = new CachedEntry(data: "alpha", size: 100, timestamp: 1.0);
        using var middle = new CachedEntry(data: "beta", size: 200, timestamp: 2.0);
        using var last = new CachedEntry(data: "gamma", size: 300, timestamp: 3.0);
        cache.StoreItem(first, "a");
        cache.StoreItem(middle, "b");
        cache.StoreItem(last, "c");

        using var retrievedFirst = cache.CachedItem("a");
        using var retrievedLast = cache.CachedItem("c");
        AssertEqual("alpha", retrievedFirst!.Data, "First of three stored entries");
        AssertEqual("gamma", retrievedLast!.Data, "Last of three stored entries");
        AssertTrue(cache.ContainsItem("b"), "Middle key present before removing it");

        cache.RemoveItem("b");
        AssertFalse(cache.ContainsItem("b"), "Middle key absent after removing it");
        AssertTrue(cache.ContainsItem("a"), "First key retained after removing the middle key");
        AssertTrue(cache.ContainsItem("c"), "Last key retained after removing the middle key");

        cache.RemoveAll();
        AssertFalse(cache.ContainsItem("a"), "First key absent after clearing");
        AssertFalse(cache.ContainsItem("c"), "Last key absent after clearing");
    }

    public void TestCacheMakeKey()
    {
        using var pipeline = new DataPipeline(label: "key-test");
        using var cache = pipeline.Cache;
        var key = cache.MakeKey("https://example.com/image.jpg", "thumb");
        AssertEqual("https://example.com/image.jpg#thumb", key, "Image URL plus thumbnail cache key");
    }

    public void TestCacheOverwrite()
    {
        using var pipeline = new DataPipeline(label: "overwrite-test");
        using var cache = pipeline.Cache;
        using var original = new CachedEntry(data: "original", size: 100, timestamp: 1.0);
        using var updated = new CachedEntry(data: "updated", size: 200, timestamp: 2.0);

        cache.StoreItem(original, "key");
        using var before = cache.CachedItem("key");
        AssertEqual("original", before!.Data, "Entry before overwrite");

        cache.StoreItem(updated, "key");
        using var after = cache.CachedItem("key");
        AssertEqual("updated", after!.Data, "Entry after overwrite");
    }

    public void TestCachedEntryConstruction()
    {
        using var entry = new CachedEntry(data: "payload", size: 512, timestamp: 99.5);
        AssertEqual("payload", entry.Data, "Constructed entry data");
        AssertEqual(512, entry.Size, "Constructed entry size");
        AssertApproxEqual(99.5, entry.Timestamp, message: "Constructed entry timestamp");

        var description = entry.GetDescribe();
        AssertTrue(description.Contains("payload"), "Entry description includes data");
        AssertTrue(description.Contains("512"), "Entry description includes size");
    }
}
