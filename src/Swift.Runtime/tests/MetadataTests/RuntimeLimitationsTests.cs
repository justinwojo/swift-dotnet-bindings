// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Threading;
using Swift;
using Swift.Runtime;
using Swift.Runtime.InteropServices;
using Xunit;

namespace BindingsGeneration.Tests;

public class RuntimeLimitationsTests
{
    /// <summary>
    /// Verifies the three-way runtime taxonomy on desktop CoreCLR.
    /// On desktop: IsMonoRuntime=false, IsDynamicCodeSupported=true, IsNativeAotRuntime=false.
    /// Critical: static constructors in SwiftArray/SwiftString use IsNativeAotRuntime (not
    /// IsDynamicCodeSupported) to gate NativeAOT-only code, because Mono AOT on iOS simulator
    /// also has IsDynamicCodeSupported=false but must NOT run NativeAOT init.
    /// </summary>
    [Fact]
    public void DesktopCoreClr_ReportsJitRuntimeFlavor()
    {
        // IsNativeAotRuntime = !IsMonoRuntime && !IsDynamicCodeSupported
        // On desktop: IsMonoRuntime=false, IsDynamicCodeSupported=true → IsNativeAotRuntime=false
        // This ensures NativeAOT-only code (SwiftArray init, SwiftString conformance registration)
        // does NOT run on Mono AOT (where IsDynamicCodeSupported is also false).
        Assert.False(SwiftRuntimeInfo.IsNativeAotRuntime);
        Assert.False(SwiftRuntimeInfo.IsMonoRuntime);
        Assert.True(RuntimeFeature.IsDynamicCodeSupported);
    }

    [Fact]
    public void Registry_NamesEachUpstreamFilingAndItsWorkaround()
    {
        var expected = new (RuntimeLimitations.Limitation Kind, string Diagnostic, string Filing, string Workaround)[]
        {
            (RuntimeLimitations.Limitation.MonoCallConvSwiftJitAssertion,
                "jit-info.c:918", "Issue 1", "@_silgen_name wrapper"),
            (RuntimeLimitations.Limitation.NonBlittableCallConvSwiftRejection,
                "marshal.c:3729", "Issue 2", "@_cdecl wrapper"),
            (RuntimeLimitations.Limitation.MonoSwiftCallDoneBlockingAbort,
                "DONE_BLOCKING", "Issue 3", "@_cdecl Swift wrapper"),
            (RuntimeLimitations.Limitation.MonoAsyncSafeHandleLifetime,
                "SafeHandle", "Tracking-issue comment", "DangerousGetHandle() + Arc.Retain/Release"),
        };
        Assert.Equal(expected.Select(e => e.Kind).Order(), RuntimeLimitations.GetAllLimitations().Order());
        foreach (var (kind, diagnostic, filing, workaround) in expected)
        {
            var description = RuntimeLimitations.Describe(kind);
            Assert.True(!string.IsNullOrWhiteSpace(description) &&
                !description.Contains("Unknown runtime limitation", StringComparison.OrdinalIgnoreCase),
                $"{kind}: no diagnostic description.");
            Assert.True(description.Contains(diagnostic, StringComparison.OrdinalIgnoreCase),
                $"{kind}: missing diagnostic '{diagnostic}' in '{description}'.");
            Assert.True(description.Contains(filing, StringComparison.OrdinalIgnoreCase),
                $"{kind}: missing filing '{filing}' in '{description}'.");
            Assert.True(description.Contains($"Workaround: {workaround}", StringComparison.OrdinalIgnoreCase),
                $"{kind}: missing workaround '{workaround}' in '{description}'.");
            if (kind == RuntimeLimitations.Limitation.MonoAsyncSafeHandleLifetime)
                Assert.DoesNotContain("Issue 3", description, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void DesktopCoreClrNotAffectedByAnyLimitation()
    {
        // On desktop CoreCLR (where unit tests run), no runtime-specific limitation applies.
        // Desktop CoreCLR is neither Mono (iOS simulator) nor NativeAOT (iOS device).
        // IsDynamicCodeSupported=true on CoreCLR, false on both NativeAOT and Mono AOT.
        var affected = RuntimeLimitations.GetAffectedLimitations();
        Assert.Empty(affected);
    }

    [Fact]
    public void NoLimitationAffectsDesktopCoreClr()
    {
        // Verify each limitation individually returns false on desktop CoreCLR.
        // Desktop is not Mono (IsMonoRuntime=false) and not NativeAOT
        // (IsDynamicCodeSupported=true), so no limitation should match.
        Assert.False(RuntimeLimitations.IsAffected(
            RuntimeLimitations.Limitation.MonoCallConvSwiftJitAssertion),
            "Mono JIT assertion should not affect desktop CoreCLR");
        Assert.False(RuntimeLimitations.IsAffected(
            RuntimeLimitations.Limitation.NonBlittableCallConvSwiftRejection),
            "Non-blittable rejection is Mono+NativeAOT only, not desktop CoreCLR");
        Assert.False(RuntimeLimitations.IsAffected(
            RuntimeLimitations.Limitation.MonoSwiftCallDoneBlockingAbort),
            "Mono CallConvSwift DONE_BLOCKING abort is Mono-only, not desktop CoreCLR");
        Assert.False(RuntimeLimitations.IsAffected(
            RuntimeLimitations.Limitation.MonoAsyncSafeHandleLifetime),
            "Mono async SafeHandle is iOS simulator only, not desktop CoreCLR");
    }

    /// <summary>
    /// Verifies that SwiftArray&lt;ExistentialContainer1&gt;.TryEagerInitialize() completes
    /// without throwing. On current runtimes, ExistentialContainer1 metadata lookup
    /// succeeds (returns true). The try-catch in TryEagerInitialize() ensures graceful
    /// fallback if metadata becomes unavailable in future runtime versions.
    /// </summary>
    [Fact]
    public void SwiftArrayOfExistentialContainer_TryEagerInitialize_ReturnsGracefully()
    {
        // TryEagerInitialize() should never throw — it either succeeds (true) or
        // catches internally and falls back to lazy init (false).
        var result = SwiftArray<ExistentialContainer1>.TryEagerInitialize();
        // On current runtime, metadata lookup succeeds for ExistentialContainer1
        Assert.True(result, "TryEagerInitialize should succeed for ExistentialContainer1 " +
            "on the current runtime");
    }

    /// <summary>
    /// Verifies that SwiftResult&lt;nint, nint&gt;.TryEagerInitialize() completes
    /// without throwing. Returns false because nint does not conform to Swift.Error
    /// (Result metadata accessor requires the Error witness table for the Failure type).
    /// </summary>
    [Fact]
    public void SwiftResult_TryEagerInitialize_ReturnsGracefully()
    {
        var result = SwiftResult<nint, nint>.TryEagerInitialize();
        // nint doesn't conform to Swift.Error, so metadata resolution fails gracefully
        Assert.False(result, "TryEagerInitialize should return false for SwiftResult<nint, nint> " +
            "(nint does not conform to Swift.Error)");
    }

    /// <summary>
    /// Verifies that SwiftDictionary&lt;nint, nint&gt;.TryEagerInitialize() completes
    /// without throwing. Mirrors the SwiftArray test — both runtime container types must
    /// populate TypeMetadata.Cache during cctor on NativeAOT so that
    /// SwiftOptional&lt;SwiftDictionary&lt;...&gt;&gt;.cctor field initializers can resolve
    /// metadata via TypeMetadata.GetTypeMetadataOrThrow without falling back to reflection
    /// (which fails on NativeAOT for explicit interface implementations on closed generics).
    /// </summary>
    [Fact]
    public void SwiftDictionary_TryEagerInitialize_ReturnsGracefully()
    {
        // TryEagerInitialize() should never throw — it either succeeds (true) or
        // catches internally and falls back to lazy init (false).
        var result = Swift.SwiftDictionary<nint, nint>.TryEagerInitialize();
        Assert.True(result,
            "TryEagerInitialize should succeed for SwiftDictionary<nint, nint> on the current runtime");
    }

    /// <summary>
    /// Verifies that SwiftSet&lt;nint&gt;.TryEagerInitialize() completes without throwing.
    /// Same architectural reason as SwiftDictionary — eager metadata cache population for
    /// NativeAOT explicit-interface-implementation closed generics.
    /// </summary>
    [Fact]
    public void SwiftSet_TryEagerInitialize_ReturnsGracefully()
    {
        var result = Swift.SwiftSet<nint>.TryEagerInitialize();
        Assert.True(result,
            "TryEagerInitialize should succeed for SwiftSet<nint> on the current runtime");
    }

    [Fact]
    public void SwiftArray_CachedMetadata_IsThreadSafe()
    {
        // Access SwiftArray<nint> metadata from multiple threads concurrently.
        // Lazy<T> (ExecutionAndPublication mode) ensures exactly one thread computes
        // the value while others wait. This test verifies no race conditions.
        const int threadCount = 10;
        var barrier = new System.Threading.Barrier(threadCount);
        var exceptions = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        var threads = new Thread[threadCount];

        for (int i = 0; i < threadCount; i++)
        {
            threads[i] = new Thread(() =>
            {
                try
                {
                    barrier.SignalAndWait();
                    using var array = new SwiftArray<nint>();
                    _ = array.Count;
                }
                catch (Exception ex)
                {
                    exceptions.Add(ex);
                }
            });
            threads[i].Start();
        }

        foreach (var t in threads)
            t.Join();

        Assert.Empty(exceptions);
    }

    // The DONE_BLOCKING abort is a Mono register-allocation defect: its wrapper can park
    // the GC-safe-region cookie in x20, the register the Swift calling convention
    // reserves for an untyped SwiftSelf, and then overwrite it with the call's own self
    // argument. It is therefore NOT specific to Set.insert, nor to any argument or
    // return shape. This registry is consulted as the exhaustive list that decides
    // whether a crash is upstream or ours, so a description that re-narrows this entry
    // to one stdlib member would send the next occurrence back to the generator.
    [Theory]
    [InlineData("x20")]
    [InlineData("register allocator")]
    [InlineData("untyped SwiftSelf")]
    public void DoneBlockingDescriptionKeepsRegisterLevelScope(string expectedSubstring)
    {
        var description = RuntimeLimitations.Describe(
            RuntimeLimitations.Limitation.MonoSwiftCallDoneBlockingAbort);
        Assert.Contains(expectedSubstring, description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DoneBlockingDescriptionIsNotScopedToSetInsertAlone()
    {
        var description = RuntimeLimitations.Describe(
            RuntimeLimitations.Limitation.MonoSwiftCallDoneBlockingAbort);

        // Naming Set.insert is fine (it is the originally filed instance); claiming the
        // limitation only happens "when calling Swift Set.insert" is what was wrong.
        Assert.DoesNotContain("when calling Swift Set.insert", description,
            StringComparison.OrdinalIgnoreCase);
    }

    // The registry decides upstream-vs-ours, so its stated breadth must not run ahead of
    // the evidence. Two arms are only mechanically possible, never observed: a cookie
    // parked in x21 (the SwiftError register), and a typed SwiftSelf<T>, whose self
    // travels in ordinary argument registers and so leaves an x20 cookie intact. If the
    // description ever presents either as established, a future crash on one of those
    // shapes gets waved through as upstream instead of being diagnosed.
    [Fact]
    public void DoneBlockingDescriptionMarksTheUnobservedArmsAsUnconfirmed()
    {
        var description = RuntimeLimitations.Describe(
            RuntimeLimitations.Limitation.MonoSwiftCallDoneBlockingAbort);

        Assert.Contains("x21/SwiftError arm is mechanically possible but unobserved", description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("typed SwiftSelf<T> travels in ordinary argument registers and is not implicated", description, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("any SwiftSelf/SwiftError P/Invoke", description,
            StringComparison.OrdinalIgnoreCase);
    }
}
