// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

#pragma warning disable SB0001 // CallConvSwift P/Invoke warning

namespace RuntimeTestsApp.Async;

/// <summary>
/// Tests async factory results for animation assets and bundles, plus the cache lifecycle.
/// </summary>
public class AsyncFactoryMethodTests : TestBase
{
    public AsyncFactoryMethodTests(TestResults results) : base(results) { }

    public async Task TestLoadAnimationFromFile()
    {
        var asset = await WithTimeout(
            AnimationAsset.LoadFromFileAsync("/path/to/animation.json"),
            DefaultAsyncTimeout);
        AssertNotNull(asset, "LoadFromFileAsync with a file path returns an asset");
        AssertEqual("animation.json", asset!.Name, "LoadFromFileAsync extracts the filename");
        AssertEqual(60, asset.FrameCount, "LoadFromFileAsync frame count");
        AssertApproxEqual(2.0, asset.Duration, message: "LoadFromFileAsync duration");
        AssertTrue(asset.GetDescribe().StartsWith("animation.json: 60 frames,", StringComparison.Ordinal),
            "The file-loaded asset's description includes its name and frame count");

        var empty = await WithTimeout(AnimationAsset.LoadFromFileAsync(""), DefaultAsyncTimeout);
        AssertNull(empty, "LoadFromFileAsync with an empty path returns null");
    }

    public async Task TestLoadAnimationFromData()
    {
        var data = new byte[] { 0x7B, 0x22, 0x76, 0x22, 0x7D };
        var asset = await WithTimeout(AnimationAsset.LoadFromDataAsync(data, "test.anim"), DefaultAsyncTimeout);
        AssertEqual("test.anim", asset.Name, "LoadFromDataAsync preserves the filename");
        AssertEqual(5, asset.FrameCount, "LoadFromDataAsync frame count matches the byte count");
        AssertTrue(asset.GetDescribe().StartsWith("test.anim: 5 frames,", StringComparison.Ordinal),
            "The byte-loaded asset's description includes its name and frame count");
    }

    public async Task TestLoadAnimationFromUrl()
    {
        var asset = await WithTimeout(
            AnimationAsset.LoadFromUrlAsync("https://cdn.example.com/anim.json"),
            DefaultAsyncTimeout);
        AssertNotNull(asset, "LoadFromUrlAsync with an HTTP URL returns an asset");
        AssertEqual("anim.json", asset!.Name, "LoadFromUrlAsync extracts the filename");
        AssertEqual(120, asset.FrameCount, "LoadFromUrlAsync frame count");
        AssertApproxEqual(4.0, asset.Duration, message: "LoadFromUrlAsync duration");
        AssertTrue(asset.GetDescribe().StartsWith("anim.json: 120 frames,", StringComparison.Ordinal),
            "The URL-loaded asset's description includes its name and frame count");

        var empty = await WithTimeout(AnimationAsset.LoadFromUrlAsync(""), DefaultAsyncTimeout);
        AssertNull(empty, "LoadFromUrlAsync with an empty URL returns null");

        var nonHttp = await WithTimeout(AnimationAsset.LoadFromUrlAsync("file:///local/path"), DefaultAsyncTimeout);
        AssertNull(nonHttp, "LoadFromUrlAsync with a file URL returns null");
    }

    public async Task TestLoadBundleFromFile()
    {
        var loaded = await WithTimeout(AnimationBundle.LoadFromFileAsync("/path/to/bundle.anim"), DefaultAsyncTimeout);
        AssertNotNull(loaded, "LoadFromFileAsync with a bundle path returns a bundle");
        AssertEqual("bundle.anim", loaded!.Filename, "LoadFromFileAsync extracts the bundle filename");

        var empty = await WithTimeout(AnimationBundle.LoadFromFileAsync(""), DefaultAsyncTimeout);
        AssertNull(empty, "LoadFromFileAsync with an empty bundle path returns null");

        var bundle = await WithTimeout(AnimationBundle.LoadFromFileAsync("/test/bundle.anim"), DefaultAsyncTimeout);
        AssertNotNull(bundle, "LoadFromFileAsync returns the bundle for index checks");
        AssertEqual(2, bundle!.GetAnimationCount(), "The indexed bundle has two animations");
        var first = bundle.Animation(0);
        AssertNotNull(first, "Bundle index 0 exists");
        AssertEqual("intro", first!.Name, "Bundle index 0 is the intro");
        var second = bundle.Animation(1);
        AssertNotNull(second, "Bundle index 1 exists");
        AssertEqual("loop", second!.Name, "Bundle index 1 is the loop");
        var outOfBounds = bundle.Animation(99);
        AssertNull(outOfBounds, "Bundle index 99 returns null");
    }

    public void TestAnimationCacheStoreAndRetrieve()
    {
        using var cache = new AnimationCacheStore();
        using var anim = new AnimationAsset(name: "test", frameCount: 30, duration: 1.0);
        cache.CacheAnimation(anim, "key1");
        AssertEqual(1, cache.CacheSize, "Cache size after storing key1");
        var retrieved = cache.CachedAnimation("key1");
        AssertNotNull(retrieved, "Cache hit for key1 returns the animation");
        AssertEqual("test", retrieved!.Name, "Cache hit for key1 preserves the stored name");

        cache.ClearCache();
        AssertEqual(0, cache.CacheSize, "Cache size after clearing key1");
    }

    public void TestAnimationCacheMiss()
    {
        using var cache = new AnimationCacheStore();
        var result = cache.CachedAnimation("nonexistent");
        AssertNull(result, "A fresh cache misses an unstored key");
    }
}
