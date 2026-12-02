// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Runtime.InteropServices;
using RuntimeTestsApp.Infrastructure;
using Swift;
using Swift.Runtime;
using Swift.Runtime.InteropServices;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.MemoryManagement;

#pragma warning disable SB0001 // every member here takes the direct Swift-convention import

/// <summary>
/// A member that takes a generic argument <c>inout</c> writes it back into the C# argument after
/// Swift returns, and that write-back builds the argument through its carrier, which can throw. By
/// then Swift has handed over the member's result at <c>+1</c>, and nothing has read it yet, so
/// nothing owns it but the wrapper. Each probe here passes a carrier that crosses into Swift but
/// cannot be read back, so every call throws from the write-back with a result outstanding; the
/// result holds a <c>TrackedRef</c>, which shows as live if the throwing exit orphaned it. A leak
/// here survives any number of collections. Members whose generic parameter is <c>inout</c> take
/// the direct Swift-convention import, so the shapes are those that import returns: a result
/// buffer a carrier adopts, a frozen struct returned in registers, a class or an Optional class
/// returned as a retained pointer, a generic class's initializer (failable or not, Swift- or
/// Objective-C-rooted), a frozen generic struct's initializer writing a raw buffer, and a function
/// with its own generic parameter. When Swift threw as well, Swift's error is what the member
/// raises, and it holds a <c>TrackedRef</c> too.
/// </summary>
public class WritebackResultOwnershipTests : TestBase
{
    public WritebackResultOwnershipTests(TestResults results) : base(results) { }

    private const int Calls = 20;

    private static void DrainFinalizers()
    {
        for (int i = 0; i < 4; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        GC.Collect();
    }

    private static void RegisterCarrier()
    {
        SwiftMarshal.RegisterSwiftObjectFactory<ThrowingWritebackCarrier>();
        SwiftMarshal.RegisterPayloadSemantics(typeof(ThrowingWritebackCarrier), PayloadConstructionSemantics.Copy);
    }

    /// <summary>
    /// Runs <paramref name="call"/> <see cref="Calls"/> times with a fresh carrier, requires every
    /// call to throw from the write-back, then requires every <c>TrackedRef</c> it produced to be gone.
    /// </summary>
    private void AssertThrowingWritebackReleasesResult(string label, Action<ThrowingWritebackCarrier, int> call)
    {
        RegisterCarrier();
        DrainFinalizers();
        LifetimeTracker.Reset();

        int thrown = LifetimeTracker.RunIsolated(() =>
        {
            int count = 0;
            for (int i = 0; i < Calls; i++)
            {
                var carrier = new ThrowingWritebackCarrier(1000 + i);
                try
                {
                    call(carrier, i);
                }
                catch (InvalidOperationException ex) when (ex.Message == ThrowingWritebackCarrier.Failure)
                {
                    count++;
                }
            }
            return count;
        });

        AssertEqual(Calls, thrown, $"{label}: every call throws from the write-back");
        DrainFinalizers();
        LifetimeTracker.AssertNoLeaks($"{label}: result abandoned by a throwing write-back");
    }

    /// <summary>A non-frozen struct result: its carrier would adopt the buffer, had it been read.</summary>
    public void TestAdoptingStructResultReleasedWhenWritebackThrows()
    {
        using var probe = new WritebackResultProbe<ThrowingWritebackCarrier>();
        AssertThrowingWritebackReleasesResult("non-frozen struct result", (carrier, i) =>
        {
            var value = carrier;
            using var _ = probe.MakeTracked(ref value, i);
        });
    }

    /// <summary>A frozen struct result holding a reference: its carrier would copy out of the buffer.</summary>
    public void TestCopyingStructResultReleasedWhenWritebackThrows()
    {
        using var probe = new WritebackResultProbe<ThrowingWritebackCarrier>();
        AssertThrowingWritebackReleasesResult("frozen struct result", (carrier, i) =>
        {
            var value = carrier;
            using var _ = probe.MakeFrozenTracked(ref value, i);
        });
    }

    /// <summary>A class result, returned directly as a retained pointer rather than through a buffer.</summary>
    public void TestClassResultReleasedWhenWritebackThrows()
    {
        using var probe = new WritebackResultProbe<ThrowingWritebackCarrier>();
        AssertThrowingWritebackReleasesResult("class result", (carrier, i) =>
        {
            var value = carrier;
            using var _ = probe.MakeTrackedRef(ref value, i);
        });
    }

    /// <summary>An Optional class result, returned directly as a retained pointer.</summary>
    public void TestOptionalClassResultReleasedWhenWritebackThrows()
    {
        using var probe = new WritebackResultProbe<ThrowingWritebackCarrier>();
        AssertThrowingWritebackReleasesResult("optional class result", (carrier, i) =>
        {
            var value = carrier;
            using var _ = probe.MakeOptionalTrackedRef(ref value, i);
        });
    }

    /// <summary>A generic class's initializer: the new instance is the unread result.</summary>
    public void TestInitializerResultReleasedWhenWritebackThrows()
    {
        AssertThrowingWritebackReleasesResult("initializer result", (carrier, i) =>
        {
            var value = carrier;
            using var _ = new WritebackResultBox<ThrowingWritebackCarrier>(ref value, i);
        });
    }

    /// <summary>A generic class's failable initializer: the new instance is the unread result.</summary>
    public void TestFailableInitializerResultReleasedWhenWritebackThrows()
    {
        AssertThrowingWritebackReleasesResult("failable initializer result", (carrier, i) =>
        {
            var value = carrier;
            if (WritebackResultBox<ThrowingWritebackCarrier>.TryCreateWithFailableTag(ref value, i, out var box))
                box.Dispose();
        });
    }

    /// <summary>
    /// A frozen generic struct holding a reference: its initializer writes into a raw buffer the
    /// constructor allocated, which nothing owns until the constructor adopts it.
    /// </summary>
    public void TestFrozenInitializerResultReleasedWhenWritebackThrows()
    {
        AssertThrowingWritebackReleasesResult("frozen initializer result", (carrier, i) =>
        {
            var value = carrier;
            using var _ = new WritebackThrowingFrozenBox<ThrowingWritebackCarrier>(ref value, i);
        });
    }

    /// <summary>
    /// An Objective-C-rooted generic class's initializer: the instance its creation helper holds
    /// is unread until the base constructor adopts it, after the write-back.
    /// </summary>
    public void TestObjCRootedInitializerResultReleasedWhenWritebackThrows()
    {
        AssertThrowingWritebackReleasesResult("ObjC-rooted initializer result", (carrier, i) =>
        {
            var value = carrier;
            using var _ = new WritebackObjCBox<ThrowingWritebackCarrier>(ref value, i);
        });
    }

    /// <summary>
    /// When Swift throws and the write-back after it throws too, Swift's error is the call's outcome:
    /// each initializer raises it, and the error (which holds a <c>TrackedRef</c>) is released with the
    /// exception rather than orphaned behind the write-back's own exception, as is result storage
    /// Swift never wrote.
    /// </summary>
    public void TestSwiftErrorRaisedWhenWritebackAlsoThrows()
    {
        RegisterCarrier();
        var members = new (string Label, Action<ThrowingWritebackCarrier, int> Call)[]
        {
            ("struct initializer", (carrier, tag) => { var value = carrier; using var _ = new WritebackThrowingStructBox<ThrowingWritebackCarrier>(ref value, tag); }),
            ("frozen struct initializer", (carrier, tag) => { var value = carrier; using var _ = new WritebackThrowingFrozenBox<ThrowingWritebackCarrier>(ref value, tag); }),
            ("class initializer", (carrier, tag) => { var value = carrier; using var _ = new WritebackThrowingClassBox<ThrowingWritebackCarrier>(ref value, tag); }),
            ("ObjC-rooted class initializer", (carrier, tag) => { var value = carrier; using var _ = new WritebackThrowingObjCBox<ThrowingWritebackCarrier>(ref value, tag); }),
        };

        foreach (var (label, call) in members)
        {
            DrainFinalizers();
            LifetimeTracker.Reset();
            int readBacks = ThrowingWritebackCarrier.ReadBackAttempts;
            int raised = LifetimeTracker.RunIsolated(() =>
            {
                int count = 0;
                for (int i = 0; i < Calls; i++)
                {
                    try
                    {
                        call(new ThrowingWritebackCarrier(2000 + i), -1 - i);
                    }
                    catch (SwiftException)
                    {
                        count++;
                    }
                    catch (InvalidOperationException ex) when (ex.Message == ThrowingWritebackCarrier.Failure)
                    {
                    }
                }
                return count;
            });
            AssertEqual(Calls, raised, $"{label}: Swift's error is raised, not the write-back's exception");
            AssertEqual(Calls, ThrowingWritebackCarrier.ReadBackAttempts - readBacks, $"{label}: the write-back ran before Swift's error was raised");
            DrainFinalizers();
            LifetimeTracker.AssertNoLeaks($"{label}: Swift error orphaned by a throwing write-back");
        }
    }

    /// <summary>
    /// The Objective-C-rooted initializer with a write-back that succeeds: Swift's write to the
    /// argument reaches the caller, an argument Swift leaves alone reads back as it was, the
    /// instance reads back, and nothing leaks.
    /// </summary>
    public void TestObjCRootedInitializerWritesBack()
    {
        DrainFinalizers();
        LifetimeTracker.Reset();

        LifetimeTracker.RunIsolated(() =>
        {
            using var seed = TestLibFunctions.MakeTrackedRefStruct(3);
            using var replacement = TestLibFunctions.MakeTrackedRefStruct(44);

            var value = seed;
            using (var box = new WritebackObjCBox<TrackedRefStruct>(ref value, replacement, 31))
            using (var held = box.Ref)
            {
                AssertEqual(31, held.Tag, "ObjC-rooted initializer result");
                AssertEqual(44, value.Value, "Swift's write to the inout argument reaches the caller");
            }
            value.Dispose();

            value = seed;
            using (var box = new WritebackObjCBox<TrackedRefStruct>(ref value, 32))
            using (var held = box.Ref)
            {
                AssertEqual(32, held.Tag, "ObjC-rooted initializer result");
                AssertEqual(3, value.Value, "an argument Swift leaves alone reads back as it was");
            }
            value.Dispose();
        });

        DrainFinalizers();
        LifetimeTracker.AssertNoLeaks("ObjC-rooted initializer after a successful write-back");
    }

    /// <summary>The direct Swift-convention import: a function with its own generic parameter.</summary>
    public void TestDirectConventionResultReleasedWhenWritebackThrows()
    {
        AssertThrowingWritebackReleasesResult("direct-convention result", (carrier, i) =>
        {
            var value = carrier;
            using var _ = TestLibFunctions.WritebackMakeTracked(ref value, i);
        });
    }

    /// <summary>
    /// A String result throws the write-back's exception, not a fault from the unread bytes, and the
    /// probe keeps working afterwards.
    /// </summary>
    public void TestStringResultSurvivesThrowingWriteback()
    {
        RegisterCarrier();
        using var probe = new WritebackResultProbe<ThrowingWritebackCarrier>();
        for (int i = 0; i < Calls; i++)
        {
            var value = new ThrowingWritebackCarrier(i);
            AssertThrows<InvalidOperationException>(() => probe.MakeLabel(ref value, i),
                "a String result's write-back throws the carrier's exception");
        }

        using var plain = new WritebackResultProbe<TrackedRefStruct>();
        using var seed = TestLibFunctions.MakeTrackedRefStruct(5);
        var arg = seed;
        AssertEqual("label-9", plain.MakeLabel(ref arg, 9), "a String result reads back when the write-back succeeds");
        arg.Dispose();
    }

    /// <summary>
    /// The same members with a carrier whose write-back succeeds: each result reads back, and the
    /// releases above did not take anything a successful read owns.
    /// </summary>
    public void TestResultsReadBackWhenWritebackSucceeds()
    {
        DrainFinalizers();
        LifetimeTracker.Reset();

        LifetimeTracker.RunIsolated(() =>
        {
            using var probe = new WritebackResultProbe<TrackedRefStruct>();
            using var seed = TestLibFunctions.MakeTrackedRefStruct(3);
            var value = seed;

            using (var tracked = probe.MakeTracked(ref value, 21))
                AssertEqual(21, tracked.Value, "non-frozen struct result");
            value.Dispose();
            value = seed;
            using (var frozen = probe.MakeFrozenTracked(ref value, 22))
                AssertEqual(22, frozen.Value, "frozen struct result");
            value.Dispose();
            value = seed;
            using (var direct = probe.MakeTrackedRef(ref value, 26))
                AssertEqual(26, direct.Tag, "class result");
            value.Dispose();
            value = seed;
            using (var free = TestLibFunctions.WritebackMakeTracked(ref value, 27))
                AssertEqual(27, free.Value, "function-level generic result");
            value.Dispose();
            value = seed;
            using (var optional = probe.MakeOptionalTrackedRef(ref value, 28))
                AssertEqual(28, optional?.Tag, "optional class result");
            value.Dispose();
            value = seed;
            using (var box = new WritebackResultBox<TrackedRefStruct>(ref value, 29))
            using (var held = box.Ref)
                AssertEqual(29, held.Tag, "initializer result");
            value.Dispose();
            value = seed;
            AssertTrue(WritebackResultBox<TrackedRefStruct>.TryCreateWithFailableTag(ref value, 30, out var created),
                "failable initializer result");
            using (created)
            using (var held = created.Ref)
                AssertEqual(30, held.Tag, "failable initializer result");
            value.Dispose();
            value = seed;
            AssertFalse(WritebackResultBox<TrackedRefStruct>.TryCreateWithFailableTag(ref value, -1, out _),
                "failable initializer reports nil");
            value.Dispose();
            value = seed;
            using (var frozenBox = new WritebackThrowingFrozenBox<TrackedRefStruct>(ref value, 31))
            using (var held = frozenBox.Ref)
                AssertEqual(31, held.Tag, "frozen initializer result");
            value.Dispose();
            value = seed;
            AssertThrows<SwiftException>(() => new WritebackThrowingFrozenBox<TrackedRefStruct>(ref value, -1),
                "frozen initializer raises Swift's error");
            value.Dispose();
        });

        DrainFinalizers();
        LifetimeTracker.AssertNoLeaks("results read back after a successful write-back");
    }

    /// <summary>
    /// A carrier that crosses into Swift as an <c>Int64</c> but cannot be read back: the write-back
    /// materializes the argument through <see cref="NewFromPayload"/>, which throws. It holds no
    /// references, so the only Swift values a probe can leak are the results.
    /// </summary>
    public sealed class ThrowingWritebackCarrier : ISwiftStruct
    {
        public const string Failure = "Injected write-back failure";

        /// <summary>How many write-backs have tried to read a carrier back.</summary>
        public static int ReadBackAttempts;

        private readonly long value;
        public ThrowingWritebackCarrier(long value) => this.value = value;

        public void Dispose() { }
        public static TypeMetadata GetTypeMetadata() => TypeMetadata.GetTypeMetadataOrThrow<long>();
        public static PayloadConstructionSemantics PayloadConstructionSemantics => PayloadConstructionSemantics.Copy;
        public static ISwiftObject NewFromPayload(IntPtr payload)
        {
            System.Threading.Interlocked.Increment(ref ReadBackAttempts);
            throw new InvalidOperationException(Failure);
        }
        public int MarshalToSwift(ref Span<byte> destination)
        {
            MemoryMarshal.Write(destination, in value);
            return sizeof(long);
        }
        public static ProtocolConformanceDescriptor GetProtocolConformanceDescriptor<TProtocol>() where TProtocol : class
            => throw new NotSupportedException();
    }
}
